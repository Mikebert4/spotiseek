using System.Globalization;

namespace SpotifySeek.Native.Core;

// The desktop can poll these same snapshots regardless of which engine owns the job.
internal sealed record SpotifyNativeJobTrack(string Uri, SpotifyNativeDownloadItem Item);

internal sealed partial class SpotifyNativeDownloadJobs(SpotifyNativeDownloadBatch batch, TimeProvider? timeProvider = null,
    SpotifyNativeDownloadSettings? settings = null, SpotifyNativeActivity? activity = null) : IAsyncDisposable
{
    private const int RecentFinishedJobs = 20;
    private static readonly TimeSpan FinalPollWindow = TimeSpan.FromMinutes(1);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly SpotifyNativeActivity _activity = activity ?? new(timeProvider ?? TimeProvider.System);
    private readonly object _gate = new();
    private readonly LinkedList<Job> _jobs = new();
    private readonly Queue<(Job Job, long Timestamp)> _finishedJobs = new();
    private readonly List<Task> _operations = [];
    private readonly CancellationTokenSource _previewStop = new();
    private Task? _shutdown;

    public SpotifyWorkerJobSnapshot Start(
        SpotifyPlaylist playlist, IReadOnlyList<SpotifyNativeJobTrack> tracks, int parallelism, string? directory = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(parallelism);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown is not null, this);
            if (_jobs.Any(other => other.IsActive && other.Playlist.Id == playlist.Id))
                throw new InvalidOperationException("This playlist already has a running batch.");
            return StartLocked(playlist, tracks, parallelism, directory: directory);
        }
    }

    public IReadOnlyList<SpotifyWorkerMatchReview> ReadReviews() => batch.History.MatchReviews.ReadSnapshots();

    public SpotifyWorkerSkipSnapshot ReadSkippedSongs() => batch.History.SkippedSongs.Read();

    public Task<SpotifyWorkerSkipSnapshot> SetSkippedAsync(SpotifyPlaylistTrack track, bool skipped,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown is not null, this);
            var update = batch.History.SkippedSongs.SetAsync(track.Uri, track.Artist, track.Title, skipped, cancellationToken);
            return TrackOperation(update);
        }
    }

    private Task<T> TrackOperation<T>(Task<T> update)
    {
        _operations.RemoveAll(task => task.IsCompleted);
        _operations.Add(ObserveOperationAsync(update));
        return update;
    }

    private static async Task ObserveOperationAsync(Task update)
    {
        try { await update.ConfigureAwait(false); }
        catch (Exception) { } // The original operation reports its outcome to the caller.
    }

    public SpotifyWorkerJobSnapshot ApproveReview(string reviewId, string candidateId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(candidateId);
        return StartReview(new(reviewId, candidateId));
    }

    public SpotifyWorkerJobSnapshot RejectReview(string reviewId) => StartReview(new(reviewId, null));

    private SpotifyWorkerJobSnapshot StartReview(SpotifyNativeReviewDecision decision)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(decision.ReviewId);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown is not null, this);
            if (_jobs.Any(job => job.IsActive && job.ReviewId == decision.ReviewId))
                throw new InvalidOperationException("This song is already being checked.");
            var review = batch.History.MatchReviews.Read(decision.ReviewId)
                ?? throw new InvalidOperationException("This review has already been handled.");
            if (batch.History.SkippedSongs.Contains(review.Track.Uri))
                throw new InvalidOperationException("Unskip this song before reviewing it.");
            if (decision.CandidateId is { } candidate && !review.Candidates.Any(item => item.Id == candidate))
                throw new ArgumentException("Choose one of the saved suggestions.", nameof(decision));
            var playlist = new SpotifyPlaylist(review.PlaylistId, review.PlaylistName, string.Empty, false, null);
            var request = new SpotifyTrackSearchRequest(review.Track.ToSearchTrack(), review.Preference, ForceFresh: true);
            var track = new SpotifyNativeJobTrack(review.Track.Uri, new(request, Identity: review.Identity, Review: decision));
            return StartLocked(playlist, [track], 1, decision.ReviewId, review.Directory);
        }
    }

    private SpotifyWorkerJobSnapshot StartLocked(SpotifyPlaylist playlist, IReadOnlyList<SpotifyNativeJobTrack> tracks,
        int parallelism, string? reviewId = null, string? directory = null)
    {
        var job = new Job(playlist, tracks, reviewId, directory);
        _jobs.AddFirst(job);
        _activity.Add("info", $"{PlaylistLabel(job)} started a batch of {job.Rows.Length} songs.", job.Id);
        if (job.IsActive)
            job.Completion = Task.Run(() => RunAsync(job, parallelism));
        else
        {
            RecordBatchEnd(job);
            RememberFinishedJob(job);
        }
        return job.Snapshot();
    }

    public SpotifyWorkerOverview ReadOverview()
    {
        lock (_gate)
        {
            TrimFinishedJobs();
            return new(_jobs.Select(job => job.Snapshot()).ToArray(), ReadReviews(), _activity.Read(),
                _activity.StartedAt, _activity.Generation);
        }
    }

    public SpotifyWorkerJobSnapshot? Read(string id)
    {
        lock (_gate)
        {
            TrimFinishedJobs();
            return _jobs.FirstOrDefault(job => job.Id == id)?.Snapshot();
        }
    }

    public IReadOnlyList<SpotifyWorkerJobSnapshot> ReadRecent()
    {
        lock (_gate)
        {
            TrimFinishedJobs();
            return _jobs.Select(job => job.Snapshot()).ToArray();
        }
    }

    public bool Cancel(string id)
    {
        lock (_gate)
        {
            var job = _jobs.FirstOrDefault(job => job.Id == id);
            if (job is null || !job.IsActive) return false;
            RequestCancellation(job);
            return true;
        }
    }

    private void RequestCancellation(Job job)
    {
        if (!job.RequestCancellation()) return;
        _activity.Add("warn", $"{PlaylistLabel(job)} cancellation requested.", job.Id);
    }

    private void RecordFinishing(Job job)
    {
        lock (_gate)
        {
            if (job.State == "running")
                _activity.Add("info", $"{PlaylistLabel(job)} entered the final finishing window.", job.Id);
        }
    }

    private async Task RunAsync(Job job, int parallelism)
    {
        var failure = false;
        var stop = job.Stop!;
        try
        {
            await batch.RunAsync(job.Items, parallelism, (index, progress) => UpdateProgress(job, index, progress),
                stop.Token, (index, result) => UpdateResult(job, index, result), () => RecordFinishing(job)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception) { failure = true; }

        Task? cancellation;
        lock (_gate)
        {
            cancellation = job.Cancellation;
            if (cancellation is null)
            {
                Finish();
                return;
            }
        }

        try { await cancellation.ConfigureAwait(false); }
        catch (Exception) { failure = true; }
        lock (_gate) Finish();

        void Finish()
        {
            stop.Dispose();
            job.State = failure ? "failed" : job.Processed == job.Rows.Length ? "completed" : "cancelled";
            for (var index = 0; index < job.Rows.Length; index++)
            {
                if (job.Finished[index]) continue;
                job.Rows[index] = job.Rows[index] with
                {
                    State = job.State,
                    Percent = null,
                    Search = null,
                    Transfer = null,
                    Message = failure ? "The batch stopped before this song could be processed." : string.Empty
                };
            }
            RecordBatchEnd(job);
            RememberFinishedJob(job);
        }
    }

    private void UpdateProgress(Job job, int index, SpotifyNativeDownloadProgress progress)
    {
        lock (_gate)
        {
            if (job.State != "running" || job.Finished[index]) return;
            var row = job.Rows[index];
            if (row.State == "skipping") return;
            if (progress.Skipping)
                job.Rows[index] = row with
                {
                    State = "skipping", Percent = null, Message = "Stopping this song.", Search = null, Transfer = null
                };
            else if (progress.RetryCode is { } retry)
            {
                _activity.Add("warn", $"{SongLabel(job, index)} {FailureLabel(retry)} Looking for a different source (retry {progress.Attempt}/3).", job.Id);
                job.Rows[index] = row with { State = "searching", Percent = null, Message = "Looking for another source.",
                    Search = null, Transfer = null };
            }
            else if (progress.Transfer is { } transfer)
            {
                var percent = progress.ExpectedBytes is > 0 and < double.PositiveInfinity
                    ? (int)Math.Clamp(100d * transfer.ReceivedBytes / progress.ExpectedBytes.Value, 0, 99)
                    : (int?)null;
                job.Rows[index] = row with
                {
                    State = "downloading",
                    Percent = percent,
                    Message = transfer.Finishing ? "Final finishing window." : string.Empty,
                    Search = null,
                    Transfer = new(transfer.ReceivedBytes, progress.ExpectedBytes, transfer.Extended, transfer.Finishing)
                };
            }
            else if (progress.Search is { } search)
            {
                job.Rows[index] = row with
                {
                    State = "searching",
                    Percent = null,
                    Message = search.Queue?.Reason switch
                    {
                        SpotifySeekSearchWaitReason.Pacing => "Waiting for the next search allowance.",
                        SpotifySeekSearchWaitReason.Connection => "Waiting for Soulseek to reconnect.",
                        SpotifySeekSearchWaitReason.Restriction => "Searches are paused by Soulseek.",
                        SpotifySeekSearchWaitReason.Concurrency => "Waiting for a search slot.",
                        _ => string.Empty
                    },
                    Search = new(search.QueryKind, search.QueryIndex, search.QueryCount, search.Queue),
                    Transfer = null
                };
            }
        }
    }

    private void UpdateResult(Job job, int index, SpotifyNativeDownloadResult result)
    {
        lock (_gate)
        {
            if (job.Finished[index]) return;
            var (state, percent, message) = result.Receipt switch
            {
                SpotifyDownloadFileStatus.Downloaded => ("complete", (int?)100, result.Error?.Message ?? string.Empty),
                SpotifyDownloadFileStatus.Exists => ("exists", (int?)100, result.Error?.Message ?? string.Empty),
                SpotifyDownloadFileStatus.Copied => ("copied", (int?)100, result.Error?.Message ?? string.Empty),
                SpotifyDownloadFileStatus.Skipped => ("skipped", null, "Saved choice: this song will be skipped."),
                SpotifyDownloadFileStatus.ExistsElsewhere => ("exists_elsewhere", null, "Kept in its existing folder."),
                _ when result.Error?.Code == "MATCH_REVIEW"
                    => ("needs_review", null, "A possible match needs checking."),
                _ when result.Error?.Code == "WRONG_VERSION_PRESENT" => ("wrong_version", null, result.Error.Message),
                _ when result.Error?.Code == "NOT_FOUND" => ("not_found", null, result.Error.Message),
                _ => ("failed", null, result.Error?.Message ?? "This song did not finish.")
            };
            if (result.ArchivedPath is not null)
                message = string.IsNullOrEmpty(message) ? "Previous version preserved in Rejected versions."
                    : "Previous version preserved in Rejected versions. " + message;
            job.Rows[index] = job.Rows[index] with
            {
                State = state, Percent = percent, Message = message, ReviewId = result.ReviewId, FileRevision = result.FileRevision,
                Search = null, Transfer = null
            };
            job.Finished[index] = true;
            job.Processed++;
            RecordSongEnd(job, index, state, result);
        }
    }

    private void RecordSongEnd(Job job, int index, string state, SpotifyNativeDownloadResult result)
    {
        var description = state switch
        {
            "complete" => "Downloaded.",
            "exists" => "Already present.",
            "copied" => "Copied from a known local file.",
            "skipped" => "Skipped by choice.",
            "exists_elsewhere" => "Kept in its other playlist folder.",
            "needs_review" => "A match needs checking.",
            "wrong_version" => "A previously rejected version is in this folder.",
            "not_found" => "No suitable match was found.",
            _ => FailureLabel(result.Error?.Code)
        };
        var level = state is "complete" or "exists" or "copied" ? "success" : state == "failed" ? "error" : "info";
        if (result.Receipt is not null && result.Error is { } error)
        {
            description += " " + FailureLabel(error.Code);
            level = "warn";
        }
        if (result.ArchivedPath is not null) description = "Previous version archived. " + description;
        _activity.Add(level, $"{SongLabel(job, index)} {description}", job.Id);
    }

    private void RecordBatchEnd(Job job)
    {
        var name = PlaylistLabel(job);
        if (job.State is "cancelled" or "failed")
        {
            _activity.Add(job.State == "failed" ? "error" : "warn",
                $"{name} batch {job.State} after {job.Processed} of {job.Rows.Length} songs.", job.Id);
            return;
        }
        var counts = job.Rows.ToLookup(row => row.State, StringComparer.Ordinal);
        var problems = counts["failed"].Count() + counts["not_found"].Count() + counts["wrong_version"].Count();
        _activity.Add(problems > 0 ? "warn" : "success",
            $"{name} finished. {counts["complete"].Count()} downloaded, {counts["exists"].Count()} already present, " +
            $"{counts["copied"].Count()} copied, {counts["skipped"].Count() + counts["exists_elsewhere"].Count()} skipped, " +
            $"{counts["needs_review"].Count()} need checking, {problems} need another try.", job.Id);
    }

    private string PlaylistLabel(Job job) => $"“{_activity.Label(job.Playlist.Name)}”";

    private string SongLabel(Job job, int index) =>
        $"Song {index + 1} of {job.Rows.Length} “{_activity.Label(job.Items[index].Search.Track.Title)}”.";

    private static string FailureLabel(string? code) => code switch
    {
        "SEARCH_RESTRICTED" => "Soulseek restricted this connection.",
        "SEARCH_POLICY_UNAVAILABLE" or "SEARCH_POLICY_ERROR" => "The search policy could not be read or saved.",
        "SEARCH_PAUSED" => "The search cooldown is still active.",
        "BACKEND_DISCONNECTED" or "RELOGGED" => "The Soulseek connection closed.",
        "PEER_ERROR" or "PEER_UNAVAILABLE" => "The source stopped or became unavailable.",
        "NO_PROGRESS" or "STALLED" => "The transfer stopped making progress.",
        "REJECTED_CONTENT" => "The source sent a previously rejected version.",
        "MAX_DURATION" or "FINAL_WINDOW" => "The transfer ran out of time.",
        "FILE_ERROR" => "There was a local file error.",
        "HISTORY_ERROR" => "The download history could not be saved.",
        "REVIEW_ERROR" => "The match review could not be read or saved.",
        "SKIP_LIST_ERROR" => "The saved skip choices could not be read.",
        "ARCHIVE_ERROR" => "The previous version could not be archived.",
        "FILE_CHANGED" => "The original song has changed since preview.",
        "TRACK_BUSY" => "The song is already being processed.",
        "APPROVED_SOURCE_UNAVAILABLE" => "The approved source became unavailable.",
        _ => "This song did not finish."
    };

    private void RememberFinishedJob(Job job)
    {
        _finishedJobs.Enqueue((job, _time.GetTimestamp()));
        TrimFinishedJobs();
    }

    private void TrimFinishedJobs()
    {
        while (_finishedJobs.Count > RecentFinishedJobs &&
               _time.GetElapsedTime(_finishedJobs.Peek().Timestamp) >= FinalPollWindow)
            _jobs.Remove(_finishedJobs.Dequeue().Job);
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_shutdown is not null) return new(_shutdown);
            var jobs = _jobs.Where(job => job.IsActive).ToArray();
            foreach (var job in jobs) RequestCancellation(job);
            var previewCancellation = _previewStop.CancelAsync();
            _shutdown = DrainAsync(Task.WhenAll(jobs.Select(job => job.Completion).Concat(_operations).Append(previewCancellation)));
            return new(_shutdown);
        }
    }

    private async Task DrainAsync(Task completion)
    {
        try { await completion.ConfigureAwait(false); }
        finally { _previewStop.Dispose(); }
    }

    private sealed class Job(SpotifyPlaylist playlist, IReadOnlyList<SpotifyNativeJobTrack> tracks, string? reviewId, string? directory)
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public SpotifyPlaylist Playlist { get; } = playlist;
        public string? ReviewId { get; } = reviewId;
        public SpotifyNativeDownloadItem[] Items { get; } = tracks.Select(track => track.Item with { Playlist = playlist }).ToArray();
        public SpotifyWorkerTrackStatus[] Rows { get; } = tracks.Select((track, index) =>
            new SpotifyWorkerTrackStatus(index.ToString(CultureInfo.InvariantCulture), "queued", null, string.Empty, Uri: track.Uri)).ToArray();
        public bool[] Finished { get; } = new bool[tracks.Count];
        public string State { get; set; } = tracks.Count == 0 ? "completed" : "running";
        public bool IsActive => State is "running" or "cancelling";
        public int Processed { get; set; }
        public CancellationTokenSource? Stop { get; } = tracks.Count == 0 ? null : new();
        public Task? Cancellation { get; private set; }
        public Task Completion { get; set; } = Task.CompletedTask;

        public bool RequestCancellation()
        {
            if (State != "running") return false;
            State = "cancelling";
            Cancellation = Stop!.CancelAsync();
            return true;
        }

        public SpotifyWorkerJobSnapshot Snapshot() =>
            new(Id, Playlist.Id, Playlist.Name, State, Rows.Length, Processed, (SpotifyWorkerTrackStatus[])Rows.Clone(), directory);
    }
}
