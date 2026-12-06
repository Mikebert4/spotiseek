using System.Net;
using System.Text.Json;
using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests;

[TestClass]
public sealed class SpotifyWebApiClientTests
{
    [TestMethod]
    public async Task ListsCurrentUserPlaylistsUsingCurrentPagedEndpoint()
    {
        var requests = new List<string>();
        var handler = new DelegateHandler((request, _) =>
        {
            requests.Add(request.RequestUri!.AbsoluteUri);
            Assert.AreEqual("Bearer synthetic-token", request.Headers.Authorization!.ToString());
            var offset = int.Parse(request.RequestUri.Query.Split("offset=")[1]);
            var firstPageItems = Enumerable.Range(0, 50).Select(index => new
            {
                id = index == 0 ? "owned" : index == 1 ? "collab" : "filler-" + index,
                name = index == 0 ? "Owned" : index == 1 ? "Collaborative" : "Filler",
                owner = new { id = index == 1 ? "other" : "me" },
                collaborative = index == 1,
                items = new { total = index == 0 ? 12 : index == 1 ? 3 : 0 }
            }).ToArray();
            var page = offset == 0
                ? JsonSerializer.Serialize(new { total = 51, items = firstPageItems })
                : """{"total":51,"items":[{"id":"followed","name":"Followed","owner":{"id":"other"},"collaborative":false,"items":{"total":8}}]}""";
            return Task.FromResult(Json(HttpStatusCode.OK, page));
        });
        var playlists = await new SpotifyWebApiClient(new HttpClient(handler)).GetCurrentUserPlaylistsAsync("synthetic-token");

        Assert.AreEqual(2, requests.Count);
        Assert.IsTrue(requests[0].StartsWith("https://api.spotify.com/v1/me/playlists?", StringComparison.Ordinal));
        Assert.IsTrue(requests[0].Contains("limit=50&offset=0", StringComparison.Ordinal));
        Assert.IsTrue(requests[1].Contains("limit=50&offset=50", StringComparison.Ordinal));
        Assert.AreEqual(51, playlists.Count);
        Assert.AreEqual("owned", playlists[0].Id);
        Assert.AreEqual(12, playlists[0].ItemCount);
        Assert.IsTrue(playlists[1].IsCollaborative);
        Assert.AreEqual("other", playlists[50].OwnerId);
    }

    [TestMethod]
    public async Task FetchesCurrentPlaylistItemsAndMapsOnlyAvailableTracks()
    {
        string? requestedUri = null;
        var handler = new DelegateHandler((request, _) =>
        {
            requestedUri = request.RequestUri!.AbsoluteUri;
            return Task.FromResult(Json(HttpStatusCode.OK, """
                {"total":3,"items":[
                  {"item":{"type":"track","uri":"spotify:track:one","name":"First","artists":[{"name":"Artist A"},{"name":"Artist B"}],"album":{"name":"Record"},"duration_ms":201000}},
                  {"item":null},
                  {"item":{"type":"episode","uri":"spotify:episode:two","name":"Podcast","artists":[]}}
                ]}
                """));
        });
        var tracks = await new SpotifyWebApiClient(new HttpClient(handler)).GetPlaylistItemsAsync("synthetic-token", "playlist-123");

        Assert.IsNotNull(requestedUri);
        Assert.IsTrue(requestedUri.Contains("/v1/playlists/playlist-123/items?", StringComparison.Ordinal));
        Assert.IsFalse(requestedUri.Contains("/tracks?", StringComparison.Ordinal));
        Assert.AreEqual(1, tracks.Count);
        Assert.AreEqual("spotify:track:one", tracks[0].Uri);
        Assert.AreEqual("Artist A, Artist B", tracks[0].Artist);
        Assert.AreEqual("First", tracks[0].Title);
        Assert.AreEqual("Record", tracks[0].Album);
        Assert.AreEqual(201000, tracks[0].DurationMs);
    }

    [TestMethod]
    public async Task ReportsForbiddenPlaylistAsAnExplicitApiError()
    {
        var client = new SpotifyWebApiClient(new HttpClient(new DelegateHandler((_, _) =>
            Task.FromResult(Json(HttpStatusCode.Forbidden, """{"error":{"status":403}}""")))));

        var error = await Assert.ThrowsExactlyAsync<SpotifyApiException>(() =>
            client.GetPlaylistItemsAsync("synthetic-token", "playlist-123"));
        Assert.AreEqual(HttpStatusCode.Forbidden, error.StatusCode);
        Assert.IsFalse(error.Message.Contains("synthetic-token", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task AnOmittedPlaylistCountIsDistinctFromAnEmptyPlaylist()
    {
        using var http = new HttpClient(new DelegateHandler((_, _) => Task.FromResult(Json(HttpStatusCode.OK, """
            {"total":4,"next":null,"items":[
              {"id":"limited","name":"Metadata only","owner":{"id":"another"}},
              {"id":"empty","name":"Empty owned playlist","items":{"total":0}},
              {"id":"older","name":"Legacy metadata","tracks":{"total":4}},
              {"id":"null-count","name":"Unavailable count","items":null}
            ]}
            """))));
        var playlists = await new SpotifyWebApiClient(http).GetCurrentUserPlaylistsAsync("synthetic-token");
        CollectionAssert.AreEqual(new int?[] { null, 0, 4, null }, playlists.Select(playlist => playlist.ItemCount).ToArray());
        Assert.AreEqual("empty", playlists[1].Id);
    }

    [TestMethod]
    public async Task UsesTheDocumentedNextOffsetAndStopsOnNullEvenIfTheCountHasChanged()
    {
        var visited = new List<string>();
        using var http = new HttpClient(new DelegateHandler((request, _) =>
        {
            visited.Add(request.RequestUri!.Query);
            return Task.FromResult(Json(HttpStatusCode.OK, visited.Count == 1 ? """
                {"total":60,"next":"https://api.spotify.com/v1/me/tracks?offset=50&limit=50","items":[
                  {"track":null},
                  {"track":{"type":"track","uri":"spotify:local:artist:album:local:120","name":"Local file","artists":[{"name":"Fixture"}]}}
                ]}
                """ : """
                {"total":75,"next":null,"items":[
                  {"track":{"type":"track","uri":"spotify:track:latestfixture","name":"Latest fixture","artists":[{"name":"Fixture"}]}}
                ]}
                """));
        }));
        var tracks = await new SpotifyWebApiClient(http).GetSavedTracksAsync("synthetic-token");
        CollectionAssert.AreEqual(new[] { "?limit=50&offset=0", "?limit=50&offset=50" }, visited);
        Assert.AreEqual("spotify:track:latestfixture", tracks.Single().Uri);
    }

    [TestMethod]
    [DataRow("https://example.test/v1/me/tracks?offset=50")]
    [DataRow("https://api.spotify.com/v1/me/playlists?offset=50")]
    [DataRow("https://api.spotify.com/v1/me/tracks?offset=0")]
    [DataRow("https://api.spotify.com/v1/me/tracks?offset=100001")]
    public async Task RejectsInvalidPaginationWithoutSendingAnotherRequest(string next)
    {
        var calls = 0;
        using var http = new HttpClient(new DelegateHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { total = 100, next, items = Array.Empty<object>() })));
        }));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => new SpotifyWebApiClient(http).GetSavedTracksAsync("synthetic-token"));
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RateLimitWaitAppliesToOtherReadsUntilSpotifyAllowsAnotherRequest(bool useDate)
    {
        var time = new TestClock();
        var calls = 0;
        using var http = new HttpClient(new DelegateHandler((_, _) =>
        {
            if (++calls > 1) return Task.FromResult(Json(HttpStatusCode.OK, """{"total":0,"items":[],"next":null}"""));
            var response = Json(HttpStatusCode.TooManyRequests, "{}");
            response.Headers.RetryAfter = useDate ? new(time.UtcNow.AddSeconds(4)) : new(TimeSpan.FromSeconds(4));
            return Task.FromResult(response);
        }));
        var client = new SpotifyWebApiClient(http, time);
        var limited = await Assert.ThrowsExactlyAsync<SpotifyApiException>(() => client.GetSavedTracksAsync("synthetic-token"));
        Assert.AreEqual(HttpStatusCode.TooManyRequests, limited.StatusCode);
        StringAssert.Contains(limited.Message, "4 seconds");
        time.UtcNow = time.UtcNow.AddSeconds(3);
        var blocked = await Assert.ThrowsExactlyAsync<SpotifyApiException>(() => client.GetPlaylistItemsAsync("synthetic-token", "playlist"));
        StringAssert.Contains(blocked.Message, "1 second");
        Assert.AreEqual(1, calls);
        time.UtcNow = time.UtcNow.AddSeconds(1);
        Assert.AreEqual(0, (await client.GetPlaylistItemsAsync("synthetic-token", "playlist")).Count);
        Assert.AreEqual(2, calls);
    }

    [TestMethod]
    public async Task QuotaReasonIsDisplayedWithoutEchoingTheServiceErrorBody()
    {
        var calls = 0;
        using var http = new HttpClient(new DelegateHandler((_, _) =>
        {
            calls++;
            var response = Json(HttpStatusCode.TooManyRequests, """
                {"error":{"status":429,"reason":"QUOTA_EXCEEDED","message":"synthetic-private-message"}}
                """);
            response.Headers.RetryAfter = new(TimeSpan.FromMinutes(1));
            return Task.FromResult(response);
        }));
        var client = new SpotifyWebApiClient(http, new TestClock());
        var limited = await Assert.ThrowsExactlyAsync<SpotifyApiException>(() => client.GetCurrentUserPlaylistsAsync("synthetic-token"));
        Assert.AreEqual(HttpStatusCode.TooManyRequests, limited.StatusCode);
        StringAssert.Contains(limited.Message, "request quota is exhausted");
        Assert.IsFalse(limited.Message.Contains("synthetic-private-message", StringComparison.Ordinal));
        var blocked = await Assert.ThrowsExactlyAsync<SpotifyApiException>(() => client.GetSavedTracksAsync("synthetic-token"));
        Assert.AreEqual(limited.Message, blocked.Message);
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public async Task FetchesSavedTracksFromCurrentLibraryEndpointAndSkipsUnavailableItems()
    {
        string? requestedUri = null;
        var handler = new DelegateHandler((request, _) =>
        {
            requestedUri = request.RequestUri!.AbsoluteUri;
            return Task.FromResult(Json(HttpStatusCode.OK, """
                {"total":3,"items":[
                  {"track":{"type":"track","uri":"spotify:track:saved","name":"Saved Song","artists":[{"name":"Saved Artist"}],"album":{"name":"Saved Album"},"duration_ms":190000}},
                  {"track":null},
                  {"track":{"type":"episode","uri":"spotify:episode:ignored","name":"Episode","artists":[]}}
                ]}
                """));
        });
        var tracks = await new SpotifyWebApiClient(new HttpClient(handler)).GetSavedTracksAsync("synthetic-token");

        Assert.IsNotNull(requestedUri);
        Assert.IsTrue(requestedUri.StartsWith("https://api.spotify.com/v1/me/tracks?", StringComparison.Ordinal));
        Assert.IsTrue(requestedUri.Contains("limit=50&offset=0", StringComparison.Ordinal));
        Assert.AreEqual(1, tracks.Count);
        Assert.AreEqual("spotify:track:saved", tracks[0].Uri);
        Assert.AreEqual("Saved Artist", tracks[0].Artist);
        Assert.AreEqual("Saved Song", tracks[0].Title);
        Assert.AreEqual(190000, tracks[0].DurationMs);
    }

    [TestMethod]
    public async Task SelectedLikedSongsUsesSavedTracksEndpointWhileOtherSelectionsUsePlaylistItems()
    {
        var requestedPaths = new List<string>();
        var handler = new DelegateHandler((request, _) =>
        {
            requestedPaths.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(Json(HttpStatusCode.OK, """{"total":0,"items":[]}"""));
        });
        var client = new SpotifyWebApiClient(new HttpClient(handler));
        var likedSongs = new SpotifyPlaylist(SpotifyWebApiClient.LikedSongsId, "Liked Songs", string.Empty, false, 0, IsLikedSongs: true);
        var playlist = new SpotifyPlaylist("playlist-id", "Playlist", "owner-id", false, 0);

        await client.GetTracksForSelectionAsync("synthetic-token", likedSongs);
        await client.GetTracksForSelectionAsync("synthetic-token", playlist);

        CollectionAssert.AreEqual(new[]
        {
            "/v1/me/tracks",
            "/v1/playlists/playlist-id/items"
        }, requestedPaths);
    }

    [TestMethod]
    public async Task RejectsInvalidPlaylistIdsBeforeSendingARequest()
    {
        var called = false;
        var client = new SpotifyWebApiClient(new HttpClient(new DelegateHandler((_, _) =>
        {
            called = true;
            return Task.FromResult(Json(HttpStatusCode.OK, """{"total":0,"items":[]}"""));
        })));

        await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
            client.GetPlaylistItemsAsync("synthetic-token", "../not-a-playlist"));
        Assert.IsFalse(called);
    }

    [TestMethod]
    public async Task FailsClearlyOnMalformedPageData()
    {
        var client = new SpotifyWebApiClient(new HttpClient(new DelegateHandler((_, _) =>
            Task.FromResult(Json(HttpStatusCode.OK, """{"total":"many","items":[]}""")))));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            client.GetCurrentUserPlaylistsAsync("synthetic-token"));
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
    };

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}
