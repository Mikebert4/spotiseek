namespace SpotifySeek.Native.Core;

public sealed record SpotifyTrackSearchQuery(string Kind, string Query, int TimeoutMilliseconds);

/// <summary>Builds a bounded query plan, preserving the literal Unicode search as the first request.</summary>
public static class SpotifyTrackQueryPlanner
{
    private static readonly HashSet<string> GenericAlbumNames = new(StringComparer.Ordinal)
        { "greatest hits", "the best of", "best of", "singles", "various artists", "unknown album" };

    public static IReadOnlyList<SpotifyTrackSearchQuery> Build(SpotifyTrackMetadata track)
    {
        ArgumentNullException.ThrowIfNull(track);
        var title = SpotifyTrackMatcher.ParseTitleForPlanning(track.Title);
        var cleanArtist = SpotifyTrackMatcher.Normalise(track.Artist);
        var cleanTitle = title.Core;
        var cleanVersion = title.Variants;
        var fallbackArtist = SpotifyTrackMatcher.LatinFold(cleanArtist);
        var fallbackTitle = SpotifyTrackMatcher.LatinFold(cleanTitle);
        var fallbackVersion = SpotifyTrackMatcher.LatinFold(cleanVersion);
        var versionedTitle = string.Join(' ', new[] { fallbackTitle, fallbackVersion }.Where(value => value.Length > 0));
        var hasAliases = fallbackArtist != cleanArtist || fallbackTitle != cleanTitle || fallbackVersion != cleanVersion;

        var queries = new List<SpotifyTrackSearchQuery>
        {
            // Keep this first and untouched: exact Unicode spelling before any alias.
            new("Artist and title", $"{track.Artist} {track.Title}", 3500),
            new(hasAliases ? "ASCII artist and title fallback" : "Simplified artist and title",
                $"{fallbackArtist} {versionedTitle}", 3500),
        };

        if (fallbackTitle.Length >= 8)
            queries.Add(new("Title with artist cross-check", fallbackTitle, 3500));
        if (fallbackVersion.Length > 0)
            queries.Add(new("Remix/version title with artist cross-check", versionedTitle, 3500));

        queries.Add(new("Artist catalogue", cleanArtist, 4500));
        if (fallbackArtist != cleanArtist)
            queries.Add(new("ASCII artist catalogue fallback", fallbackArtist, 4500));

        var cleanAlbum = SpotifyTrackMatcher.Normalise(track.Album);
        if (!string.IsNullOrEmpty(track.Album) && cleanAlbum.Length >= 8 && !GenericAlbumNames.Contains(cleanAlbum))
            queries.Add(new("Album with artist cross-check", SpotifyTrackMatcher.LatinFold(cleanAlbum), 3500));

        var seen = new HashSet<string>(StringComparer.Ordinal);
        return queries.Where(item => item.Query.Trim().Length > 0 && seen.Add(item.Query.Trim().ToLowerInvariant())).ToArray();
    }
}
