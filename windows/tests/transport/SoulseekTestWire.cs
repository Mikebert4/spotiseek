using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace SpotifySeek.Native.Tests.Transport;

internal static class SoulseekTestWire
{
    private const int MaximumFrameBytes = 1024 * 1024;
    private const int MaximumTextBytes = 16 * 1024;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    public static async Task ExpectFileTransferTokenAsync(Stream wire, uint expectedToken, CancellationToken cancellationToken)
    {
        var token = new byte[sizeof(uint)];
        await wire.ReadExactlyAsync(token, cancellationToken);
        if (BinaryPrimitives.ReadUInt32LittleEndian(token) != expectedToken)
            throw new InvalidDataException("The file connection has the wrong transfer token.");
    }

    public static async Task<byte[]> ReadAsync(Stream wire, int minimumBodyLength, CancellationToken cancellationToken)
    {
        var header = new byte[sizeof(uint)];
        await wire.ReadExactlyAsync(header, cancellationToken);
        var length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length < minimumBodyLength || length > MaximumFrameBytes)
            throw new InvalidDataException("The peer sent an invalid frame length.");

        var body = new byte[(int)length];
        await wire.ReadExactlyAsync(body, cancellationToken);
        return body;
    }

    public static async Task WriteAsync(Stream wire, Action<BinaryWriter> writeBody, CancellationToken cancellationToken)
    {
        using var packet = new MemoryStream();
        using var writer = new BinaryWriter(packet, Utf8, leaveOpen: true);
        try
        {
            writer.Write(0U);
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

    public static void WriteText(BinaryWriter writer, string text)
    {
        var bytes = Utf8.GetBytes(text);
        try
        {
            writer.Write((uint)bytes.Length);
            writer.Write(bytes);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public static string ReadText(BinaryReader reader)
    {
        var length = reader.ReadUInt32();
        if (length > MaximumTextBytes || length > reader.BaseStream.Length - reader.BaseStream.Position)
            throw new InvalidDataException("The peer string is truncated or exceeds its byte budget.");
        try { return Utf8.GetString(reader.ReadBytes((int)length)); }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException("The peer sent a string that is invalid UTF-8.", exception);
        }
    }
}
