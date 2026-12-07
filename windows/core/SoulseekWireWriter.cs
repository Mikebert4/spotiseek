using System.Security.Cryptography;
using System.Text;

namespace SpotifySeek.Native.Core;

internal static class SoulseekWireWriter
{
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    public static async Task WriteFrameAsync(Stream wire, Action<BinaryWriter> writeBody, CancellationToken cancellationToken)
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
            await wire.WriteAsync(packet.GetBuffer().AsMemory(0, length), cancellationToken).ConfigureAwait(false);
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
}
