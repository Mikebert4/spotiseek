using System.Text.RegularExpressions;

namespace SpotifySeek.Native.Core;

// Timed notices are a worker-compatibility rule for this service, not a standard wire restriction code.
internal sealed record SoulseekServerRestriction(uint MessageId, long UntilUnixMilliseconds)
{
    public const string Reason = "Soulseek has temporarily restricted this connection.";
    public const long LoginBanMilliseconds = 30 * 60_000;

    private static readonly Regex TimedBan = new(@"\byou have been banned for\s+([0-9]+)\s+minutes?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static SoulseekServerRestriction? ReadNotice(byte[] frame, long now)
    {
        try
        {
            using var reader = new BinaryReader(new MemoryStream(frame, writable: false));
            if (reader.ReadUInt32() != SoulseekServerProtocol.PrivateMessage) return null;
            var id = reader.ReadUInt32();
            var timestamp = reader.ReadUInt32();
            if (!string.Equals(SoulseekWireReader.ReadText(reader), "server", StringComparison.OrdinalIgnoreCase))
                return null;
            var match = TimedBan.Match(SoulseekWireReader.ReadText(reader));
            if (!match.Success) return null;
            var minutes = int.TryParse(match.Groups[1].Value, out var parsed) ? Math.Clamp(parsed, 1, 1440) : 1440;
            var start = timestamp == 0 ? now : Math.Min(now, timestamp * 1000L);
            return new(id, start + minutes * 60_000L);
        }
        catch (Exception error) when (error is EndOfStreamException or InvalidDataException)
        {
            return null;
        }
    }
}
