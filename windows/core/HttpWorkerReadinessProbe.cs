namespace SpotifySeek.Native.Core;

public sealed class HttpWorkerReadinessProbe(HttpClient? httpClient = null, Func<HttpClient>? clientProvider = null) : IWorkerReadinessProbe, IDisposable
{
    private readonly HttpClient? _httpClient = httpClient ?? (clientProvider is null ? new HttpClient() : null);
    private readonly bool _ownsClient = httpClient is null && clientProvider is null;

    public async Task<bool> IsReadyAsync(Uri readinessUri, CancellationToken cancellationToken)
    {
        using var probeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        probeTimeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var client = clientProvider?.Invoke() ?? _httpClient!;
            using var response = await client.GetAsync(readinessUri, HttpCompletionOption.ResponseHeadersRead, probeTimeout.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException) { return false; }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested) { return false; }
    }

    public void Dispose()
    {
        if (_ownsClient) _httpClient?.Dispose();
    }
}
