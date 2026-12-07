#if DEBUG
using SpotifySeek.Native.Core;

namespace SpotifySeek_Native;

public sealed partial class MainWindow
{
    private static bool ConnectionSetupSmokeActive =>
        Environment.GetCommandLineArgs().Contains("--smoke-test-connection-setup", StringComparer.Ordinal);

    private string GetSyntheticWorkerDirectory()
    {
        const string prefix = "--fixture-worker=";
        var runtime = Environment.GetCommandLineArgs().Single(arg => arg.StartsWith(prefix, StringComparison.Ordinal))[prefix.Length..];
        if (!Path.IsPathFullyQualified(runtime) || !File.Exists(Path.Combine(runtime, "test", "fixtures", "private-pipe-worker.cjs")) ||
            !File.Exists(Path.Combine(_dataPaths.Root, "fixture-data.txt")))
            throw new InvalidOperationException("The worker smoke test requires an explicit runtime checkout and synthetic data folder.");
        return runtime;
    }

    private Task StartConnectionSetupFixtureAsync(string node, string runtime, IReadOnlyDictionary<string, string> credentials,
        SpotifyWorkerPipeSession pipe, CancellationToken cancellationToken)
    {
        var environment = GetSyntheticWorkerEnvironment();
        var values = credentials.ToDictionary(pair => pair.Key, pair => (string?)pair.Value, StringComparer.Ordinal);
        var spec = NodeBackendLaunchSpecFactory.Create(node, runtime, values, environment, pipe, _dataPaths.Root, nativeSearchDecisions: true) with
        {
            Arguments = new[] { "test/fixtures/private-pipe-worker.cjs", "--connection-setup" }
        };
        return _workerSupervisor.StartAsync(spec, cancellationToken);
    }

    private Dictionary<string, string?> GetSyntheticWorkerEnvironment() => new()
    {
        ["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot"),
        ["TEMP"] = Path.GetTempPath(),
        ["TMP"] = Path.GetTempPath(),
        ["USERPROFILE"] = _dataPaths.Root,
        ["HOME"] = _dataPaths.Root
    };

    private async Task RunSupervisedWorkerSmokeAsync()
    {
        await Task.Yield();
        var page = (MainPage)RootFrame.Content;
        var cancellationToken = _windowLifetime.Token;
        try
        {
            var runtime = GetSyntheticWorkerDirectory();
            _workerDataLease = _dataPaths.AcquireWorkerLease();
            var resolved = NodeBackendRuntimeResolver.Resolve(AppContext.BaseDirectory, allowPathFallback: true);
            var app = (App)Microsoft.UI.Xaml.Application.Current;
            var pipe = app.BeginWorkerPipeSession();
            _downloadClient = new SpotifyWorkerApiClient(app.WorkerHttpClient);
            var dummyCredentials = new Dictionary<string, string?>
            {
                ["SLSK_USER"] = "fixture user",
                ["SLSK_PW"] = "fixture password"
            };
            var environment = GetSyntheticWorkerEnvironment();
            var longBatch = Environment.GetCommandLineArgs().Contains("--fixture-long-batch", StringComparer.Ordinal);
            var workerArguments = new List<string> { "test/fixtures/private-pipe-worker.cjs", "--hold-transfer" };
            if (longBatch && app.UseNativeMatchDecisions)
                workerArguments.Add("--long-batch");
            var spec = NodeBackendLaunchSpecFactory.Create(resolved.NodeExecutable, runtime,
                dummyCredentials, environment, pipe, _dataPaths.Root, app.UseNativeMatchDecisions) with
                { Arguments = workerArguments };
            await _workerSupervisor.StartAsync(spec, cancellationToken);
            if (app.UseNativeMatchDecisions) await StartNativeDecisionPumpAsync(app.WorkerHttpClient, cancellationToken);
            var tracks = longBatch
                ? Enumerable.Range(1, 256).Select(index =>
                    new SpotifyPlaylistTrack("spotify:track:fixture" + index, "Fixture " + index, "Song", "", 180000)).ToArray()
                : app.UseNativeMatchDecisions ? new[]
            {
                new SpotifyPlaylistTrack("spotify:track:fixture-alias", "LUCØ", "Superstar", "", 210000),
                new SpotifyPlaylistTrack("spotify:track:fixture-held", "Queued fixture", "Cancel me", "", 120000)
            }
                : new[]
            {
                new SpotifyPlaylistTrack("spotify:track:complete", "Complete", "Song", "", 180000),
                new SpotifyPlaylistTrack("spotify:track:hold", "Hold", "Song", "", 180000)
            };
            var playlist = new SpotifyPlaylist("fixture", "Fixture playlist", "", false, tracks.Length);
            page.SetPlaylistTracksLoaded(playlist, tracks);
            _selectedPlaylist = playlist;
            _selectedTracks = tracks;
            var parallel = longBatch ? app.UseNativeMatchDecisions ? 20 : 10 : 1;
            _downloadTask = StartAndMonitorDownloadAsync(playlist, tracks, new(".mp3", "copy", parallel), previewSettingsRevision: null, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            page.SetWorkerFailure(exception.Message);
        }
        finally { _startupTask = null; }
    }
}
#endif
