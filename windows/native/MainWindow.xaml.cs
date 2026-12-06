using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Windowing;
using SpotifySeek.Native.Core;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace SpotifySeek_Native;

/// <summary>
/// The application window. This hosts a Frame that displays pages. Add your
/// UI and logic to MainPage.xaml / MainPage.xaml.cs instead of here so you
/// can use Page features such as navigation events and the Loaded lifecycle.
/// </summary>
public sealed partial class MainWindow : Window
{
    private readonly WorkerSupervisor _workerSupervisor;
    private bool _allowClose;
    private Task? _shutdownTask;

    public MainWindow()
    {
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        var logoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "SpotifySeekLogo.png");
        AppTitleBar.IconSource = new ImageIconSource { ImageSource = new BitmapImage(new Uri(logoPath)) };

        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));

        _workerSupervisor = ((App)Application.Current).WorkerSupervisor;
        AppWindow.Closing += OnWindowClosing;

        // Navigate the root frame to the main page on startup.
        RootFrame.Navigate(typeof(MainPage));
    }

    private void OnWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose) return;
        args.Cancel = true;
        _shutdownTask ??= StopWorkerAndCloseAsync();
    }

    private async Task StopWorkerAndCloseAsync()
    {
        try
        {
            await _workerSupervisor.StopForApplicationExitAsync();
            _allowClose = true;
            Close();
        }
        catch (Exception exception)
        {
            _shutdownTask = null;
            if (RootFrame.Content is MainPage page) page.ShowShutdownFailure(exception.Message);
        }
    }
}
