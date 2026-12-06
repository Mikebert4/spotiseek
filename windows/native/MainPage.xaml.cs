using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using SpotifySeek.Native.Core;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace SpotifySeek_Native;

/// <summary>
/// The main content page displayed inside the application window.
/// Add your UI logic, event handlers, and data binding here.
/// </summary>
public sealed partial class MainPage : Page
{
    public event EventHandler? RetryRequested;
    public event EventHandler? SpotifyConnectRequested;
    public event Action<object?, SpotifyPlaylist>? PlaylistSelectionRequested;
    public event EventHandler? StartDownloadRequested;
    public event EventHandler? CancelDownloadRequested;
    public System.Collections.ObjectModel.ObservableCollection<SpotifyPlaylistTrack> Tracks { get; } = [];
    private readonly Dictionary<string, ComboBoxItem> _playlistItems = new(StringComparer.Ordinal);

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

    public void SetSmokeTestMode()
    {
        AppStatusInfoBar.Severity = InfoBarSeverity.Informational;
        AppStatusInfoBar.Title = "Native shell smoke test";
        AppStatusInfoBar.Message = "No credentials or backend services are loaded in this test mode.";
        AppStatusInfoBar.IsOpen = true;
        WorkerStateText.Text = "Download engine: smoke-test-only";
        RetryWorkerButton.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        ConnectSpotifyButton.IsEnabled = false;
    }

    public void SetSpotifyConnectEnabled(bool enabled)
    {
        ConnectSpotifyButton.IsEnabled = enabled;
        SpotifyAccountStatus.Text = enabled
            ? "Connect to load your latest playlists. Add http://127.0.0.1 (without a port) to your Spotify app’s Redirect URIs."
            : "Loading the saved Spotify app settings.";
    }

    public void SetSpotifyTokenRestored()
    {
        ConnectSpotifyButton.Content = "Refresh playlists";
        ConnectSpotifyButton.IsEnabled = true;
        SpotifyAccountStatus.Text = "Your Spotify sign-in is saved securely. Refresh to load the latest playlists.";
    }

    public void SetSpotifyConnecting()
    {
        ConnectSpotifyButton.IsEnabled = false;
        PlaylistPicker.IsEnabled = false;
        SpotifyAccountStatus.Text = "Waiting for Spotify approval in your browser…";
        PlaylistLoadStatus.Text = string.Empty;
    }

    public void SetSpotifyRefreshing()
    {
        ConnectSpotifyButton.IsEnabled = false;
        PlaylistPicker.IsEnabled = false;
        SpotifyAccountStatus.Text = "Refreshing your Spotify playlists…";
    }

    public void SetSpotifyReconnectRequired()
    {
        ConnectSpotifyButton.Content = "Reconnect to Spotify";
        ConnectSpotifyButton.IsEnabled = true;
        PlaylistPicker.IsEnabled = false;
        SpotifyAccountStatus.Text = "Your Spotify sign-in expired or no longer has the required access. Connect again to continue.";
    }

    public void SetSpotifyFailure(string detail)
    {
        ConnectSpotifyButton.IsEnabled = true;
        PlaylistPicker.IsEnabled = true;
        SpotifyAccountStatus.Text = detail;
    }

    public void SetSpotifyPlaylists(IReadOnlyList<SpotifyPlaylist> playlists)
    {
        _playlistItems.Clear();
        PlaylistPicker.Items.Clear();
        Tracks.Clear();
        PlaylistTracks.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        StartDownloadButton.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        CancelDownloadButton.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        DownloadDestinationText.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        var selections = new[]
        {
            new SpotifyPlaylist(SpotifyWebApiClient.LikedSongsId, "Liked Songs", string.Empty, false, 0, IsLikedSongs: true)
        }.Concat(playlists);
        foreach (var playlist in selections)
        {
            var item = new ComboBoxItem
            {
                Content = playlist.IsLikedSongs ? "Liked Songs  ·  saved tracks" : playlist.Name + "  ·  " + playlist.ItemCount + " items",
                Tag = playlist
            };
            _playlistItems.Add(playlist.Id, item);
            PlaylistPicker.Items.Add(item);
        }
        PlaylistPicker.SelectedItem = null;
        PlaylistPicker.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
        PlaylistPicker.IsEnabled = true;
        PlaylistLoadStatus.Text = playlists.Count == 0
            ? "No playlists were returned for this Spotify account."
            : "Choose a playlist to load its latest track list.";
        SpotifyAccountStatus.Text = "Spotify connected. " + playlists.Count + " playlists loaded.";
        ConnectSpotifyButton.Content = "Refresh playlists";
        ConnectSpotifyButton.IsEnabled = true;
    }

    public void SetPlaylistLoading(SpotifyPlaylist playlist)
    {
        PlaylistLoadStatus.Text = "Loading the latest tracks for “" + playlist.Name + "”…";
        Tracks.Clear();
        PlaylistTracks.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        StartDownloadButton.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        CancelDownloadButton.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        DownloadDestinationText.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
    }

    public void SetPlaylistTracksLoaded(SpotifyPlaylist playlist, IReadOnlyList<SpotifyPlaylistTrack> tracks)
    {
        if (_playlistItems.TryGetValue(playlist.Id, out var item))
            item.Content = "✓  " + playlist.Name + "  ·  " + tracks.Count + " tracks";
        Tracks.Clear();
        foreach (var track in tracks) Tracks.Add(track);
        PlaylistTracks.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
        StartDownloadButton.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        StartDownloadButton.IsEnabled = false;
        CancelDownloadButton.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        DownloadDestinationText.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        PlaylistLoadStatus.Text = tracks.Count + " tracks loaded from Spotify.";
    }

    public void SetWorkerPreview(SpotifyWorkerPreview preview)
    {
        for (var index = 0; index < Tracks.Count; index++)
        {
            var row = preview.Rows.FirstOrDefault(item => item.Id == index.ToString());
            if (row is null) continue;
            Tracks[index].Status = row.State;
            Tracks[index].Percent = row.Percent;
            Tracks[index].Message = row.Message;
        }
        DownloadDestinationText.Text = "Playlist folder: " + preview.Directory;
        DownloadDestinationText.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
        StartDownloadButton.Content = "Start download";
        StartDownloadButton.IsEnabled = Tracks.Count > 0;
        StartDownloadButton.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
        PlaylistLoadStatus.Text = Tracks.Count + " tracks checked against SpotifySeek's local history.";
    }

    public void SetDownloadStarted(SpotifyWorkerJobSnapshot job)
    {
        PlaylistPicker.IsEnabled = false;
        ConnectSpotifyButton.IsEnabled = false;
        StartDownloadButton.IsEnabled = false;
        StartDownloadButton.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        CancelDownloadButton.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
        ApplyJobSnapshot(job);
    }

    public void ApplyJobSnapshot(SpotifyWorkerJobSnapshot job)
    {
        for (var index = 0; index < Tracks.Count; index++)
        {
            var row = job.Tracks.FirstOrDefault(item => item.Id == index.ToString());
            if (row is null) continue;
            Tracks[index].Status = row.State;
            Tracks[index].Percent = row.Percent;
            Tracks[index].Message = row.Message;
        }
        PlaylistLoadStatus.Text = job.State is "running" or "cancelling"
            ? $"{job.Processed} of {job.Total} songs processed."
            : $"Batch {job.State}: {job.Processed} of {job.Total} songs processed.";
    }

    public void SetDownloadFinished(SpotifyWorkerJobSnapshot job)
    {
        PlaylistPicker.IsEnabled = true;
        ConnectSpotifyButton.IsEnabled = true;
        ApplyJobSnapshot(job);
        CancelDownloadButton.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        StartDownloadButton.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
        StartDownloadButton.IsEnabled = true;
        StartDownloadButton.Content = "Start again";
    }

    public void SetDownloadFailure(string detail)
    {
        PlaylistPicker.IsEnabled = true;
        ConnectSpotifyButton.IsEnabled = true;
        CancelDownloadButton.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        StartDownloadButton.Visibility = Tracks.Count > 0 ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        StartDownloadButton.IsEnabled = Tracks.Count > 0;
        PlaylistLoadStatus.Text = detail;
    }

    public void SetDownloadMonitoringFailure(string detail)
    {
        PlaylistLoadStatus.Text = detail;
        CancelDownloadButton.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
        StartDownloadButton.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
    }

    public void SetPreviewFailure(string detail)
    {
        StartDownloadButton.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        StartDownloadButton.IsEnabled = false;
        DownloadDestinationText.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        PlaylistLoadStatus.Text = "Could not check local files: " + detail;
    }

    public void SetDownloadLocation(string parentFolder) => DownloadDestinationText.Text = "Playlist folder: " + parentFolder;

    public void SetPlaylistUnavailable(SpotifyPlaylist playlist)
    {
        if (_playlistItems.TryGetValue(playlist.Id, out var item))
            item.Content = playlist.IsLikedSongs
                ? "⚠  Liked Songs  ·  permission needed"
                : "⚠  " + playlist.Name + "  ·  cannot load items";
        Tracks.Clear();
        PlaylistTracks.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        PlaylistLoadStatus.Text = playlist.IsLikedSongs
            ? "Spotify did not grant access to Liked Songs. Reconnect and approve the library-reading permission."
            : "Spotify does not allow this account to load that playlist’s items. The playlist must be owned by you or shared with you as a collaborator.";
    }

    public void SetWorkerStarting()
    {
        AppStatusInfoBar.Severity = InfoBarSeverity.Informational;
        AppStatusInfoBar.Title = "Starting SpotifySeek";
        AppStatusInfoBar.Message = "Starting the supervised download engine.";
        WorkerStateText.Text = "Download engine: starting";
        RetryWorkerButton.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
    }

    public void SetWorkerFailure(string detail)
    {
        AppStatusInfoBar.Severity = InfoBarSeverity.Error;
        AppStatusInfoBar.Title = "SpotifySeek could not start its download engine";
        AppStatusInfoBar.Message = detail;
        AppStatusInfoBar.IsOpen = true;
        WorkerStateText.Text = "Download engine: unavailable";
        RetryWorkerButton.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
    }

    public void SetWorkerState(WorkerState state, string? error)
    {
        switch (state)
        {
            case WorkerState.Starting:
                SetWorkerStarting();
                break;
            case WorkerState.Ready:
                AppStatusInfoBar.Severity = InfoBarSeverity.Success;
                AppStatusInfoBar.Title = "Download engine ready";
                AppStatusInfoBar.Message = "The engine is supervised by this window and stops when SpotifySeek closes.";
                AppStatusInfoBar.IsOpen = true;
                WorkerStateText.Text = "Download engine: ready";
                RetryWorkerButton.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
                break;
            case WorkerState.Failed:
            case WorkerState.Exited:
                SetWorkerFailure(error ?? "The worker stopped unexpectedly.");
                break;
            case WorkerState.Stopping:
                AppStatusInfoBar.Severity = InfoBarSeverity.Informational;
                AppStatusInfoBar.Title = "Stopping SpotifySeek";
                AppStatusInfoBar.Message = "Waiting for the download engine to stop cleanly.";
                WorkerStateText.Text = "Download engine: stopping";
                RetryWorkerButton.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
                break;
            case WorkerState.Stopped:
                WorkerStateText.Text = "Download engine: stopped";
                RetryWorkerButton.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
                break;
        }
    }

    private void OnRetryWorkerClick(object sender, Microsoft.UI.Xaml.RoutedEventArgs args) =>
        RetryRequested?.Invoke(this, EventArgs.Empty);

    private void OnConnectSpotifyClick(object sender, Microsoft.UI.Xaml.RoutedEventArgs args) =>
        SpotifyConnectRequested?.Invoke(this, EventArgs.Empty);

    private void OnPlaylistSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (PlaylistPicker.SelectedItem is ComboBoxItem { Tag: SpotifyPlaylist playlist })
            PlaylistSelectionRequested?.Invoke(this, playlist);
    }

    private void OnStartDownloadClick(object sender, Microsoft.UI.Xaml.RoutedEventArgs args) => StartDownloadRequested?.Invoke(this, EventArgs.Empty);
    private void OnCancelDownloadClick(object sender, Microsoft.UI.Xaml.RoutedEventArgs args) => CancelDownloadRequested?.Invoke(this, EventArgs.Empty);
}
