namespace SpotifySeek.Native.Core;

public sealed record NodeBackendRuntime(string NodeExecutable, string WorkerDirectory);

/// <summary>Finds the packaged Node runtime first, then a developer-installed runtime on PATH.</summary>
public static class NodeBackendRuntimeResolver
{
    private static readonly string[] RequiredPackages = ["express", "slsk-client"];

    public static NodeBackendRuntime Resolve(
        string applicationDirectory,
        string? pathEnvironment = null,
        bool allowPathFallback = false)
    {
        if (string.IsNullOrWhiteSpace(applicationDirectory) || !Path.IsPathFullyQualified(applicationDirectory))
            throw new ArgumentException("The application directory must be an absolute path.", nameof(applicationDirectory));

        var appDirectory = Path.GetFullPath(applicationDirectory);
        var workerDirectory = Path.Combine(appDirectory, "worker", "runtime");
        if (!File.Exists(Path.Combine(workerDirectory, "index.js")))
            throw new FileNotFoundException("SpotifySeek's worker files are missing. Repair or reinstall SpotifySeek.");
        if (!File.Exists(Path.Combine(workerDirectory, "package-lock.json")))
            throw new FileNotFoundException("SpotifySeek's locked worker dependencies are missing. Repair or reinstall SpotifySeek.");

        foreach (var package in RequiredPackages)
        {
            var packageFile = Path.Combine(workerDirectory, "node_modules", package, "package.json");
            if (!File.Exists(packageFile))
                throw new FileNotFoundException("SpotifySeek's worker dependencies are incomplete. Repair or reinstall SpotifySeek.");
        }

        var privateNode = Path.Combine(appDirectory, "runtime", "node", "node.exe");
        if (File.Exists(privateNode))
            return new NodeBackendRuntime(Path.GetFullPath(privateNode), workerDirectory);

        if (allowPathFallback)
        {
            var searchPath = pathEnvironment ?? Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (var directory in searchPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    var candidate = Path.Combine(directory.Trim('"'), "node.exe");
                    if (File.Exists(candidate))
                        return new NodeBackendRuntime(Path.GetFullPath(candidate), workerDirectory);
                }
                catch (ArgumentException) { }
                catch (NotSupportedException) { }
            }
        }

        throw new FileNotFoundException("SpotifySeek could not find its private Node runtime or Node.js on PATH. Repair the installation to restore the runtime.");
    }
}
