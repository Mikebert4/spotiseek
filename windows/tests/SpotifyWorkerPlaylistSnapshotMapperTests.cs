using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests;

[TestClass]
public sealed class SpotifyWorkerPlaylistSnapshotMapperTests
{
    [TestMethod]
    public void SameTrackInAnotherPlaylistCannotOverwriteSelectedPlaylistStatusByPosition()
    {
        var overview = new SpotifyWorkerOverview(
        [
            new("new-job-other-playlist", "playlist-b", "B", "completed", 2, 2,
            [
                new("0", "failed", null, "Wrong playlist row", Uri: "spotify:track:shared"),
                new("1", "complete", 100, "Other song", Uri: "spotify:track:unrelated")
            ]),
            new("old-job-selected", "playlist-a", "A", "completed", 2, 2,
            [
                new("0", "complete", 100, "Shared in A", Uri: "spotify:track:shared"),
                new("1", "exists", 100, "Second in A", Uri: "spotify:track:second")
            ])
        ], [], []);

        var mapped = SpotifyWorkerPlaylistSnapshotMapper.Map(overview.Jobs, "playlist-a",
            ["spotify:track:shared", "spotify:track:second"]);

        Assert.AreEqual(2, mapped.Count);
        Assert.AreEqual("Shared in A", mapped["spotify:track:shared"].Message);
        Assert.AreEqual("exists", mapped["spotify:track:second"].State);
    }

    [TestMethod]
    public void NewestJobForSelectedPlaylistWinsAndRowsWithoutUrisAreIgnored()
    {
        var overview = new SpotifyWorkerOverview(
        [
            new("new", "playlist-a", "A", "running", 1, 0,
            [new("0", "downloading", 30, "Newest", Uri: "spotify:track:shared")]),
            new("old", "playlist-a", "A", "completed", 1, 1,
            [new("0", "complete", 100, "Older", Uri: "spotify:track:shared"), new("1", "complete", 100, "Missing URI")])
        ], [], []);

        var mapped = SpotifyWorkerPlaylistSnapshotMapper.Map(overview.Jobs, "playlist-a", ["spotify:track:shared"]);

        Assert.AreEqual(1, mapped.Count);
        Assert.AreEqual("Newest", mapped["spotify:track:shared"].Message);
    }
}
