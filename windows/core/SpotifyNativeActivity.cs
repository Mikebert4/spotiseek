using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SpotifySeek.Native.Core;

// Structured application events for the current engine. Nothing is written to disk or captured from a console.
internal sealed partial class SpotifyNativeActivity
{
    internal const int Capacity = 300;
    private const int LabelLimit = 160;
    private const int MessageLimit = 2_000;
    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private readonly string[] _secrets;
    private readonly Queue<SpotifyWorkerActivity> _events = new(Capacity);
    private long _sequence;

    public SpotifyNativeActivity(TimeProvider clock, IEnumerable<string>? secrets = null)
    {
        _clock = clock;
        _secrets = (secrets ?? []).Where(secret => !string.IsNullOrEmpty(secret))
            .Distinct(StringComparer.Ordinal).OrderByDescending(secret => secret.Length).ToArray();
        StartedAt = Timestamp();
    }

    public string StartedAt { get; }
    public string Generation { get; } = Guid.NewGuid().ToString("N");

    public string Label(string value)
    {
        var label = TerminalControl().Replace(value ?? string.Empty, string.Empty);
        foreach (var secret in _secrets) label = label.Replace(secret, "[redacted]", StringComparison.Ordinal);
        label = Credential().Replace(label, "${label}[redacted]");
        var result = new StringBuilder(Math.Min(LabelLimit, label.Length));
        foreach (var character in label)
        {
            if (result.Length == LabelLimit) break;
            result.Append(char.IsControl(character) || CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.Format
                ? ' ' : character);
        }
        if (result.Length > 0 && char.IsHighSurrogate(result[^1])) result.Length--;
        return result.ToString().Trim();
    }

    public void Add(string level, string message, string? jobId = null)
    {
        if (message.Length > MessageLimit)
            message = message[..(char.IsHighSurrogate(message[MessageLimit - 1]) ? MessageLimit - 1 : MessageLimit)];
        lock (_gate)
        {
            if (_events.Count == Capacity) _events.Dequeue();
            _events.Enqueue(new(++_sequence, Timestamp(), level, message, jobId));
        }
    }

    public IReadOnlyList<SpotifyWorkerActivity> Read()
    {
        lock (_gate) return _events.ToArray();
    }

    private string Timestamp() => _clock.GetUtcNow().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    [GeneratedRegex(@"\x1b\[[0-?]*[ -/]*[@-~]", RegexOptions.CultureInvariant)]
    private static partial Regex TerminalControl();

    [GeneratedRegex(@"(?<label>\b(?:bearer|basic)\s+|\b(?:access_token|refresh_token|client_secret|password|authorization|code)\s*[=:]\s*)[^\s&;,]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Credential();
}
