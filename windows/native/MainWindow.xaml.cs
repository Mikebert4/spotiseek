using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Windowing;
using Windows.System;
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
    private readonly BackendStartupCoordinator _backendStartupCoordinator;
    private readonly SpotifySeekDataPaths _dataPaths;
    private readonly CancellationTokenSource _windowLifetime = new();
    private readonly SpotifyPkceTokenClient _spotifyTokenClient = new();
    private readonly SpotifyWebApiClient _spotifyWebApiClient = new();
    private readonly SpotifyWorkerApiClient _spotifyWorkerApiClient = new();
    private readonly SpotifyWorkerJobMonitor _spotifyWorkerJobMonitor = new();
    private readonly SpotifyOAuthTokenStore _spotifyTokenStore;
    private readonly SpotifyPlaylistRefreshGate _playlistRefreshGate = new();
    private bool _allowClose;
    private bool _isClosing;
    private Task? _shutdownTask;
    private Task? _startupTask;
    private CancellationTokenSource? _startupCancellation;
    private CancellationTokenSource? _playlistCancellation;
    private string? _spotifyClientId;
    private SpotifyOAuthToken? _spotifyToken;
    private Task? _spotifyTask;
    private Task? _playlistTask;
    private Task? _downloadTask;
    private SpotifyPlaylist? _selectedPlaylist;
    private IReadOnlyList<SpotifyPlaylistTrack> _selectedTracks = [];
    private string? _activeDownloadJobId;
    private int _playlistRequestId;

    public MainWindow()
    {
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        var logoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "SpotifySeekLogo.png");
        AppTitleBar.IconSource = new ImageIconSource { ImageSource = new BitmapImage(new Uri(logoPath)) };

        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));

        var app = (App)Application.Current;
        _workerSupervisor = app.WorkerSupervisor;
        _backendStartupCoordinator = app.BackendStartupCoordinator;
        _dataPaths = app.DataPaths;
        _spotifyTokenStore = new SpotifyOAuthTokenStore(_dataPaths.SpotifyToken);
        _workerSupervisor.StateChanged += OnWorkerStateChanged;
        AppWindow.Closing += OnWindowClosing;
        RootFrame.Loaded += OnRootFrameLoaded;

        // Navigate the root frame to the main page on startup.
        RootFrame.Navigate(typeof(MainPage));
        if (RootFrame.Content is MainPage loadedPage)
        {
            loadedPage.RetryRequested += OnRetryRequested;
            loadedPage.SpotifyConnectRequested += OnSpotifyConnectRequested;
            loadedPage.PlaylistSelectionRequested += OnPlaylistSelectionRequested;
            loadedPage.StartDownloadRequested += OnStartDownloadRequested;
            loadedPage.CancelDownloadRequested += OnCancelDownloadRequested;
        }
    }

    private void OnRootFrameLoaded(object sender, RoutedEventArgs args)
    {
        if (((App)Application.Current).SmokeTestWithoutBackend)
        {
            if (RootFrame.Content is MainPage page) page.SetSmokeTestMode();
            return;
        }
        QueueWorkerStartup();
    }

    private void OnRetryRequested(object? sender, EventArgs args) => QueueWorkerStartup();

    private void QueueWorkerStartup()
    {
        if (_isClosing || _startupTask is not null)
            return;
        if (RootFrame.Content is MainPage page)
            page.SetWorkerStarting();
        _startupCancellation = new CancellationTokenSource();
        _startupTask = StartWorkerAsync(_startupCancellation.Token);
    }

    private async Task StartWorkerAsync(CancellationToken cancellationToken)
    {
        await Task.Yield();

        try
        {
#if DEBUG
            var runtime = NodeBackendRuntimeResolver.Resolve(AppContext.BaseDirectory, allowPathFallback: true);
#else
            var runtime = NodeBackendRuntimeResolver.Resolve(AppContext.BaseDirectory);
#endif
            var app = (App)Application.Current;
            var credentials = await app.CredentialReader.ReadAsync(_dataPaths.EncryptedCredentials, cancellationToken);
            _spotifyClientId = credentials["SPOTIFY_CLIENT_ID"];
            var tokenCacheUnreadable = false;
            try
            {
                _spotifyToken = await _spotifyTokenStore.LoadAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                _spotifyToken = null;
                tokenCacheUnreadable = true;
            }
            DispatcherQueue.TryEnqueue(() =>
            {
                if (RootFrame.Content is MainPage currentPage)
                {
                    if (tokenCacheUnreadable)
                        currentPage.SetSpotifyFailure("The saved Spotify sign-in could not be read. Connect to Spotify again.");
                    else if (_spotifyToken is not null)
                        currentPage.SetSpotifyTokenRestored();
                    else
                        currentPage.SetSpotifyConnectEnabled(true);
                }
            });
            await _backendStartupCoordinator.StartWithCredentialsAsync(runtime.NodeExecutable, runtime.WorkerDirectory,
                credentials, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Closing the window cancels both credential loading and worker startup.
        }
        catch (Exception exception)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (RootFrame.Content is MainPage currentPage)
                    currentPage.SetWorkerFailure(exception.Message);
            });
        }
        finally
        {
            _startupTask = null;
            _startupCancellation?.Dispose();
            _startupCancellation = null;
        }
    }

    private void OnWorkerStateChanged(object? sender, WorkerState state)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (RootFrame.Content is MainPage page)
                page.SetWorkerState(state, _workerSupervisor.LastError);
        });
    }

    private void OnSpotifyConnectRequested(object? sender, EventArgs args)
    {
        if (_spotifyTask is not null || _downloadTask is not null || _isClosing) return;
        if (_spotifyToken is null)
        {
            _spotifyTask = ConnectSpotifyAsync();
            return;
        }
        if (_playlistRefreshGate.TryBeginRefresh())
            _spotifyTask = RefreshPlaylistsAsync();
    }

    private async Task ConnectSpotifyAsync()
    {
        if (RootFrame.Content is MainPage page) page.SetSpotifyConnecting();
        try
        {
            if (string.IsNullOrWhiteSpace(_spotifyClientId))
                throw new InvalidOperationException("Spotify's saved app settings are not ready yet. Wait for the engine startup check to finish.");

            using var callback = SpotifyLoopbackCallbackListener.Start();
            var request = SpotifyPkceRequest.Create(_spotifyClientId, callback.RedirectUri,
                new[] { "playlist-read-private", "playlist-read-collaborative", "user-library-read" });
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_windowLifetime.Token);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            var authorizationCode = callback.WaitForCodeAsync(request.State, timeout.Token);
            if (!await Launcher.LaunchUriAsync(request.AuthorizationUri))
            {
                timeout.Cancel();
                try { await authorizationCode; } catch (OperationCanceledException) { }
                throw new InvalidOperationException("Windows could not open Spotify's sign-in page in your browser.");
            }

            var code = await authorizationCode;
            _spotifyToken = await _spotifyTokenClient.ExchangeCodeAsync(request, code, timeout.Token);
            await _spotifyTokenStore.SaveAsync(_spotifyToken, timeout.Token);
            var playlists = await _spotifyWebApiClient.GetCurrentUserPlaylistsAsync(_spotifyToken.AccessToken, timeout.Token);
            if (RootFrame.Content is MainPage currentPage)
                currentPage.SetSpotifyPlaylists(playlists);
        }
        catch (OperationCanceledException) when (_windowLifetime.IsCancellationRequested)
        {
            // The red-X close owns and cancels the whole application session.
        }
        catch (OperationCanceledException)
        {
            if (RootFrame.Content is MainPage currentPage)
                currentPage.SetSpotifyFailure("Spotify sign-in timed out or was cancelled. Try connecting again.");
        }
        catch (Exception exception)
        {
            if (RootFrame.Content is MainPage currentPage)
                currentPage.SetSpotifyFailure(exception.Message);
        }
        finally
        {
            _spotifyTask = null;
        }
    }

    private void OnPlaylistSelectionRequested(object? sender, SpotifyPlaylist playlist)
    {
        if (_isClosing || _spotifyTask is not null || _downloadTask is not null || !_playlistRefreshGate.CanSelectPlaylist) return;
        _selectedPlaylist = null;
        _selectedTracks = [];
        try { _playlistCancellation?.Cancel(); }
        catch (ObjectDisposedException) { }
        _playlistCancellation?.Dispose();
        _playlistCancellation = CancellationTokenSource.CreateLinkedTokenSource(_windowLifetime.Token);
        var requestId = ++_playlistRequestId;
        var previous = _playlistTask;
        _playlistTask = LoadPlaylistAfterPreviousAsync(playlist, requestId, previous, _playlistCancellation.Token);
    }

    private async Task RefreshPlaylistsAsync()
    {
        if (RootFrame.Content is MainPage page) page.SetSpotifyRefreshing();
        try
        {
            await CancelAndAwaitPlaylistLoadAsync();
            _selectedPlaylist = null;
            _selectedTracks = [];
            var token = await GetValidAccessTokenAsync(_windowLifetime.Token);
            var playlists = await _spotifyWebApiClient.GetCurrentUserPlaylistsAsync(token, _windowLifetime.Token);
            if (RootFrame.Content is MainPage currentPage)
                currentPage.SetSpotifyPlaylists(playlists);
        }
        catch (OperationCanceledException) when (_windowLifetime.IsCancellationRequested) { }
        catch (SpotifyReconnectRequiredException)
        {
            if (RootFrame.Content is MainPage currentPage)
                currentPage.SetSpotifyReconnectRequired();
        }
        catch (SpotifyApiException exception) when (exception.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            await InvalidateSpotifySessionAsync(_windowLifetime.Token);
            if (RootFrame.Content is MainPage currentPage)
                currentPage.SetSpotifyReconnectRequired();
        }
        catch (Exception exception)
        {
            if (RootFrame.Content is MainPage currentPage)
                currentPage.SetSpotifyFailure(exception.Message);
        }
        finally
        {
            _playlistRefreshGate.EndRefresh();
            _spotifyTask = null;
        }
    }

    private async Task CancelAndAwaitPlaylistLoadAsync()
    {
        var cancellation = _playlistCancellation;
        var pending = _playlistTask;
        _playlistRequestId++;
        _playlistCancellation = null;
        _playlistTask = null;
        try { cancellation?.Cancel(); }
        catch (ObjectDisposedException) { }
        try
        {
            if (pending is not null)
                await pending;
        }
        finally
        {
            cancellation?.Dispose();
        }
    }

    private async Task LoadPlaylistAfterPreviousAsync(SpotifyPlaylist playlist, int requestId, Task? previous, CancellationToken cancellationToken)
    {
        if (previous is not null)
        {
            try { await previous; }
            catch (OperationCanceledException) { }
            catch (Exception) { }
        }
        if (cancellationToken.IsCancellationRequested) return;
        await LoadPlaylistItemsAsync(playlist, cancellationToken);
        if (requestId == _playlistRequestId)
            _playlistTask = null;
    }

    private async Task LoadPlaylistItemsAsync(SpotifyPlaylist playlist, CancellationToken cancellationToken)
    {
        if (RootFrame.Content is MainPage page) page.SetPlaylistLoading(playlist);
        try
        {
            var accessToken = await GetValidAccessTokenAsync(cancellationToken);
            var tracks = await _spotifyWebApiClient.GetTracksForSelectionAsync(accessToken, playlist, cancellationToken);
            if (!cancellationToken.IsCancellationRequested && RootFrame.Content is MainPage currentPage)
            {
                _selectedPlaylist = playlist;
                _selectedTracks = tracks;
                currentPage.SetPlaylistTracksLoaded(playlist, tracks);
                if (_workerSupervisor.State != WorkerState.Ready)
                {
                    currentPage.SetPreviewFailure("The download engine is not ready yet. Wait for it to start, then select this playlist again.");
                    return;
                }
                var preview = await _spotifyWorkerApiClient.PreviewAsync(playlist, tracks, ".mp3", "copy", cancellationToken);
                if (!cancellationToken.IsCancellationRequested && RootFrame.Content is MainPage previewPage)
                    previewPage.SetWorkerPreview(preview);
            }
        }
        catch (SpotifyApiException exception) when (exception.StatusCode == System.Net.HttpStatusCode.Forbidden)
        {
            if (!cancellationToken.IsCancellationRequested && RootFrame.Content is MainPage currentPage)
            {
                currentPage.SetPlaylistUnavailable(playlist);
                if (playlist.IsLikedSongs)
                    currentPage.SetSpotifyReconnectRequired();
            }
        }
        catch (SpotifyApiException exception) when (exception.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                await InvalidateSpotifySessionAsync(cancellationToken);
                if (RootFrame.Content is MainPage currentPage)
                    currentPage.SetSpotifyReconnectRequired();
            }
        }
        catch (SpotifyReconnectRequiredException)
        {
            if (!cancellationToken.IsCancellationRequested && RootFrame.Content is MainPage currentPage)
                currentPage.SetSpotifyReconnectRequired();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A newer playlist selection or the red-X close superseded this read.
        }
        catch (Exception exception)
        {
            if (!cancellationToken.IsCancellationRequested && RootFrame.Content is MainPage currentPage)
            {
                if (_selectedPlaylist?.Id == playlist.Id && _selectedTracks.Count > 0)
                    currentPage.SetPreviewFailure(exception.Message);
                else
                    currentPage.SetSpotifyFailure(exception.Message);
            }
        }
    }

    private void OnStartDownloadRequested(object? sender, EventArgs args)
    {
        if (_isClosing || _downloadTask is not null || _selectedPlaylist is null || _selectedTracks.Count == 0) return;
        _downloadTask = StartAndMonitorDownloadAsync(_selectedPlaylist, _selectedTracks, _windowLifetime.Token);
    }

    private async Task StartAndMonitorDownloadAsync(SpotifyPlaylist playlist, IReadOnlyList<SpotifyPlaylistTrack> tracks, CancellationToken cancellationToken)
    {
        try
        {
            var settings = await _spotifyWorkerApiClient.GetSettingsAsync(cancellationToken);
            var job = await _spotifyWorkerApiClient.StartDownloadAsync(playlist, tracks, ".mp3", settings.ParallelDownloads, "copy", cancellationToken);
            _activeDownloadJobId = job.Id;
            if (RootFrame.Content is MainPage page) page.SetDownloadStarted(job);
            job = await _spotifyWorkerJobMonitor.WaitForCompletionAsync(job,
                (jobId, token) => _spotifyWorkerApiClient.GetJobAsync(jobId, token),
                currentJob =>
                {
                    if (RootFrame.Content is MainPage currentPage) currentPage.ApplyJobSnapshot(currentJob);
                },
                _ =>
                {
                    if (RootFrame.Content is MainPage currentPage)
                        currentPage.SetDownloadMonitoringFailure("Status check temporarily failed; retrying. You can still cancel this batch.");
                }, cancellationToken);
            if (RootFrame.Content is MainPage completedPage) completedPage.SetDownloadFinished(job);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (!cancellationToken.IsCancellationRequested && RootFrame.Content is MainPage page)
                page.SetDownloadFailure(exception.Message);
        }
        finally
        {
            _activeDownloadJobId = null;
            _downloadTask = null;
        }
    }

    private async void OnCancelDownloadRequested(object? sender, EventArgs args)
    {
        var jobId = _activeDownloadJobId;
        if (string.IsNullOrWhiteSpace(jobId)) return;
        try
        {
            await _spotifyWorkerApiClient.CancelAsync(jobId, _windowLifetime.Token);
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
        {
            if (!_windowLifetime.IsCancellationRequested && RootFrame.Content is MainPage currentPage)
                currentPage.SetDownloadMonitoringFailure("The batch could not be cancelled yet: " + exception.Message);
        }
    }

    private async Task<string> GetValidAccessTokenAsync(CancellationToken cancellationToken)
    {
        var token = _spotifyToken ?? throw new InvalidOperationException("Connect to Spotify before choosing a playlist.");
        if (token.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(2)) return token.AccessToken;
        if (string.IsNullOrWhiteSpace(token.RefreshToken))
        {
            await InvalidateSpotifySessionAsync(cancellationToken);
            throw new SpotifyReconnectRequiredException();
        }

        SpotifyOAuthToken refreshed;
        try
        {
            refreshed = await _spotifyTokenClient.RefreshAsync(_spotifyClientId!, token.RefreshToken, cancellationToken);
        }
        catch (HttpRequestException exception) when (exception.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Unauthorized)
        {
            await InvalidateSpotifySessionAsync(cancellationToken);
            throw new SpotifyReconnectRequiredException();
        }
        _spotifyToken = new SpotifyOAuthToken(refreshed.AccessToken, refreshed.RefreshToken ?? token.RefreshToken,
            refreshed.ExpiresAt, refreshed.TokenType, refreshed.Scope);
        await _spotifyTokenStore.SaveAsync(_spotifyToken, cancellationToken);
        return _spotifyToken.AccessToken;
    }

    private async Task InvalidateSpotifySessionAsync(CancellationToken cancellationToken)
    {
        _spotifyToken = null;
        try { await _spotifyTokenStore.ClearAsync(cancellationToken); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void OnWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose) return;
        args.Cancel = true;
        _isClosing = true;
        _windowLifetime.Cancel();
        try { _playlistCancellation?.Cancel(); }
        catch (ObjectDisposedException) { }
        try { _startupCancellation?.Cancel(); }
        catch (ObjectDisposedException) { }
        _shutdownTask ??= StopWorkerAndCloseAsync();
    }

    private async Task StopWorkerAndCloseAsync()
    {
        try
        {
            await _workerSupervisor.StopForApplicationExitAsync();
            if (_startupTask is not null)
                await _startupTask;
            if (_spotifyTask is not null)
                await _spotifyTask;
            if (_playlistTask is not null)
                await _playlistTask;
            if (_downloadTask is not null)
                await _downloadTask;
            _allowClose = true;
            Close();
        }
        catch (Exception exception)
        {
            _shutdownTask = null;
            if (RootFrame.Content is MainPage page) page.ShowShutdownFailure(exception.Message);
        }
        finally
        {
            if (_allowClose)
            {
                _playlistCancellation?.Dispose();
                _windowLifetime.Dispose();
            }
        }
    }

    private sealed class SpotifyReconnectRequiredException : Exception { }
}
