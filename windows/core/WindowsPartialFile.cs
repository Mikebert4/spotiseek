using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SpotifySeek.Native.Core;

internal readonly record struct WindowsPartialIdentity(ulong Volume, ulong FileIdLow, ulong FileIdHigh, long CreationTicks)
{
    public bool IsValid => (FileIdLow != 0 || FileIdHigh != 0) && CreationTicks > 0;
}

internal enum PartialRemoval { Removed, Missing, Pending }

internal static class WindowsPartialFile
{
    private const int FileRenameInfo = 3;
    private const int FileDispositionInfo = 4;
    private const int FileIdInfo = 18;
    private const uint Delete = 0x00010000;
    private const uint ReadAttributes = 0x00000080;
    private const uint Read = 0x80000000;
    private const uint ReadWrite = 0xC0000000;
    private const uint CreateExclusive = 1;
    private const uint OpenExisting = 3;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint OverlappedSequential = 0x48000000;
    private const int FileNotFound = 2;

    public static FileStream CreateNew(string path, int bufferSize)
    {
        var handle = CreateFile(path, ReadWrite | Delete, 0, IntPtr.Zero, CreateExclusive,
            OverlappedSequential, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw FileError("Could not create the song partial.", error);
        }
        try { return new FileStream(handle, FileAccess.ReadWrite, bufferSize, isAsync: true); }
        catch
        {
            MarkForDeletion(handle);
            handle.Dispose();
            throw;
        }
    }

    public static void Publish(SafeFileHandle file, string destination)
    {
        var lengthOffset = Marshal.OffsetOf<RenameHeader>(nameof(RenameHeader.NameLength)).ToInt32();
        var nameOffset = Marshal.OffsetOf<RenameHeader>(nameof(RenameHeader.FirstCharacter)).ToInt32();
        var byteLength = Encoding.Unicode.GetByteCount(destination);
        var information = new byte[nameOffset + byteLength + sizeof(char)];
        // The replace flag and root-directory handle are zero. Destination is an absolute path.
        BinaryPrimitives.WriteUInt32LittleEndian(information.AsSpan(lengthOffset), (uint)byteLength);
        Encoding.Unicode.GetBytes(destination.AsSpan(), information.AsSpan(nameOffset));
        if (!RenameByHandle(file, FileRenameInfo, information, (uint)information.Length))
            throw FileError("Could not publish the completed song.", Marshal.GetLastPInvokeError());
    }

    public static WindowsPartialIdentity? ReadIdentity(SafeFileHandle file)
    {
        try
        {
            if ((File.GetAttributes(file) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                !GetFileInformationByHandleEx(file, FileIdInfo, out var id, (uint)Marshal.SizeOf<FileId>()))
                return null;
            var identity = new WindowsPartialIdentity(id.Volume, id.Low, id.High, File.GetCreationTimeUtc(file).Ticks);
            return identity.IsValid ? identity : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    public static PartialRemoval Remove(string path, WindowsPartialIdentity expected)
    {
        // Keep the verified object open exclusively until the file system accepts deletion of that handle.
        using var file = OpenForRecovery(path, readContents: false, out var missing);
        if (file.IsInvalid) return missing ? PartialRemoval.Missing : PartialRemoval.Pending;
        if (ReadIdentity(file) != expected) return PartialRemoval.Pending;

        return MarkForDeletion(file) ? PartialRemoval.Removed : PartialRemoval.Pending;
    }

    public static SafeFileHandle OpenForRecovery(string path, bool readContents, out bool missing)
    {
        var access = Delete | ReadAttributes | (readContents ? Read : 0);
        var file = CreateFile(path, access, 0, IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero);
        missing = file.IsInvalid && Marshal.GetLastPInvokeError() == FileNotFound;
        return file;
    }

    public static bool MarkForDeletion(SafeFileHandle file)
    {
        byte deleteFile = 1;
        return SetFileInformationByHandle(file, FileDispositionInfo, ref deleteFile, sizeof(byte));
    }

    private static IOException FileError(string message, int error) => new(message, new Win32Exception(error));

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RenameHeader
    {
        public uint Flags;
        public IntPtr RootDirectory;
        public uint NameLength;
        public char FirstCharacter;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileId
    {
        public ulong Volume;
        public ulong Low;
        public ulong High;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass,
        out FileId information, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass,
        ref byte information, uint size);

    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RenameByHandle(SafeFileHandle file, int informationClass,
        [In] byte[] information, uint size);
}
