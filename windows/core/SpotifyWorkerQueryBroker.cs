using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace SpotifySeek.Native.Core;

/// <summary>Delegates one query to the worker's paced queue without holding a pipe lane while it waits.</summary>
public sealed class SpotifyWorkerQueryBroker(
    HttpClient httpClient,
    TimeSpan? pollInterval = null,
    string? decisionId = null) : ISpotifySeekQueryBroker
{
    private readonly HttpClient _client = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    private readonly TimeSpan _pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(200);

    public async Task<SpotifySeekSearchResponse> SearchAsync(
        SpotifySeekSearchRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Query);
        if (request.Query.Length > 2048 || request.Query.Any(char.IsControl))
            throw new ArgumentException("The query is too long or contains control characters.", nameof(request));
        if (request.Timeout <= TimeSpan.Zero || request.Timeout > TimeSpan.FromSeconds(30)
            || request.QueueTimeout is { } queue && (queue <= TimeSpan.Zero || queue > TimeSpan.FromDays(1)))
            throw new ArgumentOutOfRangeException(nameof(request), "The query timeout is invalid.");
        if (_pollInterval < TimeSpan.Zero || _pollInterval > TimeSpan.FromSeconds(5))
            throw new ArgumentOutOfRangeException(nameof(pollInterval));
        cancellationToken.ThrowIfCancellationRequested();

        var ticket = new Uri(SpotifyWorkerApiClient.WorkerRoot, "query-tickets/" + Guid.NewGuid().ToString("N"));
        var start = new
        {
            query = request.Query,
            decisionId,
            timeoutMs = (int)Math.Ceiling(request.Timeout.TotalMilliseconds),
            queueTimeoutMs = request.QueueTimeout is { } allowed ? (int?)Math.Ceiling(allowed.TotalMilliseconds) : null,
            fresh = request.Fresh
        };
        var started = false;
        try
        {
            using var json = JsonContent.Create(start);
            var state = await FetchAsync(HttpMethod.Put, ticket, json, cancellationToken).ConfigureAwait(false);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                switch (state.Phase)
                {
                    case "queued" when state.Queue is { } status:
                        request.OnQueued?.Invoke(new(ToReason(status.SearchWaitReason),
                            Math.Max(1, status.SearchQueuePosition), status.SearchWaitUntil));
                        break;
                    case "searching" when !started:
                        started = true;
                        request.OnStarted?.Invoke();
                        break;
                    case "complete" when state.Sources is not null &&
                        state.QueuedMs is >= 0 and <= int.MaxValue && state.QueryMs is >= 0 and <= int.MaxValue:
                        if (!started && !state.CacheHit) request.OnStarted?.Invoke();
                        return new(state.Sources, TimeSpan.FromMilliseconds(state.QueuedMs.Value),
                            TimeSpan.FromMilliseconds(state.QueryMs.Value), state.CacheHit);
                    case "failed":
                        throw new SpotifySeekSearchException(state.Code ?? "SEARCH_FAILED",
                            state.Error ?? "The worker could not complete the search.");
                    case "waiting":
                    case "searching":
                        break;
                    default:
                        throw new SpotifySeekSearchException("SEARCH_FAILED", "The worker returned an invalid query ticket.");
                }
                await Task.Delay(_pollInterval, cancellationToken).ConfigureAwait(false);
                state = await FetchAsync(HttpMethod.Get, ticket, null, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            // The UUID is generated before PUT. Cleanup is possible even if delivery of its reply was interrupted.
            using var cleanupDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                using var response = await _client.DeleteAsync(ticket, cleanupDeadline.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException or ObjectDisposedException)
            {
                // The worker expires tickets whose owner stops polling, including during pipe disconnects.
            }
        }
    }

    private async Task<TicketState> FetchAsync(
        HttpMethod method, Uri ticket, HttpContent? body, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var message = new HttpRequestMessage(method, ticket) { Content = body };
            using var response = await _client.SendAsync(message, deadline.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new SpotifySeekSearchException("SEARCH_FAILED", "The worker no longer has this query or is running in legacy mode.");
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new SpotifySeekSearchException("SEARCH_QUEUE_TIMEOUT", "The native query queue is full.");
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<TicketState>(cancellationToken: deadline.Token).ConfigureAwait(false)
                ?? throw new SpotifySeekSearchException("SEARCH_FAILED", "The worker returned no query ticket.");
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SpotifySeekSearchException("SEARCH_TIMEOUT", "The worker did not answer the query status request.", error);
        }
        catch (Exception error) when (error is HttpRequestException or JsonException)
        {
            throw new SpotifySeekSearchException("SEARCH_FAILED", "The worker query connection was interrupted.", error);
        }
    }

    private static SpotifySeekSearchWaitReason ToReason(string? reason) => reason switch
    {
        "connection" => SpotifySeekSearchWaitReason.Connection,
        "restriction" => SpotifySeekSearchWaitReason.Restriction,
        "slot" => SpotifySeekSearchWaitReason.Concurrency,
        _ => SpotifySeekSearchWaitReason.Pacing
    };

    private sealed record TicketState(
        string? Phase, QueueState? Queue, SoulseekTrackSource[]? Sources,
        double? QueuedMs, double? QueryMs, bool CacheHit, string? Code, string? Error);

    private sealed record QueueState(string? SearchWaitReason, int SearchQueuePosition, long SearchWaitUntil);
}
