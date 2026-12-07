#if DEBUG
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using SpotifySeek.Native.Core;

namespace SpotifySeek_Native;

public sealed partial class MainWindow
{
    private const string FixtureClientId = "fixture-desktop-client";
    private readonly bool _playlistRecoverySmoke;
    private readonly PlaylistSmokeHandler? _playlistSmoke;

    private async Task InitialisePlaylistSmokeAsync(MainPage page)
    {
        await Task.Yield();
        page.SetSmokeTestMode();
        try
        {
            var cancellationToken = _windowLifetime.Token;
            var marker = Path.Combine(_dataPaths.Root, "spotify-approval-fixture.txt");
            var relativeRoot = Path.GetRelativePath(Path.GetTempPath(), _dataPaths.Root);
            if (!relativeRoot.StartsWith("SpotifySeek-native-smoke-", StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(marker) || (await File.ReadAllTextAsync(marker, cancellationToken)).Trim() != "synthetic only")
                throw new InvalidOperationException("Spotify smoke tests require an explicitly marked temporary data directory.");

            if (File.Exists(_dataPaths.EncryptedCredentials))
                throw new InvalidOperationException("Spotify smoke tests may only use synthetic connection settings.");
            if (!File.Exists(_dataPaths.NativeConnectionSettings))
                await _connectionSettingsStore.SaveAsync(new(FixtureClientId, "fixture-user", "fixture-password"), cancellationToken);
            var settings = await _connectionSettingsStore.LoadAsync(cancellationToken);
            if (settings?.SpotifyClientId != FixtureClientId)
                throw new InvalidOperationException("Spotify smoke tests may only use synthetic connection settings.");
            _spotifyClientId = settings.SpotifyClientId;
            if (_playlistRecoverySmoke)
            {
                _spotifyToken = new("fixture-old-token", null, DateTimeOffset.UtcNow.AddHours(1), "Bearer", "playlist-read-private");
                page.SetSpotifyTokenRestored();
                OnSpotifyConnectRequested(this, EventArgs.Empty);
            }
            else
            {
                await RestoreSavedSpotifySignInAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException) when (_windowLifetime.IsCancellationRequested) { }
        catch (Exception exception)
        {
            page.SetWorkerFailure(exception.Message);
        }
        finally { _startupTask = null; }
    }

    private sealed class PlaylistSmokeHandler(string dataRoot, bool recoveryFixture, bool holdApproval,
        bool inProcessFixture = false) : HttpMessageHandler
    {
        private string? _challenge;
        private string? _redirect;
        private int _approvalAttempts;
        private int _oldPlaylistReads;
        private int _availablePlaylistReads;

        public async Task<bool> OpenApprovalAsync(Uri authorizationUri, CancellationToken cancellationToken)
        {
            var request = HttpUtility.ParseQueryString(authorizationUri.Query);
            var scopes = (request["scope"] ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (authorizationUri.GetLeftPart(UriPartial.Path) != "https://accounts.spotify.com/authorize" ||
                request["client_id"] != FixtureClientId || request["response_type"] != "code" ||
                request["code_challenge_method"] != "S256" || string.IsNullOrEmpty(request["state"]) ||
                string.IsNullOrEmpty(request["code_challenge"]) ||
                !new[] { "playlist-read-private", "playlist-read-collaborative", "user-library-read" }.All(scopes.Contains) ||
                !Uri.TryCreate(request["redirect_uri"], UriKind.Absolute, out var redirect) ||
                redirect.Scheme != Uri.UriSchemeHttp || redirect.Host != "127.0.0.1" || redirect.IsDefaultPort ||
                redirect.PathAndQuery != "/" || redirect.UserInfo.Length != 0 || redirect.Fragment.Length != 0)
                throw new InvalidOperationException("The app did not open the expected PKCE approval request.");

            if (holdApproval)
            {
                await File.WriteAllTextAsync(Path.Combine(dataRoot, "fixture-approval-started.txt"), "waiting", cancellationToken);
                return true;
            }

            _challenge = request["code_challenge"];
            _redirect = redirect.AbsoluteUri;
            var deny = !recoveryFixture && !inProcessFixture && ++_approvalAttempts == 1;
            using var loopback = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });
            if (!deny)
            {
                using var invalidState = await loopback.GetAsync(new Uri(redirect, "?code=fixture-code&state=incorrect"), cancellationToken);
                if (invalidState.StatusCode != HttpStatusCode.BadRequest)
                    throw new InvalidOperationException("Spotify sign-in accepted an unexpected callback state.");
            }

            var result = deny ? "error=access_denied" : "code=fixture-code";
            var responseUri = new Uri(redirect, "?" + result + "&state=" + Uri.EscapeDataString(request["state"]!));
            using var response = await loopback.GetAsync(responseUri, cancellationToken);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException("The app rejected the synthetic Spotify callback.");
            return true;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.RequestUri?.AbsoluteUri == "https://accounts.spotify.com/api/token")
            {
                var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
                var fields = HttpUtility.ParseQueryString(body);
                var verifier = fields["code_verifier"] ?? "";
                var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
                    .TrimEnd('=').Replace('+', '-').Replace('/', '_');
                if (request.Method != HttpMethod.Post || fields.Count != 5 ||
                    fields["client_id"] != FixtureClientId || fields["grant_type"] != "authorization_code" ||
                    fields["code"] != "fixture-code" || _redirect is null || fields["redirect_uri"] != _redirect ||
                    _challenge is null || challenge != _challenge)
                    return Reply(HttpStatusCode.BadRequest, "{}");

                _challenge = null;
                return Reply(HttpStatusCode.OK, """
                    {"access_token":"fixture-new-token","refresh_token":"fixture-refresh-token","token_type":"Bearer","expires_in":3600,
                     "scope":"playlist-read-private playlist-read-collaborative user-library-read"}
                    """);
            }
            var token = request.Headers.Authorization?.Parameter;
            var route = request.RequestUri?.AbsolutePath;
            return route switch
            {
                "/v1/me/playlists" when token == "fixture-old-token" && ++_oldPlaylistReads == 2 =>
                    Reply(HttpStatusCode.TooManyRequests, """{"error":{"reason":"QUOTA_EXCEEDED"}}"""),
                "/v1/me/playlists" when token is "fixture-old-token" or "fixture-new-token" =>
                    Reply(HttpStatusCode.OK, """
                        {"total":3,"next":null,"items":[
                          {"id":"empty","name":"Empty playlist","items":{"total":0}},
                          {"id":"metadata-only","name":"Metadata only"},
                          {"id":"fixture","name":"Available playlist","items":{"total":1}}
                        ]}
                        """),
                "/v1/playlists/metadata-only/items" or "/v1/me/tracks" when token == "fixture-old-token" =>
                    Reply(HttpStatusCode.Forbidden, "{}"),
                "/v1/me/tracks" when inProcessFixture && token == "fixture-new-token" => Reply(HttpStatusCode.OK, """
                    {"total":2,"next":null,"items":[
                        {"track":{"type":"track","uri":"spotify:track:readyfixture","name":"Ready fixture song","duration_ms":210000,
                            "artists":[{"name":"Fixture Artist"}]}},
                        {"track":{"type":"track","uri":"spotify:track:heldfixture","name":"Held fixture song","duration_ms":210000,
                            "artists":[{"name":"Fixture Artist"}]}}
                    ]}
                    """),
                "/v1/me/tracks" when token == "fixture-new-token" => Reply(HttpStatusCode.OK, """
                    {"total":1,"next":null,"items":[{"track":{"type":"track","uri":"spotify:track:likedfixture","name":"Newly available liked song","artists":[{"name":"Fixture artist"}]}}]}
                    """),
                "/v1/playlists/fixture/items" when ++_availablePlaylistReads == 1 => Reply(HttpStatusCode.TooManyRequests, "{}"),
                "/v1/playlists/fixture/items" => Reply(HttpStatusCode.OK, """
                    {"total":1,"next":null,"items":[{"item":{"type":"track","uri":"spotify:track:availablefixture","name":"Available fixture song","artists":[{"name":"Fixture artist"}]}}]}
                    """),
                _ => Reply(HttpStatusCode.BadRequest, "{}")
            };
        }

        private static HttpResponseMessage Reply(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
#endif
