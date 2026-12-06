namespace SpotifySeek.Native.Core;

public enum WorkerState { Stopped, Starting, Ready, Stopping, Failed, Exited }
public sealed record WorkerLogEntry(DateTimeOffset Timestamp, string Stream, string Message);

public sealed class WorkerSupervisor(IWorkerProcessFactory processFactory, IWorkerReadinessProbe readinessProbe) : IAsyncDisposable
{
    private readonly SemaphoreSlim _operation = new(1, 1);
    private readonly object _stateLock = new();
    private IWorkerProcess? _process;
    private CancellationTokenSource? _startupCancellation;
    private WorkerState _state = WorkerState.Stopped;
    private string? _lastError;
    private bool _applicationExitRequested;
    private WorkerProcessSpec? _logRedactionSpec;

    public event EventHandler<WorkerState>? StateChanged;
    public event EventHandler<WorkerLogEntry>? LogReceived;
    public WorkerState State { get { lock (_stateLock) return _state; } }
    public string? LastError { get { lock (_stateLock) return _lastError; } }
    public bool HasOwnedProcess { get { lock (_stateLock) return _process is not null; } }
    public bool HasActiveLifecycle { get { lock (_stateLock) return _process is not null || _startupCancellation is not null; } }
    public int? OwnedProcessId { get { lock (_stateLock) return _process?.Id; } }

    public async Task StartAsync(WorkerProcessSpec spec, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        spec.Validate();
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_process is not null || State is WorkerState.Starting or WorkerState.Ready or WorkerState.Stopping)
                throw new InvalidOperationException("SpotifySeek already owns a worker process.");
            lock (_stateLock)
            {
                if (_applicationExitRequested) throw new InvalidOperationException("SpotifySeek is closing and will not start another worker.");
            }

            var stopStarting = new CancellationTokenSource();
            lock (_stateLock) _startupCancellation = stopStarting;
            SetState(WorkerState.Starting, null);
            Log("info", $"Starting worker: {Path.GetFileName(spec.Executable)}");
            IWorkerProcess process;
            try { process = processFactory.Start(spec); }
            catch (Exception exception)
            {
                lock (_stateLock) _startupCancellation = null;
                stopStarting.Dispose();
                SetState(WorkerState.Failed, exception.Message, spec);
                Log("error", $"Worker could not be started: {exception.Message}", spec);
                throw;
            }

            lock (_stateLock) { _process = process; CurrentSpec = spec; _logRedactionSpec = spec; }
            process.StandardOutputLine += OnStandardOutput;
            process.StandardErrorLine += OnStandardError;
            process.Exited += OnExited;

            using var timeout = new CancellationTokenSource(spec.StartupTimeout);
            using var startupTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopStarting.Token, timeout.Token);
            try
            {
                while (true)
                {
                    startupTimeout.Token.ThrowIfCancellationRequested();
                    if (process.HasExited) throw new InvalidOperationException("The worker exited before it became ready.");
                    if (await readinessProbe.IsReadyAsync(spec.ReadinessUri, startupTimeout.Token).ConfigureAwait(false))
                    {
                        if (process.HasExited) throw new InvalidOperationException("The worker exited as it became ready.");
                        SetState(WorkerState.Ready, null);
                        Log("info", "Worker is ready.");
                        return;
                    }
                    await Task.Delay(spec.ReadinessInterval, startupTimeout.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested && !stopStarting.IsCancellationRequested)
            {
                await StopProcessAsync(process, spec, WorkerState.Failed).ConfigureAwait(false);
                const string message = "The worker did not become ready before the startup timeout.";
                SetState(WorkerState.Failed, message);
                Log("error", message);
                throw new TimeoutException(message);
            }
            catch (OperationCanceledException)
            {
                await StopProcessAsync(process, spec, WorkerState.Stopped).ConfigureAwait(false);
                Log("info", "Worker startup was cancelled.");
                throw;
            }
            catch (Exception exception)
            {
                await StopProcessAsync(process, spec, WorkerState.Failed).ConfigureAwait(false);
                SetState(WorkerState.Failed, exception.Message, spec);
                Log("error", exception.Message, spec);
                throw;
            }
            finally
            {
                lock (_stateLock) _startupCancellation = null;
                stopStarting.Dispose();
            }
        }
        finally { _operation.Release(); }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        CancellationTokenSource? startup;
        lock (_stateLock) startup = _startupCancellation;
        try { startup?.Cancel(); } catch (ObjectDisposedException) { }
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_process is null)
            {
                SetState(WorkerState.Stopped, null);
                return;
            }

            var process = _process;
            var spec = CurrentSpec;
            if (spec is null) throw new InvalidOperationException("The worker launch settings were lost; refusing an unsafe shutdown.");
            await StopProcessAsync(process, spec, WorkerState.Stopped).ConfigureAwait(false);
        }
        finally { _operation.Release(); }
    }

    public async Task StopForApplicationExitAsync()
    {
        lock (_stateLock) _applicationExitRequested = true;
        await StopAsync().ConfigureAwait(false);
    }

    private WorkerProcessSpec? CurrentSpec { get; set; }

    private async Task StopProcessAsync(IWorkerProcess process, WorkerProcessSpec spec, WorkerState finalState)
    {
        SetState(WorkerState.Stopping, null);
        Log("info", "Stopping worker gracefully.");
        try { await process.RequestGracefulStopAsync().ConfigureAwait(false); }
        catch (Exception exception) { Log("warn", $"Graceful stop could not be sent: {exception.Message}"); }

        try { await process.WaitForExitAsync().WaitAsync(spec.GracefulShutdownTimeout).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            Log("warn", "Worker did not stop in time; terminating its owned process tree.");
            process.KillOwnedProcesses();
            await process.WaitForExitAsync().WaitAsync(spec.ForcedShutdownTimeout).ConfigureAwait(false);
        }

        process.StandardOutputLine -= OnStandardOutput;
        process.StandardErrorLine -= OnStandardError;
        process.Exited -= OnExited;
        await process.DisposeAsync().ConfigureAwait(false);
        lock (_stateLock)
        {
            if (ReferenceEquals(_process, process)) _process = null;
            if (_process is null) CurrentSpec = null;
            if (_process is null) _logRedactionSpec = null;
        }
        SetState(finalState, finalState == WorkerState.Failed ? LastError : null);
        Log("info", finalState == WorkerState.Failed ? "Worker stopped after a startup failure." : "Worker stopped.");
    }

    private void OnStandardOutput(object? sender, string line) => Log("info", line);
    private void OnStandardError(object? sender, string line) => Log("error", line);

    private void OnExited(object? sender, int exitCode)
    {
        if (State == WorkerState.Stopping || State == WorkerState.Stopped) return;
        var message = $"Worker exited unexpectedly with code {exitCode}.";
        SetState(WorkerState.Exited, message);
        Log("error", message);
    }

    private static string Redact(string message, WorkerProcessSpec? spec)
    {
        var secrets = spec?.SensitiveValues;
        if (secrets is null) return message;
        foreach (var secret in secrets)
            if (!string.IsNullOrEmpty(secret)) message = message.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
        return message;
    }

    private string Redact(string message) => Redact(message, _logRedactionSpec);

    private void SetState(WorkerState state, string? error, WorkerProcessSpec? redactionSpec = null)
    {
        lock (_stateLock) { _state = state; _lastError = error is null ? null : Redact(error, redactionSpec ?? _logRedactionSpec); }
        StateChanged?.Invoke(this, state);
    }

    private void Log(string level, string message, WorkerProcessSpec? redactionSpec = null) =>
        LogReceived?.Invoke(this, new WorkerLogEntry(DateTimeOffset.UtcNow, level, Redact(message, redactionSpec ?? _logRedactionSpec)));

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _operation.Dispose();
        if (readinessProbe is IDisposable disposableProbe) disposableProbe.Dispose();
    }
}
