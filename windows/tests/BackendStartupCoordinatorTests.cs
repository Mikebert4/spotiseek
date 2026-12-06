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
            await coordinator.StartAsync(Path.Combine(root, "node.exe"), root, settings);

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
            coordinator.StartAsync(Path.Combine(Path.GetTempPath(), "node.exe"), Path.GetTempPath(), Path.Combine(Path.GetTempPath(), "settings.xml")));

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

    private sealed class FakeWorker : IWorkerProcess
    {
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public event EventHandler<string>? StandardOutputLine { add { } remove { } }
        public event EventHandler<string>? StandardErrorLine { add { } remove { } }
        public event EventHandler<int>? Exited;
        public bool HasExited { get; private set; }
        public int Id => 91;
        public Task WaitForExitAsync(CancellationToken cancellationToken = default) => _exited.Task.WaitAsync(cancellationToken);
        public ValueTask RequestGracefulStopAsync(CancellationToken cancellationToken = default) { Exit(0); return ValueTask.CompletedTask; }
        public void KillOwnedProcesses() => Exit(-1);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        private void Exit(int code) { if (HasExited) return; HasExited = true; Exited?.Invoke(this, code); _exited.TrySetResult(); }
    }
}
