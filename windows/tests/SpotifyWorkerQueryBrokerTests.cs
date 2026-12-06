using System.Net;
using System.Net.Http.Json;
using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests;

[TestClass]
public sealed class SpotifyWorkerQueryBrokerTests
{
    [TestMethod]
    public async Task AbandonedStartResponseStillCleansUpTheKnownTicket()
    {
        Uri? ticket = null;
        var deleted = false;
        using var client = new HttpClient(new FixtureHandler((message, _) =>
        {
            if (message.Method == HttpMethod.Put)
            {
                ticket = message.RequestUri;
                throw new HttpRequestException("Synthetic break after PUT.");
            }
            Assert.AreEqual(HttpMethod.Delete, message.Method);
            Assert.AreEqual(ticket, message.RequestUri);
            deleted = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        }));
        var broker = new SpotifyWorkerQueryBroker(client);

        var error = await Assert.ThrowsExactlyAsync<SpotifySeekSearchException>(
            () => broker.SearchAsync(new("LUCØ Superstar", TimeSpan.FromSeconds(3))));

        Assert.AreEqual("SEARCH_FAILED", error.Code);
        Assert.IsTrue(deleted);
    }

    [TestMethod]
    public async Task CallerCancellationReleasesTheTicketEvenWhenItsStatusRequestIsWaiting()
    {
        using var cancellation = new CancellationTokenSource();
        var deleted = false;
        using var client = new HttpClient(new FixtureHandler(async (message, token) =>
        {
            if (message.Method == HttpMethod.Put)
                return new(HttpStatusCode.Accepted) { Content = JsonContent.Create(new { phase = "waiting" }) };
            if (message.Method == HttpMethod.Get)
            {
                cancellation.Cancel();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            Assert.AreEqual(HttpMethod.Delete, message.Method);
            Assert.IsFalse(token.IsCancellationRequested, "Ticket cleanup must have its own deadline.");
            deleted = true;
            return new(HttpStatusCode.NoContent);
        }));
        var broker = new SpotifyWorkerQueryBroker(client, TimeSpan.Zero);

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => broker.SearchAsync(new("LUCØ Superstar", TimeSpan.FromSeconds(3)), cancellation.Token));

        Assert.IsTrue(deleted);
    }

    private sealed class FixtureHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
