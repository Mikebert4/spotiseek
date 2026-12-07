#if DEBUG
using System.Net;
using SpotifySeek.Native.Core;

namespace SpotifySeek_Native;

public sealed partial class MainWindow
{
    private readonly bool _inProcessSmoke;

    private async Task StartInProcessSmokeAsync(CancellationToken cancellationToken)
    {
        var root = _dataPaths.Root;
        var parts = Path.GetRelativePath(Path.GetTempPath(), root).Split(Path.DirectorySeparatorChar);
        const string prefix = "SpotifySeek-native-smoke-";
        if (parts is not [var folder, "data"] || !folder.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParseExact(folder[prefix.Length..], "N", out _))
            throw new InvalidOperationException("The in-process smoke test requires an isolated temporary data directory.");

        var marker = Path.Combine(root, "native-engine-fixture.txt");
        if (!Directory.Exists(root) || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0 ||
            (File.GetAttributes(Path.GetDirectoryName(root)!) & FileAttributes.ReparsePoint) != 0 ||
            !File.Exists(marker) || (File.GetAttributes(marker) & FileAttributes.ReparsePoint) != 0 ||
            (await File.ReadAllTextAsync(marker, cancellationToken)).Trim() != "synthetic only" ||
            Directory.EnumerateFileSystemEntries(root).Any(path => !string.Equals(path, marker, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("The in-process smoke test requires a clean, marked fixture directory.");

        const string portPrefix = "--fixture-soulseek-port=";
        var portArgument = Environment.GetCommandLineArgs().SingleOrDefault(arg => arg.StartsWith(portPrefix, StringComparison.Ordinal));
        if (portArgument is null || !int.TryParse(portArgument[portPrefix.Length..], out var port) || port is < 1 or > 65535)
            throw new InvalidOperationException("The in-process smoke test requires a scripted loopback server.");

        var parent = Path.Combine(root, "synthetic-music");
        _nativeEngine = await SpotifyNativeEngine.OpenLoopbackAsync(_dataPaths, new IPEndPoint(IPAddress.Loopback, port),
            new(FixtureClientId, "fixture", "fixture-password"), 177, 1, parent, parent, cancellationToken);
        _downloadClient = new SpotifyNativeDownloadClient(_nativeEngine);
        _spotifyClientId = FixtureClientId;
        if (_isClosing || RootFrame.Content is not MainPage page) return;
        page.SetWorkerState(WorkerState.Ready, null, inProcess: true);
        page.SetSpotifyConnectEnabled(true);
        StartOverviewRefreshTimer();
        await EnsureNativeWorkspaceLoadedAsync(cancellationToken);
    }
}
#endif
