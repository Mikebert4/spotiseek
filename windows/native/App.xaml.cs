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

    public App()
    {
        InitializeComponent();
        WorkerSupervisor = new WorkerSupervisor(new ManagedWorkerProcessFactory(), new HttpWorkerReadinessProbe());
        CredentialReader = new PowerShellCredentialReader();
        BackendStartupCoordinator = new BackendStartupCoordinator(WorkerSupervisor, CredentialReader);
        DataPaths = SpotifySeekDataPaths.FromArguments(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetCommandLineArgs().Skip(1).ToArray());
        SmokeTestWithoutBackend = Environment.GetCommandLineArgs().Skip(1)
            .Any(argument => argument is "--smoke-test-no-backend" or "--smoke-test-reviews");
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow();
        _window.Activate();
    }
}
