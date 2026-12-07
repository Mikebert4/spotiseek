#if DEBUG
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using SpotifySeek.Native.Core;

namespace SpotifySeek_Native;

public sealed partial class MainWindow
{
    private readonly bool _reviewSmokeActive;

    private static SpotifyWorkerApiClient CreateReviewSmokeClient() => new(new HttpClient(new ReviewSmokeHandler()));

    private void InitialiseReviewSmoke(MainPage page)
    {
        page.SetSmokeTestMode();
        _ = RefreshOverviewAsync(_windowLifetime.Token);
    }

    // No sockets, credentials or music files are used by this WinUI smoke fixture.
    private sealed class ReviewSmokeHandler : HttpMessageHandler
    {
        private readonly List<string> _pendingReviews = ["approve", "reject", "close"];
        private readonly List<object> _logs = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath;
            if (request.Method == HttpMethod.Get && path == "/status")
            {
                return Respond(new
                {
                    startedAt = "2026-12-06T10:00:00Z",
                    jobs = Array.Empty<object>(),
                    matchReviews = _pendingReviews.Select(Review).ToArray(),
                    logs = _logs.ToArray(),
                    uploads = new { activeConnections = 0, allowedConnections = 0, sharedFolders = 0, supported = false }
                });
            }

            var parts = path?.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (request.Method != HttpMethod.Post || parts is not ["matches", var reviewId, var action] ||
                !_pendingReviews.Contains(reviewId) || action is not ("approve" or "reject"))
                return Respond(new { error = "Unexpected synthetic review request." }, HttpStatusCode.BadRequest);

            if (action == "approve")
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                if (body.RootElement.GetProperty("candidateId").GetString() != reviewId + "-candidate")
                    return Respond(new { error = "The wrong synthetic candidate was approved." }, HttpStatusCode.BadRequest);
            }
            _pendingReviews.Remove(reviewId);
            _logs.Add(new
            {
                id = _logs.Count + 1,
                timestamp = "2026-12-06T10:00:01Z",
                level = "info",
                message = $"Fixture action: {action} {reviewId}"
            });
            return Respond(new { job = new { id = "fixture-" + reviewId, playlistId = "fixture", state = "cancelled", total = 1, processed = 0 } });
        }

        private static object Review(string id) => new
        {
            id,
            uri = "spotify:track:" + id,
            artist = "Fixture artist",
            title = "Fixture " + id,
            playlistId = "fixture",
            playlistName = "Fixture playlist",
            createdAt = "2026-12-06T10:00:00Z",
            candidates = new[] { new { id = id + "-candidate", file = "Fixture version.mp3", duration = 180, score = 85, reason = "Synthetic duration match" } }
        };

        private static HttpResponseMessage Respond(object content, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(content) };
    }
}
#endif
