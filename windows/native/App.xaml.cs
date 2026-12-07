using Microsoft.UI.Xaml;
using SpotifySeek.Native.Core;

namespace SpotifySeek_Native;

public sealed partial class App : Application
{
    private MainWindow? _window;
    public WorkerSupervisor WorkerSupervisor { get; }
    public BackendStartupCoordinator BackendStartupCoordinator { get; }
    public SpotifySeekDataPaths DataPaths { get; }
    public ICredentialReader CredentialReader { get; }
    public bool SmokeTestWithoutBackend { get; }
    public bool UseNativeMatchDecisions { get; }
    public HttpClient WorkerHttpClient { get; private set; }

    public App()
    {
        InitializeComponent();
        var pipeSession = new SpotifyWorkerPipeSession();
        WorkerHttpClient = pipeSession.CreateClient();
        WorkerSupervisor = new WorkerSupervisor(new ManagedWorkerProcessFactory(), new HttpWorkerReadinessProbe(clientProvider: () => WorkerHttpClient));
        CredentialReader = new PowerShellCredentialReader();
        BackendStartupCoordinator = new BackendStartupCoordinator(WorkerSupervisor, CredentialReader);
        var arguments = Environment.GetCommandLineArgs().Skip(1).ToArray();
        DataPaths = SpotifySeekDataPaths.FromArguments(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), arguments);
        SmokeTestWithoutBackend = arguments.Any(argument =>
            argument is "--smoke-test-no-backend" or "--smoke-test-reviews" or "--smoke-test-supervised-worker" or "--smoke-test-playlists" or "--smoke-test-spotify-sign-in" or "--smoke-test-connection-setup" or "--smoke-test-in-process");
        UseNativeMatchDecisions = !arguments.Contains("--legacy-match-decisions", StringComparer.Ordinal);
    }

    public SpotifyWorkerPipeSession BeginWorkerPipeSession()
    {
        var session = new SpotifyWorkerPipeSession();
        var previous = WorkerHttpClient;
        WorkerHttpClient = session.CreateClient();
        previous.Dispose();
        return session;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow();
        _window.Activate();
    }
}
