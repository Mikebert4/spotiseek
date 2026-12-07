using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace SpotifySeek.Native.Core;

internal sealed record SpotifyNativeReviewTrack(
    string Uri, string Artist, string Title, long DurationMs, string? Album, string[]? Artists,
    string? DisplayArtist = null, string? DisplayTitle = null)
{
    public SpotifyTrackMetadata ToSearchTrack() => new(Artist, Title, DurationMs, Album, Artists);
}

internal sealed record SpotifyNativeReviewSource(
    string? User, string? File, double Size, double? Duration, bool Slots,
    double Speed, JsonNode? Bitrate, string? FileType)
{
    public static SpotifyNativeReviewSource From(SoulseekTrackSource source) =>
        new(source.User, source.File, source.Size, source.DurationSeconds, source.SlotsAvailable, source.Speed,
            JsonValue.Create(source.Bitrate), source.FileType);

    public SoulseekTrackSource ToSearchSource() => new(User, File, Size, Duration, Slots, Speed,
        Bitrate is JsonValue value && value.TryGetValue<string>(out var text) ? text : Bitrate?.ToJsonString(), FileType);
}

internal sealed record SpotifyNativeReviewCandidate(string Id, SpotifyNativeReviewSource Source, int Score, string Reason);

internal sealed record SpotifyNativeSavedReview(
    string Id, SpotifyNativeReviewTrack Track, string PlaylistId, string PlaylistName, string Preference,
    string Directory, string CreatedAt, SpotifyNativeReviewCandidate[] Candidates)
{
    public SpotifyNativeDownloadIdentity Identity => new(Track.Uri, Directory, "download");

    public SpotifyWorkerMatchReview ToSnapshot() => new(Id, Track.Uri,
        string.IsNullOrWhiteSpace(Track.DisplayArtist) ? Track.Artist : Track.DisplayArtist,
        string.IsNullOrWhiteSpace(Track.DisplayTitle) ? Track.Title : Track.DisplayTitle,
        PlaylistId, PlaylistName, Preference, Directory, CreatedAt,
        Candidates.Select(candidate => new SpotifyWorkerReviewCandidate(candidate.Id, Id, candidate.Source.File ?? string.Empty,
            candidate.Source.Duration, candidate.Score, candidate.Reason)).ToArray());
}

internal sealed record SpotifyNativeReviewDecision(string ReviewId, string? CandidateId);

// Like the download history, this version 1 store is written only by the owner of the data-root lease.
internal sealed class SpotifyNativeMatchReviews(string filename)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };
    private readonly SemaphoreSlim _writer = new(1, 1);
    private JsonObject _document = ReadDocument(filename);

    public SpotifyNativeSavedReview? Read(string id) => ReadReviews(Volatile.Read(ref _document))
        .FirstOrDefault(review => review.Id == id);

    public IReadOnlyList<SpotifyWorkerMatchReview> ReadSnapshots() => ReadReviews(Volatile.Read(ref _document))
        .Select(review => review.ToSnapshot()).ToArray();

    public SpotifyNativeSavedReview? Find(SpotifyNativeDownloadIdentity identity, string preference) =>
        ReadReviews(Volatile.Read(ref _document)).FirstOrDefault(review => Matches(review, identity, preference));

    public TrackMatchFeedback ReadFeedback(string uri)
    {
        var saved = Tracks(Volatile.Read(ref _document))[uri];
        if (saved is not null and not JsonObject) throw Unreadable();
        var track = saved as JsonObject;
        try
        {
            var hashes = track?["hashes"]?.Deserialize<string[]>(JsonOptions);
            if (hashes?.Any(hash => hash is null) == true) throw Unreadable();
            return new(ReadEntries(track, "accepted"), ReadEntries(track, "rejected"), hashes);
        }
        catch (JsonException error) { throw Unreadable(error); }
    }

    public Task<string> SaveReviewAsync(SpotifyNativeDownloadIdentity identity, SpotifyTrackSearchRequest request,
        SpotifyPlaylist playlist, IReadOnlyList<TrackMatchScore> candidates, CancellationToken token, Action<Action>? commit = null) =>
        UpdateAsync(document =>
        {
            var reviews = Reviews(document);
            var previous = ReadReviews(document).FirstOrDefault(review => Matches(review, identity, request.PreferredFormat));
            if (previous is not null) return (previous.Id, false);

            var track = request.Track;
            var entry = new SpotifyNativeSavedReview(Guid.NewGuid().ToString("D"),
                new(identity.Uri, track.Artist, track.Title, track.DurationMilliseconds, track.Album, track.Artists?.ToArray()),
                playlist.Id, playlist.Name, request.PreferredFormat, Path.TrimEndingDirectorySeparator(Path.GetFullPath(identity.Directory)),
                Now(), candidates.Take(3).Select(candidate => new SpotifyNativeReviewCandidate(Guid.NewGuid().ToString("D"),
                    SpotifyNativeReviewSource.From(candidate.Source), candidate.Score, candidate.Reason)).ToArray());
            // Write the worker's persisted fields, excluding the computed download identity.
            reviews.Add(JsonSerializer.SerializeToNode(new
            {
                entry.Id, entry.Track, entry.PlaylistId, entry.PlaylistName, entry.Preference, entry.Directory, entry.CreatedAt,
                entry.Candidates
            }, JsonOptions));
            return (entry.Id, true);
        }, token, commit);

    public Task<bool> RejectAsync(string id, CancellationToken token, Action<Action>? commit = null) => UpdateAsync(document =>
    {
        var review = ReadReviews(document).FirstOrDefault(item => item.Id == id);
        if (review is null) return (false, false);
        foreach (var candidate in review.Candidates)
            Remember(document, review.Track.Uri, candidate.Source.ToSearchSource(), "rejected");
        Remove(Reviews(document), id);
        return (true, true);
    }, token, commit);

    public Task<bool> RejectVersionAsync(SpotifyNativeDownloadIdentity identity, string preference,
        SoulseekTrackSource? source, string hash, CancellationToken token, Action<Action> commit) => UpdateAsync(document =>
    {
        var track = FeedbackForWrite(document, identity.Uri);
        if (source is not null) Remember(document, identity.Uri, source, "rejected");
        var hashes = track["hashes"] as JsonArray;
        if (hashes is null)
        {
            if (track["hashes"] is not null) throw Unreadable();
            track["hashes"] = hashes = new JsonArray();
        }
        var changed = source is not null;
        if (!hashes.Any(node => node is JsonValue value && value.TryGetValue<string>(out var previous) &&
            string.Equals(previous, hash, StringComparison.OrdinalIgnoreCase)))
        {
            hashes.Add(hash);
            changed = true;
        }
        var pending = ReadReviews(document).FirstOrDefault(review => Matches(review, identity, preference));
        if (pending is not null)
        {
            Remove(Reviews(document), pending.Id);
            changed = true;
        }
        return (changed, changed);
    }, token, commit);

    public Task<bool> CompleteApprovalAsync(string reviewId, SoulseekTrackSource? endorsed,
        CancellationToken token, Action<Action> commit) => UpdateAsync(document =>
    {
        var review = ReadReviews(document).FirstOrDefault(item => item.Id == reviewId);
        if (review is null) return (false, false);
        if (endorsed is not null) Remember(document, review.Track.Uri, endorsed, "accepted");
        Remove(Reviews(document), reviewId);
        return (true, true);
    }, token, commit);

    private async Task<T> UpdateAsync<T>(Func<JsonObject, (T Result, bool Changed)> change, CancellationToken token, Action<Action>? commit = null)
    {
        await _writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var next = (JsonObject)_document.DeepClone();
            var (result, changed) = change(next);
            if (changed)
            {
                await SpotifySeekJsonState.WriteAsync(filename, next, JsonOptions, token, commit).ConfigureAwait(false);
                Volatile.Write(ref _document, next);
            }
            return result;
        }
        finally { _writer.Release(); }
    }

    private static JsonObject ReadDocument(string filename)
    {
        try
        {
            using var input = File.OpenRead(filename);
            var document = JsonNode.Parse(input) as JsonObject ?? throw Unreadable();
            if (document["version"]?.GetValue<int>() != 1 || document["tracks"] is not JsonObject ||
                document["reviews"] is not JsonArray) throw Unreadable();
            return document;
        }
        catch (FileNotFoundException) { return new() { ["version"] = 1, ["tracks"] = new JsonObject(), ["reviews"] = new JsonArray() }; }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        {
            throw Unreadable(error);
        }
    }

    private static IEnumerable<SpotifyNativeSavedReview> ReadReviews(JsonObject document)
    {
        foreach (var row in Reviews(document))
        {
            SpotifyNativeSavedReview? review;
            try { review = row.Deserialize<SpotifyNativeSavedReview>(JsonOptions); }
            catch (JsonException error) { throw Unreadable(error); }
            if (review is null || string.IsNullOrWhiteSpace(review.Id) || review.Track is null ||
                string.IsNullOrWhiteSpace(review.Track.Uri) || string.IsNullOrWhiteSpace(review.Track.Artist) ||
                string.IsNullOrWhiteSpace(review.Track.Title) || string.IsNullOrWhiteSpace(review.PlaylistId) ||
                review.Preference is not (".mp3" or ".flac" or ".m4a" or ".aiff") ||
                !Path.IsPathFullyQualified(review.Directory ?? string.Empty) || review.Candidates is not { Length: > 0 } ||
                review.Candidates.Any(candidate => candidate?.Source is null || string.IsNullOrWhiteSpace(candidate.Id) ||
                    string.IsNullOrWhiteSpace(candidate.Source.File) || string.IsNullOrWhiteSpace(candidate.Source.User)))
                throw Unreadable();
            yield return review;
        }
    }

    private static TrackMatchFeedbackEntry[] ReadEntries(JsonObject? track, string field)
    {
        try
        {
            var entries = track?[field].Deserialize<TrackMatchFeedbackEntry[]>(JsonOptions) ?? [];
            if (entries.Any(entry => entry is null)) throw Unreadable();
            return entries;
        }
        catch (JsonException error) { throw Unreadable(error); }
    }

    private static void Remember(JsonObject document, string uri, SoulseekTrackSource source, string field)
    {
        var track = FeedbackForWrite(document, uri);
        if (track[field] is null) track[field] = new JsonArray();
        if (track[field] is not JsonArray list) throw Unreadable();
        var key = SpotifyTrackMatcher.SourceKey(source);
        for (var index = list.Count - 1; index >= 0; index--)
        {
            if (list[index] is not JsonObject entry) throw Unreadable();
            if (entry["key"] is JsonValue value && value.TryGetValue<string>(out var savedKey) && savedKey == key)
                list.RemoveAt(index);
        }
        list.Add(new JsonObject { ["key"] = key, ["signature"] = SpotifyTrackMatcher.Signature(source), ["timestamp"] = Now() });
    }

    private static JsonObject FeedbackForWrite(JsonObject document, string uri)
    {
        var tracks = Tracks(document);
        if (tracks[uri] is null) tracks[uri] = new JsonObject { ["accepted"] = new JsonArray(), ["rejected"] = new JsonArray(), ["hashes"] = new JsonArray() };
        if (tracks[uri] is not JsonObject track) throw Unreadable();
        return track;
    }

    private static bool Matches(SpotifyNativeSavedReview review, SpotifyNativeDownloadIdentity identity, string preference) =>
        review.Track.Uri == identity.Uri && review.Preference == preference &&
        string.Equals(Path.TrimEndingDirectorySeparator(review.Directory),
            Path.TrimEndingDirectorySeparator(identity.Directory), StringComparison.OrdinalIgnoreCase);

    private static JsonObject Tracks(JsonObject document) => (JsonObject)document["tracks"]!;
    private static JsonArray Reviews(JsonObject document) => (JsonArray)document["reviews"]!;

    private static void Remove(JsonArray reviews, string id)
    {
        for (var index = reviews.Count - 1; index >= 0; index--)
            if (reviews[index]?["id"]?.GetValue<string>() == id) reviews.RemoveAt(index);
    }

    private static string Now() => DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
    private static InvalidDataException Unreadable(Exception? inner = null) =>
        new("Saved track reviews are unreadable and have been left in place.", inner);
}
