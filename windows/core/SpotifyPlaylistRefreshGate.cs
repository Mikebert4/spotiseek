namespace SpotifySeek.Native.Core;

/// <summary>Prevents playlist loads from starting while the picker is being refreshed.</summary>
public sealed class SpotifyPlaylistRefreshGate
{
    private int _refreshInProgress;

    public bool IsRefreshInProgress => Volatile.Read(ref _refreshInProgress) != 0;
    public bool CanSelectPlaylist => !IsRefreshInProgress;

    public bool TryBeginRefresh() => Interlocked.CompareExchange(ref _refreshInProgress, 1, 0) == 0;

    public void EndRefresh() => Interlocked.Exchange(ref _refreshInProgress, 0);
}
