using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace SpotifySeek_Native;

/// <summary>
/// The main content page displayed inside the application window.
/// Add your UI logic, event handlers, and data binding here.
/// </summary>
public sealed partial class MainPage : Page
{
    public MainPage()
    {
        InitializeComponent();
        var logoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "SpotifySeekLogo.png");
        SpotifySeekLogo.Source = new BitmapImage(new Uri(logoPath));
    }

    public void ShowShutdownFailure(string detail)
    {
        AppStatusInfoBar.Severity = InfoBarSeverity.Error;
        AppStatusInfoBar.Title = "SpotifySeek could not confirm the worker stopped";
        AppStatusInfoBar.Message = detail;
        AppStatusInfoBar.IsOpen = true;
    }
}
