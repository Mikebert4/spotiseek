using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests;

[TestClass]
public sealed class SpotifyWorkerJobMonitorTests
{
    [TestMethod]
    public async Task RetriesHttpTimeoutAndKeepsPollingUntilBatchCompletes()
    {
        var calls = 0;
        var updates = new List<string>();
        var errors = new List<Exception>();
        var initial = Job("running", 0);
        var monitor = new SpotifyWorkerJobMonitor(TimeSpan.Zero);

        var final = await monitor.WaitForCompletionAsync(initial, (_, _) =>
        {
            calls++;
            if (calls == 1) throw new TaskCanceledException("Synthetic HttpClient timeout");
            return Task.FromResult<SpotifyWorkerJobSnapshot?>(Job("completed", 1));
        }, snapshot => updates.Add(snapshot.State), error => errors.Add(error));

        Assert.AreEqual(2, calls);
        Assert.AreEqual("completed", final.State);
        CollectionAssert.AreEqual(new[] { "completed" }, updates);
        Assert.AreEqual(1, errors.Count);
        Assert.IsInstanceOfType<TaskCanceledException>(errors[0]);
    }

    [TestMethod]
    public async Task RetriesTransportErrorsWithoutDroppingTheActiveJob()
    {
        var calls = 0;
        var monitor = new SpotifyWorkerJobMonitor(TimeSpan.Zero);

        var final = await monitor.WaitForCompletionAsync(Job("running", 0), (_, _) =>
        {
            calls++;
            if (calls == 1) throw new HttpRequestException("Synthetic loopback interruption");
            return Task.FromResult<SpotifyWorkerJobSnapshot?>(Job("cancelled", 0));
        });

        Assert.AreEqual(2, calls);
        Assert.AreEqual("cancelled", final.State);
    }

    [TestMethod]
    public async Task CallerCancellationIsNotMistakenForAnHttpTimeout()
    {
        using var cancellation = new CancellationTokenSource();
        var calls = 0;
        var monitor = new SpotifyWorkerJobMonitor(TimeSpan.Zero);

        await Assert.ThrowsAsync<OperationCanceledException>(() => monitor.WaitForCompletionAsync(Job("running", 0), (_, _) =>
        {
            calls++;
            cancellation.Cancel();
            return Task.FromCanceled<SpotifyWorkerJobSnapshot?>(cancellation.Token);
        }, cancellationToken: cancellation.Token));

        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public async Task SendsProgressAndTransientErrorsThroughTheSuppliedDispatcher()
    {
        var callbacks = new Queue<Action>();
        var observed = new List<string>();
        var calls = 0;
        var monitor = new SpotifyWorkerJobMonitor(TimeSpan.Zero);

        await monitor.WaitForCompletionAsync(Job("running", 0), (_, _) =>
        {
            calls++;
            if (calls == 1) throw new HttpRequestException("Synthetic timeout");
            if (calls == 2) return Task.FromResult<SpotifyWorkerJobSnapshot?>(Job("running", 0));
            return Task.FromResult<SpotifyWorkerJobSnapshot?>(Job("completed", 1));
        },
        snapshot => observed.Add("update:" + snapshot.State),
        error => observed.Add("error:" + error.Message),
        dispatchCallback: callbacks.Enqueue);

        Assert.AreEqual(0, observed.Count, "The monitor should enqueue callbacks instead of running UI work inline.");
        Assert.AreEqual(3, callbacks.Count);
        while (callbacks.TryDequeue(out var callback)) callback();
        CollectionAssert.AreEqual(new[] { "error:Synthetic timeout", "update:running", "update:completed" }, observed);
    }

    private static SpotifyWorkerJobSnapshot Job(string state, int processed) =>
        new("job-123", "playlist", "Playlist", state, 1, processed, []);
}
