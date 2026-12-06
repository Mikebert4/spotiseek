#if DEBUG
using System.Net;
using System.Text;
using SpotifySeek.Native.Core;

namespace SpotifySeek_Native;

public sealed partial class MainWindow
{
    private readonly bool _playlistSmokeActive;

    private void InitialisePlaylistSmoke(MainPage page)
    {
        page.SetSmokeTestMode();
        _spotifyToken = new("fixture-old-token", null, DateTimeOffset.UtcNow.AddHours(1), "Bearer", "playlist-read-private");
        page.SetSpotifyTokenRestored();
        OnSpotifyConnectRequested(this, EventArgs.Empty);
    }

    private static SpotifyOAuthToken ApproveSyntheticSpotify(string[] scopes)
    {
        if (!scopes.Contains("user-library-read", StringComparer.Ordinal))
            throw new InvalidOperationException("The approval did not request the library scope.");
        return new("fixture-new-token", null, DateTimeOffset.UtcNow.AddHours(1), "Bearer", string.Join(' ', scopes));
    }

    private static SpotifyWebApiClient CreatePlaylistSmokeClient() => new(new HttpClient(new PlaylistSmokeHandler()));

    private sealed class PlaylistSmokeHandler : HttpMessageHandler
    {
        private int _oldPlaylistReads;
        private int _availablePlaylistReads;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var token = request.Headers.Authorization?.Parameter;
            var route = request.RequestUri?.AbsolutePath;
            var response = route switch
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
                "/v1/me/tracks" when token == "fixture-new-token" => Reply(HttpStatusCode.OK, """
                    {"total":1,"next":null,"items":[{"track":{"type":"track","uri":"spotify:track:likedfixture","name":"Newly available liked song","artists":[{"name":"Fixture artist"}]}}]}
                    """),
                "/v1/playlists/fixture/items" when ++_availablePlaylistReads == 1 => Reply(HttpStatusCode.TooManyRequests, "{}"),
                "/v1/playlists/fixture/items" => Reply(HttpStatusCode.OK, """
                    {"total":1,"next":null,"items":[{"item":{"type":"track","uri":"spotify:track:availablefixture","name":"Available fixture song","artists":[{"name":"Fixture artist"}]}}]}
                    """),
                _ => Reply(HttpStatusCode.BadRequest, "{}")
            };
            return Task.FromResult(response);
        }

        private static HttpResponseMessage Reply(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
#endif
