namespace SpotifySeek.Native.Core;

/// <summary>Polls worker status while treating transient transport and HTTP timeouts as retryable.</summary>
public sealed class SpotifyWorkerJobMonitor(TimeSpan? pollingInterval = null)
{
    private readonly TimeSpan _pollingInterval = pollingInterval ?? TimeSpan.FromSeconds(1);

    public async Task<SpotifyWorkerJobSnapshot> WaitForCompletionAsync(
        SpotifyWorkerJobSnapshot initial,
        Func<string, CancellationToken, Task<SpotifyWorkerJobSnapshot?>> readJob,
        Action<SpotifyWorkerJobSnapshot>? onUpdate = null,
        Action<Exception>? onTransientError = null,
        CancellationToken cancellationToken = default,
        Action<Action>? dispatchCallback = null)
    {
        ArgumentNullException.ThrowIfNull(initial);
        ArgumentNullException.ThrowIfNull(readJob);
        if (_pollingInterval < TimeSpan.Zero || _pollingInterval > TimeSpan.FromMinutes(1))
            throw new ArgumentOutOfRangeException(nameof(pollingInterval));

        var current = initial;
        while (current.State is "running" or "cancelling")
        {
            await Task.Delay(_pollingInterval, cancellationToken).ConfigureAwait(false);
            SpotifyWorkerJobSnapshot? latest;
            try
            {
                latest = await readJob(current.Id, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException exception) when (!cancellationToken.IsCancellationRequested)
            {
                Dispatch(() => onTransientError?.Invoke(exception), dispatchCallback);
                continue;
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                // HttpClient.Timeout also uses cancellation exceptions; only a
                // caller-cancelled token signals application shutdown here.
                Dispatch(() => onTransientError?.Invoke(exception), dispatchCallback);
                continue;
            }

            if (latest is null)
                throw new InvalidOperationException("The worker no longer has this batch in its status history.");
            current = latest;
            Dispatch(() => onUpdate?.Invoke(latest), dispatchCallback);
        }
        return current;
    }

    private static void Dispatch(Action callback, Action<Action>? dispatchCallback)
    {
        if (dispatchCallback is null) callback();
        else dispatchCallback(callback);
    }
}
