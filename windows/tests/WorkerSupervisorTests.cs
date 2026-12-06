using System.Diagnostics;
using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests;

[TestClass]
public sealed class WorkerSupervisorTests
{
    private static WorkerProcessSpec Spec(TimeSpan? timeout = null) => new()
    {
        Executable = "fixture-worker.exe",
        WorkingDirectory = Path.GetTempPath(),
        Arguments = [],
        ReadinessUri = new Uri("http://127.0.0.1:8888/status"),
        StartupTimeout = timeout ?? TimeSpan.FromSeconds(1),
        ReadinessInterval = TimeSpan.FromMilliseconds(1),
        GracefulShutdownTimeout = TimeSpan.FromMilliseconds(20),
        ForcedShutdownTimeout = TimeSpan.FromMilliseconds(20),
    };

    [TestMethod]
    public async Task StartsOnlyAfterReadinessSucceedsAndForwardsWorkerLogs()
    {
        var worker = new FakeWorker();
        var probe = new SequenceProbe(false, false, true);
        await using var supervisor = new WorkerSupervisor(new FakeFactory(worker), probe);
        var logs = new List<WorkerLogEntry>();
        supervisor.LogReceived += (_, entry) => logs.Add(entry);

        await supervisor.StartAsync(Spec());

        Assert.AreEqual(WorkerState.Ready, supervisor.State);
        Assert.AreEqual(3, probe.Calls);
        worker.WriteOutput("test log line");
        worker.WriteError("test error line");
        Assert.IsTrue(logs.Any(entry => entry.Message == "test log line"));
        Assert.IsTrue(logs.Any(entry => entry.Message == "test error line" && entry.Stream == "error"));
        Assert.IsTrue(supervisor.HasOwnedProcess);
    }

    [TestMethod]
    public async Task RedactsWorkerCredentialsFromLogsAndLastError()
    {
        const string secret = "dummy-client-secret";
        var worker = new FakeWorker();
        await using var supervisor = new WorkerSupervisor(new FakeFactory(worker), new SequenceProbe(true));
        var logged = new List<WorkerLogEntry>();
        supervisor.LogReceived += (_, entry) => logged.Add(entry);
        await supervisor.StartAsync(Spec() with { SensitiveValues = [secret] });

        worker.WriteError($"authentication failed for {secret}");

        Assert.IsFalse(logged.Any(entry => entry.Message.Contains(secret, StringComparison.Ordinal)));
        Assert.IsTrue(logged.Any(entry => entry.Message.Contains("[REDACTED]", StringComparison.Ordinal)));
        worker.Exit(1);
        Assert.IsFalse(supervisor.LastError!.Contains(secret, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task RedactsCredentialWhenStartupFailureEchoesIt()
    {
        const string secret = "dummy-client-secret";
        var worker = new FakeWorker();
        await using var supervisor = new WorkerSupervisor(new FakeFactory(worker), new ThrowingProbe(secret));
        var logged = new List<WorkerLogEntry>();
        supervisor.LogReceived += (_, entry) => logged.Add(entry);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => supervisor.StartAsync(Spec() with { SensitiveValues = [secret] }));

        Assert.IsFalse(supervisor.LastError!.Contains(secret, StringComparison.Ordinal));
        Assert.IsFalse(logged.Any(entry => entry.Message.Contains(secret, StringComparison.Ordinal)));
        Assert.IsTrue(logged.Any(entry => entry.Message.Contains("[REDACTED]", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task StartupTimeoutStopsAndDisposesWorker()
    {
        var worker = new FakeWorker();
        await using var supervisor = new WorkerSupervisor(new FakeFactory(worker), new SequenceProbe(false));

        await Assert.ThrowsExactlyAsync<TimeoutException>(() => supervisor.StartAsync(Spec(TimeSpan.FromMilliseconds(15))));

        Assert.AreEqual(WorkerState.Failed, supervisor.State);
        Assert.IsFalse(supervisor.HasOwnedProcess);
        Assert.IsTrue(worker.GracefulStopRequested);
        Assert.IsTrue(worker.Disposed);
    }

    [TestMethod]
    public async Task UnexpectedExitIsReportedAndCanBeCleanedUp()
    {
        var worker = new FakeWorker();
        await using var supervisor = new WorkerSupervisor(new FakeFactory(worker), new SequenceProbe(true));
        await supervisor.StartAsync(Spec());

        worker.Exit(7);

        Assert.AreEqual(WorkerState.Exited, supervisor.State);
        StringAssert.Contains(supervisor.LastError!, "code 7");
        await supervisor.StopAsync();
        Assert.IsFalse(supervisor.HasOwnedProcess);
    }

    [TestMethod]
    public async Task ExitBeforeReadinessFailsAndCleansUpWorker()
    {
        var worker = new FakeWorker();
        var probe = new ExitWorkerProbe(worker);
        await using var supervisor = new WorkerSupervisor(new FakeFactory(worker), probe);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => supervisor.StartAsync(Spec()));

        Assert.AreEqual(WorkerState.Failed, supervisor.State);
        Assert.IsTrue(worker.Disposed);
        Assert.IsFalse(supervisor.HasOwnedProcess);
    }

    [TestMethod]
    public async Task StopRequestsGracefulExitBeforeDisposingWorker()
    {
        var worker = new FakeWorker(exitWhenAskedToStop: true);
        await using var supervisor = new WorkerSupervisor(new FakeFactory(worker), new SequenceProbe(true));
        await supervisor.StartAsync(Spec());

        await supervisor.StopAsync();

        Assert.IsTrue(worker.GracefulStopRequested);
        Assert.IsFalse(worker.KillRequested);
        Assert.IsTrue(worker.Disposed);
        Assert.AreEqual(WorkerState.Stopped, supervisor.State);
        Assert.IsFalse(supervisor.HasOwnedProcess);
    }

    [TestMethod]
    public async Task StopKillsOwnedTreeWhenGracefulStopTimesOut()
    {
        var worker = new FakeWorker();
        await using var supervisor = new WorkerSupervisor(new FakeFactory(worker), new SequenceProbe(true));
        await supervisor.StartAsync(Spec());

        await supervisor.StopAsync();

        Assert.IsTrue(worker.KillRequested);
        Assert.IsTrue(worker.Disposed);
        Assert.AreEqual(WorkerState.Stopped, supervisor.State);
    }

    [TestMethod]
    public async Task CancellingStartupStopsWorkerAndPropagatesCancellation()
    {
        var worker = new FakeWorker();
        await using var supervisor = new WorkerSupervisor(new FakeFactory(worker), new SequenceProbe(false));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(15));

        await Assert.ThrowsAsync<OperationCanceledException>(() => supervisor.StartAsync(Spec(TimeSpan.FromSeconds(2)), cancellation.Token));

        Assert.IsTrue(worker.GracefulStopRequested);
        Assert.IsTrue(worker.Disposed);
        Assert.AreEqual(WorkerState.Stopped, supervisor.State);
    }

    [TestMethod]
    public async Task StopDuringStartupCancelsReadinessWaitAndOwnsCleanup()
    {
        var worker = new FakeWorker();
        await using var supervisor = new WorkerSupervisor(new FakeFactory(worker), new SequenceProbe(false));
        var start = supervisor.StartAsync(Spec(TimeSpan.FromSeconds(5)));
        await WaitUntilAsync(() => supervisor.State == WorkerState.Starting, TimeSpan.FromSeconds(1));

        await supervisor.StopAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => start);

        Assert.IsTrue(worker.GracefulStopRequested);
        Assert.IsTrue(worker.Disposed);
        Assert.IsFalse(supervisor.HasOwnedProcess);
        Assert.AreEqual(WorkerState.Stopped, supervisor.State);
    }

    [TestMethod]
    public async Task ApplicationExitPreventsAWorkerStartingAfterTheWindowCloses()
    {
        var factory = new FakeFactory(new FakeWorker());
        await using var supervisor = new WorkerSupervisor(factory, new SequenceProbe(true));

        await supervisor.StopForApplicationExitAsync();
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => supervisor.StartAsync(Spec()));

        Assert.AreEqual(0, factory.StartCalls);
        Assert.IsFalse(supervisor.HasActiveLifecycle);
    }

    [TestMethod]
    public async Task RejectsNonLoopbackReadinessUrlBeforeStartingProcess()
    {
        var factory = new FakeFactory(new FakeWorker());
        await using var supervisor = new WorkerSupervisor(factory, new SequenceProbe(true));
        var spec = Spec() with { ReadinessUri = new Uri("http://example.com/status") };

        await Assert.ThrowsExactlyAsync<ArgumentException>(() => supervisor.StartAsync(spec));

        Assert.AreEqual(0, factory.StartCalls);
    }

    [TestMethod]
    public async Task WindowsJobStopsDescendantWhenOwnedWorkerExitsOnWindowClose()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("The process job integration test requires Windows.");
        var powerShell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(powerShell)) Assert.Inconclusive("Windows PowerShell is not installed.");

        var root = Path.Combine(Path.GetTempPath(), $"SpotifySeek-worker-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var childPidFile = Path.Combine(root, "child.pid");
        var readyFile = Path.Combine(root, "ready.txt");
        var fixture = Path.Combine(AppContext.BaseDirectory, "fixtures", "fake-worker.ps1");
        Assert.IsTrue(File.Exists(fixture), "The fake worker script must be copied beside the test output.");

        var spec = new WorkerProcessSpec
        {
            Executable = powerShell,
            WorkingDirectory = root,
            Arguments = ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", fixture, childPidFile, readyFile],
            ReadinessUri = new Uri("http://127.0.0.1:8888/status"),
            StartupTimeout = TimeSpan.FromSeconds(8),
            ReadinessInterval = TimeSpan.FromMilliseconds(25),
            GracefulShutdownTimeout = TimeSpan.FromSeconds(3),
            ForcedShutdownTimeout = TimeSpan.FromSeconds(3),
        };
        await using var supervisor = new WorkerSupervisor(new ManagedWorkerProcessFactory(), new FileReadinessProbe(readyFile));
        try
        {
            await supervisor.StartAsync(spec);
            var childPid = int.Parse(await File.ReadAllTextAsync(childPidFile));
            Assert.IsTrue(ProcessExists(childPid), "The fake descendant should be running before shutdown.");

            await supervisor.StopAsync();

            await WaitUntilAsync(() => !ProcessExists(childPid), TimeSpan.FromSeconds(3));
            Assert.IsFalse(ProcessExists(childPid), "Closing SpotifySeek must not leave an owned child process behind.");
            Assert.AreEqual(WorkerState.Stopped, supervisor.State);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task WindowsJobForceStopRemovesWorkerAndDescendantWhenWorkerIgnoresClose()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("The process job integration test requires Windows.");
        var powerShell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(powerShell)) Assert.Inconclusive("Windows PowerShell is not installed.");

        var root = Path.Combine(Path.GetTempPath(), $"SpotifySeek-worker-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var childPidFile = Path.Combine(root, "child.pid");
        var readyFile = Path.Combine(root, "ready.txt");
        var fixture = Path.Combine(AppContext.BaseDirectory, "fixtures", "fake-worker.ps1");
        var spec = new WorkerProcessSpec
        {
            Executable = powerShell,
            WorkingDirectory = root,
            Arguments = ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", fixture, childPidFile, readyFile, "-IgnoreStop"],
            ReadinessUri = new Uri("http://127.0.0.1:8888/status"),
            StartupTimeout = TimeSpan.FromSeconds(8),
            ReadinessInterval = TimeSpan.FromMilliseconds(25),
            GracefulShutdownTimeout = TimeSpan.FromMilliseconds(150),
            ForcedShutdownTimeout = TimeSpan.FromSeconds(3),
        };
        await using var supervisor = new WorkerSupervisor(new ManagedWorkerProcessFactory(), new FileReadinessProbe(readyFile));
        try
        {
            await supervisor.StartAsync(spec);
            var workerPid = supervisor.OwnedProcessId!.Value;
            var childPid = int.Parse(await File.ReadAllTextAsync(childPidFile));
            await supervisor.StopAsync();
            await WaitUntilAsync(() => !ProcessExists(workerPid) && !ProcessExists(childPid), TimeSpan.FromSeconds(3));
            Assert.IsFalse(ProcessExists(workerPid), "The timed-out worker must be terminated.");
            Assert.IsFalse(ProcessExists(childPid), "The timed-out worker's descendants must be terminated with it.");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task RealWorkerDrainsLargeStandardOutputAndErrorWithoutBlockingReadiness()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("The process stream integration test requires Windows.");
        var powerShell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(powerShell)) Assert.Inconclusive("Windows PowerShell is not installed.");

        var root = Path.Combine(Path.GetTempPath(), $"SpotifySeek-worker-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var childPidFile = Path.Combine(root, "child.pid");
        var readyFile = Path.Combine(root, "ready.txt");
        var fixture = Path.Combine(AppContext.BaseDirectory, "fixtures", "fake-worker.ps1");
        var spec = new WorkerProcessSpec
        {
            Executable = powerShell,
            WorkingDirectory = root,
            Arguments = ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", fixture, childPidFile, readyFile, "-EmitMany"],
            ReadinessUri = new Uri("http://127.0.0.1:8888/status"),
            StartupTimeout = TimeSpan.FromSeconds(8),
            ReadinessInterval = TimeSpan.FromMilliseconds(25),
            GracefulShutdownTimeout = TimeSpan.FromSeconds(3),
            ForcedShutdownTimeout = TimeSpan.FromSeconds(3),
        };
        await using var supervisor = new WorkerSupervisor(new ManagedWorkerProcessFactory(), new FileReadinessProbe(readyFile));
        var stdout = 0;
        var stderr = 0;
        supervisor.LogReceived += (_, entry) =>
        {
            if (entry.Message.StartsWith("stdout-", StringComparison.Ordinal)) Interlocked.Increment(ref stdout);
            if (entry.Message.StartsWith("stderr-", StringComparison.Ordinal)) Interlocked.Increment(ref stderr);
        };
        try
        {
            await supervisor.StartAsync(spec);
            await WaitUntilAsync(() => Volatile.Read(ref stdout) == 2000 && Volatile.Read(ref stderr) == 2000, TimeSpan.FromSeconds(5));
            Assert.AreEqual(2000, Volatile.Read(ref stdout));
            Assert.AreEqual(2000, Volatile.Read(ref stderr));
            await supervisor.StopAsync();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    private static bool ProcessExists(int id)
    {
        try { using var process = Process.GetProcessById(id); return !process.HasExited; }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!predicate() && DateTime.UtcNow < deadline) await Task.Delay(25);
    }

    private sealed class FakeFactory(FakeWorker worker) : IWorkerProcessFactory
    {
        public int StartCalls { get; private set; }
        public IWorkerProcess Start(WorkerProcessSpec spec) { StartCalls++; return worker; }
    }

    private sealed class SequenceProbe(params bool[] results) : IWorkerReadinessProbe
    {
        public int Calls { get; private set; }
        public Task<bool> IsReadyAsync(Uri readinessUri, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var index = Math.Min(Calls++, results.Length - 1);
            return Task.FromResult(results[index]);
        }
    }

    private sealed class FileReadinessProbe(string path) : IWorkerReadinessProbe
    {
        public Task<bool> IsReadyAsync(Uri readinessUri, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(File.Exists(path));
        }
    }

    private sealed class ExitWorkerProbe(FakeWorker worker) : IWorkerReadinessProbe
    {
        public Task<bool> IsReadyAsync(Uri readinessUri, CancellationToken cancellationToken)
        {
            worker.Exit(3);
            return Task.FromResult(false);
        }
    }

    private sealed class ThrowingProbe(string message) : IWorkerReadinessProbe
    {
        public Task<bool> IsReadyAsync(Uri readinessUri, CancellationToken cancellationToken) => throw new InvalidOperationException(message);
    }

    private sealed class FakeWorker(bool exitWhenAskedToStop = false) : IWorkerProcess
    {
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public event EventHandler<string>? StandardOutputLine;
        public event EventHandler<string>? StandardErrorLine;
        public event EventHandler<int>? Exited;
        public bool HasExited { get; private set; }
        public int Id => 42;
        public bool GracefulStopRequested { get; private set; }
        public bool KillRequested { get; private set; }
        public bool Disposed { get; private set; }
        public Task WaitForExitAsync(CancellationToken cancellationToken = default) => _exited.Task.WaitAsync(cancellationToken);
        public ValueTask RequestGracefulStopAsync(CancellationToken cancellationToken = default)
        {
            GracefulStopRequested = true;
            if (exitWhenAskedToStop) Exit(0);
            return ValueTask.CompletedTask;
        }
        public void KillOwnedProcesses() { KillRequested = true; Exit(-9); }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
        public void WriteOutput(string line) => StandardOutputLine?.Invoke(this, line);
        public void WriteError(string line) => StandardErrorLine?.Invoke(this, line);
        public void Exit(int code)
        {
            if (HasExited) return;
            HasExited = true;
            Exited?.Invoke(this, code);
            _exited.TrySetResult();
        }
    }
}
