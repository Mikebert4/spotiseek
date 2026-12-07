using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace SpotifySeek.Native.Core;

internal sealed record SoulseekPeerInvitation(string Peer, string Type, IPEndPoint Endpoint, uint CallbackToken);

internal static class SoulseekServerProtocol
{
    private const uint LoginCode = 1;
    private const uint WaitPortCode = 2;
    private const uint FileSearchCode = 26;
    public const uint GetPeerAddress = 3;
    public const int MaximumServerFrame = 1024 * 1024;
    public const uint ConnectToPeer = 18;
    public const uint PrivateMessage = 22;
    private const uint AcknowledgePrivateMessage = 23;
    public const uint CantConnectToPeer = 1001;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    public static Task WriteLoginAsync(Stream wire, string user, string password, uint majorVersion, uint minorVersion,
        CancellationToken cancellationToken) =>
        SoulseekWireWriter.WriteFrameAsync(wire, writer =>
        {
            writer.Write(LoginCode);
            SoulseekWireWriter.WriteText(writer, user);
            SoulseekWireWriter.WriteText(writer, password);
            writer.Write(majorVersion);
            SoulseekWireWriter.WriteText(writer, LoginChecksum(user, password));
            writer.Write(minorVersion);
        }, cancellationToken);

    public static Task WriteListenPortAsync(Stream wire, int port, CancellationToken cancellationToken) =>
        SoulseekWireWriter.WriteFrameAsync(wire, writer =>
        {
            writer.Write(WaitPortCode);
            writer.Write((uint)port);
        }, cancellationToken);

    public static Task WriteSearchAsync(Stream wire, uint token, string query, CancellationToken cancellationToken) =>
        SoulseekWireWriter.WriteFrameAsync(wire, writer =>
        {
            writer.Write(FileSearchCode);
            writer.Write(token);
            SoulseekWireWriter.WriteText(writer, query);
        }, cancellationToken);

    public static Task WritePeerRefusalAsync(Stream wire, SoulseekPeerInvitation invitation, CancellationToken cancellationToken) =>
        SoulseekWireWriter.WriteFrameAsync(wire, writer =>
        {
            writer.Write(CantConnectToPeer);
            writer.Write(invitation.CallbackToken);
            SoulseekWireWriter.WriteText(writer, invitation.Peer);
        }, cancellationToken);

    public static Task WritePeerAddressQueryAsync(Stream wire, string peer, CancellationToken cancellationToken) =>
        SoulseekWireWriter.WriteFrameAsync(wire, writer =>
        {
            writer.Write(GetPeerAddress);
            SoulseekWireWriter.WriteText(writer, peer);
        }, cancellationToken);

    public static Task WritePeerCallbackRequestAsync(Stream wire, string peer, uint token, CancellationToken cancellationToken) =>
        SoulseekWireWriter.WriteFrameAsync(wire, writer =>
        {
            writer.Write(ConnectToPeer);
            writer.Write(token);
            SoulseekWireWriter.WriteText(writer, peer);
            SoulseekWireWriter.WriteText(writer, "P");
        }, cancellationToken);

    public static Task WriteMessageAcknowledgementAsync(Stream wire, uint id, CancellationToken cancellationToken) =>
        SoulseekWireWriter.WriteFrameAsync(wire, writer =>
        {
            writer.Write(AcknowledgePrivateMessage);
            writer.Write(id);
        }, cancellationToken);

    public static (string Peer, IPEndPoint? Endpoint) ReadPeerAddress(byte[] frame)
    {
        using var reader = new BinaryReader(new MemoryStream(frame, writable: false));
        _ = reader.ReadUInt32();
        var peer = SoulseekWireReader.ReadText(reader);
        var address = ReadIPv4(reader);
        var port = reader.ReadUInt32();
        // Later servers may append obfuscation fields. Use only the advertised plain endpoint.
        return (peer, port is > 0 and <= ushort.MaxValue ? new IPEndPoint(address, (int)port) : null);
    }

    public static SoulseekPeerInvitation? ReadPeerInvitation(byte[] frame)
    {
        using var reader = new BinaryReader(new MemoryStream(frame, writable: false));
        if (reader.ReadUInt32() != ConnectToPeer) return null;
        var peer = SoulseekWireReader.ReadText(reader);
        var type = SoulseekWireReader.ReadText(reader);
        if (peer.Length == 0 || frame.Length - reader.BaseStream.Position != 5 * sizeof(uint) + sizeof(byte))
            return null;

        var address = ReadIPv4(reader);
        var port = reader.ReadUInt32();
        var token = reader.ReadUInt32();
        var privileged = reader.ReadByte();
        var obfuscation = reader.ReadUInt32();
        _ = reader.ReadUInt32(); // Obfuscated port is unused by this transport.
        return port is > 0 and <= ushort.MaxValue && token != 0 && privileged <= 1 && obfuscation == 0
            ? new(peer, type, new IPEndPoint(address, (int)port), token) : null;
    }

    public static IPAddress ReadIPv4(BinaryReader reader)
    {
        Span<byte> address = stackalloc byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32BigEndian(address, reader.ReadUInt32());
        return new IPAddress(address);
    }

    private static string LoginChecksum(string user, string password)
    {
        // The login protocol requires MD5 over the UTF-8 username and password.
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

    public static async Task<(bool Accepted, bool Restricted)> ReadLoginResultAsync(Stream wire, CancellationToken cancellationToken)
    {
        var body = await SoulseekWireReader.ReadFrameAsync(wire, sizeof(uint) + sizeof(byte), MaximumServerFrame,
            cancellationToken).ConfigureAwait(false);
        try
        {
            using var reader = new BinaryReader(new MemoryStream(body, writable: false), Utf8);
            if (reader.ReadUInt32() != LoginCode)
                throw new InvalidDataException("The server sent an unexpected message before login.");

            var result = ReadFlag(reader);
            var message = SoulseekWireReader.ReadText(reader);
            if (result)
            {
                _ = reader.ReadUInt32(); // IP address reported by the server.
                _ = SoulseekWireReader.ReadText(reader); // Returned login checksum.
                _ = ReadFlag(reader); // Supporter flag.
            }
            return (result, !result && string.Equals(message, "BANNED", StringComparison.OrdinalIgnoreCase));
        }
        finally { CryptographicOperations.ZeroMemory(body); }
    }

    private static bool ReadFlag(BinaryReader reader) => reader.ReadByte() switch
    {
        0 => false,
        1 => true,
        _ => throw new InvalidDataException("The server sent an invalid flag.")
    };
}
