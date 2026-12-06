using System.Net;
using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests;

[TestClass]
public sealed class SpotifyWorkerApiClientTests
{
    [TestMethod]
    public async Task PreviewPostsLatestPlaylistTracksAndReturnsLocalFileStates()
    {
        string? path = null;
        string? payload = null;
        var client = CreateClient((request, body) =>
        {
            path = request.RequestUri!.PathAndQuery;
            payload = body;
            return """{"directory":"C:\\Music\\Set","rows":[{"id":"0","state":"exists","percent":100,"message":"Already in folder"}]}""";
        });
        var playlist = new SpotifyPlaylist("playlist-id", "Set", "owner", false, 1);

        var preview = await client.PreviewAsync(playlist, [new SpotifyPlaylistTrack("spotify:track:1", "Artist", "Title", "Album", 180000)], ".mp3");

        Assert.AreEqual("/playlist/preview", path);
        Assert.IsNotNull(payload);
        Assert.IsTrue(payload.Contains("\"artist\":\"Artist\"", StringComparison.Ordinal));
        Assert.IsTrue(payload.Contains("\"uri\":\"spotify:track:1\"", StringComparison.Ordinal));
        Assert.IsTrue(payload.Contains("\"existingAction\":\"copy\"", StringComparison.Ordinal));
        Assert.AreEqual("C:\\Music\\Set", preview.Directory);
        Assert.AreEqual("exists", preview.Rows[0].State);
        Assert.AreEqual(100, preview.Rows[0].Percent);
    }

    [TestMethod]
    public async Task StartSendsBatchLimitsAndMapsReturnedJob()
    {
        string? path = null;
        string? payload = null;
        var client = CreateClient((request, body) =>
        {
            path = request.RequestUri!.PathAndQuery;
            payload = body;
            return """{"message":"started","job":{"id":"job-123","playlistId":"__liked_songs__","playlistName":"Liked Songs","state":"running","total":1,"processed":0,"tracks":[{"id":"0","state":"searching","percent":null,"message":"Searching"}]}}""";
        });
        var playlist = new SpotifyPlaylist(SpotifyWebApiClient.LikedSongsId, "Liked Songs", string.Empty, false, 1, IsLikedSongs: true);

        var job = await client.StartDownloadAsync(playlist, [new SpotifyPlaylistTrack("spotify:track:1", "Artist", "Title", "Album", 180000)], ".flac", 10);

        Assert.AreEqual("/download", path);
        Assert.IsNotNull(payload);
        Assert.IsTrue(payload.Contains("\"playlistId\":\"__liked_songs__\"", StringComparison.Ordinal));
        Assert.IsTrue(payload.Contains("\"parallelDownloads\":10", StringComparison.Ordinal));
        Assert.IsTrue(payload.Contains("\"fileTypePreference\":\".flac\"", StringComparison.Ordinal));
        Assert.AreEqual("job-123", job.Id);
        Assert.AreEqual("running", job.State);
        Assert.AreEqual("searching", job.Tracks[0].State);
    }

    [TestMethod]
    public async Task ReadsJobSnapshotsAndReturnsNullWhenTheJobHasFallenOutOfStatusHistory()
    {
        var client = CreateClient((request, _) => request.RequestUri!.AbsolutePath == "/status"
            ? """{"jobs":[{"id":"job-123","playlistId":"playlist","playlistName":"Set","state":"completed","total":1,"processed":1,"tracks":[{"id":"0","state":"complete","percent":100}]}]}"""
            : "{}", HttpMethod.Get);

        var job = await client.GetJobAsync("job-123");
        var missing = await client.GetJobAsync("old-job");

        Assert.IsNotNull(job);
        Assert.AreEqual("completed", job.State);
        Assert.AreEqual(1, job.Processed);
        Assert.AreEqual(100, job.Tracks[0].Percent);
        Assert.IsNull(missing);
    }

    [TestMethod]
    public async Task ReadsExistingDownloadLocationAndParallelismFromTheWorker()
    {
        var client = CreateClient((request, _) => request.RequestUri!.AbsolutePath == "/settings"
            ? """{"parentFolder":"C:\\Users\\Example\\Music","parallelDownloads":10}"""
            : "{}", HttpMethod.Get);

        var settings = await client.GetSettingsAsync();

        Assert.AreEqual("C:\\Users\\Example\\Music", settings.ParentFolder);
        Assert.AreEqual(10, settings.ParallelDownloads);
    }

    [TestMethod]
    public async Task CancelUsesEscapedJobPath()
    {
        string? path = null;
        var client = CreateClient((request, _) => { path = request.RequestUri!.PathAndQuery; return "{}"; });
        await client.CancelAsync("job / 1");
        Assert.AreEqual("/jobs/job%20%2F%201/cancel", path);
    }

    [TestMethod]
    public async Task RejectsUnsupportedFormatAndParallelLimitBeforeCallingWorker()
    {
        var calls = 0;
        var client = CreateClient((_, _) => { calls++; return "{}"; });
        var playlist = new SpotifyPlaylist("playlist", "Set", "owner", false, 1);
        var tracks = new[] { new SpotifyPlaylistTrack("spotify:track:1", "Artist", "Title", "Album", 180000) };

        await Assert.ThrowsExactlyAsync<ArgumentException>(() => client.PreviewAsync(playlist, tracks, ".wav"));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => client.StartDownloadAsync(playlist, tracks, ".mp3", 21));
        Assert.AreEqual(0, calls);
    }

    [TestMethod]
    public async Task SurfacesWorkerValidationErrorsWithoutExposingRequestCredentials()
    {
        var client = new SpotifyWorkerApiClient(new HttpClient(new DelegateHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict)
            {
                Content = new StringContent("""{"error":"This playlist already has a running batch."}""")
            }))));
        var playlist = new SpotifyPlaylist("playlist", "Set", "owner", false, 1);

        var error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => client.StartDownloadAsync(
            playlist, [new SpotifyPlaylistTrack("spotify:track:1", "Artist", "Title", "Album", 180000)], ".mp3", 10));

        Assert.AreEqual(HttpStatusCode.Conflict, error.StatusCode);
        Assert.AreEqual("This playlist already has a running batch.", error.Message);
        Assert.IsFalse(error.Message.Contains("token", StringComparison.OrdinalIgnoreCase));
    }

    private static SpotifyWorkerApiClient CreateClient(Func<HttpRequestMessage, string, string> response, HttpMethod? method = null) =>
        new(new HttpClient(new DelegateHandler(async (request, cancellationToken) =>
        {
            var body = string.Empty;
            if (request.Content is not null)
            {
                using var bodyReader = new StreamReader(await request.Content.ReadAsStreamAsync(cancellationToken));
                body = await bodyReader.ReadToEndAsync(cancellationToken);
            }
            if (method is not null) Assert.AreEqual(method, request.Method);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response(request, body), System.Text.Encoding.UTF8, "application/json") };
        })));

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}
