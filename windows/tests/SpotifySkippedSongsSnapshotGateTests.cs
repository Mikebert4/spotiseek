using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests;

[TestClass]
public sealed class SpotifySkippedSongsSnapshotGateTests
{
    [TestMethod]
    public void DelayedOlderResponseCannotReplaceNewerSkipList()
    {
        var gate = new SpotifySkippedSongsSnapshotGate();
        var firstUpdate = Snapshot(10, "spotify:track:a");
        var secondUpdate = Snapshot(11, "spotify:track:a", "spotify:track:b");

        Assert.IsTrue(gate.TryApply(secondUpdate));
        Assert.IsFalse(gate.TryApply(firstUpdate));

        Assert.AreEqual(11, gate.Current.Revision);
        CollectionAssert.AreEqual(new[] { "spotify:track:a", "spotify:track:b" },
            gate.Current.Tracks.Select(track => track.Uri).ToArray());
    }

    [TestMethod]
    public void AllowsEqualRevisionSnapshotAndRejectsNull()
    {
        var gate = new SpotifySkippedSongsSnapshotGate();
        var snapshot = Snapshot(4, "spotify:track:a");

        Assert.IsTrue(gate.TryApply(snapshot));
        Assert.IsTrue(gate.TryApply(snapshot));
        Assert.ThrowsExactly<ArgumentNullException>(() => gate.TryApply(null!));
    }

    [TestMethod]
    public void AcceptsAValidLegacySnapshotWithANegativeRevisionAsTheFirstState()
    {
        var gate = new SpotifySkippedSongsSnapshotGate();
        var legacy = Snapshot(-7, "spotify:track:legacy");

        Assert.IsTrue(gate.TryApply(legacy));
        Assert.AreEqual(-7, gate.Current.Revision);
        Assert.AreEqual("spotify:track:legacy", gate.Current.Tracks.Single().Uri);
        Assert.IsFalse(gate.TryApply(Snapshot(-8, "spotify:track:older")));
    }

    private static SpotifyWorkerSkipSnapshot Snapshot(long revision, params string[] uris) =>
        new(revision, uris.Select(uri => new SpotifyWorkerSkippedTrack(uri, "Artist", uri, null)).ToArray());
}
