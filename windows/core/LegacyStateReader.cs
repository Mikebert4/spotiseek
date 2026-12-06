using System.Text.Json;

namespace SpotifySeek.Native.Core;

public sealed record LegacyDownloadSettings(string ParentFolder, int ParallelDownloads);
public sealed record LegacySkippedSong(string Uri, string Artist, string Title);
public sealed record LegacyStateSnapshot(
    int DownloadHistoryTrackCount,
    LegacyDownloadSettings? DownloadSettings,
    IReadOnlyList<LegacySkippedSong> SkippedSongs,
    int MatchFeedbackTrackCount,
    int PendingReviewCount,
    bool HasSearchPolicy,
    bool HasEncryptedCredentials);

/// <summary>
/// Read-only reader for the version 1 Node state files. It deliberately never parses or
/// exports the encrypted PowerShell credential file.
/// </summary>
public sealed class LegacyStateReader
{
    private const long JavaScriptMaxSafeInteger = 9_007_199_254_740_991;

    public LegacyStateSnapshot Read(SpotifySeekDataPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);

        using var history = ReadJson(paths.DownloadHistory);
        using var downloadSettings = ReadJson(paths.DownloadSettings);
        using var skips = ReadJson(paths.SkippedSongs);
        using var matches = ReadJson(paths.TrackMatches);
        using var policy = ReadJson(paths.SearchPolicy);

        var historyCount = 0;
        if (history is not null)
        {
            RequireVersion(history.RootElement, SpotifySeekDataPaths.DownloadHistoryName);
            historyCount = RequireObject(history.RootElement, "tracks", SpotifySeekDataPaths.DownloadHistoryName).EnumerateObject().Count();
        }

        LegacyDownloadSettings? settings = null;
        if (downloadSettings is not null)
        {
            var root = downloadSettings.RootElement;
            RequireVersion(root, SpotifySeekDataPaths.DownloadSettingsName);
            var folder = RequireString(root, "parentFolder", SpotifySeekDataPaths.DownloadSettingsName);
            if (!Path.IsPathFullyQualified(folder))
            {
                throw InvalidState(SpotifySeekDataPaths.DownloadSettingsName, "parentFolder must be an absolute path");
            }

            var parallelDownloads = root.TryGetProperty("parallelDownloads", out var parallelValue)
                ? ReadInteger32(parallelValue, SpotifySeekDataPaths.DownloadSettingsName, "parallelDownloads")
                : 10;
            if (parallelDownloads is < 1 or > 20)
            {
                throw InvalidState(SpotifySeekDataPaths.DownloadSettingsName, "parallelDownloads must be between 1 and 20");
            }

            settings = new LegacyDownloadSettings(Path.GetFullPath(folder), parallelDownloads);
        }

        var skippedSongs = new List<LegacySkippedSong>();
        if (skips is not null)
        {
            var root = skips.RootElement;
            RequireVersion(root, SpotifySeekDataPaths.SkippedSongsName);
            RequireJavaScriptInteger(root, "revision", SpotifySeekDataPaths.SkippedSongsName, requireNonNegative: false);
            var tracks = RequireArray(root, "tracks", SpotifySeekDataPaths.SkippedSongsName);
            foreach (var track in tracks.EnumerateArray())
            {
                skippedSongs.Add(new LegacySkippedSong(
                    RequireString(track, "uri", SpotifySeekDataPaths.SkippedSongsName, allowEmpty: true),
                    RequireString(track, "artist", SpotifySeekDataPaths.SkippedSongsName, allowEmpty: true),
                    RequireString(track, "title", SpotifySeekDataPaths.SkippedSongsName, allowEmpty: true)));
            }
        }

        var feedbackCount = 0;
        var reviewCount = 0;
        if (matches is not null)
        {
            var root = matches.RootElement;
            RequireVersion(root, SpotifySeekDataPaths.TrackMatchesName);
            feedbackCount = RequireObject(root, "tracks", SpotifySeekDataPaths.TrackMatchesName).EnumerateObject().Count();
            reviewCount = RequireArray(root, "reviews", SpotifySeekDataPaths.TrackMatchesName).GetArrayLength();
        }

        var hasSearchPolicy = false;
        if (policy is not null)
        {
            var root = policy.RootElement;
            RequireVersion(root, SpotifySeekDataPaths.SearchPolicyName);
            RequireJavaScriptInteger(root, "nextStartAt", SpotifySeekDataPaths.SearchPolicyName, requireNonNegative: true);
            RequireJavaScriptInteger(root, "pausedUntil", SpotifySeekDataPaths.SearchPolicyName, requireNonNegative: true);
            hasSearchPolicy = true;
        }

        return new LegacyStateSnapshot(
            historyCount,
            settings,
            skippedSongs,
            feedbackCount,
            reviewCount,
            hasSearchPolicy,
            File.Exists(paths.EncryptedCredentials));
    }

    private static JsonDocument? ReadJson(string filename)
    {
        if (!File.Exists(filename))
        {
            return null;
        }

        try
        {
            return JsonDocument.Parse(File.ReadAllText(filename));
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"Saved state file '{Path.GetFileName(filename)}' is not valid JSON; it has been left unchanged.", exception);
        }
    }

    private static void RequireVersion(JsonElement root, string filename)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("version", out var value) ||
            value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var version) || version != 1)
        {
            throw InvalidState(filename, "unsupported or missing version");
        }
    }

    private static JsonElement RequireObject(JsonElement root, string property, string filename)
    {
        if (!root.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Object)
        {
            throw InvalidState(filename, $"'{property}' must be an object");
        }

        return value;
    }

    private static JsonElement RequireArray(JsonElement root, string property, string filename)
    {
        if (!root.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Array)
        {
            throw InvalidState(filename, $"'{property}' must be an array");
        }

        return value;
    }

    private static string RequireString(JsonElement root, string property, string filename, bool allowEmpty = false)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String)
        {
            throw InvalidState(filename, $"'{property}' must be text");
        }

        var text = value.GetString() ?? string.Empty;
        if (!allowEmpty && string.IsNullOrWhiteSpace(text))
        {
            throw InvalidState(filename, $"'{property}' cannot be empty");
        }

        return text;
    }

    private static void RequireJavaScriptInteger(JsonElement root, string property, string filename, bool requireNonNegative)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(property, out var value) ||
            value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var integer) ||
            integer > JavaScriptMaxSafeInteger || (requireNonNegative && integer < 0))
        {
            throw InvalidState(filename, $"'{property}' must be a safe integer{(requireNonNegative ? " greater than or equal to zero" : string.Empty)}");
        }
    }

    private static int ReadInteger32(JsonElement value, string filename, string property)
    {
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var result))
        {
            throw InvalidState(filename, $"'{property}' must be an integer");
        }

        return result;
    }

    private static InvalidDataException InvalidState(string filename, string reason) =>
        new($"Saved state file '{Path.GetFileName(filename)}' is not readable ({reason}); it has been left unchanged.");
}
