using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests;

[TestClass]
public sealed class SpotifyNativeBatchPlannerTests
{
    [TestMethod]
    [DataRow(5, 20)]
    [DataRow(6, 10)]
    [DataRow(11, 10)]
    [DataRow(12, 8)]
    public void LimitsUseTheSharedQueueDepth(int queued, int expected)
    {
        var plan = SpotifyNativeBatchPlanner.Plan(new("pass", 3, 100, 3, 20), queued);
        Assert.AreEqual(new SpotifyNativeBatchPlan("pass", 3, expected - 3, expected), plan);
    }

    [TestMethod]
    public void APlanRespectsCurrentWorkAndTheEndOfThePass()
    {
        Assert.IsNull(SpotifyNativeBatchPlanner.Plan(new("pass", 20, 40, 14, 20), 12));
        Assert.IsNull(SpotifyNativeBatchPlanner.Plan(new("pass", 40, 40, 3, 20), 0));
        Assert.AreEqual(new SpotifyNativeBatchPlan("pass", 40, 1, 2),
            SpotifyNativeBatchPlanner.Plan(new("pass", 40, 41, 0, 2), 12));
    }

    [TestMethod]
    public void RetryPlansKeepOnlyRecoverableFailuresInPlaylistOrder()
    {
        string[] retryable = ["PEERS_BUSY", "PEER_UNAVAILABLE", "NO_ALTERNATIVE_PEER", "PEER_ERROR", "NO_PROGRESS", "STALLED",
            "REQUEST_TIMEOUT", "MAX_DURATION", "FINAL_WINDOW", "SEARCH_INCOMPLETE", "SEARCH_QUEUE_TIMEOUT"];
        var failures = retryable.Select((code, position) => new SpotifyNativeRetryFailure(position * 2, code)).ToList();
        failures.AddRange([new(31, "NOT_FOUND"), new(32, "CANCELLED"), new(33, "EACCES"),
            new(34, "MATCH_REVIEW"), new(35, "WRONG_VERSION_PRESENT"), new(36, "SYNTHETIC_UNKNOWN")]);
        var plan = SpotifyNativeBatchPlanner.PlanRetries(new("generation", 256, failures.ToArray()));
        Assert.AreEqual("generation", plan.Id);
        Assert.AreEqual(256, plan.From);
        CollectionAssert.AreEqual(Enumerable.Range(0, retryable.Length).Select(index => index * 2).ToArray(), plan.Indices);
    }
}
