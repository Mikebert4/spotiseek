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
    public event EventHandler? ConnectionSettingsRequested;
    public event Action<object?, SpotifyPlaylist>? PlaylistSelectionRequested;
    public event EventHandler? StartDownloadRequested;
    public event EventHandler? CancelDownloadRequested;
    public event EventHandler? ChooseDownloadFolderRequested;
    public event Action<object?, SpotifyDownloadOptions>? DownloadOptionsChanged;
    public event Action<object?, SpotifyPlaylistTrack, bool>? SkipTrackRequested;
    public event Action<object?, SpotifyWorkerMatchReview>? ReviewRequested;
    public event Action<object?, SpotifyPlaylistTrack>? WrongVersionRequested;
    public System.Collections.ObjectModel.ObservableCollection<SpotifyPlaylistTrack> Tracks { get; } = [];
    public System.Collections.ObjectModel.ObservableCollection<SpotifyWorkerSkippedTrack> SkippedSongs { get; } = [];
    public System.Collections.ObjectModel.ObservableCollection<SpotifyWorkerMatchReview> MatchReviews { get; } = [];
    public System.Collections.ObjectModel.ObservableCollection<SpotifyWorkerActivity> Activity { get; } = [];
    private readonly Dictionary<string, ComboBoxItem> _playlistItems = new(StringComparer.Ordinal);
    private bool _suppressDownloadOptionsChanged;
    private bool _hasDownloadPreview;
    private string? _selectedWorkerPlaylistId;
    private SpotifyPlaylist? _playlistToRetry;
    private string? _activityGeneration;
    private SpotifySeekSearchBrokerStatus? _searchStatus;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _searchClock;
    private readonly SpotifySkippedSongsSnapshotGate _skippedSongsState = new();

    public MainPage()
    {
        InitializeComponent();
        Unloaded += (_, _) => ClearNetworkStatus();
        for (var count = 1; count <= 20; count++)
            ParallelDownloadsPicker.Items.Add(new ComboBoxItem { Content = count.ToString(), Tag = count });
        foreach (var (label, tag) in new[] { ("MP3", ".mp3"), ("FLAC", ".flac"), ("M4A", ".m4a"), ("AIFF", ".aiff") })
            FileTypePicker.Items.Add(new ComboBoxItem { Content = label, Tag = tag });
        foreach (var (label, tag) in new[] { ("Copy known local file", "copy"), ("Skip known local file", "skip"), ("Download again", "download") })
            ExistingActionPicker.Items.Add(new ComboBoxItem { Content = label, Tag = tag });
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
        PlaylistPicker.IsEnabled = false;
        SetDownloadSettingsEnabled(false);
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
        StartDownloadButton.IsEnabled = false;
        SpotifyAccountStatus.Text = "Waiting for Spotify approval in your browser…";
        PlaylistLoadStatus.Text = string.Empty;
    }

    public void SetSpotifyRefreshing()
    {
        ConnectSpotifyButton.IsEnabled = false;
        PlaylistPicker.IsEnabled = false;
        StartDownloadButton.IsEnabled = false;
        SpotifyAccountStatus.Text = "Refreshing your Spotify playlists…";
    }

    public void SetSpotifyReconnectRequired()
    {
        ClearPlaylistRetry();
        ConnectSpotifyButton.Content = "Reconnect to Spotify";
        ConnectSpotifyButton.IsEnabled = true;
        PlaylistPicker.IsEnabled = false;
        StartDownloadButton.IsEnabled = false;
        SpotifyAccountStatus.Text = "Your Spotify sign-in expired or no longer has the required access. Connect again to continue.";
    }

    public void SetSpotifyFailure(string detail, bool canRefresh = false)
    {
        if (canRefresh) ConnectSpotifyButton.Content = "Refresh playlists";
        ConnectSpotifyButton.IsEnabled = true;
        PlaylistPicker.IsEnabled = true;
        StartDownloadButton.IsEnabled = _hasDownloadPreview && Tracks.Count > 0;
        SpotifyAccountStatus.Text = detail;
    }

    public void SetPlaylistLoadFailure(SpotifyPlaylist playlist, string detail)
    {
        _playlistToRetry = playlist;
        PlaylistLoadStatus.Text = detail;
        RetryPlaylistButton.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
    }

    private void OnRetryPlaylistClick(object sender, Microsoft.UI.Xaml.RoutedEventArgs args)
    {
        if (_playlistToRetry is { } playlist) PlaylistSelectionRequested?.Invoke(this, playlist);
    }

    private void ClearPlaylistRetry()
    {
        _playlistToRetry = null;
        RetryPlaylistButton.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
    }

    public void SetLibraryApprovalRequired()
    {
        ConnectSpotifyButton.Content = "Reconnect to Spotify";
        ConnectSpotifyButton.IsEnabled = true;
    }

    public void SetSpotifyPlaylists(IReadOnlyList<SpotifyPlaylist> playlists)
    {
        ClearPlaylistRetry();
        _selectedWorkerPlaylistId = null;
        _playlistItems.Clear();
        PlaylistPicker.Items.Clear();
        Tracks.Clear();
        PlaylistTracks.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        _hasDownloadPreview = false;
        StartDownloadButton.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        CancelDownloadButton.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        DownloadDestinationText.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        var selections = new[]
        {
            new SpotifyPlaylist(SpotifyWebApiClient.LikedSongsId, "Liked Songs", string.Empty, false, 0, IsLikedSongs: true)
        }.Concat(playlists);
        foreach (var playlist in selections)
        {
            var label = playlist.IsLikedSongs ? "Liked Songs  ·  saved tracks"
                : playlist.ItemCount is int count ? $"{playlist.Name}  ·  {count} items"
                : $"⚠  {playlist.Name}  ·  items unavailable";
            var item = new ComboBoxItem
            {
                Content = label,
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
        ClearPlaylistRetry();
        _selectedWorkerPlaylistId = playlist.IsLikedSongs ? "__liked_songs__" : playlist.Id;
        PlaylistLoadStatus.Text = "Loading the latest tracks for “" + playlist.Name + "”…";
        Tracks.Clear();
        PlaylistTracks.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        _hasDownloadPreview = false;
        StartDownloadButton.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        CancelDownloadButton.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        DownloadDestinationText.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
    }

    public void SetPlaylistTracksLoaded(SpotifyPlaylist playlist, IReadOnlyList<SpotifyPlaylistTrack> tracks)
    {
        _selectedWorkerPlaylistId = playlist.IsLikedSongs ? "__liked_songs__" : playlist.Id;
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

    public void SetPreviewPending()
    {
        _hasDownloadPreview = false;
        StartDownloadButton.IsEnabled = false;
        DownloadDestinationText.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        PlaylistLoadStatus.Text = "Checking local files…";
    }

    public void SetWorkerPreview(SpotifyWorkerPreview preview)
    {
        _hasDownloadPreview = true;
        for (var index = 0; index < Tracks.Count; index++)
        {
            var row = preview.Rows.FirstOrDefault(item => item.Id == index.ToString());
            if (row is null) continue;
            Tracks[index].Status = Tracks[index].IsSkipped ? "skipped" : row.State;
            Tracks[index].Percent = row.Percent;
            Tracks[index].Message = Tracks[index].IsSkipped ? "Saved choice: this song will be skipped." : row.Message;
            Tracks[index].FileRevision = row.FileRevision;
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

    public void ApplyJobSnapshot(SpotifyWorkerJobSnapshot job, bool allowIndexFallback = true)
    {
        if (job.PlaylistId != _selectedWorkerPlaylistId) return;
        if (!allowIndexFallback)
        {
            var trackStates = SpotifyWorkerPlaylistSnapshotMapper.Map(new[] { job },
                _selectedWorkerPlaylistId, Tracks.Select(track => track.Uri));
            foreach (var track in Tracks)
                if (trackStates.TryGetValue(track.Uri, out var state)) ApplyTrackStatus(track, state);
            return;
        }

        for (var index = 0; index < Tracks.Count; index++)
        {
            var row = job.Tracks.FirstOrDefault(item => item.Id == index.ToString());
            if (row is not null) ApplyTrackStatus(Tracks[index], row);
        }
        SetJobSummary(job);
    }

    private static void ApplyTrackStatus(SpotifyPlaylistTrack track, SpotifyWorkerTrackStatus row)
    {
        track.Status = row.State;
        track.Percent = row.Percent;
        track.Message = row.Message;
        track.FileRevision = row.FileRevision;
    }

    public void SetWorkerOverview(SpotifyWorkerOverview overview)
    {
        var incomingReviews = overview.Reviews.OrderBy(review => review.CreatedAt, StringComparer.Ordinal).ToArray();
        var reviewIds = incomingReviews.Select(review => review.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var stale in MatchReviews.Where(review => !reviewIds.Contains(review.Id)).ToArray())
            MatchReviews.Remove(stale);
        foreach (var review in incomingReviews)
            if (!MatchReviews.Any(existing => existing.Id == review.Id)) MatchReviews.Add(review);
        NeedsCheckingHeader.Text = "Needs checking (" + MatchReviews.Count + ")";
        NeedsCheckingEmptyText.Visibility = MatchReviews.Count == 0 ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        NeedsCheckingList.Visibility = MatchReviews.Count > 0 ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

        var generation = overview.ActivityGeneration ?? overview.StartedAt;
        if (_activityGeneration != generation)
        {
            Activity.Clear();
            _activityGeneration = generation;
        }
        var incomingActivity = overview.Activity.OrderBy(entry => entry.Id).TakeLast(100).ToArray();
        var activityIds = incomingActivity.Select(entry => entry.Id).ToHashSet();
        foreach (var stale in Activity.Where(entry => !activityIds.Contains(entry.Id)).ToArray())
            Activity.Remove(stale);
        foreach (var entry in incomingActivity)
            if (!Activity.Any(existing => existing.Id == entry.Id)) Activity.Add(entry);
        SetNetworkStatus(overview);
        ActivityEmptyText.Text = "No recent activity.";
        ActivityEmptyText.Visibility = Activity.Count > 0 ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;
    }

    private void SetNetworkStatus(SpotifyWorkerOverview overview)
    {
        UploadStatusText.Visibility = overview.Uploads is null ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;
        if (overview.Uploads is { } uploads)
            UploadStatusText.Text = $"Uploads · {uploads.ActiveConnections} active · {uploads.AllowedConnections} allowed";

        _searchStatus = overview.Search;
        SearchStatusText.Visibility = _searchStatus is not null || overview.SearchStatusUnavailable
            ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        if (overview.SearchStatusUnavailable) SearchStatusText.Text = "Search status is temporarily unavailable.";
        UpdateSearchCountdown();
    }

    private void UpdateSearchCountdown()
    {
        if (_searchStatus is not { } search)
        {
            _searchClock?.Stop();
            return;
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var pause = Math.Max(search.Policy.PausedUntil ?? 0, search.ConnectionRetryAt ?? 0);
        var deadline = pause > now ? pause : search.Connected && search.Queued > 0 ? search.Policy.NextStartAt : 0;
        var seconds = Math.Max(0, (deadline - now + 999) / 1000);
        var counts = $"Searches · {search.Active} active · {search.Queued} waiting";
        SearchStatusText.Text = search.PolicyFaulted ? "The search policy is unavailable."
            : pause > now ? $"Searches paused for {seconds / 60}m {seconds % 60}s."
            : !search.Connected ? "Soulseek disconnected."
            : seconds > 0 ? $"{counts} · next in {seconds}s" : counts;

        if (search.PolicyFaulted || seconds == 0)
        {
            _searchClock?.Stop();
            return;
        }
        if (_searchClock is null)
        {
            _searchClock = DispatcherQueue.CreateTimer();
            _searchClock.Interval = TimeSpan.FromSeconds(1);
            _searchClock.Tick += (_, _) => UpdateSearchCountdown();
        }
        if (!_searchClock.IsRunning) _searchClock.Start();
    }

    private void ClearNetworkStatus()
    {
        _searchStatus = null;
        _searchClock?.Stop();
        UploadStatusText.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        SearchStatusText.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
    }

    private void SetJobSummary(SpotifyWorkerJobSnapshot job) => PlaylistLoadStatus.Text = job.State is "running" or "cancelling"
        ? $"{job.Processed} of {job.Total} songs processed."
        : $"Batch {job.State}: {job.Processed} of {job.Total} songs processed.";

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
        StartDownloadButton.IsEnabled = Tracks.Count > 0 && _hasDownloadPreview;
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
        _hasDownloadPreview = false;
        DownloadDestinationText.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        PlaylistLoadStatus.Text = "Could not check local files: " + detail;
    }

    public void SetDownloadLocation(string parentFolder) => DownloadDestinationText.Text = "Playlist folder: " + parentFolder;

    public void SetWorkerSettings(SpotifyWorkerSettings settings, SpotifyNativePreferences preferences)
    {
        DownloadParentFolderText.Text = settings.ParentFolder;
        _suppressDownloadOptionsChanged = true;
        try
        {
            ParallelDownloadsPicker.SelectedItem = ParallelDownloadsPicker.Items
                .OfType<ComboBoxItem>().FirstOrDefault(item => item.Tag is int value && value == settings.ParallelDownloads);
            FileTypePicker.SelectedItem = FileTypePicker.Items
                .OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, preferences.FileTypePreference));
            ExistingActionPicker.SelectedItem = ExistingActionPicker.Items
                .OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, preferences.ExistingAction));
        }
        finally { _suppressDownloadOptionsChanged = false; }
        ChooseDownloadFolderButton.IsEnabled = true;
        ParallelDownloadsPicker.IsEnabled = true;
        FileTypePicker.IsEnabled = true;
        ExistingActionPicker.IsEnabled = true;
    }

    public SpotifyDownloadOptions? GetDownloadOptions()
    {
        if (ParallelDownloadsPicker.SelectedItem is not ComboBoxItem { Tag: int parallel } ||
            FileTypePicker.SelectedItem is not ComboBoxItem { Tag: string format } ||
            ExistingActionPicker.SelectedItem is not ComboBoxItem { Tag: string action }) return null;
        return new(format, action, parallel);
    }

    public void SetSkippedSongs(SpotifyWorkerSkipSnapshot snapshot)
    {
        if (!_skippedSongsState.TryApply(snapshot)) return;
        var skippedSongs = snapshot.Tracks;
        SkippedSongs.Clear();
        foreach (var song in skippedSongs) SkippedSongs.Add(song);
        SkippedSongsHeader.Text = "Skipped songs (" + skippedSongs.Count + ")";
        SkippedSongsHeader.Visibility = skippedSongs.Count > 0 ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        SkippedSongsList.Visibility = skippedSongs.Count > 0 ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        var skippedUris = skippedSongs.Select(song => song.Uri).ToHashSet(StringComparer.Ordinal);
        foreach (var track in Tracks)
        {
            track.IsSkipped = skippedUris.Contains(track.Uri);
            if (track.IsSkipped)
            {
                track.Status = "skipped";
                track.Message = "Saved choice: this song will be skipped.";
            }
            else if (track.Status == "skipped")
            {
                track.Status = "Ready";
                track.Message = string.Empty;
            }
        }
    }

    public void SetDownloadOptionsFailure(string detail) => PlaylistLoadStatus.Text = "Could not save download settings: " + detail;

    public void SetFolderSelectionEnabled(bool enabled) => ChooseDownloadFolderButton.IsEnabled = enabled;

    public void SetDownloadSettingsEnabled(bool enabled)
    {
        ChooseDownloadFolderButton.IsEnabled = enabled;
        ParallelDownloadsPicker.IsEnabled = enabled;
        FileTypePicker.IsEnabled = enabled;
        ExistingActionPicker.IsEnabled = enabled;
        StartDownloadButton.IsEnabled = enabled && Tracks.Count > 0 && _hasDownloadPreview;
    }

    public void SetSkipOperationFailure(string detail) => PlaylistLoadStatus.Text = "Could not save skip choice: " + detail;

    public void SetReviewFailure(string detail) => PlaylistLoadStatus.Text = "Could not update this match: " + detail;

    public void SetActivityFailure(string detail)
    {
        ClearNetworkStatus();
        ActivityEmptyText.Text = detail;
        ActivityEmptyText.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
    }

    public void SetPlaylistUnavailable(SpotifyPlaylist playlist)
    {
        _selectedWorkerPlaylistId = playlist.IsLikedSongs ? "__liked_songs__" : playlist.Id;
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
        AppStatusInfoBar.Message = "Starting the download engine.";
        WorkerStateText.Text = "Download engine: starting";
        ConnectionSettingsStatus.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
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

    public void SetWorkerState(WorkerState state, string? error, bool inProcess = false)
    {
        if (state != WorkerState.Ready) ClearNetworkStatus();
        switch (state)
        {
            case WorkerState.Starting:
                SetWorkerStarting();
                break;
            case WorkerState.Ready:
                AppStatusInfoBar.Severity = InfoBarSeverity.Success;
                AppStatusInfoBar.Title = "Download engine ready";
                AppStatusInfoBar.Message = "The engine stops when SpotifySeek closes.";
                AppStatusInfoBar.IsOpen = true;
                WorkerStateText.Text = inProcess ? "Download engine: native ready" : "Download engine: ready";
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

    public void SetConnectionSetupRequired(string detail)
    {
        AppStatusInfoBar.Severity = InfoBarSeverity.Informational;
        AppStatusInfoBar.Title = "Set up SpotifySeek";
        AppStatusInfoBar.Message = detail;
        WorkerStateText.Text = "Download engine: needs setup";
        RetryWorkerButton.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
    }

    public void SetConnectionSettingsAvailable()
    {
        ConnectionSettingsButton.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
        ConnectionSettingsButton.IsEnabled = true;
    }

    public void ShowConnectionSettingsStatus(string message)
    {
        ConnectionSettingsStatus.Text = message;
        ConnectionSettingsStatus.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
    }

    private void OnConnectionSettingsClick(object sender, Microsoft.UI.Xaml.RoutedEventArgs args) =>
        ConnectionSettingsRequested?.Invoke(this, EventArgs.Empty);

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

    private void OnChooseDownloadFolderClick(object sender, Microsoft.UI.Xaml.RoutedEventArgs args) => ChooseDownloadFolderRequested?.Invoke(this, EventArgs.Empty);

    private void OnDownloadOptionsChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_suppressDownloadOptionsChanged && GetDownloadOptions() is { } options)
            DownloadOptionsChanged?.Invoke(this, options);
    }

    private void OnSkipTrackClick(object sender, Microsoft.UI.Xaml.RoutedEventArgs args)
    {
        if (sender is Button { Tag: SpotifyPlaylistTrack track })
            SkipTrackRequested?.Invoke(this, track, !track.IsSkipped);
    }

    private void OnWrongVersionClick(object sender, Microsoft.UI.Xaml.RoutedEventArgs args)
    {
        if (sender is Button { Tag: SpotifyPlaylistTrack { HasFileRevision: true } track })
            WrongVersionRequested?.Invoke(this, track);
    }

    private void OnReviewMatchClick(object sender, Microsoft.UI.Xaml.RoutedEventArgs args)
    {
        if (sender is Button { Tag: SpotifyWorkerMatchReview review })
            ReviewRequested?.Invoke(this, review);
    }

    private void OnUnskipSavedTrackClick(object sender, Microsoft.UI.Xaml.RoutedEventArgs args)
    {
        if (sender is Button { Tag: SpotifyWorkerSkippedTrack skipped } &&
            Tracks.FirstOrDefault(track => track.Uri == skipped.Uri) is { } track)
            SkipTrackRequested?.Invoke(this, track, false);
        else if (sender is Button { Tag: SpotifyWorkerSkippedTrack entry })
            SkipTrackRequested?.Invoke(this, new SpotifyPlaylistTrack(entry.Uri, entry.Artist, entry.Title, string.Empty, 0), false);
    }
}
