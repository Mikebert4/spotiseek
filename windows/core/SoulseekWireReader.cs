using System.Buffers.Binary;
using System.Text;

namespace SpotifySeek.Native.Core;

internal static class SoulseekWireReader
{
    private const int MaximumTextBytes = 16 * 1024;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    public static async Task<byte[]> ReadFrameAsync(
        Stream wire, int minimumBodyLength, int maximumBodyLength, CancellationToken cancellationToken)
    {
        var length = await ReadUInt32Async(wire, cancellationToken);
        if (length < minimumBodyLength || length > maximumBodyLength)
            throw new InvalidDataException("The peer sent an invalid frame length.");

        var body = new byte[(int)length];
        await wire.ReadExactlyAsync(body, cancellationToken);
        return body;
    }

    public static async Task<uint> ReadUInt32Async(Stream wire, CancellationToken cancellationToken)
    {
        var bytes = new byte[sizeof(uint)];
        await wire.ReadExactlyAsync(bytes, cancellationToken);
        return BinaryPrimitives.ReadUInt32LittleEndian(bytes);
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
