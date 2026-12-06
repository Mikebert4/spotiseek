using Microsoft.UI.Xaml;
using SpotifySeek.Native.Core;

namespace SpotifySeek_Native;

public sealed partial class App : Application
{
    private MainWindow? _window;
    public WorkerSupervisor WorkerSupervisor { get; }

    public App()
    {
        InitializeComponent();
        WorkerSupervisor = new WorkerSupervisor(new ManagedWorkerProcessFactory(), new HttpWorkerReadinessProbe());
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow();
        _window.Activate();
    }
}
