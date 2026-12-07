using System.Text.Json;
using System.Text.Json.Nodes;
using System.Globalization;

namespace SpotifySeek.Native.Core;

internal sealed record SpotifyNativeDownloadIdentity(string Uri, string Directory, string ExistingAction = "copy");
internal sealed record SpotifyDownloadReuseResult(string Path, SpotifyDownloadFileStatus Status, string? FileRevision = null);
internal sealed record SpotifyKnownDownload(string Path, bool InDestination, bool Rejected, string? Revision);

internal sealed class SpotifyRejectedDownloadException()
    : IOException("A previously rejected version is in this folder. Preserve it before trying another source.");

// The native app and its supervised worker share the version 1 history format.
// A history owner holds the same data-root lease the native window uses before starting Node.
internal sealed partial class SpotifyNativeDownloadHistory : IDisposable
{
    private static readonly string[] Formats = [".mp3", ".flac", ".m4a", ".aiff"];
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly SemaphoreSlim _stateGate = new(1, 1);
    private readonly Dictionary<string, TrackLock> _trackLocks = new(StringComparer.Ordinal);
    private readonly string _filename;
    private readonly FileStream _lease;
    private readonly JsonObject _document;
    private readonly JsonObject _tracks;
    private readonly Lazy<SpotifyNativeMatchReviews> _matchReviews;
    private readonly Lazy<SpotifyNativeSkippedSongs> _skippedSongs;
    private readonly SpotifySeekDataPaths _paths;
    private SpotifyNativeDownloadSettings? _settings;

    private SpotifyNativeDownloadHistory(string filename, FileStream lease, JsonObject document, JsonObject tracks,
        SpotifyPartialFileJournal partials, SpotifyPartialRecovery recovery, SpotifySeekDataPaths paths)
    {
        _filename = filename;
        _paths = paths;
        _lease = lease;
        _document = document;
        _tracks = tracks;
        _matchReviews = new(() => new SpotifyNativeMatchReviews(paths.TrackMatches));
        _skippedSongs = new(() => new SpotifyNativeSkippedSongs(paths.SkippedSongs));
        Partials = partials;
        Recovery = recovery;
    }

    public SpotifyPartialFileJournal Partials { get; }
    public SpotifyPartialRecovery Recovery { get; }
    public SpotifyNativeMatchReviews MatchReviews => _matchReviews.Value;
    public SpotifyNativeSkippedSongs SkippedSongs => _skippedSongs.Value;

    public async Task<SpotifyNativeDownloadSettings> OpenSettingsAsync(string windowsMusicFolder, string legacyMusicFolder,
        CancellationToken cancellationToken)
    {
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return _settings ??= await SpotifyNativeDownloadSettings.OpenAsync(_paths, windowsMusicFolder, legacyMusicFolder,
                cancellationToken).ConfigureAwait(false);
        }
        finally { _stateGate.Release(); }
    }

    public static SpotifyNativeDownloadHistory Open(SpotifySeekDataPaths paths) =>
        OpenOwned(paths, paths.AcquireWorkerLease());

    // Transfer the window's lease after stopping its worker. The history then owns the lease until disposal.
    public static SpotifyNativeDownloadHistory TakeWindowLease(SpotifySeekDataPaths paths, ref FileStream? windowLease)
    {
        if (windowLease is not { CanRead: true, CanWrite: true } lease || !SamePath(lease.Name, paths.WorkerLeasePath))
            throw new InvalidOperationException("The window must own this data directory before switching the history writer.");
        windowLease = null;
        return OpenOwned(paths, lease);
    }

    private static SpotifyNativeDownloadHistory OpenOwned(SpotifySeekDataPaths paths, FileStream lease)
    {
        try
        {
            JsonObject document;
            try
            {
                using var stream = File.OpenRead(paths.DownloadHistory);
                document = JsonNode.Parse(stream) as JsonObject ?? throw Unreadable();
            }
            catch (FileNotFoundException) { document = new JsonObject { ["version"] = 1, ["tracks"] = new JsonObject() }; }
            if (Value<int>(document, "version") != 1 || document["tracks"] is not JsonObject tracks ||
                tracks.Any(entry => entry.Value is not JsonArray))
                throw Unreadable();
            var partials = new SpotifyPartialFileJournal(paths.Root);
            return new(paths.DownloadHistory, lease, document, tracks, partials, partials.Recover(), paths);
        }
        catch (Exception error) when (error is JsonException or ArgumentException)
        {
            lease.Dispose();
            throw Unreadable(error);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public async Task<T> WithTrackAsync<T>(string uri, string preference, Func<Task<T>> work, CancellationToken cancellationToken)
    {
        var key = Key(uri, preference);
        TrackLock entry;
        lock (_trackLocks)
        {
            if (!_trackLocks.TryGetValue(key, out entry!)) _trackLocks.Add(key, entry = new TrackLock());
            entry.Users++;
        }
        var ownsLock = false;
        try
        {
            await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            ownsLock = true;
            return await work().ConfigureAwait(false);
        }
        finally
        {
            if (ownsLock) entry.Gate.Release();
            lock (_trackLocks)
            {
                if (--entry.Users == 0)
                {
                    _trackLocks.Remove(key);
                    entry.Gate.Dispose();
                }
            }
        }
    }

    public async Task<SpotifyKnownDownload?> InspectAsync(SpotifyNativeDownloadIdentity identity, SpotifyTrackSearchRequest request,
        CancellationToken cancellationToken)
    {
        var directory = SpotifyNativeDownloadPaths.NormaliseParent(identity.Directory);
        var records = await ReadRecordsAsync(Key(identity.Uri, request.PreferredFormat), cancellationToken).ConfigureAwait(false);
        using var known = await FindFileAsync(directory, request, records, includeElsewhere: true, cancellationToken).ConfigureAwait(false);
        return known is null ? null : new(known.Stream.Name, known.InDestination, known.Rejected, ReadRevision(known.Stream, known.Stamp));
    }

    public async Task<SpotifyDownloadReuseResult?> ReuseAsync(
        SpotifyNativeDownloadIdentity identity, SpotifyTrackSearchRequest request, CancellationToken cancellationToken, Action<Action>? commit = null)
    {
        var key = Key(identity.Uri, request.PreferredFormat);
        if (identity.ExistingAction is not ("copy" or "skip" or "download"))
            throw new ArgumentException("The existing-file action is invalid.", nameof(identity));
        var directory = SpotifyNativeDownloadPaths.NormaliseParent(identity.Directory);
        Directory.CreateDirectory(directory);
        var records = await ReadRecordsAsync(key, cancellationToken).ConfigureAwait(false);
        using var known = await FindFileAsync(directory, request, records, identity.ExistingAction != "download", cancellationToken)
            .ConfigureAwait(false);
        if (known is null) return null;

        var source = known.Stream;
        if (known.InDestination)
        {
            if (known.Rejected) throw new SpotifyRejectedDownloadException();
            await RecordAsync(key, source.Name, known.Stamp, null, null, cancellationToken).ConfigureAwait(false);
            return new(source.Name, SpotifyDownloadFileStatus.Exists, ReadRevision(source, known.Stamp));
        }
        if (identity.ExistingAction == "skip") return new(source.Name, SpotifyDownloadFileStatus.ExistsElsewhere);

        var destination = Path.Combine(directory, Path.GetFileName(source.Name));
        var result = await SpotifySongFilePublisher.PublishAsync(destination, async (output, token) =>
        {
            await source.CopyToAsync(output, token).ConfigureAwait(false);
            if (output.Length != known.Stamp.Size || FileStamp.Read(source) != known.Stamp)
                throw new IOException("The known source changed while it was being copied.");
        }, cancellationToken, journal: Partials, commit: commit).ConfigureAwait(false);
        using var file = File.Open(destination, FileMode.Open, FileAccess.Read, FileShare.Read);
        var copied = result == SpotifyDownloadFileStatus.Downloaded;
        var destinationStamp = FileStamp.Read(file);
        if (!copied)
            await CheckLocalRejectionAsync(file, destinationStamp, records, request.Feedback).ConfigureAwait(false);
        await RecordAsync(key, destination, destinationStamp, copied ? known.Record?["source"] : null,
            copied ? known.Record?["match"] : null, CancellationToken.None).ConfigureAwait(false);
        return new(destination, copied ? SpotifyDownloadFileStatus.Copied : SpotifyDownloadFileStatus.Exists,
            ReadRevision(file, destinationStamp));
    }

    private static async Task<OpenDownload?> FindFileAsync(string directory, SpotifyTrackSearchRequest request, JsonObject[] records,
        bool includeElsewhere, CancellationToken cancellationToken)
    {
        var preferredFormats = new[] { request.PreferredFormat }.Concat(Formats).Distinct(StringComparer.Ordinal);
        var existing = records.Select(RecordPath).OfType<string>()
            .Where(path => SamePath(Path.GetDirectoryName(path), directory))
            .Concat(preferredFormats.Select(format => Path.Combine(directory, SongFileName(request.Track, format))))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var path in existing)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var found = OpenDownload.TryRead(path, inDestination: true);
            if (found is null) continue;
            try
            {
                found.Rejected = IsLocalRejection(path, found.Stamp, records, request.Feedback) ||
                    await SpotifySongFilePublisher.IsRejectedContentAsync(found.Stream, request.Feedback?.Hashes, cancellationToken)
                        .ConfigureAwait(false);
                return found;
            }
            catch
            {
                found.Dispose();
                throw;
            }
        }

        if (!includeElsewhere) return null;
        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = RecordPath(record);
            if (path is null || SamePath(Path.GetDirectoryName(path), directory) || Rejected(record, request.Feedback))
                continue;
            var found = OpenDownload.TryRead(path, inDestination: false, record);
            if (found is null) continue;
            try
            {
                if (found.Stamp.Matches(record) &&
                    !await SpotifySongFilePublisher.IsRejectedContentAsync(found.Stream, request.Feedback?.Hashes, cancellationToken)
                        .ConfigureAwait(false))
                    return found;
            }
            catch
            {
                found.Dispose();
                throw;
            }
            found.Dispose();
        }
        return null;
    }

    public async Task<string?> RecordCompletedAsync(string uri, string preference, string path,
        SoulseekTrackSource? source, TrackMatchScore? match, SpotifyTrackSearchRequest? existing = null)
    {
        var sourceInfo = source is null ? null : JsonSerializer.SerializeToNode(new
        {
            source.User, source.File, source.Size, Duration = source.DurationSeconds, source.SlotsAvailable,
            source.Speed, source.Bitrate, source.FileType
        }, JsonOptions);
        var matchInfo = match is null ? null : JsonSerializer.SerializeToNode(new
        {
            match.Score, File = match.Source.File, match.Reason
        }, JsonOptions);
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var key = Key(uri, preference);
        var stamp = FileStamp.Read(file);
        if (existing is not null)
            await CheckLocalRejectionAsync(file, stamp, await ReadRecordsAsync(key, CancellationToken.None).ConfigureAwait(false),
                existing.Feedback).ConfigureAwait(false);
        await RecordAsync(key, file.Name, stamp, sourceInfo, matchInfo, CancellationToken.None).ConfigureAwait(false);
        return ReadRevision(file, stamp);
    }

    public async Task<SoulseekTrackSource?> ReadRecordedSourceAsync(string uri, string preference, string path)
    {
        using var file = TryOpen(path);
        if (file is null) return null;
        var stamp = FileStamp.Read(file);
        var records = await ReadRecordsAsync(Key(uri, preference), CancellationToken.None).ConfigureAwait(false);
        var recorded = records.FirstOrDefault(record => SamePath(RecordPath(record), file.Name) &&
            stamp.Matches(record) && Value<bool>(record, "rejected") != true);
        return recorded is null ? null : ReadSource(recorded);
    }

    private async Task<JsonObject[]> ReadRecordsAsync(string key, CancellationToken cancellationToken)
    {
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return Records(key).Select(record => (JsonObject)record.DeepClone()).ToArray(); }
        finally { _stateGate.Release(); }
    }

    private async Task RecordAsync(string key, string path, FileStamp stamp, JsonNode? source, JsonNode? match,
        CancellationToken cancellationToken)
    {
        if (stamp.Size <= 0) throw new IOException("An empty file cannot be recorded as complete.");
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var previous = _tracks[key];
            var records = previous as JsonArray ?? new JsonArray();
            var known = records.OfType<JsonObject>().FirstOrDefault(record => SamePath(RecordPath(record), path));
            var updated = known?.DeepClone() as JsonObject ?? new JsonObject();
            if (known is not null && !stamp.Matches(known))
            {
                updated.Remove("source");
                updated.Remove("match");
            }
            if (source is not null) updated["source"] = source.DeepClone();
            if (match is not null) updated["match"] = match.DeepClone();
            updated["path"] = path;
            updated["size"] = stamp.Size;
            updated["mtimeMs"] = stamp.ModifiedMilliseconds;
            updated["completedAt"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
                System.Globalization.CultureInfo.InvariantCulture);
            updated["rejected"] = false;
            var next = new JsonArray(records.Where(record => record is not JsonObject row || !SamePath(RecordPath(row), path))
                .Select(record => record?.DeepClone()).ToArray());
            next.Add(updated);
            _tracks[key] = next;
            try { await SpotifySeekJsonState.WriteAsync(_filename, _document, JsonOptions, cancellationToken).ConfigureAwait(false); }
            catch
            {
                if (previous is null) _tracks.Remove(key);
                else _tracks[key] = previous;
                throw;
            }
        }
        finally { _stateGate.Release(); }
    }

    private IEnumerable<JsonObject> Records(string key) =>
        _tracks[key] is JsonArray records ? records.OfType<JsonObject>() : [];

    private static string Key(string uri, string preference)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uri);
        if (!Formats.Contains(preference, StringComparer.Ordinal))
            throw new ArgumentException("The audio format is unsupported.", nameof(preference));
        return $"{uri}|{preference}";
    }

    internal static string SongFileName(SpotifyTrackMetadata track, string format)
    {
        if (!Formats.Contains(format, StringComparer.Ordinal))
            throw new ArgumentException("The audio format is unsupported.", nameof(format));
        return SpotifyNativeDownloadPaths.SafePart($"{track.Artist} - {track.Title}", 120) + format;
    }

    private static FileStream? TryOpen(string path)
    {
        try
        {
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            try
            {
                if (stream.Length > 0) return stream;
            }
            catch
            {
                stream.Dispose();
                throw;
            }
            stream.Dispose();
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string? RecordPath(JsonObject record)
    {
        var path = Text(record, "path");
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            return null;
        try
        {
            var fullPath = Path.GetFullPath(path);
            var name = Path.GetFileName(fullPath);
            return string.IsNullOrEmpty(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                !Formats.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase) ? null : fullPath;
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    private static bool SamePath(string? left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static async Task CheckLocalRejectionAsync(FileStream file, FileStamp stamp, IEnumerable<JsonObject> records,
        TrackMatchFeedback? feedback)
    {
        if (IsLocalRejection(file.Name, stamp, records, feedback) ||
            await SpotifySongFilePublisher.IsRejectedContentAsync(file, feedback?.Hashes, CancellationToken.None).ConfigureAwait(false))
            throw new SpotifyRejectedDownloadException();
    }

    private static bool IsLocalRejection(string path, FileStamp stamp, IEnumerable<JsonObject> records,
        TrackMatchFeedback? feedback) =>
        records.Any(record => SamePath(RecordPath(record), path) && stamp.Matches(record) && Rejected(record, feedback));

    private static bool Rejected(JsonObject record, TrackMatchFeedback? feedback)
    {
        if (Value<bool>(record, "rejected") == true) return true;
        if (feedback?.Rejected is not { Count: > 0 } rejected || ReadSource(record) is not { } candidate) return false;
        return rejected.Any(item => item.Key == SpotifyTrackMatcher.SourceKey(candidate) ||
            item.Signature == SpotifyTrackMatcher.Signature(candidate));
    }

    private static SoulseekTrackSource? ReadSource(JsonObject record) =>
        record["source"] is JsonObject source
            ? new(Text(source, "user"), Text(source, "file"), Value<double>(source, "size") ?? 0, Value<double>(source, "duration"))
            : null;

    private static string? Text(JsonObject json, string key) =>
        json[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static T? Value<T>(JsonObject json, string key) where T : struct =>
        json[key] is JsonValue value && value.TryGetValue<T>(out var number) ? number : null;

    private static InvalidDataException Unreadable(Exception? inner = null) =>
        new("The download history is unreadable and has been left in place.", inner);

    public void Dispose()
    {
        _stateGate.Dispose();
        _lease.Dispose();
    }

    private sealed class TrackLock
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public int Users { get; set; }
    }

    private sealed class OpenDownload(FileStream stream, FileStamp stamp, bool inDestination, JsonObject? record) : IDisposable
    {
        public FileStream Stream { get; } = stream;
        public FileStamp Stamp { get; } = stamp;
        public bool InDestination { get; } = inDestination;
        public JsonObject? Record { get; } = record;
        public bool Rejected { get; set; }
        public static OpenDownload? TryRead(string path, bool inDestination, JsonObject? record = null)
        {
            var stream = TryOpen(path);
            if (stream is null) return null;
            try { return new(stream, FileStamp.Read(stream), inDestination, record); }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        public void Dispose() => Stream.Dispose();
    }

    private readonly record struct FileStamp(long Size, double ModifiedMilliseconds)
    {
        public static FileStamp Read(FileStream file)
        {
            var ticks = File.GetLastWriteTimeUtc(file.SafeFileHandle).Ticks - DateTime.UnixEpoch.Ticks;
            var (seconds, remainder) = Math.DivRem(ticks, TimeSpan.TicksPerSecond);
            if (remainder < 0) (seconds, remainder) = (seconds - 1, remainder + TimeSpan.TicksPerSecond);
            return new(file.Length, seconds * 1_000d + remainder / (double)TimeSpan.TicksPerMillisecond);
        }

        public string Revision => string.Create(CultureInfo.InvariantCulture, $"{Size}:{ModifiedMilliseconds:R}");

        public bool Matches(JsonObject record) =>
            Size == Value<long>(record, "size") && ModifiedMilliseconds == Value<double>(record, "mtimeMs");
    }
}
