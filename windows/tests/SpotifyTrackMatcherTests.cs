using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests;

[TestClass]
public sealed class SpotifyTrackMatcherTests
{
    private static readonly SpotifyTrackMetadata Teardrop = new(
        "Massive Attack", "Teardrop", 330_000, "Mezzanine");

    [TestMethod]
    public void NodeParityCorpusKeepsExactAndDiacriticEquivalentMatchesAutomatic()
    {
        var exact = SpotifyTrackMatcher.ScoreCandidate(
            Source("Massive Attack - Teardrop.mp3", 330), Teardrop);
        Assert.AreEqual(100, exact.Score);
        Assert.IsTrue(exact.Eligible);
        Assert.IsTrue(exact.AutoDownloadEligible);
        Assert.IsFalse(exact.CharacterAlias);
        Assert.AreEqual(".mp3", exact.Source.FileType);
        Assert.AreEqual("Exact title; artist confirmed; duration differs by 0.0s", exact.Reason);

        var diacritics = SpotifyTrackMatcher.ScoreCandidate(
            Source("Beyonce - Deja Vu.mp3", 240), new SpotifyTrackMetadata("Beyoncé", "Déjà Vu", 240_000));
        Assert.AreEqual(100, diacritics.Score);
        Assert.IsTrue(diacritics.Eligible);
        Assert.IsFalse(diacritics.CharacterAlias);
    }

    [TestMethod]
    public void FuzzyTitleWithoutDurationIsReviewableButCannotAutoDownload()
    {
        var result = SpotifyTrackMatcher.ScoreCandidate(
            Source("Massive Attack - Teardropx.mp3", null), Teardrop);

        Assert.AreEqual(86, result.Score);
        Assert.IsTrue(result.Eligible);
        Assert.IsTrue(result.Score < 90);
        Assert.IsFalse(result.AutoDownloadEligible);
        Assert.AreEqual(8.0 / 9.0, result.TitleSimilarity, 0.0000001);
        Assert.AreEqual("Similar title; artist confirmed; duration unavailable", result.Reason);
    }

    [TestMethod]
    public void LatinAliasNeedsArtistAndTitleConfidenceAndReportsTheAlias()
    {
        var result = SpotifyTrackMatcher.ScoreCandidate(
            Source("LUCO - Night Drive.mp3", 210), new SpotifyTrackMetadata("LUCØ", "Night Drive", 210_000));

        Assert.AreEqual(100, result.Score);
        Assert.IsTrue(result.Eligible);
        Assert.IsTrue(result.CharacterAlias);
        StringAssert.Contains(result.Reason, "common Latin spelling equivalent");
    }

    [TestMethod]
    public void WrongArtistRecordingVersionNamedRemixTitleNumberAndDurationAreRejected()
    {
        AssertRejected(Source("Other Artist - Teardrop.mp3", 330), Teardrop,
            "Artist is not confirmed in the filename or folders");
        AssertRejected(Source("Massive Attack - Teardrop (Live).mp3", 330), Teardrop,
            "Different recording version");
        AssertRejected(Source("Artist - Song (Bob Remix).mp3", 200),
            new SpotifyTrackMetadata("Artist", "Song (Alice Remix)", 200_000), "Different named remix");
        AssertRejected(Source("Artist - Song 2.mp3", 200),
            new SpotifyTrackMetadata("Artist", "Song 1", 200_000), "Different title number");
        AssertRejected(Source("Massive Attack - Teardrop.mp3", 360), Teardrop,
            "Duration differs too much from Spotify");
    }

    [TestMethod]
    public void MissingRequestedVersionAndMarginalDurationCapConfidenceBelowAutomaticThreshold()
    {
        var missingVersion = SpotifyTrackMatcher.ScoreCandidate(
            Source("Massive Attack - Teardrop.mp3", 330),
            new SpotifyTrackMetadata("Massive Attack", "Teardrop - Radio Edit", 330_000));
        Assert.AreEqual(89, missingVersion.Score);
        Assert.IsTrue(missingVersion.Eligible);
        Assert.IsFalse(missingVersion.AutoDownloadEligible);
        Assert.IsFalse(missingVersion.Score >= 90);
        StringAssert.Contains(missingVersion.Reason, "requested version is not labelled");

        var marginalDuration = SpotifyTrackMatcher.ScoreCandidate(
            Source("Massive Attack - Teardrop.mp3", 342), Teardrop);
        Assert.AreEqual(89, marginalDuration.Score);
        Assert.IsTrue(marginalDuration.Eligible);
        Assert.IsFalse(marginalDuration.Score >= 90);
    }

    [TestMethod]
    public void DurationBoundaryValuesMatchNodePresenceAndRejectionRules()
    {
        var target = new SpotifyTrackMetadata("Massive Attack", "Teardrop", 330_000);

        AssertRejected(Source("Massive Attack - Teardrop.mp3", double.PositiveInfinity), target,
            "Duration differs too much from Spotify");

        foreach (var unavailable in new double?[] { null, 0, -1, double.NegativeInfinity, double.NaN })
        {
            var result = SpotifyTrackMatcher.ScoreCandidate(Source("Massive Attack - Teardrop.mp3", unavailable), target);
            Assert.AreEqual(93, result.Score, $"Unexpected confidence for duration {unavailable}.");
            Assert.IsTrue(result.Eligible);
            Assert.IsNull(result.DurationDifferenceSeconds);
        }
    }

    [TestMethod]
    public void ShortTitleFuzzyMatchesAreCappedBelowReviewThreshold()
    {
        var result = SpotifyTrackMatcher.ScoreCandidate(
            Source("MGMT - Kidz.mp3", 300), new SpotifyTrackMetadata("MGMT", "Kids", 300_000));
        Assert.IsTrue(result.Score < 75);
        Assert.IsFalse(result.Eligible);
    }

    [TestMethod]
    public void RejectionFeedbackMatchesStableSourceKeyAndLatinFoldedSignature()
    {
        var source = Source("LUCO - Night Drive.mp3", 210);
        var target = new SpotifyTrackMetadata("LUCØ", "Night Drive", 210_000);
        var rejectedBySignature = new TrackMatchFeedback(Rejected:
            [new TrackMatchFeedbackEntry(Signature: "lucø night drive mp3|100|210")]);
        var rejectedByPeerKey = new TrackMatchFeedback(Rejected:
            [new TrackMatchFeedbackEntry(Key: "peer|luco - night drive.mp3")]);

        AssertRejected(source, target, "Previously marked as the wrong version", rejectedBySignature);
        AssertRejected(source, target, "Previously marked as the wrong version", rejectedByPeerKey);

        var differentlyFormatted = new TrackMatchFeedback(Rejected:
            [new TrackMatchFeedbackEntry(Signature: "LUCØ - NIGHT DRIVE.MP3|100|210")]);
        Assert.IsTrue(SpotifyTrackMatcher.ScoreCandidate(source, target, differentlyFormatted).Eligible,
            "Persisted signatures are compared after alias folding only; punctuation and case are not normalised again.");
    }

    [TestMethod]
    public void RankingUsesPreferredFormatAfterIdentityAndConfidenceTie()
    {
        var highSpeedFlac = Source("Massive Attack - Teardrop.flac", 330, speed: 999_999_999);
        var slowMp3 = Source("Massive Attack - Teardrop.mp3", 330, speed: 1);

        var ranked = SpotifyTrackMatcher.RankCandidates([highSpeedFlac, slowMp3], Teardrop, ".mp3");

        Assert.AreEqual(2, ranked.Count);
        Assert.AreEqual(".mp3", ranked[0].Source.FileType);
    }

    [TestMethod]
    public void ReviewRankingIncludesUncertainMatchesAndHonoursAvailabilityFilter()
    {
        var source = Source("Massive Attack - Teardr.mp3", null);
        var review = SpotifyTrackMatcher.RankReviewCandidates([source], Teardrop, ".mp3");
        Assert.AreEqual(1, review.Count);
        Assert.IsTrue(review[0].Score >= 60 && review[0].Score < 75);

        var hidden = SpotifyTrackMatcher.RankReviewCandidates([source], Teardrop, ".mp3", unavailable: _ => true);
        Assert.AreEqual(0, hidden.Count);
    }

    [TestMethod]
    public void IncompleteUnsupportedOrOversizedSourceDetailsAreRejected()
    {
        AssertRejected(Source("Massive Attack - Teardrop.wav", 330), Teardrop,
            "Unsupported or incomplete source details");
        AssertRejected(new SoulseekTrackSource("", "Massive Attack - Teardrop.mp3", 100, 330), Teardrop,
            "Unsupported or incomplete source details");
        AssertRejected(new SoulseekTrackSource("Peer", new string('x', 1501) + ".mp3", 100, 330), Teardrop,
            "Unsupported or incomplete source details");
        AssertRejected(new SoulseekTrackSource("Peer", "Massive Attack - Teardrop.mp3", double.NaN, 330), Teardrop,
            "Unsupported or incomplete source details");
    }

    [TestMethod]
    public void QueryPlanAlwaysChecksLiteralUnicodeBeforeAsciiAliases()
    {
        var plan = SpotifyTrackQueryPlanner.Build(new SpotifyTrackMetadata("LUCØ", "Superstar", 210_000));

        Assert.AreEqual("Artist and title", plan[0].Kind);
        Assert.AreEqual("LUCØ Superstar", plan[0].Query);
        Assert.AreEqual("ASCII artist and title fallback", plan[1].Kind);
        Assert.AreEqual("luco superstar", plan[1].Query);
        Assert.IsTrue(plan.Count <= 5);
    }

    [TestMethod]
    public void QueryPlanPreservesRemixTextAndAvoidsGenericAlbumFallbacks()
    {
        var plan = SpotifyTrackQueryPlanner.Build(
            new SpotifyTrackMetadata("Luca Testa", "Last Christmas - Hardstyle Remix", 240_000, "Greatest Hits"));

        Assert.AreEqual("Luca Testa Last Christmas - Hardstyle Remix", plan[0].Query);
        Assert.IsTrue(plan.Any(query => query.Query.Contains("hardstyle remix", StringComparison.OrdinalIgnoreCase)));
        Assert.IsFalse(plan.Any(query => query.Kind == "Album with artist cross-check"));
        Assert.IsTrue(plan.Count <= 5);
    }

    [TestMethod]
    public void QueryPlanMatchesFullUnicodeAliasAndAlbumFallbackOrder()
    {
        var plan = SpotifyTrackQueryPlanner.Build(new SpotifyTrackMetadata(
            "LUCØ", "Superstar - Hardstyle Remix", 210_000, "Mødern Classics"));

        CollectionAssert.AreEqual(new[]
        {
            new SpotifyTrackSearchQuery("Artist and title", "LUCØ Superstar - Hardstyle Remix", 3500),
            new SpotifyTrackSearchQuery("ASCII artist and title fallback", "luco superstar hardstyle remix", 3500),
            new SpotifyTrackSearchQuery("Title with artist cross-check", "superstar", 3500),
            new SpotifyTrackSearchQuery("Remix/version title with artist cross-check", "superstar hardstyle remix", 3500),
            new SpotifyTrackSearchQuery("Artist catalogue", "lucø", 4500),
            new SpotifyTrackSearchQuery("ASCII artist catalogue fallback", "luco", 4500),
            new SpotifyTrackSearchQuery("Album with artist cross-check", "modern classics", 3500),
        }, plan.ToArray());
    }

    private static SoulseekTrackSource Source(string file, double? duration, double speed = 100) =>
        new("Peer", file, 100, duration, SlotsAvailable: true, Speed: speed);

    private static void AssertRejected(
        SoulseekTrackSource source,
        SpotifyTrackMetadata track,
        string reason,
        TrackMatchFeedback? feedback = null)
    {
        var result = SpotifyTrackMatcher.ScoreCandidate(source, track, feedback);
        Assert.AreEqual(0, result.Score);
        Assert.IsFalse(result.Eligible);
        Assert.AreEqual(reason, result.Reason);
    }
}
