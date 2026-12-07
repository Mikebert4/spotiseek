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
        await SoulseekTestWire.WriteAsync(wire, writer =>
        {
            writer.Write(LoginCode);
            SoulseekTestWire.WriteText(writer, user);
            SoulseekTestWire.WriteText(writer, password);
            writer.Write(majorVersion);
            SoulseekTestWire.WriteText(writer, LoginChecksum(user, password));
            writer.Write(minorVersion);
        }, cancellationToken);

        if (!await ReadLoginResultAsync(wire, cancellationToken)) return false;

        await SoulseekTestWire.WriteAsync(wire, writer =>
        {
            writer.Write(FileSearchCode);
            writer.Write(token);
            SoulseekTestWire.WriteText(writer, query);
        }, cancellationToken);
        return true;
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
        var body = await SoulseekTestWire.ReadAsync(wire, sizeof(uint) + sizeof(byte), cancellationToken);
        using var reader = new BinaryReader(new MemoryStream(body, writable: false), Utf8);
        if (reader.ReadUInt32() != LoginCode)
            throw new InvalidDataException("The server sent an unexpected message before login.");

        var result = ReadFlag(reader);
        _ = SoulseekTestWire.ReadText(reader);
        if (result)
        {
            _ = reader.ReadUInt32(); // IP address reported by the server.
            _ = SoulseekTestWire.ReadText(reader); // Password checksum returned in the protocol reply.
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
}
