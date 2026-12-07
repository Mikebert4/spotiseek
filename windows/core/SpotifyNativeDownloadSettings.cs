using System.Text.Json;
using System.Text.Json.Nodes;

namespace SpotifySeek.Native.Core;

// This store belongs to the native history owner. The window releases the Node writer before transferring that lease.
internal sealed class SpotifyNativeDownloadSettings
{
    private const int DefaultParallelDownloads = 10;
    private const long MaximumRevision = 9_007_199_254_740_991L;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly string _filename;
    private State _current;

    private SpotifyNativeDownloadSettings(string filename, State current)
    {
        _filename = filename;
        _current = current;
    }

    public static async Task<SpotifyNativeDownloadSettings> OpenAsync(SpotifySeekDataPaths paths,
        string windowsMusicFolder, string legacyMusicFolder, CancellationToken cancellationToken)
    {
        var path = paths.DownloadSettings;
        try
        {
            await using var stream = File.OpenRead(path);
            var document = await JsonNode.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            return new(path, Parse(document as JsonObject ?? throw Unreadable()));
        }
        catch (FileNotFoundException)
        {
            var legacy = File.Exists(paths.DownloadHistory) || File.Exists(paths.EncryptedCredentials);
            var parentFolder = SpotifyNativeDownloadPaths.NormaliseParent(legacy ? legacyMusicFolder : windowsMusicFolder);
            var document = new JsonObject
            {
                ["version"] = 1, ["revision"] = 0L, ["parentFolder"] = parentFolder,
                ["parallelDownloads"] = DefaultParallelDownloads
            };
            if (!legacy)
                await SpotifySeekJsonState.WriteAsync(path, document, JsonOptions, cancellationToken).ConfigureAwait(false);
            return new(path, Parse(document));
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException or ArgumentException)
        {
            throw Unreadable(error);
        }
    }

    public SpotifyWorkerSettings Read() => Volatile.Read(ref _current).Settings;

    public async Task<SpotifyWorkerSettings> UpdateAsync(string? parentFolder, int? parallelDownloads,
        CancellationToken cancellationToken)
    {
        if (parallelDownloads is < 1 or > 20)
            throw new ArgumentOutOfRangeException(nameof(parallelDownloads), "Choose 1 to 20 simultaneous songs.");
        var selected = parentFolder is null ? null : SpotifyNativeDownloadPaths.NormaliseParent(parentFolder);
        await _writer.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            var previous = _current;
            var snapshot = previous.Settings;
            var folder = snapshot.ParentFolder;
            if (selected is not null && !string.Equals(selected, snapshot.ParentFolder, StringComparison.OrdinalIgnoreCase))
            {
                if (!System.IO.Directory.Exists(selected))
                    throw new IOException("This folder cannot be reached. Choose an existing folder.");
                folder = selected;
            }
            if (snapshot.Revision == MaximumRevision) throw new IOException("The saved settings revision cannot be increased.");
            var revision = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), snapshot.Revision + 1);
            var document = (JsonObject)previous.Document.DeepClone();
            document["parentFolder"] = folder;
            document["parallelDownloads"] = parallelDownloads ?? snapshot.ParallelDownloads;
            document["revision"] = revision;
            var next = Parse(document);
            await SpotifySeekJsonState.WriteAsync(_filename, document, JsonOptions, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _current, next);
            return next.Settings;
        }
        finally { _writer.Release(); }
    }

    private static State Parse(JsonObject document)
    {
        if (document["version"]?.GetValue<int>() != 1 || document["parentFolder"] is not JsonValue parent ||
            !parent.TryGetValue<string>(out var folder) || folder is null) throw Unreadable();
        var parallel = document["parallelDownloads"]?.GetValue<int>() ?? DefaultParallelDownloads;
        var revision = document["revision"]?.GetValue<long>() ?? 0;
        if (parallel is < 1 or > 20 || revision is < 0 or > MaximumRevision) throw Unreadable();
        return new(document, new(SpotifyNativeDownloadPaths.NormaliseParent(folder), parallel, revision));
    }

    private static InvalidDataException Unreadable(Exception? inner = null) =>
        new("The download location settings are unreadable and have been left in place.", inner);

    private sealed record State(JsonObject Document, SpotifyWorkerSettings Settings);
}
