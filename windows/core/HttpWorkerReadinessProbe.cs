namespace SpotifySeek.Native.Core;

public sealed class HttpWorkerReadinessProbe(HttpClient? httpClient = null) : IWorkerReadinessProbe
{
    private readonly HttpClient _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
    private readonly bool _ownsClient = httpClient is null;

    public async Task<bool> IsReadyAsync(Uri readinessUri, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _httpClient.GetAsync(readinessUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException) { return false; }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested) { return false; }
    }

    public void Dispose()
    {
        if (_ownsClient) _httpClient.Dispose();
    }
}
