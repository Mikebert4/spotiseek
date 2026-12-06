namespace SpotifySeek.Native.Core;

public sealed record WorkerProcessSpec
{
    public required string Executable { get; init; }
    public required string WorkingDirectory { get; init; }
    public required IReadOnlyList<string> Arguments { get; init; }
    public required Uri ReadinessUri { get; init; }
    public IReadOnlyDictionary<string, string?> Environment { get; init; } = new Dictionary<string, string?>();
    public IReadOnlyCollection<string> SensitiveValues { get; init; } = [];
    public bool InheritEnvironment { get; init; } = true;
    public TimeSpan StartupTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan ReadinessInterval { get; init; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan GracefulShutdownTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan ForcedShutdownTimeout { get; init; } = TimeSpan.FromSeconds(5);

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Executable)) throw new ArgumentException("A worker executable is required.", nameof(Executable));
        if (string.IsNullOrWhiteSpace(WorkingDirectory) || !Path.IsPathFullyQualified(WorkingDirectory)) throw new ArgumentException("The worker directory must be an absolute path.", nameof(WorkingDirectory));
        if (Arguments is null || Arguments.Any(argument => argument is null)) throw new ArgumentException("Worker arguments cannot be null.", nameof(Arguments));
        if (Environment is null || SensitiveValues is null) throw new ArgumentException("Worker environment settings cannot be null.");
        if (ReadinessUri is null || ReadinessUri.Scheme != Uri.UriSchemeHttp || !ReadinessUri.IsLoopback) throw new ArgumentException("Worker readiness must use a loopback HTTP URL.", nameof(ReadinessUri));
        if (StartupTimeout <= TimeSpan.Zero || ReadinessInterval <= TimeSpan.Zero || GracefulShutdownTimeout < TimeSpan.Zero || ForcedShutdownTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(StartupTimeout), "Worker timeouts must be positive (graceful shutdown may be zero).");
    }
}
