using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SpotifySeek.Native.Core;

public sealed record SpotifyTrackMetadata(
    string Artist,
    string Title,
    long DurationMilliseconds,
    string? Album = null,
    IReadOnlyList<string>? Artists = null);

public sealed record SoulseekTrackSource(
    string? User,
    string? File,
    double Size,
    double? DurationSeconds = null,
    bool SlotsAvailable = false,
    double Speed = 0,
    string? Bitrate = null,
    string? FileType = null);

public sealed record TrackMatchFeedbackEntry(string? Key = null, string? Signature = null);

public sealed record TrackMatchFeedback(
    IReadOnlyList<TrackMatchFeedbackEntry>? Accepted = null,
    IReadOnlyList<TrackMatchFeedbackEntry>? Rejected = null,
    IReadOnlyList<string>? Hashes = null);

public sealed record TrackMatchScore(
    SoulseekTrackSource Source,
    int Score,
    bool Eligible,
    string Reason,
    double? DurationDifferenceSeconds,
    bool AlbumMatch,
    bool Endorsed,
    double TitleSimilarity,
    bool CharacterAlias)
{
    /// <summary>Only scores in the automatic-confidence band may start an unreviewed transfer.</summary>
    public bool AutoDownloadEligible => Eligible && Score >= 90;
}

/// <summary>Ports SpotifySeek's candidate identity and confidence scoring rules from the Node worker.</summary>
public static class SpotifyTrackMatcher
{
    private static readonly HashSet<string> SupportedFormats = new(StringComparer.OrdinalIgnoreCase)
        { ".mp3", ".flac", ".m4a", ".aiff" };

    private static readonly Dictionary<char, string> LatinAliases = new()
    {
        ['Ø'] = "O", ['ø'] = "o", ['Ł'] = "L", ['ł'] = "l", ['Æ'] = "AE", ['æ'] = "ae",
        ['Œ'] = "OE", ['œ'] = "oe", ['ß'] = "ss", ['ẞ'] = "SS", ['Ð'] = "D", ['ð'] = "d",
        ['Đ'] = "D", ['đ'] = "d", ['Þ'] = "TH", ['þ'] = "th", ['Ħ'] = "H", ['ħ'] = "h",
        ['ı'] = "i", ['Ŋ'] = "N", ['ŋ'] = "n", ['Ŧ'] = "T", ['ŧ'] = "t", ['ſ'] = "s",
    };

    private static readonly Regex Marks = new(@"\p{M}", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex NonLettersOrDigits = new(@"[^\p{L}\p{N}]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Benign = new(@"\b(remaster(?:ed)?|anniversary|deluxe|original (?:mix|version)|album version|\d{2,3}\s?kbps|flac|mp3|lossless|vinyl|cd rip)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex VersionPattern = new(@"\b(remix|rework|mix|live|acoustic|instrumental|karaoke|cover|demo|radio edit|edit|extended|sped up|speed up|slowed|nightcore|mashup|re recorded|rerecorded|mono|stereo|clean)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex FeaturedParenthetical = new(@"\([^)]*\b(?:feat\.?|ft\.?)\s+[^)]*\)", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex FeaturedSuffix = new(@"\s+\b(?:feat\.?|ft\.?)\s+.*$", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Bracketed = new(@"[\[(]([^\]\)]+)[\])]", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex DashSuffix = new(@"\s[-–—]\s(.+)$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex KnownSuffix = new(@"\s+(original mix|radio edit|extended mix|live|acoustic|instrumental|remix|remastered(?: \d{4})?)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex LeadingTrackNumber = new(@"^\s*(?:\d{1,2}[-_. ]+){1,2}(?=\D)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex LeadingShortTrackNumber = new(@"^\d{1,2} (?=\D)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex NumberWord = new(@"^\d+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex OriginalMixOrVersion = new(@"\boriginal (?:mix|version)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex OriginalMixOnly = new(@"\boriginal mix\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex DateOrBpm = new(@"^\s*(?:\d{4}|\d{2,3}\s*bpm)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly (string Name, Regex Pattern)[] VersionTagPatterns =
    [
        ("remix", new(@"\b(remix|rework)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("live", new(@"\blive\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("acoustic", new(@"\bacoustic\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("instrumental", new(@"\binstrumental\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("karaoke", new(@"\bkaraoke\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("cover", new(@"\bcover\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("demo", new(@"\bdemo\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("edit", new(@"\b(?:radio )?edit\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("extended", new(@"\bextended\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("speed", new(@"\b(sped up|speed up|nightcore)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("slowed", new(@"\bslowed\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("mashup", new(@"\bmashup\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("rerecorded", new(@"\b(re recorded|rerecorded)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("clean", new(@"\bclean\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
    ];

    public static string Normalise(string? value)
    {
        var decomposed = (value ?? string.Empty).Normalize(NormalizationForm.FormKD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var character in decomposed)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(character);
            if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
                continue;
            builder.Append(character);
        }

        var clean = builder.ToString().ToLowerInvariant()
            .Replace("’", string.Empty, StringComparison.Ordinal)
            .Replace("'", string.Empty, StringComparison.Ordinal)
            .Replace("`", string.Empty, StringComparison.Ordinal)
            .Replace("&", " and ", StringComparison.Ordinal);
        return Whitespace.Replace(NonLettersOrDigits.Replace(clean, " ").Trim(), " ");
    }

    public static string LatinFold(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
            builder.Append(LatinAliases.TryGetValue(character, out var replacement) ? replacement : character);
        return builder.ToString();
    }

    public static (string Core, string Variants) ParseTitleForPlanning(string? value)
    {
        var parts = ParseTitle(value);
        return (parts.Core, parts.Variants);
    }

    public static string MatchText(string? value) => Normalise(LatinFold(value));

    public static string Basename(string? file)
    {
        if (string.IsNullOrEmpty(file)) return string.Empty;
        var separator = Math.Max(file.LastIndexOf('/'), file.LastIndexOf('\\'));
        return separator < 0 ? file : file[(separator + 1)..];
    }

    public static string SourceKey(SoulseekTrackSource source) =>
        $"{(source.User ?? string.Empty).ToLowerInvariant()}|{(source.File ?? string.Empty).ToLowerInvariant()}";

    public static string Signature(SoulseekTrackSource source) =>
        $"{Normalise(Basename(source.File))}|{source.Size.ToString("0", CultureInfo.InvariantCulture)}|{Math.Floor((source.DurationSeconds ?? 0) + 0.5).ToString(CultureInfo.InvariantCulture)}";

    internal static bool SameSourceVersion(SoulseekTrackSource left, SoulseekTrackSource right) =>
        SourceKey(left) == SourceKey(right) && Signature(left) == Signature(right);

    public static double Similarity(string? left, string? right)
    {
        var a = left ?? string.Empty;
        var b = right ?? string.Empty;
        if (string.Equals(a, b, StringComparison.Ordinal)) return 1;
        if (a.Length == 0 || b.Length == 0) return 0;
        a = a[..Math.Min(240, a.Length)];
        b = b[..Math.Min(240, b.Length)];

        var previous = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var current = new int[b.Length + 1];
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                current[j] = Math.Min(current[j - 1] + 1,
                    Math.Min(previous[j] + 1, previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1)));
            }
            previous = current;
        }

        var editSimilarity = 1.0 - (double)previous[b.Length] / Math.Max(a.Length, b.Length);
        var leftWords = Words(a).ToHashSet(StringComparer.Ordinal);
        var rightWords = Words(b).ToHashSet(StringComparer.Ordinal);
        var common = leftWords.Count(rightWords.Contains);
        var wordSimilarity = 2.0 * common / (leftWords.Count + rightWords.Count);
        return Math.Max(editSimilarity, wordSimilarity);
    }

    public static TrackMatchScore ScoreCandidate(
        SoulseekTrackSource source,
        SpotifyTrackMetadata track,
        TrackMatchFeedback? feedback = null)
    {
        var file = source.File ?? string.Empty;
        var fileType = Extension(Basename(file)).ToLowerInvariant();
        var scoredSource = source with { FileType = fileType };
        TrackMatchScore Reject(string reason) => new(scoredSource, 0, false, reason, null, false, false, 0, false);

        if (!SupportedFormats.Contains(fileType) || string.IsNullOrEmpty(source.User) || string.IsNullOrEmpty(source.File)
            || source.File.Length > 1500 || !double.IsFinite(source.Size) || source.Size <= 0
            || Math.Truncate(source.Size) != source.Size || source.Size > 9_007_199_254_740_991d)
            return Reject("Unsupported or incomplete source details");

        if ((feedback?.Rejected ?? []).Any(item =>
                string.Equals(item.Key, SourceKey(source), StringComparison.Ordinal)
                || SameSignature(item.Signature, Signature(source))))
            return Reject("Previously marked as the wrong version");

        var primary = Normalise(track.Artist);
        var primaryAliases = new[] { primary, primary.StartsWith("the ", StringComparison.Ordinal) ? primary[4..] : primary }
            .Where(value => value.Length > 0).ToArray();
        var full = $" {Normalise(source.File)} ";
        var originalArtistMatch = primary.Length > 0 && primaryAliases.Any(alias => full.Contains($" {alias} ", StringComparison.Ordinal));
        var foldedFull = $" {MatchText(source.File)} ";
        var artistMatch = originalArtistMatch || primary.Length > 0 && primaryAliases.Any(alias => foldedFull.Contains($" {MatchText(alias)} ", StringComparison.Ordinal));
        if (!artistMatch) return Reject("Artist is not confirmed in the filename or folders");

        var characterAlias = !originalArtistMatch;
        var candidateTitle = LeadingTrackNumber.Replace(PathlessExtension(Basename(source.File)), string.Empty);
        var artistValues = primaryAliases.Concat(track.Artists ?? []).ToArray();
        var artists = artistValues.SelectMany(value => new[] { Normalise(value), MatchText(value) })
            .Where(value => value.Length > 0).Distinct(StringComparer.Ordinal)
            .OrderByDescending(value => value.Length).ToArray();

        var sections = Regex.Split(candidateTitle, @"\s[-–—]\s", RegexOptions.CultureInvariant).ToList();
        if (sections.Count > 0 && IsArtistSection(sections[0], artists)) sections.RemoveAt(0);
        if (sections.Count > 1 && IsArtistSection(sections[^1], artists)) sections.RemoveAt(sections.Count - 1);
        candidateTitle = string.Join(" - ", sections);

        var candidate = ParseTitle(candidateTitle);
        var originalCandidateCore = StripArtist(candidate.Core, artists);
        candidate = candidate with { Core = StripArtist(MatchText(candidate.Core), artists) };
        var expected = ParseTitle(track.Title);
        var originalExpectedCore = expected.Core;
        expected = expected with { Core = MatchText(expected.Core) };
        if (originalExpectedCore != originalCandidateCore
            && (expected.Core != originalExpectedCore || candidate.Core != originalCandidateCore))
            characterAlias = true;

        if (candidate.Core.Length == 0 || expected.Core.Length == 0) return Reject("No usable song title");
        if (candidate.Tags.Any(tag => !expected.Tags.Contains(tag, StringComparer.Ordinal))) return Reject("Different recording version");

        var unconfirmedVersion = expected.Tags.Any(tag => !candidate.Tags.Contains(tag, StringComparer.Ordinal));
        if (!unconfirmedVersion && (expected.Tags.Contains("remix", StringComparer.Ordinal) || expected.Tags.Contains("mix", StringComparer.Ordinal)))
        {
            var targetNames = RemixWords(MatchText(expected.Variants));
            var candidateNames = RemixWords(MatchText(candidate.Variants));
            if (targetNames.Count > 0 && (targetNames.Any(word => !candidateNames.Contains(word)) || candidateNames.Any(word => !targetNames.Contains(word))))
                return Reject("Different named remix");
            if (expected.Variants != candidate.Variants
                && (MatchText(expected.Variants) != expected.Variants || MatchText(candidate.Variants) != candidate.Variants))
                characterAlias = true;
        }

        var expectedNumbers = string.Join(' ', Words(expected.Core).Where(word => NumberWord.IsMatch(word)));
        var actualNumbers = string.Join(' ', Words(candidate.Core).Where(word => NumberWord.IsMatch(word)));
        if (expectedNumbers != actualNumbers) return Reject("Different title number");

        var titleScore = Similarity(expected.Core, candidate.Core);
        var targetSeconds = track.DurationMilliseconds / 1000.0;
        var seconds = source.DurationSeconds ?? 0;
        // Match the Node worker: any positive duration is considered present. In
        // particular, +Infinity is rejected by the subsequent duration-difference
        // limit instead of being treated as unavailable and boosting confidence.
        var hasDuration = seconds > 0 && targetSeconds > 0;
        double? difference = hasDuration ? Math.Abs(seconds - targetSeconds) : null;
        if (difference is { } durationDifference && durationDifference > Math.Max(12, targetSeconds * 0.08))
            return Reject("Duration differs too much from Spotify");

        var closeDuration = difference is { } closeDifference && closeDifference <= Math.Max(3, targetSeconds * 0.02);
        var score = (int)Math.Round(60 * titleScore + 25 + (hasDuration
            ? Math.Max(0, 15 * (1 - difference!.Value / Math.Max(12, targetSeconds * 0.08)))
            : 8), MidpointRounding.AwayFromZero);

        if (expected.Core.Length <= 5 && titleScore < 1) score = Math.Min(score, 74);
        if (titleScore < 0.82) score = Math.Min(score, 74);
        if (titleScore < 0.97 && !closeDuration) score = Math.Min(score, 89);
        if (titleScore < 0.92) score = Math.Min(score, 89);
        if (hasDuration && !closeDuration) score = Math.Min(score, 89);
        if (unconfirmedVersion) score = Math.Min(score, 89);
        if (characterAlias && !closeDuration) score = Math.Min(score, 89);

        var albumMatch = !string.IsNullOrEmpty(track.Album)
            && MatchText(source.File).Contains(MatchText(track.Album), StringComparison.Ordinal);
        var endorsed = (feedback?.Accepted ?? []).Any(item => SameSignature(item.Signature, Signature(source)));
        var reason = $"{(titleScore == 1 ? "Exact" : "Similar")} title; artist confirmed; "
            + (hasDuration ? $"duration differs by {difference!.Value.ToString("F1", CultureInfo.InvariantCulture)}s" : "duration unavailable")
            + (characterAlias ? "; common Latin spelling equivalent" : string.Empty)
            + (unconfirmedVersion ? "; requested version is not labelled" : string.Empty);
        return new TrackMatchScore(scoredSource, Math.Clamp(score, 0, 100), score >= 75, reason, difference,
            albumMatch, endorsed, titleScore, characterAlias);
    }

    public static IReadOnlyList<TrackMatchScore> RankCandidates(
        IEnumerable<SoulseekTrackSource> results,
        SpotifyTrackMetadata track,
        string preference,
        TrackMatchFeedback? feedback = null,
        Func<SoulseekTrackSource, bool>? unavailable = null) =>
        RankScoredCandidates(results, track, preference, feedback, unavailable).Where(item => item.Eligible).ToArray();

    public static IReadOnlyList<TrackMatchScore> RankReviewCandidates(
        IEnumerable<SoulseekTrackSource> results,
        SpotifyTrackMetadata track,
        string preference,
        TrackMatchFeedback? feedback = null,
        Func<SoulseekTrackSource, bool>? unavailable = null,
        int minimumScore = 60) =>
        RankScoredCandidates(results, track, preference, feedback, unavailable).Where(item => item.Score >= minimumScore).ToArray();

    private static List<TrackMatchScore> RankScoredCandidates(
        IEnumerable<SoulseekTrackSource> results,
        SpotifyTrackMetadata track,
        string preference,
        TrackMatchFeedback? feedback,
        Func<SoulseekTrackSource, bool>? unavailable) =>
        results.Where(source => unavailable?.Invoke(source) != true)
            .Select(source => ScoreCandidate(source, track, feedback))
            .Where(item => item.Score > 0)
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.CharacterAlias)
            .ThenByDescending(item => item.Source.SlotsAvailable)
            .ThenByDescending(item => string.Equals(item.Source.FileType, preference, StringComparison.Ordinal))
            .ThenByDescending(item => item.Endorsed)
            .ThenByDescending(item => item.AlbumMatch)
            .ThenByDescending(item => Math.Min(double.IsNaN(item.Source.Speed) ? 0 : item.Source.Speed, 100_000_000))
            .ToList();

    private static (string Core, string[] Tags, string Variants) ParseTitle(string? value)
    {
        var variants = new List<string>();
        var core = FeaturedParenthetical.Replace(value ?? string.Empty, " ");
        core = FeaturedSuffix.Replace(core, string.Empty);
        core = Bracketed.Replace(core, match =>
        {
            var inside = match.Groups[1].Value;
            if (VersionPattern.IsMatch(inside) && !OriginalMixOrVersion.IsMatch(inside))
            {
                variants.Add(inside);
                return " ";
            }
            return Benign.IsMatch(inside) || DateOrBpm.IsMatch(inside) ? " " : match.Value;
        });
        core = DashSuffix.Replace(core, match =>
        {
            var suffix = match.Groups[1].Value;
            if (VersionPattern.IsMatch(suffix) && !OriginalMixOrVersion.IsMatch(suffix))
            {
                variants.Add(suffix);
                return " ";
            }
            return Benign.IsMatch(suffix) ? " " : match.Value;
        });
        core = KnownSuffix.Replace(core, match =>
        {
            var suffix = match.Groups[1].Value;
            if (!Benign.IsMatch(suffix)) variants.Add(suffix);
            return " ";
        });

        var variantText = string.Join(' ', variants);
        var tags = VersionTags(variantText);
        return (Normalise(core), tags, Normalise(variantText));
    }

    private static string[] VersionTags(string text)
    {
        var value = Normalise(text);
        var tags = VersionTagPatterns.Where(item => item.Pattern.IsMatch(value)).Select(item => item.Name).ToList();
        if (Regex.IsMatch(value, @"\bmix\b", RegexOptions.CultureInvariant)
            && !OriginalMixOnly.IsMatch(value)) tags.Add("mix");
        return tags.ToArray();
    }

    private static string StripArtist(string core, IReadOnlyList<string> artists)
    {
        foreach (var artist in artists)
        {
            if (core.StartsWith(artist + " ", StringComparison.Ordinal)) core = core[(artist.Length + 1)..];
            else if (core.EndsWith(" " + artist, StringComparison.Ordinal)) core = core[..^(artist.Length + 1)];
        }
        return LeadingShortTrackNumber.Replace(core, string.Empty);
    }

    private static bool IsArtistSection(string value, IReadOnlyList<string> artists) =>
        artists.Contains(Normalise(value), StringComparer.Ordinal) || artists.Contains(MatchText(value), StringComparer.Ordinal);

    private static HashSet<string> RemixWords(string value) =>
        Words(value).Where(word => word is not ("remix" or "mix" or "rework" or "version" or "the" or "a"))
            .ToHashSet(StringComparer.Ordinal);

    private static IEnumerable<string> Words(string value) => Normalise(value).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static bool SameSignature(string? left, string right) =>
        left is not null && string.Equals(LatinFold(left), LatinFold(right), StringComparison.Ordinal);

    private static string PathlessExtension(string file)
    {
        var index = file.LastIndexOf('.');
        return index <= 0 ? file : file[..index];
    }

    private static string Extension(string file)
    {
        var index = file.LastIndexOf('.');
        return index < 0 ? string.Empty : file[index..];
    }
}
