using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests;

[TestClass]
public sealed class SpotifyPlaylistRefreshGateTests
{
    [TestMethod]
    public void AllowsOnlyOnePlaylistRefreshAtATime()
    {
        var gate = new SpotifyPlaylistRefreshGate();

        Assert.IsTrue(gate.TryBeginRefresh());
        Assert.IsTrue(gate.IsRefreshInProgress);
        Assert.IsFalse(gate.CanSelectPlaylist);
        Assert.IsFalse(gate.TryBeginRefresh());

        gate.EndRefresh();

        Assert.IsFalse(gate.IsRefreshInProgress);
        Assert.IsTrue(gate.CanSelectPlaylist);
        Assert.IsTrue(gate.TryBeginRefresh());
    }

    [TestMethod]
    public void RefreshStateCanBeUsedToRejectPlaylistSelectionUntilRefreshEnds()
    {
        var gate = new SpotifyPlaylistRefreshGate();
        Assert.IsTrue(gate.TryBeginRefresh());

        Assert.IsFalse(gate.CanSelectPlaylist);

        gate.EndRefresh();
        Assert.IsTrue(gate.CanSelectPlaylist);
    }
}
