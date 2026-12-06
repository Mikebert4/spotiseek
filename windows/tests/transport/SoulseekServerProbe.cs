using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace SpotifySeek.Native.Tests.Transport;

// Test-only connection to a scripted server. The shipping app still uses the Node transport.
internal static class SoulseekServerProbe
{
    private const uint LoginCode = 1;
    private const uint FileSearchCode = 26;
    private const int MaximumReplyBytes = 1024 * 1024;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    public static async Task<bool> SendSearchAfterLoginAsync(
        IPEndPoint server, string user, string password, uint majorVersion, uint minorVersion,
        uint token, string query, CancellationToken cancellationToken)
    {
        if (!IPAddress.IsLoopback(server.Address))
            throw new ArgumentException("The transport probe is limited to loopback fixtures.", nameof(server));

        using var client = new TcpClient(server.AddressFamily);
        await client.ConnectAsync(server, cancellationToken);
        await using var wire = client.GetStream();
        await WriteFrameAsync(wire, LoginCode, writer =>
        {
            WriteText(writer, user);
            WriteText(writer, password);
            writer.Write(majorVersion);
            WriteText(writer, LoginChecksum(user, password));
            writer.Write(minorVersion);
        }, cancellationToken);

        if (!await ReadLoginResultAsync(wire, cancellationToken)) return false;

        await WriteFrameAsync(wire, FileSearchCode, writer =>
        {
            writer.Write(token);
            WriteText(writer, query);
        }, cancellationToken);
        return true;
    }

    private static async Task WriteFrameAsync(Stream wire, uint code, Action<BinaryWriter> writeBody,
        CancellationToken cancellationToken)
    {
        using var packet = new MemoryStream();
        using var writer = new BinaryWriter(packet, Utf8, leaveOpen: true);
        try
        {
            writer.Write(0U);
            writer.Write(code);
            writeBody(writer);
            var length = checked((int)packet.Length);
            packet.Position = 0;
            writer.Write((uint)(length - sizeof(uint)));
            await wire.WriteAsync(packet.GetBuffer().AsMemory(0, length), cancellationToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(packet.GetBuffer().AsSpan(0, checked((int)packet.Length)));
        }
    }

    private static void WriteText(BinaryWriter writer, string text)
    {
        var bytes = Utf8.GetBytes(text);
        try
        {
            writer.Write((uint)bytes.Length);
            writer.Write(bytes);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static string LoginChecksum(string user, string password)
    {
        // MD5 is required by the wire protocol. The fixture has no password-storage role.
        var userLength = Utf8.GetByteCount(user);
        var bytes = new byte[checked(userLength + Utf8.GetByteCount(password))];
        try
        {
            Utf8.GetBytes(user.AsSpan(), bytes.AsSpan(0, userLength));
            Utf8.GetBytes(password.AsSpan(), bytes.AsSpan(userLength));
            return Convert.ToHexStringLower(MD5.HashData(bytes));
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static async Task<bool> ReadLoginResultAsync(Stream wire, CancellationToken cancellationToken)
    {
        var header = new byte[sizeof(uint)];
        await wire.ReadExactlyAsync(header, cancellationToken);
        var length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length < sizeof(uint) + sizeof(byte) || length > MaximumReplyBytes)
            throw new InvalidDataException("The server sent an invalid frame length.");

        var body = new byte[(int)length];
        await wire.ReadExactlyAsync(body, cancellationToken);
        using var reader = new BinaryReader(new MemoryStream(body, writable: false), Utf8);
        if (reader.ReadUInt32() != LoginCode)
            throw new InvalidDataException("The server sent an unexpected message before login.");

        var result = ReadFlag(reader);
        SkipText(reader);
        if (result)
        {
            _ = reader.ReadUInt32(); // IP address reported by the server.
            SkipText(reader); // Password checksum returned in the protocol reply.
            _ = ReadFlag(reader); // Supporter flag.
        }
        return result;
    }

    private static bool ReadFlag(BinaryReader reader) => reader.ReadByte() switch
    {
        0 => false,
        1 => true,
        _ => throw new InvalidDataException("The server sent an invalid flag.")
    };

    private static void SkipText(BinaryReader reader)
    {
        var length = reader.ReadUInt32();
        var stream = reader.BaseStream;
        if (length > stream.Length - stream.Position)
            throw new InvalidDataException("The server sent an invalid string length.");
        stream.Position += length;
    }
}
