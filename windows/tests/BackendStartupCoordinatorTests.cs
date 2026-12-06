using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests;

[TestClass]
public sealed class BackendStartupCoordinatorTests
{
    [TestMethod]
    public async Task LoadsSavedSettingsBuildsLeastPrivilegeSpecAndWaitsForWorkerReadiness()
    {
        var root = Path.Combine(Path.GetTempPath(), $"SpotifySeek-backend-start-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "index.js"), "// synthetic fixture");
        var worker = new FakeWorker();
        var factory = new FakeFactory(worker);
        await using var supervisor = new WorkerSupervisor(factory, new ReadyProbe());
        var credentialReader = new FakeCredentialReader();
        var coordinator = new BackendStartupCoordinator(supervisor, credentialReader,
            name => name == "SystemRoot" ? "C:\\Windows" : name == "PATH" ? "C:\\Windows\\System32" : name == "UNRELATED_SECRET" ? "must-not-pass" : null);
        var settings = Path.Combine(root, "settings.xml");
        try
        {
            await coordinator.StartAsync(Path.Combine(root, "node.exe"), root, settings, new SpotifyWorkerPipeSession());

            Assert.AreEqual(settings, credentialReader.LastPath);
            Assert.AreEqual(1, factory.StartCalls);
            Assert.IsTrue(supervisor.HasOwnedProcess);
            Assert.AreEqual("dummy-client-secret", factory.LastSpec!.Environment["SPOTIFY_CLIENT_SECRET"]);
            Assert.IsFalse(factory.LastSpec.Environment.ContainsKey("UNRELATED_SECRET"));
            Assert.IsFalse(factory.LastSpec.Arguments.Contains("dummy-client-secret"));
            await supervisor.StopAsync();
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public async Task DoesNotLaunchWorkerWhenSavedSettingsCannotBeRead()
    {
        var worker = new FakeWorker();
        var factory = new FakeFactory(worker);
        await using var supervisor = new WorkerSupervisor(factory, new ReadyProbe());
        var coordinator = new BackendStartupCoordinator(supervisor, new FailingCredentialReader());

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            coordinator.StartAsync(Path.Combine(Path.GetTempPath(), "node.exe"), Path.GetTempPath(), Path.Combine(Path.GetTempPath(), "settings.xml"), new SpotifyWorkerPipeSession()));

        Assert.AreEqual(0, factory.StartCalls);
        Assert.IsFalse(supervisor.HasOwnedProcess);
    }

    [TestMethod]
    public async Task StartsFromAlreadyDecryptedCredentialsWithoutRunningReaderTwice()
    {
        var root = Path.Combine(Path.GetTempPath(), $"SpotifySeek-backend-credentials-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "index.js"), "// synthetic fixture");
        var factory = new FakeFactory(new FakeWorker());
        await using var supervisor = new WorkerSupervisor(factory, new ReadyProbe());
        var coordinator = new BackendStartupCoordinator(supervisor, new FailingCredentialReader());
        IReadOnlyDictionary<string, string> credentials = new Dictionary<string, string>
        {
            ["SPOTIFY_CLIENT_ID"] = "dummy-client-id", ["SPOTIFY_CLIENT_SECRET"] = "dummy-client-secret",
            ["SLSK_USER"] = "dummy-user", ["SLSK_PW"] = "dummy-password",
        };
        try
        {
            await coordinator.StartWithCredentialsAsync(Path.Combine(root, "node.exe"), root, credentials, new SpotifyWorkerPipeSession(), root);
            Assert.AreEqual(1, factory.StartCalls);
            Assert.AreEqual("dummy-client-secret", factory.LastSpec!.Environment["SPOTIFY_CLIENT_SECRET"]);
            await supervisor.StopAsync();
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public async Task RetryAfterUnexpectedWorkerExitDisposesOldProcessAndStartsFreshWorker()
    {
        var root = Path.Combine(Path.GetTempPath(), $"SpotifySeek-retry-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "index.js"), "// synthetic worker");
        var firstWorker = new FakeWorker();
        var secondWorker = new FakeWorker();
        var factory = new RestartableFakeFactory(firstWorker, secondWorker);
        await using var supervisor = new WorkerSupervisor(factory, new ReadyProbe());
        var coordinator = new BackendStartupCoordinator(supervisor, new FakeCredentialReader());
        try
        {
            var node = Path.Combine(root, "node.exe");
            var settings = Path.Combine(root, "settings.xml");
            await coordinator.StartAsync(node, root, settings, new SpotifyWorkerPipeSession());
            firstWorker.Exit(7);

            await coordinator.StartAsync(node, root, settings, new SpotifyWorkerPipeSession());

            Assert.IsTrue(firstWorker.Disposed);
            Assert.AreEqual(2, factory.StartCalls);
            Assert.AreEqual(WorkerState.Ready, supervisor.State);
            Assert.AreSame(secondWorker, factory.LastWorker);
            await supervisor.StopAsync();
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public async Task StartupCancellationDuringCredentialReadDoesNotLaunchWorker()
    {
        var factory = new FakeFactory(new FakeWorker());
        await using var supervisor = new WorkerSupervisor(factory, new ReadyProbe());
        var credentialReader = new BlockingCredentialReader();
        var coordinator = new BackendStartupCoordinator(supervisor, credentialReader);
        using var cancellation = new CancellationTokenSource();

        var startTask = coordinator.StartAsync("node.exe", Path.GetTempPath(), "settings.xml", new SpotifyWorkerPipeSession(), cancellation.Token);
        await credentialReader.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();

        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => startTask);
        Assert.AreEqual(0, factory.StartCalls);
        Assert.IsFalse(supervisor.HasOwnedProcess);
    }

    private sealed class FakeCredentialReader : ICredentialReader
    {
        public string? LastPath { get; private set; }
        public Task<IReadOnlyDictionary<string, string>> ReadAsync(string settingsPath, CancellationToken cancellationToken = default)
        {
            LastPath = settingsPath;
            IReadOnlyDictionary<string, string> values = new Dictionary<string, string>
            {
                ["SPOTIFY_CLIENT_ID"] = "dummy-client-id", ["SPOTIFY_CLIENT_SECRET"] = "dummy-client-secret",
                ["SLSK_USER"] = "dummy-user", ["SLSK_PW"] = "dummy-password",
            };
            return Task.FromResult(values);
        }
    }

    private sealed class FailingCredentialReader : ICredentialReader
    {
        public Task<IReadOnlyDictionary<string, string>> ReadAsync(string settingsPath, CancellationToken cancellationToken = default) =>
            Task.FromException<IReadOnlyDictionary<string, string>>(new InvalidOperationException("Synthetic credential-read failure."));
    }

    private sealed class BlockingCredentialReader : ICredentialReader
    {
        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IReadOnlyDictionary<string, string>> ReadAsync(string settingsPath, CancellationToken cancellationToken = default)
        {
            ReadStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Unreachable after cancellation.");
        }
    }

    private sealed class ReadyProbe : IWorkerReadinessProbe
    {
        public Task<bool> IsReadyAsync(Uri readinessUri, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class FakeFactory(FakeWorker worker) : IWorkerProcessFactory
    {
        public int StartCalls { get; private set; }
        public WorkerProcessSpec? LastSpec { get; private set; }
        public IWorkerProcess Start(WorkerProcessSpec spec) { StartCalls++; LastSpec = spec; return worker; }
    }

    private sealed class RestartableFakeFactory(params FakeWorker[] workers) : IWorkerProcessFactory
    {
        private int _nextWorker;
        public int StartCalls { get; private set; }
        public FakeWorker? LastWorker { get; private set; }

        public IWorkerProcess Start(WorkerProcessSpec spec)
        {
            if (_nextWorker >= workers.Length)
                throw new InvalidOperationException("No synthetic worker remains in this fixture.");
            StartCalls++;
            LastWorker = workers[_nextWorker++];
            return LastWorker;
        }
    }

    private sealed class FakeWorker : IWorkerProcess
    {
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public event EventHandler<string>? StandardOutputLine { add { } remove { } }
        public event EventHandler<string>? StandardErrorLine { add { } remove { } }
        public event EventHandler<int>? Exited;
        public bool HasExited { get; private set; }
        public bool Disposed { get; private set; }
        public int Id => 91;
        public Task WaitForExitAsync(CancellationToken cancellationToken = default) => _exited.Task.WaitAsync(cancellationToken);
        public ValueTask RequestGracefulStopAsync(CancellationToken cancellationToken = default) { Exit(0); return ValueTask.CompletedTask; }
        public void KillOwnedProcesses() => Exit(-1);
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
        public void Exit(int code) { if (HasExited) return; HasExited = true; Exited?.Invoke(this, code); _exited.TrySetResult(); }
    }
}
