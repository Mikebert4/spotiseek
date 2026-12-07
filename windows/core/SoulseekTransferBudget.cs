namespace SpotifySeek.Native.Core;

internal enum SoulseekTransferTimeout
{
    NoProgress,
    Stalled,
    MaximumDuration,
    FinalWindow
}

internal sealed class SoulseekTransferTimeoutException(SoulseekTransferTimeout reason) : TimeoutException(reason switch
{
    SoulseekTransferTimeout.NoProgress => "The source did not start sending song data in time.",
    SoulseekTransferTimeout.Stalled => "The download stopped making progress.",
    SoulseekTransferTimeout.MaximumDuration => "The download reached its maximum duration.",
    _ => "The final finishing window ended before the download completed."
})
{
    public SoulseekTransferTimeout Reason { get; } = reason;
}

internal sealed record SoulseekTransferTiming(
    TimeSpan Initial, TimeSpan Idle, TimeSpan Maximum, TimeSpan FinalGrace)
{
    public static SoulseekTransferTiming Default { get; } =
        new(TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(4), TimeSpan.FromSeconds(30));
}

internal readonly record struct SoulseekTransferStatus(
    TimeSpan ActiveTime, long ReceivedBytes, bool Extended, bool Finishing, TimeSpan Remaining,
    SoulseekTransferTimeout? Timeout);

// One budget per song. Peer attempts charge active time. Searching between attempts does not.
internal sealed class SoulseekTransferBudget
{
    private readonly object _gate = new();
    private readonly TimeProvider _time;
    private readonly long _origin;
    private readonly SoulseekTransferTiming _timing;
    private TaskCompletionSource _changed = NewSignal();
    private TimeSpan _used;
    private TimeSpan? _attemptStarted;
    private TimeSpan _lastProgress;
    private TimeSpan? _finalDeadline;
    private long _bytes;

    public SoulseekTransferBudget(SoulseekTransferTiming? timing = null, TimeProvider? timeProvider = null)
    {
        _timing = timing ?? SoulseekTransferTiming.Default;
        if (_timing.Initial <= TimeSpan.Zero || _timing.Idle <= TimeSpan.Zero || _timing.FinalGrace <= TimeSpan.Zero ||
            _timing.Maximum < _timing.Initial || _timing.Maximum > TimeSpan.FromDays(1) ||
            _timing.Idle > TimeSpan.FromDays(1) || _timing.FinalGrace > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(timing));
        _time = timeProvider ?? TimeProvider.System;
        _origin = _time.GetTimestamp();
    }

    private TimeSpan Now => _time.GetElapsedTime(_origin);

    public SoulseekTransferStatus Status
    {
        get { lock (_gate) return GetStatusLocked(Now); }
    }

    public async Task<T> RunAttemptAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        BeginAttempt();
        using var expired = new CancellationTokenSource();
        using var io = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, expired.Token);
        using var stopMonitor = new CancellationTokenSource();
        var monitor = MonitorAsync(expired, stopMonitor.Token);
        try
        {
            return await operation(io.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            ThrowIfExpired();
            throw;
        }
        finally
        {
            stopMonitor.Cancel();
            try { await monitor.ConfigureAwait(false); }
            finally { EndAttempt(); }
        }
    }

    internal void BeginAttempt()
    {
        lock (_gate)
        {
            if (_attemptStarted is not null) throw new InvalidOperationException("A peer attempt is already in progress.");
            var now = Now;
            CheckTimeout(GetStatusLocked(now));
            _attemptStarted = now;
            _lastProgress = now;
            _bytes = 0;
        }
    }

    internal void EndAttempt()
    {
        lock (_gate)
        {
            if (_attemptStarted is not { } start) return;
            _used += Now - start;
            _attemptStarted = null;
        }
    }

    public void RecordProgress(long receivedBytes)
    {
        lock (_gate)
        {
            if (_attemptStarted is null) throw new InvalidOperationException("No peer attempt is in progress.");
            var now = Now;
            CheckTimeout(GetStatusLocked(now));
            if (receivedBytes <= _bytes) return;
            var firstByte = _bytes == 0;
            _bytes = receivedBytes;
            _lastProgress = now;
            // Only the first byte may move the deadline earlier. Later bytes extend the idle limit.
            if (firstByte) NotifyDeadlineChangedLocked();
        }
    }

    public bool GrantFinalGrace()
    {
        lock (_gate)
        {
            var now = Now;
            var status = GetStatusLocked(now);
            if (_attemptStarted is null || _finalDeadline is not null || status.ReceivedBytes == 0 || status.Timeout is not null)
                return false;
            _finalDeadline = now + Smaller(_timing.FinalGrace, _timing.Maximum + _timing.FinalGrace - status.ActiveTime);
            NotifyDeadlineChangedLocked();
            return true;
        }
    }

    public void ThrowIfExpired() => CheckTimeout(Status);

    private async Task MonitorAsync(CancellationTokenSource expired, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                SoulseekTransferStatus status;
                Task changed;
                lock (_gate)
                {
                    status = GetStatusLocked(Now);
                    changed = _changed.Task;
                }
                if (status.Timeout is not null)
                {
                    expired.Cancel();
                    return;
                }
                try { await changed.WaitAsync(status.Remaining, _time, cancellationToken).ConfigureAwait(false); }
                catch (TimeoutException) { } // Recheck against the monotonic clock.
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private SoulseekTransferStatus GetStatusLocked(TimeSpan now)
    {
        var age = _used + (_attemptStarted is { } start ? now - start : TimeSpan.Zero);
        var final = _finalDeadline is not null;
        var remaining = _finalDeadline is { } deadline ? deadline - now : _timing.Maximum - age;
        SoulseekTransferTimeout? timeout = remaining <= TimeSpan.Zero
            ? final ? SoulseekTransferTimeout.FinalWindow : SoulseekTransferTimeout.MaximumDuration
            : null;
        var active = _attemptStarted is not null;
        if (active && timeout is null)
        {
            var phaseRemaining = (_bytes == 0 ? _timing.Initial : _timing.Idle) - (now - _lastProgress);
            if (phaseRemaining <= TimeSpan.Zero)
                timeout = _bytes == 0 ? SoulseekTransferTimeout.NoProgress : SoulseekTransferTimeout.Stalled;
            remaining = Smaller(remaining, phaseRemaining);
        }
        return new(age, active ? _bytes : 0, active && _bytes > 0 && age >= _timing.Initial,
            final, remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, timeout);
    }

    private static void CheckTimeout(SoulseekTransferStatus status)
    {
        if (status.Timeout is { } reason) throw new SoulseekTransferTimeoutException(reason);
    }

    private void NotifyDeadlineChangedLocked()
    {
        _changed.TrySetResult();
        _changed = NewSignal();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static TimeSpan Smaller(TimeSpan left, TimeSpan right) => left < right ? left : right;
}
