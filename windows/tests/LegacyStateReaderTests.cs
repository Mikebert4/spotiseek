using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests;

[TestClass]
public sealed class LegacyStateReaderTests
{
    [TestMethod]
    public void ReadsVersionOneStateReadOnlyAndRetainsConfiguredValues()
    {
        using var fixture = new LegacyStateFixture();
        var before = fixture.ReadAllFiles();
        var snapshot = new LegacyStateReader().Read(fixture.Paths);

        Assert.AreEqual(1, snapshot.DownloadHistoryTrackCount);
        Assert.AreEqual(@"C:\Users\Fixture\OneDrive\Music", snapshot.DownloadSettings?.ParentFolder);
        Assert.AreEqual(10, snapshot.DownloadSettings?.ParallelDownloads);
        Assert.AreEqual(1, snapshot.SkippedSongs.Count);
        Assert.AreEqual("spotify:track:fixture", snapshot.SkippedSongs[0].Uri);
        Assert.AreEqual(1, snapshot.MatchFeedbackTrackCount);
        Assert.AreEqual(1, snapshot.PendingReviewCount);
        Assert.IsTrue(snapshot.HasSearchPolicy);
        Assert.IsTrue(snapshot.HasEncryptedCredentials);

        CollectionAssert.AreEquivalent(before, fixture.ReadAllFiles());
    }

    [TestMethod]
    public void MissingStateFilesProduceAnEmptySnapshotWithoutCreatingFiles()
    {
        using var fixture = new LegacyStateFixture(writeState: false);

        var snapshot = new LegacyStateReader().Read(fixture.Paths);

        Assert.AreEqual(0, snapshot.DownloadHistoryTrackCount);
        Assert.IsNull(snapshot.DownloadSettings);
        Assert.AreEqual(0, snapshot.SkippedSongs.Count);
        Assert.AreEqual(0, snapshot.MatchFeedbackTrackCount);
        Assert.AreEqual(0, snapshot.PendingReviewCount);
        Assert.IsFalse(snapshot.HasSearchPolicy);
        Assert.IsFalse(snapshot.HasEncryptedCredentials);
        Assert.AreEqual(0, Directory.GetFiles(fixture.Root).Length);
    }

    [TestMethod]
    public void UnsupportedHistoryVersionFailsClosedAndLeavesSourceUntouched()
    {
        using var fixture = new LegacyStateFixture(writeState: false);
        var path = fixture.Paths.DownloadHistory;
        const string unsupported = "{\"version\":2,\"tracks\":{}}";
        File.WriteAllText(path, unsupported);

        var error = Assert.ThrowsExactly<InvalidDataException>(() => new LegacyStateReader().Read(fixture.Paths));

        StringAssert.Contains(error.Message, "download-history.json");
        Assert.AreEqual(unsupported, File.ReadAllText(path));
    }

    [TestMethod]
    public void RelativeConfiguredMusicFolderFailsClosed()
    {
        using var fixture = new LegacyStateFixture(writeState: false);
        File.WriteAllText(fixture.Paths.DownloadSettings, "{\"version\":1,\"revision\":1,\"parentFolder\":\"Music\",\"parallelDownloads\":10}");

        Assert.ThrowsExactly<InvalidDataException>(() => new LegacyStateReader().Read(fixture.Paths));
    }

    [TestMethod]
    public void MalformedJsonFailsClosedAndLeavesSourceUntouched()
    {
        using var fixture = new LegacyStateFixture(writeState: false);
        const string malformed = "{not-json";
        File.WriteAllText(fixture.Paths.DownloadHistory, malformed);

        var error = Assert.ThrowsExactly<InvalidDataException>(() => new LegacyStateReader().Read(fixture.Paths));

        StringAssert.Contains(error.Message, "download-history.json");
        Assert.AreEqual(malformed, File.ReadAllText(fixture.Paths.DownloadHistory));
    }

    [TestMethod]
    public void SkipEntryWithWrongShapeFailsClosedAndLeavesSourceUntouched()
    {
        using var fixture = new LegacyStateFixture(writeState: false);
        const string invalid = "{\"version\":1,\"revision\":1,\"tracks\":[\"not an object\"]}";
        File.WriteAllText(fixture.Paths.SkippedSongs, invalid);

        var error = Assert.ThrowsExactly<InvalidDataException>(() => new LegacyStateReader().Read(fixture.Paths));

        StringAssert.Contains(error.Message, "skipped-songs.json");
        Assert.AreEqual(invalid, File.ReadAllText(fixture.Paths.SkippedSongs));
    }

    [TestMethod]
    public void SearchPolicyMustUsePersistedNonNegativeSafeIntegerTimestamps()
    {
        foreach (var invalidValue in new[] { "-1", "1.5", "9007199254740992", "null" })
        {
            using var fixture = new LegacyStateFixture(writeState: false);
            var invalid = $"{{\"version\":1,\"nextStartAt\":{invalidValue},\"pausedUntil\":0}}";
            File.WriteAllText(fixture.Paths.SearchPolicy, invalid);

            Assert.ThrowsExactly<InvalidDataException>(() => new LegacyStateReader().Read(fixture.Paths), invalidValue);
            Assert.AreEqual(invalid, File.ReadAllText(fixture.Paths.SearchPolicy));
        }
    }

    [TestMethod]
    public void DownloadSettingsRetainLegacyDefaultParallelismWhenFieldIsAbsent()
    {
        using var fixture = new LegacyStateFixture(writeState: false);
        File.WriteAllText(fixture.Paths.DownloadSettings, "{\"version\":1,\"parentFolder\":\"C:\\\\Music\"}");

        var snapshot = new LegacyStateReader().Read(fixture.Paths);

        Assert.AreEqual(10, snapshot.DownloadSettings?.ParallelDownloads);
        Assert.AreEqual(@"C:\Music", snapshot.DownloadSettings?.ParentFolder);
    }

    [TestMethod]
    public void InvalidSavedParallelismFailsClosed()
    {
        foreach (var invalidValue in new[] { "0", "21", "1.5", "\"10\"" })
        {
            using var fixture = new LegacyStateFixture(writeState: false);
            var invalid = $"{{\"version\":1,\"parentFolder\":\"C:\\\\Music\",\"parallelDownloads\":{invalidValue}}}";
            File.WriteAllText(fixture.Paths.DownloadSettings, invalid);

            Assert.ThrowsExactly<InvalidDataException>(() => new LegacyStateReader().Read(fixture.Paths), invalidValue);
            Assert.AreEqual(invalid, File.ReadAllText(fixture.Paths.DownloadSettings));
        }
    }

    [TestMethod]
    public void CredentialFileIsOnlyDetectedAndNeverIncludedInSnapshotValues()
    {
        using var fixture = new LegacyStateFixture(writeState: false);
        File.WriteAllText(fixture.Paths.EncryptedCredentials, "synthetic-encrypted-credential-marker");

        var snapshot = new LegacyStateReader().Read(fixture.Paths);

        Assert.IsTrue(snapshot.HasEncryptedCredentials);
        Assert.IsFalse(snapshot.ToString()!.Contains("synthetic-encrypted-credential-marker", StringComparison.Ordinal));
    }

    private sealed class LegacyStateFixture : IDisposable
    {
        public LegacyStateFixture(bool writeState = true)
        {
            Root = Path.Combine(AppContext.BaseDirectory, "test-fixtures", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Paths = SpotifySeekDataPaths.FromArguments(AppContext.BaseDirectory, ["--data-directory", Root]);
            if (writeState)
            {
                Write(SpotifySeekDataPaths.DownloadHistoryName, "{\"version\":1,\"tracks\":{\"spotify:track:fixture|.mp3\":[{\"path\":\"C:\\\\Music\\\\Fixture.mp3\",\"size\":12,\"mtimeMs\":1}]}}");
                Write(SpotifySeekDataPaths.DownloadSettingsName, "{\"version\":1,\"revision\":1796540000000,\"parentFolder\":\"C:\\\\Users\\\\Fixture\\\\OneDrive\\\\Music\",\"parallelDownloads\":10}");
                Write(SpotifySeekDataPaths.SkippedSongsName, "{\"version\":1,\"revision\":1796540000001,\"tracks\":[{\"uri\":\"spotify:track:fixture\",\"artist\":\"Fixture Artist\",\"title\":\"Fixture Track\",\"skippedAt\":\"2026-12-06T00:00:00Z\"}]}");
                Write(SpotifySeekDataPaths.TrackMatchesName, "{\"version\":1,\"tracks\":{\"spotify:track:fixture\":{\"accepted\":[],\"rejected\":[],\"hashes\":[]}},\"reviews\":[{\"id\":\"fixture-review\"}]}");
                Write(SpotifySeekDataPaths.SearchPolicyName, "{\"version\":1,\"nextStartAt\":1796540000000,\"pausedUntil\":0,\"pauseReason\":\"\"}");
                File.WriteAllText(Paths.EncryptedCredentials, "synthetic-encrypted-credential-marker");
            }
        }

        public string Root { get; }
        public SpotifySeekDataPaths Paths { get; }

        public Dictionary<string, string> ReadAllFiles() => Directory.GetFiles(Root)
            .ToDictionary(path => Path.GetFileName(path) ?? throw new InvalidDataException("Test fixture path has no filename."), File.ReadAllText, StringComparer.OrdinalIgnoreCase);

        private void Write(string filename, string json) => File.WriteAllText(Path.Combine(Root, filename), json);

        public void Dispose()
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
    }
}
