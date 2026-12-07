using System.Security.Cryptography;
using System.Text;
using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests.Transport;

internal static class SoulseekTestWire
{
    private const int MaximumFrameBytes = 1024 * 1024;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    public static async Task ExpectFileTransferTokenAsync(Stream wire, uint expectedToken, CancellationToken cancellationToken)
    {
        if (await SoulseekWireReader.ReadUInt32Async(wire, cancellationToken) != expectedToken)
            throw new InvalidDataException("The file connection has the wrong transfer token.");
    }

    public static Task<byte[]> ReadAsync(Stream wire, int minimumBodyLength, CancellationToken cancellationToken) =>
        SoulseekWireReader.ReadFrameAsync(wire, minimumBodyLength, MaximumFrameBytes, cancellationToken);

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

    public static string ReadText(BinaryReader reader) => SoulseekWireReader.ReadText(reader);
}
