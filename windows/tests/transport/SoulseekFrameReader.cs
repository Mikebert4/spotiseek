using System.Buffers.Binary;

namespace SpotifySeek.Native.Tests.Transport;

internal static class SoulseekFrameReader
{
    private const int MaximumFrameBytes = 1024 * 1024;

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
}
