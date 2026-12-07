using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests.Transport;

internal static class SoulseekTestWire
{
    private const int MaximumFrameBytes = 1024 * 1024;

    public static async Task ExpectFileTransferTokenAsync(Stream wire, uint expectedToken, CancellationToken cancellationToken)
    {
        if (await SoulseekWireReader.ReadUInt32Async(wire, cancellationToken) != expectedToken)
            throw new InvalidDataException("The file connection has the wrong transfer token.");
    }

    public static Task<byte[]> ReadAsync(Stream wire, int minimumBodyLength, CancellationToken cancellationToken) =>
        SoulseekWireReader.ReadFrameAsync(wire, minimumBodyLength, MaximumFrameBytes, cancellationToken);

    public static Task WriteAsync(Stream wire, Action<BinaryWriter> writeBody, CancellationToken cancellationToken) =>
        SoulseekWireWriter.WriteFrameAsync(wire, writeBody, cancellationToken);

    public static void WriteText(BinaryWriter writer, string text) => SoulseekWireWriter.WriteText(writer, text);

    public static string ReadText(BinaryReader reader) => SoulseekWireReader.ReadText(reader);
}
