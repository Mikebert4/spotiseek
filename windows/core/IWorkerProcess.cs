namespace SpotifySeek.Native.Core;

public interface IWorkerProcess : IAsyncDisposable
{
    event EventHandler<string>? StandardOutputLine;
    event EventHandler<string>? StandardErrorLine;
    event EventHandler<int>? Exited;
    bool HasExited { get; }
    int Id { get; }
    Task WaitForExitAsync(CancellationToken cancellationToken = default);
    ValueTask RequestGracefulStopAsync(CancellationToken cancellationToken = default);
    void KillOwnedProcesses();
}

public interface IWorkerProcessFactory
{
    IWorkerProcess Start(WorkerProcessSpec spec);
}

public interface IWorkerReadinessProbe
{
    Task<bool> IsReadyAsync(Uri readinessUri, CancellationToken cancellationToken);
}
