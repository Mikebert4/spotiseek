using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SpotifySeek.Native.Core;

internal sealed class WindowsProtectedJsonFile(string filename, string purpose)
{
    private readonly byte[] _entropy = Encoding.UTF8.GetBytes(purpose);

    public async Task<T?> LoadAsync<T>(CancellationToken cancellationToken) where T : class
    {
        ValidatePath();
        byte[] encrypted;
        try { encrypted = await File.ReadAllBytesAsync(filename, cancellationToken).ConfigureAwait(false); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }

        byte[]? plaintext = null;
        try
        {
            plaintext = WindowsDpapi.Unprotect(encrypted, _entropy);
            return JsonSerializer.Deserialize<T>(plaintext) ?? throw new JsonException();
        }
        catch (Exception exception) when (exception is JsonException or Win32Exception)
        {
            throw new InvalidDataException("The protected settings file could not be read for this Windows account.", exception);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encrypted);
            if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public async Task SaveAsync<T>(T value, CancellationToken cancellationToken)
    {
        ValidatePath();
        cancellationToken.ThrowIfCancellationRequested();
        var directory = Path.GetDirectoryName(Path.GetFullPath(filename))!;
        var temporary = Path.Combine(directory, Path.GetFileName(filename) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(value);
        byte[]? encrypted = null;
        try
        {
            encrypted = WindowsDpapi.Protect(plaintext, _entropy);
            Directory.CreateDirectory(directory);
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                await stream.WriteAsync(encrypted, cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, filename, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            if (encrypted is not null) CryptographicOperations.ZeroMemory(encrypted);
            try { File.Delete(temporary); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    public void Delete()
    {
        ValidatePath();
        if (File.Exists(filename)) File.Delete(filename);
    }

    private void ValidatePath()
    {
        if (!Path.IsPathFullyQualified(filename))
            throw new ArgumentException("The protected settings path must be absolute.", nameof(filename));
    }

    private static class WindowsDpapi
    {
        private const uint UiForbidden = 0x1;

        public static byte[] Protect(byte[] plaintext, byte[] entropy) => Transform(plaintext, entropy, protect: true);
        public static byte[] Unprotect(byte[] ciphertext, byte[] entropy) => Transform(ciphertext, entropy, protect: false);

        private static byte[] Transform(byte[] data, byte[] purpose, bool protect)
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("Credential protection requires Windows DPAPI.");
            var dataHandle = GCHandle.Alloc(data, GCHandleType.Pinned);
            var entropyHandle = GCHandle.Alloc(purpose, GCHandleType.Pinned);
            var input = new DataBlob(data.Length, dataHandle.AddrOfPinnedObject());
            var entropy = new DataBlob(purpose.Length, entropyHandle.AddrOfPinnedObject());
            DataBlob output = default;
            try
            {
                var success = protect
                    ? CryptProtectData(ref input, null, ref entropy, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output)
                    : CryptUnprotectData(ref input, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output);
                if (!success) throw new Win32Exception(Marshal.GetLastWin32Error());
                var result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, result.Length);
                return result;
            }
            finally
            {
                if (output.Data != IntPtr.Zero)
                {
                    if (!protect)
                        for (var offset = 0; offset < output.Size; offset++) Marshal.WriteByte(output.Data, offset, 0);
                    _ = LocalFree(output.Data);
                }
                entropyHandle.Free();
                dataHandle.Free();
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob(int size, IntPtr data)
        {
            public int Size = size;
            public IntPtr Data = data;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptProtectData(ref DataBlob input, string? description, ref DataBlob entropy,
            IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);

        [DllImport("crypt32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, ref DataBlob entropy,
            IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);
    }
}
