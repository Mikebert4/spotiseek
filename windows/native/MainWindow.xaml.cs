using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Windowing;
using Microsoft.UI.Dispatching;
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
    private readonly SpotifyPkceTokenClient _spotifyTokenClient;
    private readonly SpotifyWebApiClient _spotifyWebApiClient;
    private ISpotifyDownloadClient _downloadClient;
    private SpotifyNativeEngine? _nativeEngine = null;
    private readonly SpotifyWorkerJobMonitor _spotifyWorkerJobMonitor = new();
    private readonly SpotifyOAuthTokenStore _spotifyTokenStore;
    private readonly NativeConnectionSettingsStore _connectionSettingsStore;
    private readonly SpotifyNativePreferencesStore _nativePreferencesStore;
    private readonly SpotifyPlaylistRefreshGate _playlistRefreshGate = new();
    private bool _allowClose;
    private bool _isClosing;
    private FileStream? _workerDataLease;
    private Task? _shutdownTask;
    private Task? _startupTask;
    private CancellationTokenSource? _startupCancellation;
    private CancellationTokenSource? _playlistCancellation;
    private string? _spotifyClientId;
    private SpotifyOAuthToken? _spotifyToken;
    private bool _spotifyRequiresApproval;
    private Task? _spotifyTask;
    private Task? _playlistTask;
    private Task? _downloadTask;
    private Task? _nativeDecisionTask;
    private CancellationTokenSource? _nativeDecisionCancellation;
    private SpotifyPlaylist? _selectedPlaylist;
    private IReadOnlyList<SpotifyPlaylistTrack> _selectedTracks = [];
    private string? _activeDownloadJobId;
    private SpotifyWorkerSettings? _workerSettings;
    private SpotifyNativePreferences _nativePreferences = new();
    private Task? _workspaceLoadTask;
    private Task? _optionsSaveTask;
    private Task? _reviewDialogTask;
    private readonly HashSet<Task> _followupTasks = [];
    private readonly HashSet<string> _promptedReviewIds = new(StringComparer.Ordinal);
    private readonly SpotifyReviewPromptCoordinator _reviewPromptCoordinator = new();
    private bool _isPromptingReviewQueue;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _overviewTimer;
    private readonly SemaphoreSlim _overviewRefreshGate = new(1, 1);
    private ContentDialog? _activeContentDialog;
    private bool _folderPickerOpen;
    private readonly HashSet<string> _skipMutations = new(StringComparer.Ordinal);
    private int _playlistRequestId;
    private int _previewRequestId;
    private long? _previewSettingsRevision;
    private long _skipRevision;
    private bool DownloadEngineReady => _nativeEngine is not null || _workerSupervisor.State == WorkerState.Ready;

    public MainWindow()
    {
        InitializeComponent();

        var app = (App)Application.Current;
#if DEBUG
        _reviewSmokeActive = Environment.GetCommandLineArgs().Contains("--smoke-test-reviews", StringComparer.Ordinal);
        var arguments = Environment.GetCommandLineArgs();
        _playlistRecoverySmoke = arguments.Contains("--smoke-test-playlists", StringComparer.Ordinal);
        _inProcessSmoke = arguments.Contains("--smoke-test-in-process", StringComparer.Ordinal);
        if (_inProcessSmoke || _playlistRecoverySmoke || arguments.Contains("--smoke-test-spotify-sign-in", StringComparer.Ordinal))
        {
            _playlistSmoke = new PlaylistSmokeHandler(app.DataPaths.Root, _playlistRecoverySmoke,
                arguments.Contains("--fixture-spotify-wait-for-approval", StringComparer.Ordinal), _inProcessSmoke);
        }
        _downloadClient = _reviewSmokeActive ? CreateReviewSmokeClient() : new SpotifyWorkerApiClient(app.WorkerHttpClient);
        var spotifyHttp = _playlistSmoke is null ? null : new HttpClient(_playlistSmoke);
        _spotifyWebApiClient = new(spotifyHttp);
        _spotifyTokenClient = new(spotifyHttp);
#else
        _downloadClient = new SpotifyWorkerApiClient(app.WorkerHttpClient);
        _spotifyWebApiClient = new();
        _spotifyTokenClient = new();
#endif

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        var logoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "SpotifySeekLogo.png");
        AppTitleBar.IconSource = new ImageIconSource { ImageSource = new BitmapImage(new Uri(logoPath)) };

        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));

        _workerSupervisor = app.WorkerSupervisor;
        _backendStartupCoordinator = app.BackendStartupCoordinator;
        _dataPaths = app.DataPaths;
        _spotifyTokenStore = new SpotifyOAuthTokenStore(_dataPaths.SpotifyToken);
        _connectionSettingsStore = new(_dataPaths, app.CredentialReader);
        _nativePreferencesStore = new SpotifyNativePreferencesStore(_dataPaths.NativePreferences);
        _workerSupervisor.StateChanged += OnWorkerStateChanged;
        AppWindow.Closing += OnWindowClosing;
        RootFrame.Loaded += OnRootFrameLoaded;

        // Navigate the root frame to the main page on startup.
        RootFrame.Navigate(typeof(MainPage));
        if (RootFrame.Content is MainPage loadedPage)
        {
            loadedPage.RetryRequested += OnRetryRequested;
            loadedPage.ConnectionSettingsRequested += OnConnectionSettingsRequested;
            loadedPage.SpotifyConnectRequested += OnSpotifyConnectRequested;
            loadedPage.PlaylistSelectionRequested += OnPlaylistSelectionRequested;
            loadedPage.StartDownloadRequested += OnStartDownloadRequested;
            loadedPage.CancelDownloadRequested += OnCancelDownloadRequested;
            loadedPage.ChooseDownloadFolderRequested += OnChooseDownloadFolderRequested;
            loadedPage.DownloadOptionsChanged += OnDownloadOptionsChanged;
            loadedPage.SkipTrackRequested += OnSkipTrackRequested;
            loadedPage.ReviewRequested += OnReviewRequested;
            loadedPage.WrongVersionRequested += OnWrongVersionRequested;
        }
    }

    private void OnRootFrameLoaded(object sender, RoutedEventArgs args)
    {
#if DEBUG
        if (ConnectionSetupSmokeActive || _inProcessSmoke)
        {
            QueueWorkerStartup();
            return;
        }
        if (Environment.GetCommandLineArgs().Contains("--smoke-test-supervised-worker", StringComparer.Ordinal))
        {
            _startupTask ??= RunSupervisedWorkerSmokeAsync();
            return;
        }
        if (_reviewSmokeActive)
        {
            if (RootFrame.Content is MainPage reviewPage) InitialiseReviewSmoke(reviewPage);
            return;
        }
        if (_playlistSmoke is not null)
        {
            if (RootFrame.Content is MainPage page) _startupTask ??= InitialisePlaylistSmokeAsync(page);
            return;
        }
#endif
        if (((App)Application.Current).SmokeTestWithoutBackend)
        {
            if (RootFrame.Content is MainPage page) page.SetSmokeTestMode();
            return;
        }
        QueueWorkerStartup();
    }

    private void OnRetryRequested(object? sender, EventArgs args)
    {
#if DEBUG
        if (ConnectionSetupSmokeActive || _inProcessSmoke)
        {
            QueueWorkerStartup();
            return;
        }
#endif
        if (!((App)Application.Current).SmokeTestWithoutBackend) QueueWorkerStartup();
    }

    private void QueueWorkerStartup()
    {
        if (_isClosing || _startupTask is not null || _nativeEngine is not null || _activeContentDialog is not null)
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
            if (_inProcessSmoke)
            {
                await StartInProcessSmokeAsync(cancellationToken);
                return;
            }
            var fixtureDirectory = ConnectionSetupSmokeActive ? GetSyntheticWorkerDirectory() : null;
#endif
            var app = (App)Application.Current;
            cancellationToken.ThrowIfCancellationRequested();
            _workerDataLease ??= _dataPaths.AcquireWorkerLease();
            try
            {
                _connectionSettings = await _connectionSettingsStore.LoadAsync(cancellationToken);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or KeyNotFoundException)
            {
                _connectionSettings = null;
                if (RootFrame.Content is MainPage setupPage)
                    setupPage.SetConnectionSetupRequired("The saved connection settings could not be read. Open Connection settings to re-enter them.");
                return;
            }

            if (_connectionSettings is null)
            {
                if (RootFrame.Content is MainPage setupPage)
                    setupPage.SetConnectionSetupRequired("Enter your Spotify Client ID and Soulseek sign-in to start the download engine.");
                return;
            }

#if DEBUG
            var runtime = NodeBackendRuntimeResolver.Resolve(AppContext.BaseDirectory, allowPathFallback: true);
#else
            var runtime = NodeBackendRuntimeResolver.Resolve(AppContext.BaseDirectory);
#endif
            _spotifyClientId = _connectionSettings.SpotifyClientId;
            await RestoreSavedSpotifySignInAsync(cancellationToken);
            await StopNativeDecisionPumpAsync();
            cancellationToken.ThrowIfCancellationRequested();
            var pipeSession = app.BeginWorkerPipeSession();
            _downloadClient = new SpotifyWorkerApiClient(app.WorkerHttpClient);
            var credentials = _connectionSettings.GetWorkerCredentials();
#if DEBUG
            if (fixtureDirectory is not null)
                await StartConnectionSetupFixtureAsync(runtime.NodeExecutable, fixtureDirectory, credentials, pipeSession, cancellationToken);
            else
#endif
            {
                var musicFolder = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic, Environment.SpecialFolderOption.DoNotVerify);
                await _backendStartupCoordinator.StartWithCredentialsAsync(runtime.NodeExecutable, runtime.WorkerDirectory,
                    credentials, pipeSession, _dataPaths.Root, cancellationToken, app.UseNativeMatchDecisions,
                    defaultDownloadFolder: string.IsNullOrEmpty(musicFolder) ? null : musicFolder);
            }
            if (app.UseNativeMatchDecisions)
                await StartNativeDecisionPumpAsync(app.WorkerHttpClient, cancellationToken);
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
            if (!_isClosing && _workerDataLease is not null && RootFrame.Content is MainPage settingsPage)
                settingsPage.SetConnectionSettingsAvailable();
        }
    }

    private void OnWorkerStateChanged(object? sender, WorkerState state)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (RootFrame.Content is MainPage page)
                page.SetWorkerState(state, _workerSupervisor.LastError);
            if (state == WorkerState.Ready && !_isClosing)
            {
                StartOverviewRefreshTimer();
                _ = EnsureNativeWorkspaceLoadedAsync(_windowLifetime.Token);
            }
            else if (state != WorkerState.Ready)
            {
                _overviewTimer?.Stop();
            }
        });
    }

    private void StartOverviewRefreshTimer()
    {
        if (_overviewTimer is null)
        {
            _overviewTimer = DispatcherQueue.CreateTimer();
            _overviewTimer.Interval = TimeSpan.FromSeconds(2);
            _overviewTimer.IsRepeating = true;
            _overviewTimer.Tick += async (_, _) => await RefreshOverviewAsync(_windowLifetime.Token, waitForTurn: false);
        }
        _overviewTimer.Start();
        _ = RefreshOverviewAsync(_windowLifetime.Token);
    }

    private async Task RefreshOverviewAsync(CancellationToken cancellationToken, bool waitForTurn = true)
    {
        if (_isClosing || !CanReadWorkerOverview) return;
        try
        {
            if (!await _overviewRefreshGate.WaitAsync(waitForTurn ? Timeout.Infinite : 0, cancellationToken)) return;
            try
            {
                var overview = await _downloadClient.GetOverviewAsync(cancellationToken);
                if (!_isClosing && RootFrame.Content is MainPage page)
                    page.SetWorkerOverview(overview);
            }
            finally { _overviewRefreshGate.Release(); }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (!_isClosing && RootFrame.Content is MainPage page)
                page.SetActivityFailure("Could not refresh recent activity: " + exception.Message);
        }
    }

    private bool CanReadWorkerOverview
    {
        get
        {
#if DEBUG
            if (_reviewSmokeActive) return true;
#endif
            return DownloadEngineReady;
        }
    }

    private void OnSpotifyConnectRequested(object? sender, EventArgs args)
    {
        if (_spotifyTask is not null || _downloadTask is not null || _isClosing) return;
        if (_spotifyToken is null || _spotifyRequiresApproval)
        {
            _spotifyTask = ConnectSpotifyAsync();
            return;
        }
        if (_playlistRefreshGate.TryBeginRefresh())
            _spotifyTask = RefreshPlaylistsAsync();
    }

    private async Task ConnectSpotifyAsync()
    {
        await Task.Yield();
        if (RootFrame.Content is MainPage page) page.SetSpotifyConnecting();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_windowLifetime.Token);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            await CancelAndAwaitPlaylistLoadAsync();
            var token = await AuthorizeSpotifyAsync(timeout.Token);
            await _spotifyTokenStore.SaveAsync(token, timeout.Token, _spotifyClientId);
            _spotifyToken = token;
            _spotifyRequiresApproval = false;
            var playlists = await _spotifyWebApiClient.GetCurrentUserPlaylistsAsync(token.AccessToken, timeout.Token);
            _selectedPlaylist = null;
            _selectedTracks = [];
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
                currentPage.SetSpotifyFailure("Spotify sign-in timed out or was cancelled. Try connecting again.",
                    _spotifyToken is not null && !_spotifyRequiresApproval);
        }
        catch (Exception exception)
        {
            if (RootFrame.Content is MainPage currentPage)
                currentPage.SetSpotifyFailure(exception.Message, _spotifyToken is not null && !_spotifyRequiresApproval);
        }
        finally
        {
            _spotifyTask = null;
        }
    }

    private async Task RestoreSavedSpotifySignInAsync(CancellationToken cancellationToken)
    {
        var cacheUnreadable = false;
        try
        {
            _spotifyToken = await _spotifyTokenStore.LoadAsync(cancellationToken, _spotifyClientId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            _spotifyToken = null;
            cacheUnreadable = true;
        }
        if (_isClosing || RootFrame.Content is not MainPage page) return;
        if (cacheUnreadable)
            page.SetSpotifyFailure("The saved Spotify sign-in could not be read. Connect to Spotify again.");
        else if (_spotifyToken is not null)
            page.SetSpotifyTokenRestored();
        else
            page.SetSpotifyConnectEnabled(true);
    }

    private async Task<SpotifyOAuthToken> AuthorizeSpotifyAsync(CancellationToken cancellationToken)
    {
        string[] scopes = ["playlist-read-private", "playlist-read-collaborative", "user-library-read"];
        if (string.IsNullOrWhiteSpace(_spotifyClientId))
            throw new InvalidOperationException("Spotify's saved app settings are not ready yet. Wait for the engine startup check to finish.");

        using var callback = SpotifyLoopbackCallbackListener.Start();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var request = SpotifyPkceRequest.Create(_spotifyClientId, callback.RedirectUri, scopes);
        var authorizationCode = callback.WaitForCodeAsync(request.State, lifetime.Token);
        try
        {
            if (!await LaunchSpotifyApprovalAsync(request.AuthorizationUri, lifetime.Token))
                throw new InvalidOperationException("Windows could not open Spotify's sign-in page in your browser.");
            var code = await authorizationCode;
            return await _spotifyTokenClient.ExchangeCodeAsync(request, code, cancellationToken);
        }
        finally
        {
            lifetime.Cancel();
            try { await authorizationCode; }
            catch (Exception) { } // Preserve the exception from launching or authorising.
        }
    }

    private Task<bool> LaunchSpotifyApprovalAsync(Uri uri, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
#if DEBUG
        if (_playlistSmoke is not null) return _playlistSmoke.OpenApprovalAsync(uri, cancellationToken);
#endif
        return Launcher.LaunchUriAsync(uri).AsTask(cancellationToken);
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
        await Task.Yield();
        if (RootFrame.Content is MainPage page) page.SetSpotifyRefreshing();
        try
        {
            await CancelAndAwaitPlaylistLoadAsync();
            var token = await GetValidAccessTokenAsync(_windowLifetime.Token);
            var playlists = await _spotifyWebApiClient.GetCurrentUserPlaylistsAsync(token, _windowLifetime.Token);
            _selectedPlaylist = null;
            _selectedTracks = [];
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
        await Task.Yield();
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
                if (!DownloadEngineReady)
                {
                    currentPage.SetPreviewFailure("The download engine is not ready yet. Wait for it to start, then select this playlist again.");
                    return;
                }
                await EnsureNativeWorkspaceLoadedAsync(cancellationToken);
                var skips = await _downloadClient.GetSkippedSongsAsync(cancellationToken);
                ApplySkipSnapshot(skips);
                await RefreshSelectedPreviewAsync(playlist, tracks, cancellationToken);
            }
        }
        catch (SpotifyApiException exception) when (exception.StatusCode == System.Net.HttpStatusCode.Forbidden)
        {
            if (!cancellationToken.IsCancellationRequested && RootFrame.Content is MainPage currentPage)
            {
                currentPage.SetPlaylistUnavailable(playlist);
                if (playlist.IsLikedSongs)
                {
                    _spotifyRequiresApproval = true;
                    currentPage.SetLibraryApprovalRequired();
                }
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
                    currentPage.SetPlaylistLoadFailure(playlist, exception.Message);
            }
        }
    }

    private void ApplySkipSnapshot(SpotifyWorkerSkipSnapshot skips)
    {
        if (skips.Revision < _skipRevision) return;
        _skipRevision = skips.Revision;
        if (RootFrame.Content is MainPage page) page.SetSkippedSongs(skips);
    }

    private void ApplyDownloadSettings(SpotifyWorkerSettings settings)
    {
        if (_workerSettings is null || settings.Revision >= _workerSettings.Revision)
            _workerSettings = settings;
        if (RootFrame.Content is MainPage page) page.SetWorkerSettings(_workerSettings, _nativePreferences);
    }

    private Task RefreshSelectedPreviewAsync(CancellationToken cancellationToken) =>
        _selectedPlaylist is { } playlist && _selectedTracks.Count > 0
            ? RefreshSelectedPreviewAsync(playlist, _selectedTracks, cancellationToken)
            : Task.CompletedTask;

    private async Task RefreshSelectedPreviewAsync(SpotifyPlaylist playlist, IReadOnlyList<SpotifyPlaylistTrack> tracks,
        CancellationToken cancellationToken)
    {
        if (_isClosing || _selectedPlaylist != playlist || !ReferenceEquals(_selectedTracks, tracks)) return;
        var request = ++_previewRequestId;
        var selectionRequest = _playlistRequestId;
        var preferences = _nativePreferences;
        _previewSettingsRevision = null;
        var page = RootFrame.Content as MainPage;
        page?.SetPreviewPending();
        try
        {
            var preview = await _downloadClient.PreviewAsync(playlist, tracks, preferences.FileTypePreference,
                preferences.ExistingAction, cancellationToken);
            if (!IsCurrent()) return;
            if (preview.SettingsRevision is { } settingsRevision && settingsRevision < _workerSettings?.Revision ||
                preview.SkipRevision is { } skipRevision && skipRevision < _skipRevision)
            {
                page?.SetPreviewFailure("The library changed while checking local files. Select the playlist again to refresh it.");
                return;
            }
            _previewSettingsRevision = preview.SettingsRevision;
            page?.SetWorkerPreview(preview);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (IsCurrent()) page?.SetPreviewFailure(exception.Message);
        }

        bool IsCurrent() => !_isClosing && !cancellationToken.IsCancellationRequested && request == _previewRequestId
            && selectionRequest == _playlistRequestId && _selectedPlaylist == playlist
            && ReferenceEquals(_selectedTracks, tracks) && preferences == _nativePreferences;
    }

    private void OnStartDownloadRequested(object? sender, EventArgs args)
    {
        if (_isClosing || _spotifyTask is not null || _downloadTask is not null || _optionsSaveTask is not null ||
            _folderPickerOpen || _playlistTask is not null || _skipMutations.Count != 0 ||
            _selectedPlaylist is null || _selectedTracks.Count == 0) return;
        var options = (RootFrame.Content as MainPage)?.GetDownloadOptions();
        if (options is null) return;
        _downloadTask = StartAndMonitorDownloadAsync(_selectedPlaylist, _selectedTracks, options, _previewSettingsRevision, _windowLifetime.Token);
    }

    private async Task StartAndMonitorDownloadAsync(SpotifyPlaylist playlist, IReadOnlyList<SpotifyPlaylistTrack> tracks, SpotifyDownloadOptions options,
        long? previewSettingsRevision, CancellationToken cancellationToken)
    {
        await Task.Yield();
        SpotifyWorkerJobSnapshot? finishedJob = null;
        try
        {
            var job = await _downloadClient.StartDownloadAsync(playlist, tracks,
                options.FileTypePreference, options.ParallelDownloads, options.ExistingAction, cancellationToken, previewSettingsRevision);
            _activeDownloadJobId = job.Id;
            if (RootFrame.Content is MainPage page) page.SetDownloadStarted(job);
            job = await _spotifyWorkerJobMonitor.WaitForCompletionAsync(job,
                (jobId, token) => _downloadClient.GetJobAsync(jobId, token),
                currentJob =>
                {
                    if (_activeDownloadJobId == currentJob.Id && RootFrame.Content is MainPage currentPage)
                        currentPage.ApplyJobSnapshot(currentJob);
                },
                _ =>
                {
                    if (_activeDownloadJobId == job.Id && RootFrame.Content is MainPage currentPage)
                        currentPage.SetDownloadMonitoringFailure("Status check temporarily failed; retrying. You can still cancel this batch.");
                }, cancellationToken, DispatchMonitorCallback);
            finishedJob = job;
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
            if (finishedJob?.State == "completed")
                _ = RefreshThenPromptNeedsCheckingAsync();
        }
    }

    private async Task RefreshThenPromptNeedsCheckingAsync()
    {
        await RefreshOverviewAsync(_windowLifetime.Token);
        await PromptNeedsCheckingAsync();
    }

    private void OnReviewRequested(object? sender, SpotifyWorkerMatchReview review)
    {
        if (_connectionSettingsTask is not null) return;
        _promptedReviewIds.Add(review.Id);
        _ = QueueReviewDialogAsync(review);
    }

    private async Task<bool> QueueReviewDialogAsync(SpotifyWorkerMatchReview review)
    {
        if (_isClosing) return false;
        if (!_reviewPromptCoordinator.TryBeginDialog())
        {
            if (_reviewDialogTask is not null) await _reviewDialogTask;
            return false;
        }
        var task = ShowReviewDialogAsync(review, _windowLifetime.Token);
        _reviewDialogTask = task;
        try { return await task; }
        finally
        {
            _reviewDialogTask = null;
            _reviewPromptCoordinator.CompleteDialog();
            if (!_isPromptingReviewQueue && !_isClosing && _reviewPromptCoordinator.TryTakeDeferredPrompt())
            {
                _ = PromptNeedsCheckingAsync();
            }
        }
    }

    private async Task<bool> ShowReviewDialogAsync(SpotifyWorkerMatchReview review, CancellationToken cancellationToken)
    {
        var candidatePicker = new ComboBox { Header = "Possible versions", MinWidth = 420 };
        foreach (var candidate in review.Candidates)
        {
            var score = candidate.Score is int value ? value + "% match · " : string.Empty;
            var duration = candidate.Duration is double seconds && seconds is >= 0 and < 86400
                ? " · " + TimeSpan.FromSeconds(seconds).ToString(@"h\:mm\:ss")
                : string.Empty;
            candidatePicker.Items.Add(new ComboBoxItem
            {
                Content = score + candidate.File + duration + (string.IsNullOrWhiteSpace(candidate.Reason) ? string.Empty : "\n" + candidate.Reason),
                Tag = candidate.Id
            });
        }
        candidatePicker.SelectedIndex = candidatePicker.Items.Count > 0 ? 0 : -1;
        var content = new StackPanel { Spacing = 10, MaxWidth = 620 };
        content.Children.Add(new TextBlock { Text = review.TrackLabel, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap });
        content.Children.Add(new TextBlock { Text = "Playlist: " + review.PlaylistName, TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap });
        content.Children.Add(new TextBlock { Text = "Choose a suggestion to download, or reject all suggestions and search again.", TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap });
        content.Children.Add(candidatePicker);
        var dialog = new ContentDialog
        {
            Title = "Check this possible match",
            Content = content,
            PrimaryButtonText = "Download selected version",
            SecondaryButtonText = "None look right — search again",
            CloseButtonText = "Later",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootFrame.XamlRoot,
            IsPrimaryButtonEnabled = candidatePicker.SelectedItem is not null
        };
        candidatePicker.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = candidatePicker.SelectedItem is not null;

        try
        {
            _activeContentDialog = dialog;
            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.None) return false;
            var job = result == ContentDialogResult.Primary && candidatePicker.SelectedItem is ComboBoxItem { Tag: string candidateId }
                ? await _downloadClient.ApproveReviewAsync(review.Id, candidateId, cancellationToken)
                : await _downloadClient.RejectReviewAsync(review.Id, cancellationToken);
            StartFollowupJob(job);
            await RefreshOverviewAsync(cancellationToken);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return false; }
        catch (Exception exception)
        {
            if (RootFrame.Content is MainPage page) page.SetReviewFailure(exception.Message);
            return false;
        }
        finally { if (ReferenceEquals(_activeContentDialog, dialog)) _activeContentDialog = null; }
    }

    private async Task PromptNeedsCheckingAsync()
    {
        if (_isClosing) return;
        if (_connectionSettingsTask is not null || _isPromptingReviewQueue || _reviewDialogTask is not null || _reviewPromptCoordinator.IsDialogOpen)
        {
            _reviewPromptCoordinator.DeferPrompt();
            return;
        }
        if (RootFrame.Content is not MainPage page) return;
        _isPromptingReviewQueue = true;
        try
        {
            foreach (var review in page.MatchReviews.ToArray())
            {
                if (!_promptedReviewIds.Add(review.Id)) continue;
                var handled = await QueueReviewDialogAsync(review);
                if (!handled) break;
                if (_isClosing) break;
            }
        }
        finally
        {
            _isPromptingReviewQueue = false;
            if (!_isClosing && _reviewPromptCoordinator.TryTakeDeferredPrompt())
                _ = PromptNeedsCheckingAsync();
        }
    }

    private void OnWrongVersionRequested(object? sender, SpotifyPlaylistTrack track) => _ = ConfirmWrongVersionAsync(track);

    private async Task ConfirmWrongVersionAsync(SpotifyPlaylistTrack track)
    {
        var playlist = _selectedPlaylist;
        var revision = track.FileRevision;
        var options = (RootFrame.Content as MainPage)?.GetDownloadOptions();
        if (_isClosing || playlist is null || string.IsNullOrWhiteSpace(revision) || options is null ||
            _optionsSaveTask is not null || _folderPickerOpen || _connectionSettingsTask is not null) return;
        if (!_reviewPromptCoordinator.TryBeginDialog())
        {
            if (RootFrame.Content is MainPage busyPage) busyPage.SetReviewFailure("Finish the open review first, then try reporting this version again.");
            return;
        }
        var dialog = new ContentDialog
        {
            Title = "Try another version?",
            Content = $"The current file for {track.Artist} — {track.Title} will be moved into a ‘Rejected versions’ subfolder with its filename preserved. SpotifySeek will remember this choice and search again.",
            PrimaryButtonText = "Keep file and search again",
            CloseButtonText = "Keep current version",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootFrame.XamlRoot
        };
        try
        {
            _activeContentDialog = dialog;
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            var job = await _downloadClient.FlagWrongVersionAsync(track, playlist,
                options.FileTypePreference, revision, _windowLifetime.Token);
            track.Status = "searching";
            track.Percent = null;
            track.FileRevision = null;
            track.Message = "Checking the current file before searching again.";
            StartFollowupJob(job);
        }
        catch (OperationCanceledException) when (_windowLifetime.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (RootFrame.Content is MainPage page) page.SetReviewFailure(exception.Message);
        }
        finally
        {
            if (ReferenceEquals(_activeContentDialog, dialog)) _activeContentDialog = null;
            _reviewPromptCoordinator.CompleteDialog();
            if (!_isPromptingReviewQueue && !_isClosing && _reviewPromptCoordinator.TryTakeDeferredPrompt())
                _ = PromptNeedsCheckingAsync();
        }
    }

    private void StartFollowupJob(SpotifyWorkerJobSnapshot job)
    {
        var task = MonitorFollowupJobAsync(job, _windowLifetime.Token);
        _followupTasks.Add(task);
        _ = RemoveCompletedFollowupAsync(task);
    }

    private async Task RemoveCompletedFollowupAsync(Task task)
    {
        try { await task; }
        finally { _followupTasks.Remove(task); }
    }

    private async Task MonitorFollowupJobAsync(SpotifyWorkerJobSnapshot job, CancellationToken cancellationToken)
    {
        try
        {
            var finished = await _spotifyWorkerJobMonitor.WaitForCompletionAsync(job,
                (jobId, token) => _downloadClient.GetJobAsync(jobId, token),
                currentJob =>
                {
                    if (RootFrame.Content is MainPage page) page.ApplyJobSnapshot(currentJob, allowIndexFallback: false);
                },
                _ =>
                {
                    if (RootFrame.Content is MainPage page) page.SetActivityFailure("Status check for a review download failed. Retrying…");
                },
                cancellationToken, DispatchMonitorCallback);
            await RefreshOverviewAsync(cancellationToken);
            if (finished.State == "completed")
            {
                if (_downloadTask is null) await PromptNeedsCheckingAsync();
                else _reviewPromptCoordinator.DeferPrompt();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (!_isClosing && RootFrame.Content is MainPage page) page.SetReviewFailure(exception.Message);
        }
    }

    private void DispatchMonitorCallback(Action callback) => DispatcherQueue.TryEnqueue(() =>
    {
        if (!_isClosing) callback();
    });

    private async Task EnsureNativeWorkspaceLoadedAsync(CancellationToken cancellationToken)
    {
        if (_workspaceLoadTask is null)
        {
            var load = LoadNativeWorkspaceAsync(cancellationToken);
            _workspaceLoadTask = load;
            try { await load; }
            finally
            {
                if (ReferenceEquals(_workspaceLoadTask, load))
                    _workspaceLoadTask = null;
            }
            return;
        }
        await _workspaceLoadTask;
    }

    private async Task LoadNativeWorkspaceAsync(CancellationToken cancellationToken)
    {
        try
        {
            var settings = await _downloadClient.GetSettingsAsync(cancellationToken);
            var skips = await _downloadClient.GetSkippedSongsAsync(cancellationToken);
            SpotifyNativePreferences preferences;
            try { preferences = await _nativePreferencesStore.LoadAsync(cancellationToken); }
            catch (InvalidDataException exception)
            {
                preferences = new();
                if (RootFrame.Content is MainPage preferencesPage)
                    preferencesPage.SetDownloadOptionsFailure(exception.Message + " Choose options to replace it.");
            }
            _nativePreferences = preferences;
            ApplyDownloadSettings(settings);
            ApplySkipSnapshot(skips);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (RootFrame.Content is MainPage page)
                page.SetDownloadOptionsFailure(exception.Message);
        }
    }

    private void OnDownloadOptionsChanged(object? sender, SpotifyDownloadOptions options)
    {
        if (_isClosing || _downloadTask is not null || _optionsSaveTask is not null) return;
        _optionsSaveTask = SaveDownloadOptionsAsync(options, _windowLifetime.Token);
    }

    private async Task SaveDownloadOptionsAsync(SpotifyDownloadOptions options, CancellationToken cancellationToken)
    {
        await Task.Yield();
        var page = RootFrame.Content as MainPage;
        page?.SetDownloadSettingsEnabled(false);
        var previousPreferences = _nativePreferences;
        try
        {
            var preferences = new SpotifyNativePreferences(options.FileTypePreference, options.ExistingAction);
            await _nativePreferencesStore.SaveAsync(preferences, cancellationToken);
            var updated = await _downloadClient.UpdateSettingsAsync(parallelDownloads: options.ParallelDownloads,
                cancellationToken: cancellationToken);
            _nativePreferences = preferences;
            ApplyDownloadSettings(updated);
            await RefreshSelectedPreviewAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            try { await _nativePreferencesStore.SaveAsync(previousPreferences, cancellationToken); }
            catch (Exception) { }
            if (_workerSettings is { } previous) ApplyDownloadSettings(previous);
            page?.SetDownloadOptionsFailure(exception.Message);
        }
        finally
        {
            if (!_windowLifetime.IsCancellationRequested)
                page?.SetDownloadSettingsEnabled(true);
            _optionsSaveTask = null;
        }
    }

    private async void OnChooseDownloadFolderRequested(object? sender, EventArgs args)
    {
        if (_folderPickerOpen || _downloadTask is not null || _connectionSettingsTask is not null || _isClosing) return;
        _folderPickerOpen = true;
        var page = RootFrame.Content as MainPage;
        page?.SetFolderSelectionEnabled(false);
        try
        {
            var picker = new Windows.Storage.Pickers.FolderPicker();
            picker.FileTypeFilter.Add("*");
            var windowHandle = WinRT.Interop.WindowNative.GetWindowHandle(this);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, windowHandle);
            var selectedFolder = await picker.PickSingleFolderAsync();
            if (selectedFolder is null) return;
            await EnsureNativeWorkspaceLoadedAsync(_windowLifetime.Token);
            var updated = await _downloadClient.UpdateSettingsAsync(parentFolder: selectedFolder.Path,
                cancellationToken: _windowLifetime.Token);
            ApplyDownloadSettings(updated);
            await RefreshSelectedPreviewAsync(_windowLifetime.Token);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !_windowLifetime.IsCancellationRequested)
        {
            page?.SetDownloadOptionsFailure(exception.Message);
        }
        finally
        {
            _folderPickerOpen = false;
            if (!_windowLifetime.IsCancellationRequested) page?.SetFolderSelectionEnabled(true);
        }
    }

    private async void OnSkipTrackRequested(object? sender, SpotifyPlaylistTrack track, bool skipped)
    {
        if (_isClosing || !_skipMutations.Add(track.Uri)) return;
        try
        {
            var skipList = await _downloadClient.SetSkippedAsync(track, skipped, _windowLifetime.Token);
            ApplySkipSnapshot(skipList);
            if (_downloadTask is null)
                await RefreshSelectedPreviewAsync(_windowLifetime.Token);
        }
        catch (Exception exception)
        {
            try
            {
                var savedSkips = await _downloadClient.GetSkippedSongsAsync(_windowLifetime.Token);
                ApplySkipSnapshot(savedSkips);
            }
            catch (Exception) { }
            if (RootFrame.Content is MainPage failurePage)
                failurePage.SetSkipOperationFailure(exception.Message);
        }
        finally { _skipMutations.Remove(track.Uri); }
    }

    private async void OnCancelDownloadRequested(object? sender, EventArgs args)
    {
        var jobId = _activeDownloadJobId;
        if (string.IsNullOrWhiteSpace(jobId)) return;
        try
        {
            await _downloadClient.CancelAsync(jobId, _windowLifetime.Token);
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or InvalidOperationException)
        {
            if (!_windowLifetime.IsCancellationRequested && _activeDownloadJobId == jobId && RootFrame.Content is MainPage currentPage)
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
        await _spotifyTokenStore.SaveAsync(_spotifyToken, cancellationToken, _spotifyClientId);
        return _spotifyToken.AccessToken;
    }

    private async Task InvalidateSpotifySessionAsync(CancellationToken cancellationToken)
    {
        _spotifyToken = null;
        try { await _spotifyTokenStore.ClearAsync(cancellationToken); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private async Task StartNativeDecisionPumpAsync(HttpClient client, CancellationToken startupToken)
    {
        _nativeDecisionCancellation = CancellationTokenSource.CreateLinkedTokenSource(_windowLifetime.Token);
        var pump = new SpotifyNativeDecisionPump(client);
        _nativeDecisionTask = pump.RunAsync(_nativeDecisionCancellation.Token);
        try { await pump.Ready.WaitAsync(TimeSpan.FromSeconds(8), startupToken); }
        catch
        {
            await StopNativeDecisionPumpAsync();
            await _workerSupervisor.StopAsync();
            throw;
        }
    }

    private async Task StopNativeDecisionPumpAsync()
    {
        if (_nativeDecisionCancellation is not { } cancellation) return;
        cancellation.Cancel();
        try
        {
            if (_nativeDecisionTask is { } task) await task;
        }
        finally
        {
            cancellation.Dispose();
            _nativeDecisionCancellation = null;
            _nativeDecisionTask = null;
        }
    }

    private void OnWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose) return;
        args.Cancel = true;
        _isClosing = true;
        _activeContentDialog?.Hide();
        _overviewTimer?.Stop();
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
            await StopNativeDecisionPumpAsync();
            if (_workspaceLoadTask is not null)
                await _workspaceLoadTask;
            if (_nativeEngine is not null)
                await _nativeEngine.DisposeAsync();
            if (_spotifyTask is not null)
                await _spotifyTask;
            if (_playlistTask is not null)
                await _playlistTask;
            if (_downloadTask is not null)
                await _downloadTask;
            if (_optionsSaveTask is not null)
                await _optionsSaveTask;
            if (_connectionSettingsTask is not null)
                await _connectionSettingsTask;
            while (_followupTasks.Count > 0)
                await Task.WhenAll(_followupTasks.ToArray());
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
                _workerDataLease?.Dispose();
                ((App)Application.Current).WorkerHttpClient.Dispose();
                _windowLifetime.Dispose();
            }
        }
    }

    private sealed class SpotifyReconnectRequiredException : Exception { }
}
