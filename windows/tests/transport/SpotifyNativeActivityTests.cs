using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests.Transport;

[TestClass]
public sealed class SpotifyNativeActivityTests
{
    [TestMethod]
    public void ConcurrentEventsRetainOnlyTheNewestSequenceAndSnapshotsStayDetached()
    {
        var clock = new FixedClock();
        var first = new SpotifyNativeActivity(clock);
        var second = new SpotifyNativeActivity(clock);

        Parallel.For(0, 380, index => first.Add("info", $"Event {index}."));
        var events = first.Read();

        Assert.HasCount(SpotifyNativeActivity.Capacity, events);
        CollectionAssert.AreEqual(Enumerable.Range(81, 300).Select(value => (long)value).ToArray(),
            events.Select(item => item.Id).ToArray());
        Assert.AreEqual("2026-10-01T12:00:00.000Z", events[0].Timestamp);
        Assert.AreEqual(first.StartedAt, second.StartedAt);
        Assert.AreNotEqual(first.Generation, second.Generation);
        first.Add("success", "Another event.");
        Assert.AreEqual(81L, events[0].Id);
        Assert.AreEqual(82L, first.Read()[0].Id);
        Assert.IsEmpty(second.Read());
    }

    [TestMethod]
    public void TrackLabelsStripControlsAndCredentialValuesAndAreBounded()
    {
        var activity = new SpotifyNativeActivity(new FixedClock(), ["fixture-password", "fixture-client"]);
        var text = activity.Label("\u001b[31mfixture-password\r\nfixture-client password=hidden-value Bearer fixture-token");

        Assert.AreEqual("[redacted]  [redacted] password=[redacted] Bearer [redacted]", text);
        var bounded = activity.Label(new string('x', 159) + "🎵 title suffix");
        Assert.AreEqual(159, bounded.Length);
        Assert.IsFalse(bounded.Any(char.IsSurrogate));
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
    }
}
