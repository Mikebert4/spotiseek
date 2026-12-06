using System.Net;
using System.Security.Cryptography;
using System.Text;
using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests;

[TestClass]
public sealed class SpotifyPkceAuthorizationTests
{
    [TestMethod]
    public void CreatesAnS256AuthorizationRequestWithRandomStateAndVerifier()
    {
        var redirect = new Uri("http://127.0.0.1:49152/");
        var first = SpotifyPkceRequest.Create("synthetic-client", redirect, ["playlist-read-private", "user-library-read"]);
        var second = SpotifyPkceRequest.Create("synthetic-client", redirect, ["playlist-read-private", "user-library-read"]);

        Assert.AreEqual("https", first.AuthorizationUri.Scheme);
        Assert.AreEqual("accounts.spotify.com", first.AuthorizationUri.Host);
        Assert.AreNotEqual(first.State, second.State);
        Assert.AreNotEqual(first.CodeVerifier, second.CodeVerifier);
        Assert.IsTrue(first.CodeVerifier.Length is >= 43 and <= 128);

        var query = ParseQuery(first.AuthorizationUri.Query);
        Assert.AreEqual("synthetic-client", query["client_id"]);
        Assert.AreEqual("code", query["response_type"]);
        Assert.AreEqual(redirect.AbsoluteUri, query["redirect_uri"]);
        Assert.AreEqual("S256", query["code_challenge_method"]);
        Assert.AreEqual("playlist-read-private user-library-read", query["scope"]);
        Assert.AreEqual(first.State, query["state"]);
        var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(first.CodeVerifier)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.AreEqual(challenge, query["code_challenge"]);
    }

    [TestMethod]
    public void RejectsNonLoopbackRedirectUris()
    {
        Assert.ThrowsExactly<ArgumentException>(() =>
            SpotifyPkceRequest.Create("synthetic-client", new Uri("http://example.test/callback"), ["playlist-read-private"]));
        Assert.ThrowsExactly<ArgumentException>(() =>
            SpotifyPkceRequest.Create("synthetic-client", new Uri("https://127.0.0.1/callback"), ["playlist-read-private"]));
    }

    [TestMethod]
    public void SecretBearingOAuthObjectsRedactTheirGeneratedStringRepresentation()
    {
        var request = SpotifyPkceRequest.Create("synthetic-client", new Uri("http://127.0.0.1:49152/"), ["playlist-read-private"]);
        var token = new SpotifyOAuthToken("synthetic-access-secret", "synthetic-refresh-secret", DateTimeOffset.UtcNow.AddHours(1), "Bearer", "playlist-read-private");

        Assert.IsFalse(request.ToString().Contains(request.CodeVerifier, StringComparison.Ordinal));
        Assert.IsFalse(request.ToString().Contains(request.State, StringComparison.Ordinal));
        Assert.IsFalse(token.ToString().Contains("synthetic-access-secret", StringComparison.Ordinal));
        Assert.IsFalse(token.ToString().Contains("synthetic-refresh-secret", StringComparison.Ordinal));
        Assert.IsTrue(token.ToString().Contains("[redacted]", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ExchangesAuthorizationCodeWithoutSendingAClientSecret()
    {
        string? requestUri = null;
        string? requestMethod = null;
        string? requestBody = null;
        var handler = new DelegateHandler(async (request, cancellationToken) =>
        {
            requestUri = request.RequestUri!.AbsoluteUri;
            requestMethod = request.Method.Method;
            requestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"access_token":"synthetic-access","token_type":"Bearer","expires_in":3600,"refresh_token":"synthetic-refresh","scope":"playlist-read-private"}""")
            };
        });
        var request = SpotifyPkceRequest.Create("synthetic-client", new Uri("http://127.0.0.1:49152/"), ["playlist-read-private"]);
        var token = await new SpotifyPkceTokenClient(new HttpClient(handler)).ExchangeCodeAsync(request, "synthetic-code");

        Assert.AreEqual("POST", requestMethod);
        Assert.AreEqual("https://accounts.spotify.com/api/token", requestUri);
        Assert.IsNotNull(requestBody);
        Assert.IsFalse(requestBody.Contains("client_secret", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(requestBody.Contains("synthetic-secret", StringComparison.Ordinal));
        var fields = ParseQuery(requestBody);
        Assert.AreEqual("synthetic-client", fields["client_id"]);
        Assert.AreEqual("authorization_code", fields["grant_type"]);
        Assert.AreEqual("synthetic-code", fields["code"]);
        Assert.AreEqual(request.CodeVerifier, fields["code_verifier"]);
        Assert.AreEqual(request.RedirectUri.AbsoluteUri, fields["redirect_uri"]);
        Assert.AreEqual("synthetic-access", token.AccessToken);
        Assert.AreEqual("synthetic-refresh", token.RefreshToken);
        Assert.AreEqual("Bearer", token.TokenType);
        Assert.AreEqual("playlist-read-private", token.Scope);
        Assert.IsTrue(token.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(59));
    }

    [TestMethod]
    public async Task RefreshKeepsTheRequestOnThePublicClientFlowAndHandlesOmittedRefreshToken()
    {
        string? requestBody = null;
        var handler = new DelegateHandler(async (request, cancellationToken) =>
        {
            requestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"access_token":"renewed-access","token_type":"Bearer","expires_in":1800}""")
            };
        });
        var token = await new SpotifyPkceTokenClient(new HttpClient(handler)).RefreshAsync("synthetic-client", "synthetic-refresh");

        Assert.IsNotNull(requestBody);
        var fields = ParseQuery(requestBody);
        Assert.AreEqual("synthetic-client", fields["client_id"]);
        Assert.AreEqual("refresh_token", fields["grant_type"]);
        Assert.AreEqual("synthetic-refresh", fields["refresh_token"]);
        Assert.IsFalse(fields.ContainsKey("client_secret"));
        Assert.IsNull(token.RefreshToken);
        Assert.AreEqual("renewed-access", token.AccessToken);
    }

    [TestMethod]
    public async Task LoopbackCallbackValidatesStateAndReturnsTheAuthorizationCode()
    {
        using var listener = SpotifyLoopbackCallbackListener.Start();
        const string state = "synthetic-state";
        var receive = listener.WaitForCodeAsync(state);
        using var client = new HttpClient();
        using var response = await client.GetAsync(listener.RedirectUri + "?code=synthetic-code&state=synthetic-state");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("synthetic-code", await receive);
        Assert.IsTrue((await response.Content.ReadAsStringAsync()).Contains("return to SpotifySeek", StringComparison.OrdinalIgnoreCase));
        Assert.IsTrue(response.Headers.TryGetValues("Cache-Control", out var cacheControl));
        Assert.IsTrue(cacheControl!.Contains("no-store", StringComparer.OrdinalIgnoreCase));
    }

    [TestMethod]
    public async Task LoopbackCallbackRejectsMismatchedStateBeforeReturningTheCode()
    {
        using var listener = SpotifyLoopbackCallbackListener.Start();
        var receive = listener.WaitForCodeAsync("expected-state");
        using var client = new HttpClient();
        using var badResponse = await client.GetAsync(listener.RedirectUri + "?code=synthetic-code&state=attacker-state");
        Assert.AreEqual(HttpStatusCode.BadRequest, badResponse.StatusCode);
        using var goodResponse = await client.GetAsync(listener.RedirectUri + "?code=synthetic-code&state=expected-state");
        Assert.AreEqual(HttpStatusCode.OK, goodResponse.StatusCode);
        Assert.AreEqual("synthetic-code", await receive);
    }

    [TestMethod]
    public async Task LoopbackCallbackCanBeCancelledWhenTheWindowCloses()
    {
        using var listener = SpotifyLoopbackCallbackListener.Start();
        using var cancellation = new CancellationTokenSource();
        var receive = listener.WaitForCodeAsync("synthetic-state", cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => receive);
        listener.Dispose();
    }

    private static Dictionary<string, string> ParseQuery(string query) =>
        query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(item => item.Split('=', 2))
            .ToDictionary(parts => Uri.UnescapeDataString(parts[0]), parts => parts.Length == 2 ? Uri.UnescapeDataString(parts[1]) : string.Empty, StringComparer.Ordinal);

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}
