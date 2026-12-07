using System.Net;

namespace SpotifySeek.Native.Core;

// Owns the loopback candidate from its data lease through socket shutdown. The installed app still uses Node.
internal sealed class SpotifyNativeEngine : IAsyncDisposable
{
    private static readonly SpotifyWorkerUploads Uploads = new(0, 0, 0, Supported: false);
    private readonly object _gate = new();
    private readonly SpotifyNativeDownloadHistory _history;
    private readonly SpotifySeekSearchBroker _broker;
    private readonly SpotifyNativeActivity _activity;
    private bool _connectionEnded;
    private bool _policyReported;
    private bool _closing;
    private Task? _shutdown;

    private SpotifyNativeEngine(SpotifyNativeDownloadHistory history, SpotifySeekSearchBroker broker,
        SpotifyNativeDownloadJobs jobs, SpotifyNativeActivity activity)
    {
        _history = history;
        _broker = broker;
        _activity = activity;
        Jobs = jobs;
        lock (_gate)
        {
            broker.ConnectionEnded += RecordConnectionEnd;
            broker.PolicyFaulted += RecordPolicyFault;
            if (broker.ConnectionFailure is { } failure) RecordConnectionEnd(failure);
            else _activity.Add("info", "Soulseek connected.");
            if (broker.HasPolicyFault) RecordPolicyFault(null);
        }
    }

    public SpotifyNativeDownloadJobs Jobs { get; }

    public static async Task<SpotifyNativeEngine> OpenLoopbackAsync(SpotifySeekDataPaths paths, IPEndPoint endpoint,
        NativeConnectionSettings credentials, uint majorVersion, uint minorVersion,
        string windowsMusicFolder, string legacyMusicFolder, CancellationToken cancellationToken, TimeProvider? timeProvider = null)
    {
        if (!IPAddress.IsLoopback(endpoint.Address))
            throw new ArgumentException("The in-process candidate accepts loopback servers only.", nameof(endpoint));
        cancellationToken.ThrowIfCancellationRequested();
        var clock = timeProvider ?? TimeProvider.System;
        var history = SpotifyNativeDownloadHistory.Open(paths);
        SpotifySeekSearchPacer? pacer = null;
        SoulseekSearchSession? session = null;
        SpotifySeekSearchBroker? broker = null;
        SpotifyNativeDownloadJobs? jobs = null;
        try
        {
            var settings = await history.OpenSettingsAsync(windowsMusicFolder, legacyMusicFolder, cancellationToken).ConfigureAwait(false);
            _ = history.MatchReviews;
            _ = history.SkippedSongs;
            pacer = new(paths.SearchPolicy, unixMillisecondsNow: () => clock.GetUtcNow().ToUnixTimeMilliseconds());
            session = await SoulseekSearchSession.ConnectLocalAsync(endpoint, credentials.SoulseekUser, credentials.SoulseekPassword,
                majorVersion, minorVersion, pacer, cancellationToken, clock).ConfigureAwait(false);
            broker = new(session, pacer, timeProvider: clock);
            cancellationToken.ThrowIfCancellationRequested();
            var activity = new SpotifyNativeActivity(clock, [credentials.SpotifyClientId, credentials.SoulseekUser, credentials.SoulseekPassword]);
            var batch = new SpotifyNativeDownloadBatch(new SpotifyTrackSearchCoordinator(broker, timeProvider: clock),
                session.DownloadAsync, timeProvider: clock, history: history);
            jobs = new(batch, clock, settings, activity);
            return new(history, broker, jobs, activity);
        }
        catch
        {
            try
            {
                try
                {
                    if (jobs is not null) await jobs.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    if (broker is not null) await broker.DisposeAsync().ConfigureAwait(false);
                    else
                    {
                        try
                        {
                            if (session is not null) await session.DisposeAsync().ConfigureAwait(false);
                        }
                        finally { pacer?.Dispose(); }
                    }
                }
            }
            finally { history.Dispose(); }
            throw;
        }
    }

    public async Task<SpotifyWorkerOverview> GetOverviewAsync(CancellationToken cancellationToken = default)
    {
        SpotifyWorkerOverview overview;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            cancellationToken.ThrowIfCancellationRequested();
            overview = Jobs.ReadOverview();
        }

        try
        {
            var search = await _broker.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            var reason = search.Policy.PauseReason == SoulseekServerRestriction.Reason ? "Soulseek restricted this connection." :
                search.Policy.PausedUntil is not null ? "Search cooldown is active." : string.Empty;
            return overview with { Search = search with { Policy = search.Policy with { PauseReason = reason } }, Uploads = Uploads };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or TimeoutException)
        {
            return overview with { Uploads = Uploads, SearchStatusUnavailable = true };
        }
    }

    private void RecordConnectionEnd(SpotifySeekSearchException failure)
    {
        lock (_gate)
        {
            if (_closing || _connectionEnded) return;
            _connectionEnded = true;
            if (failure.Code == "SEARCH_POLICY_UNAVAILABLE") RecordPolicyFault(failure);
            else _activity.Add("warn", failure.Code == "SEARCH_RESTRICTED"
                ? "Soulseek restricted this connection. Searches are paused."
                : "The Soulseek connection closed.");
        }
    }

    private void RecordPolicyFault(Exception? _)
    {
        lock (_gate)
        {
            if (_closing || _policyReported) return;
            _policyReported = true;
            _activity.Add("error", "The Soulseek search policy could not be read or saved. New searches are stopped.");
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_shutdown is not null) return new(_shutdown);
            _closing = true;
            _broker.ConnectionEnded -= RecordConnectionEnd;
            _broker.PolicyFaulted -= RecordPolicyFault;
            _shutdown = DisposeCoreAsync();
            return new(_shutdown);
        }
    }

    private async Task DisposeCoreAsync()
    {
        try
        {
            try { await Jobs.DisposeAsync().ConfigureAwait(false); }
            finally { await _broker.DisposeAsync().ConfigureAwait(false); }
        }
        finally { _history.Dispose(); }
    }
}
