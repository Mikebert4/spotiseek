using System.Text.RegularExpressions;

namespace SpotifySeek.Native.Core;

internal static partial class SpotifyNativeDownloadPaths
{
    public const string LikedSongsId = "__liked_songs__";

    public static string PlaylistId(SpotifyPlaylist playlist) => playlist.IsLikedSongs ? LikedSongsId : playlist.Id;

    public static string PlaylistDirectory(string parentFolder, SpotifyPlaylist playlist)
    {
        var id = PlaylistId(playlist);
        if (id is "" or LikedSongsId) return Path.Combine(parentFolder, "Spotify Liked");
        if (id is null || !ValidPlaylistId().IsMatch(id))
            throw new ArgumentException("Invalid playlist identifier.", nameof(playlist));

        var suffix = $" [{id}]";
        var name = string.IsNullOrEmpty(playlist.Name) ? "Playlist" : playlist.Name;
        return Path.Combine(parentFolder, SafePart(name, 80 - suffix.Length) + suffix);
    }

    public static string SafePart(string value, int maximumLength)
    {
        var name = Whitespace().Replace(InvalidCharacters().Replace(value, "_"), " ").Trim(' ');
        name = Truncate(name);
        if (name.Length == 0) name = "Untitled";
        if (ReservedName().IsMatch(name)) name = Truncate("_" + name);
        return name;

        string Truncate(string text)
        {
            if (text.Length > maximumLength)
            {
                // Node passes a replacement character to Windows when its UTF-16 slice splits a pair.
                text = char.IsHighSurrogate(text[maximumLength - 1])
                    ? text[..(maximumLength - 1)] + '\uFFFD'
                    : text[..maximumLength];
            }
            return text.TrimEnd('.', ' ');
        }
    }

    public static string NormaliseParent(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder) ||
            folder.StartsWith(@"\\.\", StringComparison.Ordinal) || folder.Any(character => character < ' '))
            throw new ArgumentException("Choose a download folder using its full path.", nameof(folder));
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
    }

    [GeneratedRegex(@"\A[a-zA-Z0-9_-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ValidPlaylistId();

    [GeneratedRegex("[<>:\"/\\\\|?*\\x00-\\x1f]", RegexOptions.CultureInvariant)]
    private static partial Regex InvalidCharacters();

    [GeneratedRegex(@"[\u0020\u00A0\u1680\u2000-\u200A\u2028\u2029\u202F\u205F\u3000\uFEFF]+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"^(con|prn|aux|nul|com[1-9]|lpt[1-9])(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReservedName();
}
