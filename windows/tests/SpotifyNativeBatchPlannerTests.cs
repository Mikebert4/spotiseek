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
}
