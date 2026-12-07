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
    public async Task UpdatesTheSavedLocationAndConcurrencyWithoutChangingTheAudioDefaults()
    {
        string? path = null;
        string? payload = null;
        var client = CreateClient((request, body) =>
        {
            path = request.RequestUri!.PathAndQuery;
            payload = body;
            return """{"version":1,"revision":17,"parentFolder":"D:\\Music","parallelDownloads":8}""";
        }, HttpMethod.Put);

        var result = await client.UpdateSettingsAsync(new SpotifyWorkerSettings("D:\\Music", 8, 16));

        Assert.AreEqual("/settings", path);
        Assert.IsNotNull(payload);
        Assert.IsTrue(payload.Contains("\"parentFolder\":\"D:\\\\Music\"", StringComparison.Ordinal));
        Assert.IsTrue(payload.Contains("\"parallelDownloads\":8", StringComparison.Ordinal));
        Assert.AreEqual(17, result.Revision);
    }

    [TestMethod]
    public async Task AChangeToOneSettingOmitsTheOtherFromThePatch()
    {
        var payloads = new List<string>();
        ISpotifyDownloadClient client = CreateClient((request, body) =>
        {
            Assert.AreEqual("/settings", request.RequestUri!.AbsolutePath);
            payloads.Add(body);
            return """{"parentFolder":"D:\\Music","parallelDownloads":8}""";
        }, HttpMethod.Put);

        await client.UpdateSettingsAsync(parallelDownloads: 8);
        await client.UpdateSettingsAsync(parentFolder: @"D:\Music");

        CollectionAssert.AreEqual(new[] { """{"parallelDownloads":8}""", """{"parentFolder":"D:\\Music"}""" }, payloads);
    }

    [TestMethod]
    public async Task ReadsExistingSkippedSongEntriesWithoutDroppingTheirDisplayMetadata()
    {
        var client = CreateClient((request, _) =>
        {
            Assert.AreEqual("/skips", request.RequestUri!.PathAndQuery);
            return """{"revision":-7,"tracks":[{"uri":"spotify:track:1","artist":"Artist","title":"Song","skippedAt":"2026-12-06T10:00:00Z"}]}""";
        }, HttpMethod.Get);

        var tracks = await client.GetSkippedSongsAsync();

        Assert.AreEqual(-7, tracks.Revision);
        Assert.AreEqual(1, tracks.Tracks.Count);
        Assert.AreEqual("spotify:track:1", tracks.Tracks[0].Uri);
        Assert.AreEqual("Artist", tracks.Tracks[0].Artist);
        Assert.AreEqual("Song", tracks.Tracks[0].Title);
        Assert.AreEqual("2026-12-06T10:00:00Z", tracks.Tracks[0].SkippedAt);
    }

    [TestMethod]
    public async Task SkipAndUnskipSendTheSameTrackIdentityAndReturnThePersistedList()
    {
        var requestBodies = new List<string>();
        var client = CreateClient((request, body) =>
        {
            Assert.AreEqual("/skips", request.RequestUri!.PathAndQuery);
            requestBodies.Add(body);
            return body.Contains("\"skipped\":true", StringComparison.Ordinal)
                ? """{"revision":10,"tracks":[{"uri":"spotify:track:1","artist":"Artist","title":"Song","skippedAt":"now"}]}"""
                : """{"revision":11,"tracks":[]}""";
        }, HttpMethod.Put);
        var track = new SpotifyPlaylistTrack("spotify:track:1", "Artist", "Song", "Album", 180000);

        var skipped = await client.SetSkippedAsync(track, true);
        var unskipped = await client.SetSkippedAsync(track, false);

        Assert.AreEqual(10, skipped.Revision);
        Assert.AreEqual(1, skipped.Tracks.Count);
        Assert.AreEqual("spotify:track:1", skipped.Tracks[0].Uri);
        Assert.AreEqual(11, unskipped.Revision);
        Assert.AreEqual(0, unskipped.Tracks.Count);
        Assert.AreEqual(2, requestBodies.Count);
        Assert.IsTrue(requestBodies[0].Contains("\"skipped\":true", StringComparison.Ordinal));
        Assert.IsTrue(requestBodies[1].Contains("\"skipped\":false", StringComparison.Ordinal));
        Assert.IsTrue(requestBodies.All(body => body.Contains("\"artist\":\"Artist\"", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task OverviewReadsJobsReviewsCandidatesAndSanitisedActivity()
    {
        var client = CreateClient((_, _) => """{"startedAt":"2026-12-06T09:00:00Z","jobs":[{"id":"job-1","playlistId":"set-1","playlistName":"Set","state":"completed","total":1,"processed":1,"tracks":[{"id":"0","uri":"spotify:track:1","state":"complete","percent":100,"fileRevision":"5:123.5"}]}],"matchReviews":[{"id":"review-1","uri":"spotify:track:2","artist":"Artist","title":"Song","playlistId":"set-1","playlistName":"Set","preference":".mp3","directory":"C:\\Music\\Set","createdAt":"2026-12-06T10:00:00Z","candidates":[{"id":"candidate-1","file":"Artist - Song.mp3","duration":182.5,"score":86,"reason":"Title and duration match"}]}],"logs":[{"id":12,"timestamp":"2026-12-06T10:00:01Z","level":"success","message":"Set: complete","jobId":"job-1"}]}""", HttpMethod.Get);

        var overview = await client.GetOverviewAsync();

        Assert.AreEqual("2026-12-06T09:00:00Z", overview.StartedAt);
        Assert.AreEqual(1, overview.Jobs.Count);
        Assert.AreEqual("spotify:track:1", overview.Jobs[0].Tracks[0].Uri);
        Assert.AreEqual("5:123.5", overview.Jobs[0].Tracks[0].FileRevision);
        Assert.AreEqual(1, overview.Reviews.Count);
        Assert.AreEqual("Artist — Song", overview.Reviews[0].TrackLabel);
        Assert.AreEqual(86, overview.Reviews[0].Candidates[0].Score);
        Assert.IsTrue(overview.Reviews[0].CandidateSummary.Contains("86%", StringComparison.Ordinal));
        Assert.AreEqual(12, overview.Activity[0].Id);
        Assert.AreEqual("success", overview.Activity[0].Level);
    }

    [TestMethod]
    public async Task ApproveAndRejectUseEscapedReviewIdsAndReturnFollowupJobs()
    {
        var paths = new List<string>();
        var payloads = new List<string>();
        var client = CreateClient((request, body) =>
        {
            paths.Add(request.RequestUri!.PathAndQuery);
            payloads.Add(body);
            return """{"job":{"id":"followup","playlistId":"set","playlistName":"Set","state":"running","total":1,"processed":0,"tracks":[]}}""";
        }, HttpMethod.Post);

        var approved = await client.ApproveReviewAsync("review / 1", "candidate-2");
        var rejected = await client.RejectReviewAsync("review / 1");

        CollectionAssert.AreEqual(new[] { "/matches/review%20%2F%201/approve", "/matches/review%20%2F%201/reject" }, paths);
        Assert.IsTrue(payloads[0].Contains("\"candidateId\":\"candidate-2\"", StringComparison.Ordinal));
        Assert.AreEqual("{}", payloads[1]);
        Assert.AreEqual("followup", approved.Id);
        Assert.AreEqual("followup", rejected.Id);
    }

    [TestMethod]
    public async Task WrongVersionRequestSendsTrackPlaylistAndOptimisticFileRevision()
    {
        string? payload = null;
        var client = CreateClient((_, body) =>
        {
            payload = body;
            return """{"job":{"id":"retry-1","playlistId":"__liked_songs__","playlistName":"Liked Songs","state":"running","total":1,"processed":0,"tracks":[]}}""";
        }, HttpMethod.Post);
        var playlist = new SpotifyPlaylist(SpotifyWebApiClient.LikedSongsId, "Liked Songs", string.Empty, false, 0, IsLikedSongs: true);
        var track = new SpotifyPlaylistTrack("spotify:track:3", "Artist", "Wrong Song", "Album", 210000);

        var job = await client.FlagWrongVersionAsync(track, playlist, ".flac", "12345:1700000000000");

        Assert.AreEqual("retry-1", job.Id);
        Assert.IsNotNull(payload);
        Assert.IsTrue(payload.Contains("\"playlistId\":\"__liked_songs__\"", StringComparison.Ordinal));
        Assert.IsTrue(payload.Contains("\"uri\":\"spotify:track:3\"", StringComparison.Ordinal));
        Assert.IsTrue(payload.Contains("\"fileTypePreference\":\".flac\"", StringComparison.Ordinal));
        Assert.IsTrue(payload.Contains("\"expectedFileRevision\":\"12345:1700000000000\"", StringComparison.Ordinal));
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
