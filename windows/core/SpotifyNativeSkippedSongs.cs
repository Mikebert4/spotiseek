using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SpotifySeek.Native.Core;

// The history owner holds the data lease for both the skip file and all admitted library songs.
internal sealed class SpotifyNativeSkippedSongs(string filename)
{
    private const long MaxRevision = 9_007_199_254_740_991L;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly object _gate = new();
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly HashSet<ActiveSong> _active = [];
    private State _current = Load(filename);

    public SpotifyWorkerSkipSnapshot Read() => Volatile.Read(ref _current).Snapshot();
    public bool Contains(string uri) => Volatile.Read(ref _current).Contains(uri);

    public ActiveSong? TryAdmit(string uri, CancellationToken batchToken, bool requireIdle = false)
    {
        lock (_gate)
        {
            batchToken.ThrowIfCancellationRequested();
            if (_current.Contains(uri)) return null;
            if (_active.Any(song => song.Uri == uri && (requireIdle || song.RequiresExclusiveAdmission)))
                throw new SpotifyWrongVersionException("TRACK_BUSY", "Wait for this song to finish or cancel its current transfer first.");
            var song = new ActiveSong(this, uri, batchToken, requireIdle);
            _active.Add(song);
            return song;
        }
    }

    public async Task<SpotifyWorkerSkipSnapshot> SetAsync(string uri, string artist, string title, bool skipped,
        CancellationToken cancellationToken)
    {
        if (!ValidValue(uri) || !ValidValue(artist) || !ValidValue(title))
            throw new ArgumentException("Choose a song with a Spotify reference, artist, title and skip choice.");

        await _writer.WaitAsync(cancellationToken).ConfigureAwait(false);
        State updated;
        Task[] stopping = [];
        try
        {
            updated = _current;
            if (updated.Contains(uri) != skipped)
            {
                var document = (JsonObject)updated.Document.DeepClone();
                var tracks = (JsonArray)document["tracks"]!;
                if (skipped)
                    tracks.Add(JsonSerializer.SerializeToNode(new SkippedTrack(uri, artist, title,
                        DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)), JsonOptions));
                else
                    for (var index = tracks.Count - 1; index >= 0; index--)
                        if (tracks[index]?["uri"]?.GetValue<string>() == uri) tracks.RemoveAt(index);

                if (updated.Revision >= MaxRevision)
                    throw new IOException("The saved skip revision cannot be increased.");
                document["revision"] = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), updated.Revision + 1);
                updated = Parse(document);
                try
                {
                    await SpotifySeekJsonState.WriteAsync(filename, document, JsonOptions, cancellationToken, Publish)
                        .ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    throw new IOException("Could not save your skip choice. The song has not been stopped.", error);
                }
            }
            else Publish(static () => { });

            void Publish(Action replace)
            {
                // The same gate orders this state change and each song's final file rename.
                lock (_gate)
                {
                    replace();
                    Volatile.Write(ref _current, updated);
                    if (skipped)
                        stopping = _active.Where(song => song.Uri == uri).Select(song => song.RequestSkip()).ToArray();
                }
            }
        }
        finally { _writer.Release(); }

        // A committed choice must drain all work it stopped, even if the requesting UI has closed.
        try { await Task.WhenAll(stopping).ConfigureAwait(false); }
        catch (Exception error)
        {
            throw new IOException("The skip choice was saved, but stopping the song could not be confirmed.", error);
        }
        return updated.Snapshot();
    }

    private static bool ValidValue(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 1_000;

    private static State Load(string filename)
    {
        try
        {
            using var stream = File.OpenRead(filename);
            return Parse(JsonNode.Parse(stream) as JsonObject ?? throw Unreadable());
        }
        catch (FileNotFoundException)
        {
            return Parse(new() { ["version"] = 1, ["revision"] = 0L, ["tracks"] = new JsonArray() });
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        {
            throw Unreadable(error);
        }
    }

    private static State Parse(JsonObject document)
    {
        if (document["version"]?.GetValue<int>() != 1 || document["revision"] is not JsonValue value ||
            !value.TryGetValue<long>(out var revision) || revision is < 0 or > MaxRevision ||
            document["tracks"] is not JsonArray rows) throw Unreadable();
        var tracks = rows.Deserialize<SkippedTrack[]>(JsonOptions) ?? throw Unreadable();
        if (tracks.Any(track => track is null || track.Uri is null || track.Artist is null || track.Title is null))
            throw Unreadable();
        return new(document, revision, tracks);
    }

    private static InvalidDataException Unreadable(Exception? inner = null) =>
        new("The skipped songs file is unreadable and has been left in place.", inner);

    private sealed record SkippedTrack(string Uri, string Artist, string Title, string? SkippedAt);

    private sealed record State(JsonObject Document, long Revision, SkippedTrack[] Tracks)
    {
        public bool Contains(string uri) => Tracks.Any(track => track.Uri == uri);

        public SpotifyWorkerSkipSnapshot Snapshot() => new(Revision, Tracks.Select(track =>
            new SpotifyWorkerSkippedTrack(track.Uri, track.Artist, track.Title, track.SkippedAt)).ToArray());
    }

    internal sealed class ActiveSong(SpotifyNativeSkippedSongs owner, string uri, CancellationToken batchToken,
        bool requiresExclusiveAdmission) : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(batchToken);
        private readonly TaskCompletionSource _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? _cancelling;
        private int _skipRequested;

        public string Uri { get; } = uri;
        public bool RequiresExclusiveAdmission { get; } = requiresExclusiveAdmission;
        public CancellationToken Token => _stop.Token;
        public bool SkipRequested => Volatile.Read(ref _skipRequested) != 0;

        // Called under the admission lock, after the new state has been saved.
        public Task RequestSkip()
        {
            Volatile.Write(ref _skipRequested, 1);
            _cancelling ??= _stop.CancelAsync();
            return _settled.Task;
        }

        public void Commit(Action publish)
        {
            lock (owner._gate)
            {
                Token.ThrowIfCancellationRequested();
                publish();
            }
        }

        public async ValueTask DisposeAsync()
        {
            Task? cancelling;
            lock (owner._gate)
            {
                owner._active.Remove(this);
                cancelling = _cancelling;
            }

            try
            {
                if (cancelling is not null) await cancelling.ConfigureAwait(false);
            }
            catch (Exception error) { _settled.TrySetException(error); }
            finally
            {
                _stop.Dispose();
                _settled.TrySetResult();
            }
        }
    }
}
