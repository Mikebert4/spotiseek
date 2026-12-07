using System.Diagnostics;
using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests.Transport;

[TestClass]
public sealed class SpotifyNativeDownloadLibraryTests
{
    private const string Format = ".mp3";
    private static readonly SpotifyPlaylist Playlist = new("edm-remix-fixture", "Fixture playlist", "owner", false, null);
    private static readonly byte[] NewBytes = [2, 3, 5, 7, 11, 13, 17, 19];

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task CleanInstallSavesWindowsMusicWithoutCreatingItAndLoadsTheSameChoiceOnRestart()
    {
        using var fixture = new Fixture();
        using (var history = SpotifyNativeDownloadHistory.Open(fixture.Paths))
        {
            await using var jobs = await fixture.OpenAsync(history);
            var initial = jobs.ReadSettings();
            Assert.AreEqual(new SpotifyWorkerSettings(fixture.WindowsMusic, 10), initial);
            Assert.IsTrue(File.Exists(fixture.Paths.DownloadSettings));
            Assert.IsFalse(Directory.Exists(fixture.WindowsMusic));

            var liked = Playlist with { Id = SpotifyWebApiClient.LikedSongsId, Name = "Liked Songs", IsLikedSongs = true };
            var plan = jobs.Prepare(liked, [Song("New")], new());
            var preview = await jobs.PreviewAsync(plan, fixture.Deadline);
            Assert.AreEqual(Path.Combine(fixture.WindowsMusic, "Spotify Liked"), preview.Directory);
            Assert.AreEqual("ready", preview.Rows.Single().State);
            Assert.AreEqual("__liked_songs__", plan.Playlist.Id);
            Assert.IsFalse(Directory.Exists(fixture.WindowsMusic));
            Assert.IsFalse(File.Exists(fixture.Paths.DownloadHistory));
            Assert.IsFalse(File.Exists(fixture.Paths.TrackMatches));
        }

        using var reopened = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        await using var restarted = await fixture.OpenAsync(reopened, alternateDefault: fixture.Alternate);
        Assert.AreEqual(fixture.WindowsMusic, restarted.ReadSettings().ParentFolder);
        Assert.IsFalse(Directory.Exists(fixture.WindowsMusic));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LegacyHistoryOrSettingsPreservesThePreviousDefault(bool hasHistory)
    {
        using var fixture = new Fixture();
        if (hasHistory) await File.WriteAllTextAsync(fixture.Paths.DownloadHistory, """{"version":1,"tracks":{}}""", fixture.Deadline);
        else await File.WriteAllTextAsync(fixture.Paths.EncryptedCredentials, "fixture legacy marker", fixture.Deadline);
        using var history = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        await using var jobs = await fixture.OpenAsync(history);

        Assert.AreEqual(fixture.LegacyMusic, jobs.ReadSettings().ParentFolder);
        Assert.IsFalse(File.Exists(fixture.Paths.DownloadSettings));
        Assert.IsFalse(Directory.Exists(fixture.LegacyMusic));
        var saved = await jobs.UpdateSettingsAsync(parallelDownloads: 15, cancellationToken: fixture.Deadline);
        Assert.AreEqual(fixture.LegacyMusic, saved.ParentFolder);
        Assert.AreEqual(15, saved.ParallelDownloads);
        Assert.IsFalse(Directory.Exists(fixture.LegacyMusic));
    }

    [TestMethod]
    public async Task ConcurrentFieldChangesMergeAndAPreparedBatchUsesTheSameFolderAsItsPreview()
    {
        using var fixture = new Fixture();
        using var history = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        await using var jobs = await fixture.OpenAsync(history, alternateDefault: fixture.Alternate);
        var track = Song("Snapshot");
        track.Artists = ["Fixture Artist"];
        var captured = jobs.Prepare(Playlist, [track], new());
        var preview = await jobs.PreviewAsync(captured, fixture.Deadline);
        Assert.AreEqual(Path.Combine(fixture.Alternate, "Fixture playlist [edm-remix-fixture]"), preview.Directory);
        Assert.AreEqual(captured.Settings.Revision, preview.SettingsRevision);
        Assert.IsFalse(Directory.Exists(preview.Directory));
        track.Title = "Changed in UI";
        track.Artists[0] = "Changed in UI";

        var folderChange = jobs.UpdateSettingsAsync(parentFolder: fixture.Second, cancellationToken: fixture.Deadline);
        var countChange = jobs.UpdateSettingsAsync(parallelDownloads: 3, cancellationToken: fixture.Deadline);
        await Task.WhenAll(folderChange, countChange);
        var updated = jobs.ReadSettings();
        Assert.AreEqual(fixture.Second, updated.ParentFolder);
        Assert.AreEqual(3, updated.ParallelDownloads);
        Assert.AreEqual(Math.Max(folderChange.Result.Revision, countChange.Result.Revision), updated.Revision);
        Assert.AreNotEqual(folderChange.Result.Revision, countChange.Result.Revision);
        Assert.AreEqual("Fixture Artist", captured.Tracks.Single().Item.Search.Track.Artists!.Single());

        var job = await fixture.FinishAsync(jobs, jobs.Start(captured));
        Assert.AreEqual(preview.Directory, job.Directory);
        Assert.AreEqual("complete", job.Tracks.Single().State);
        Assert.IsFalse(string.IsNullOrWhiteSpace(job.Tracks.Single().FileRevision));
        CollectionAssert.AreEqual(NewBytes, await File.ReadAllBytesAsync(
            Path.Combine(preview.Directory, "Fixture Artist - Snapshot.mp3"), fixture.Deadline));
        Assert.IsFalse(File.Exists(Path.Combine(preview.Directory, "Fixture Artist - Changed in UI.mp3")));

        var next = jobs.Prepare(Playlist, [Song("Next")], new());
        Assert.AreEqual(Path.Combine(fixture.Second, "Fixture playlist [edm-remix-fixture]"), next.Directory);
        Assert.AreEqual(3, next.Settings.ParallelDownloads);
        Assert.IsFalse(Directory.Exists(next.Directory));
    }

    [TestMethod]
    [DataRow("copy", "local_available", "copied")]
    [DataRow("skip", "will_skip_local", "exists_elsewhere")]
    [DataRow("download", "ready", "complete")]
    public async Task PreviewUsesTheSameLocalFileRulesAsTheBatchAndWritesNothing(
        string action, string expectedLocalPreview, string expectedLocalResult)
    {
        using var fixture = new Fixture();
        using var history = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        await using var jobs = await fixture.OpenAsync(history, alternateDefault: fixture.Alternate);
        var existing = Song("Present");
        var known = Song("Known");
        var wrong = Song("Wrong");
        var review = Song("Review");
        var skipped = Song("Skipped");
        var plan = jobs.Prepare(Playlist, [existing, known, wrong, review, skipped, Song("Missing")], new(Format, action));
        Directory.CreateDirectory(plan.Directory);
        var existingPath = Path.Combine(plan.Directory, "Fixture Artist - Present.flac");
        await File.WriteAllBytesAsync(existingPath, [42], fixture.Deadline);
        var knownPath = Path.Combine(fixture.Second, "Original basename.mp3");
        await File.WriteAllBytesAsync(knownPath, [8, 9, 10], fixture.Deadline);
        await history.RecordCompletedAsync(known.Uri, Format, knownPath, SourceFor(known.Title), null);
        var wrongPath = Path.Combine(plan.Directory, "Fixture Artist - Wrong.mp3");
        await File.WriteAllBytesAsync(wrongPath, [1, 3], fixture.Deadline);
        var wrongSource = SourceFor(wrong.Title);
        await history.RecordCompletedAsync(wrong.Uri, Format, wrongPath, wrongSource, null);
        var rejectedId = await MakeReviewAsync(history, plan.Tracks[2], wrongSource, fixture.Deadline);
        await history.MatchReviews.RejectAsync(rejectedId, fixture.Deadline);
        var pendingId = await MakeReviewAsync(history, plan.Tracks[3], SourceFor(review.Title), fixture.Deadline);
        await jobs.SetSkippedAsync(skipped, true, fixture.Deadline);
        var historyBefore = await File.ReadAllBytesAsync(fixture.Paths.DownloadHistory, fixture.Deadline);
        var reviewsBefore = await File.ReadAllBytesAsync(fixture.Paths.TrackMatches, fixture.Deadline);
        var filesBefore = Directory.GetFiles(plan.Directory);

        var preview = await jobs.PreviewAsync(plan, fixture.Deadline);

        CollectionAssert.AreEqual(new[] { "exists", expectedLocalPreview, "wrong_version", "needs_review", "skipped", "ready" },
            preview.Rows.Select(row => row.State).ToArray());
        CollectionAssert.AreEqual(new[] { "0", "1", "2", "3", "4", "5" }, preview.Rows.Select(row => row.Id).ToArray());
        Assert.AreEqual(existing.Uri, preview.Rows[0].Uri);
        Assert.AreEqual(100, preview.Rows[0].Percent);
        StringAssert.StartsWith(preview.Rows[0].FileRevision!, "1:");
        Assert.IsNull(preview.Rows[1].FileRevision);
        Assert.AreEqual(pendingId, preview.Rows[3].ReviewId);
        Assert.AreEqual(jobs.ReadSkippedSongs().Revision, preview.SkipRevision);
        CollectionAssert.AreEqual(historyBefore, await File.ReadAllBytesAsync(fixture.Paths.DownloadHistory, fixture.Deadline));
        CollectionAssert.AreEqual(reviewsBefore, await File.ReadAllBytesAsync(fixture.Paths.TrackMatches, fixture.Deadline));
        CollectionAssert.AreEquivalent(filesBefore, Directory.GetFiles(plan.Directory));

        // The preview has gone stale. Its source disappears before the actual job starts.
        File.Delete(existingPath);
        var final = await fixture.FinishAsync(jobs, jobs.Start(plan));
        CollectionAssert.AreEqual(new[] { "complete", expectedLocalResult, "wrong_version", "needs_review", "skipped", "complete" },
            final.Tracks.Select(row => row.State).ToArray());
        StringAssert.StartsWith(final.Tracks[0].FileRevision!, "8:");
        Assert.AreEqual(preview.Rows[2].FileRevision, (await jobs.PreviewAsync(plan, fixture.Deadline)).Rows[2].FileRevision);
        var copied = Path.Combine(plan.Directory, "Original basename.mp3");
        if (action == "copy") CollectionAssert.AreEqual(new byte[] { 8, 9, 10 }, File.ReadAllBytes(copied));
        else Assert.IsFalse(File.Exists(copied));
        CollectionAssert.AreEqual(new byte[] { 1, 3 }, File.ReadAllBytes(wrongPath));
    }

    [TestMethod]
    public async Task ANewSkipInvalidatesThePreviewRevisionAndAnOldPlanStillObeysIt()
    {
        using var fixture = new Fixture();
        using var history = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        await using var jobs = await fixture.OpenAsync(history, alternateDefault: fixture.Alternate);
        var track = Song("Skip after preview");
        var prepared = jobs.Prepare(Playlist, [track], new());
        var earlier = await jobs.PreviewAsync(prepared, fixture.Deadline);
        Assert.AreEqual("ready", earlier.Rows.Single().State);

        var saved = await jobs.SetSkippedAsync(track, true, fixture.Deadline);
        var final = await fixture.FinishAsync(jobs, jobs.Start(prepared));
        var refreshed = await jobs.PreviewAsync(prepared, fixture.Deadline);

        Assert.IsTrue(saved.Revision > earlier.SkipRevision);
        Assert.AreEqual(saved.Revision, refreshed.SkipRevision);
        Assert.AreEqual("skipped", refreshed.Rows.Single().State);
        Assert.AreEqual("skipped", final.Tracks.Single().State);
        Assert.IsFalse(Directory.Exists(prepared.Directory));
        Assert.IsFalse(File.Exists(fixture.Paths.DownloadHistory));
    }

    [TestMethod]
    public async Task ARejectedSettingsWriteKeepsThePreviousSnapshotAndLeavesTheStateFileIntact()
    {
        using var fixture = new Fixture();
        using var history = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        await using var jobs = await fixture.OpenAsync(history, alternateDefault: fixture.Alternate);
        var before = jobs.ReadSettings();
        var original = await File.ReadAllBytesAsync(fixture.Paths.DownloadSettings, fixture.Deadline);
        using (File.Open(fixture.Paths.DownloadSettings, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var blocked = await Assert.ThrowsAsync<Exception>(() => jobs.UpdateSettingsAsync(parentFolder: fixture.Second,
                cancellationToken: fixture.Deadline));
            Assert.IsTrue(blocked is IOException or UnauthorizedAccessException);
        }

        await Assert.ThrowsAsync<IOException>(() => jobs.UpdateSettingsAsync(parentFolder: Path.Combine(fixture.Second, "missing"),
            cancellationToken: fixture.Deadline));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => jobs.UpdateSettingsAsync(parallelDownloads: 21,
            cancellationToken: fixture.Deadline));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => jobs.UpdateSettingsAsync(parentFolder: "relative",
            cancellationToken: fixture.Deadline));
        Assert.AreEqual(before, jobs.ReadSettings());
        CollectionAssert.AreEqual(original, await File.ReadAllBytesAsync(fixture.Paths.DownloadSettings, fixture.Deadline));
        Assert.IsEmpty(Directory.GetFiles(fixture.Paths.Root, "*.tmp"));
    }

    [TestMethod]
    public async Task CorruptSettingsDoNotFallBackToAConvenientFolderOrOverwriteTheOriginal()
    {
        using var fixture = new Fixture();
        const string corrupt = """{"version":1,"parentFolder":"relative","parallelDownloads":10}""";
        await File.WriteAllTextAsync(fixture.Paths.DownloadSettings, corrupt, fixture.Deadline);
        using var history = SpotifyNativeDownloadHistory.Open(fixture.Paths);

        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await fixture.OpenAsync(history));

        Assert.AreEqual(corrupt, await File.ReadAllTextAsync(fixture.Paths.DownloadSettings, fixture.Deadline));
        Assert.IsFalse(Directory.Exists(fixture.WindowsMusic));
    }

    [TestMethod]
    public void FolderNamesKeepThePlaylistSuffixAndDoNotSplitAnEmojiOrUseAnInvalidComponent()
    {
        using var fixture = new Fixture();
        var prefix = "A" + new string('x', 74);
        var name = prefix + "🎵 longer";
        var first = SpotifyNativeDownloadPaths.PlaylistDirectory(fixture.Alternate, Playlist with { Id = "p", Name = name });
        var second = SpotifyNativeDownloadPaths.PlaylistDirectory(fixture.Alternate, Playlist with { Id = "q", Name = name });
        Assert.AreEqual(prefix + "\uFFFD [p]", Path.GetFileName(first));
        Assert.AreNotEqual(first, second);
        Assert.AreEqual("_CON [p]", Path.GetFileName(SpotifyNativeDownloadPaths.PlaylistDirectory(fixture.Alternate,
            Playlist with { Id = "p", Name = " CON ... " })));
        Assert.AreEqual("Music_ 2026 _ Fest [p]", Path.GetFileName(SpotifyNativeDownloadPaths.PlaylistDirectory(fixture.Alternate,
            Playlist with { Id = "p", Name = " Music/ 2026 : Fest .. " })));
        Assert.ThrowsExactly<ArgumentException>(() => SpotifyNativeDownloadPaths.PlaylistDirectory(fixture.Alternate,
            Playlist with { Id = "../outside" }));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NodeAndNativeReadTheSameSettingsFolderNameAndCompletedFileRevision(bool splitEmoji)
    {
        if (!TestContext.Properties.TryGetValue("WorkerRuntime", out var path) || path is not string runtime)
        {
            Assert.Inconclusive("Set --test-parameter WorkerRuntime to run the Node settings and folder round trip.");
            return;
        }
        using var fixture = new Fixture();
        await RunNodeAsync(runtime, fixture, """
            const [runtime, filename, music] = process.argv.slice(1);
            const path = require('node:path');
            const fs = require('node:fs');
            const { DownloadSettings } = require(path.join(runtime, 'download-settings.js'));
            new DownloadSettings(filename, music).update({ parallelDownloads: 6 });
            const state = JSON.parse(fs.readFileSync(filename, 'utf8'));
            state.fixtureExtension = { preserved: true };
            fs.writeFileSync(filename, JSON.stringify(state));
            """);
        var suffixLength = Playlist.Id.Length + 3;
        var name = splitEmoji ? new string('x', 79 - suffixLength) + "🎵 Mix" : "CON. 🎧 Electro / Remix... ";
        var playlist = Playlist with { Name = name };
        SpotifyWorkerSettings updated;
        SpotifyWorkerJobSnapshot result;
        using (var history = SpotifyNativeDownloadHistory.Open(fixture.Paths))
        {
            await using var jobs = await fixture.OpenAsync(history);
            Assert.AreEqual(fixture.Alternate, jobs.ReadSettings().ParentFolder);
            Assert.AreEqual(6, jobs.ReadSettings().ParallelDownloads);
            updated = await jobs.UpdateSettingsAsync(parentFolder: fixture.Second, cancellationToken: fixture.Deadline);
            var plan = jobs.Prepare(playlist, [Song("Revision")], new());
            result = await fixture.FinishAsync(jobs, jobs.Start(plan));
            Assert.AreEqual("complete", result.Tracks.Single().State);
        }
        await RunNodeAsync(runtime, fixture, """
            const [runtime, filename, music, folder, revision, playlistId, playlistName, directory, version] = process.argv.slice(1);
            const assert = require('node:assert/strict');
            const fs = require('node:fs');
            const path = require('node:path');
            const { DownloadSettings } = require(path.join(runtime, 'download-settings.js'));
            const { getDownloadDirectory } = require(path.join(runtime, 'download-paths.js'));
            const state = new DownloadSettings(filename, music).snapshot();
            assert.equal(state.parentFolder, folder);
            assert.equal(state.parallelDownloads, 6);
            assert.equal(state.revision, Number(revision));
            assert.equal(state.fixtureExtension.preserved, true);
            assert.equal(directory, getDownloadDirectory(playlistId, playlistName, folder).toWellFormed());
            const { size, mtimeMs } = fs.statSync(path.join(directory, 'Fixture Artist - Revision.mp3'));
            assert.equal(version.split(':').slice(0, 2).join(':'), `${size}:${mtimeMs}`);
            """, fixture.Second, updated.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture), playlist.Id,
            playlist.Name, result.Directory!, result.Tracks.Single().FileRevision!);
    }

    private static SpotifyPlaylistTrack Song(string title) => new("spotify:track:fixture-" + title, "Fixture Artist", title, "", 200_000);

    private static SoulseekTrackSource SourceFor(string title) => new("fixture-peer", $"Fixture Artist - {title}.mp3",
        NewBytes.Length, 200, true, 10, "320", Format);

    private static Task<string> MakeReviewAsync(SpotifyNativeDownloadHistory history, SpotifyNativeJobTrack track,
        SoulseekTrackSource source, CancellationToken cancellationToken) =>
        history.MatchReviews.SaveReviewAsync(track.Item.Identity!, track.Item.Search, Playlist,
            [SpotifyTrackMatcher.ScoreCandidate(source, track.Item.Search.Track)], cancellationToken);

    private static async Task RunNodeAsync(string runtime, Fixture fixture, string script, params string[] args)
    {
        var start = new ProcessStartInfo("node.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-e", script, runtime, fixture.Paths.DownloadSettings, fixture.Alternate }.Concat(args))
            start.ArgumentList.Add(arg);
        start.Environment["SPOTIFYSEEK_DATA_ROOT"] = fixture.Paths.Root;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not launch the Node library fixture.");
        var error = process.StandardError.ReadToEndAsync(fixture.Deadline);
        try
        {
            await process.WaitForExitAsync(fixture.Deadline);
            Assert.AreEqual(0, process.ExitCode, await error);
        }
        finally { if (!process.HasExited) process.Kill(); }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("spotifyseek-library-fixture-").FullName;
        private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(15));
        public SpotifySeekDataPaths Paths { get; }
        public string WindowsMusic => Path.Combine(_root, "Windows Music");
        public string LegacyMusic => Path.Combine(_root, "Previous Music");
        public string Alternate { get; }
        public string Second { get; }
        public CancellationToken Deadline => _deadline.Token;

        public Fixture()
        {
            Paths = SpotifySeekDataPaths.FromArguments(_root);
            Directory.CreateDirectory(Paths.Root);
            Alternate = Directory.CreateDirectory(Path.Combine(_root, "Alternate")).FullName;
            Second = Directory.CreateDirectory(Path.Combine(_root, "Second")).FullName;
        }

        public Task<SpotifyNativeDownloadJobs> OpenAsync(SpotifyNativeDownloadHistory history, string? alternateDefault = null)
        {
            var broker = new ScriptedBroker((request, _) =>
            {
                var title = request.Query.Replace("Fixture Artist ", "", StringComparison.Ordinal);
                return Task.FromResult(new SpotifySeekSearchResponse([SourceFor(title)], TimeSpan.Zero, TimeSpan.Zero, false));
            });
            var batch = new SpotifyNativeDownloadBatch(new SpotifyTrackSearchCoordinator(broker),
                (_, path, _, _, token, journal, commit, hashes) => SpotifySongFilePublisher.PublishAsync(path,
                    (file, stop) => file.WriteAsync(NewBytes, stop).AsTask(), token, journal: journal, commit: commit, rejectedHashes: hashes),
                history: history);
            return SpotifyNativeDownloadJobs.OpenLibraryAsync(batch, alternateDefault ?? WindowsMusic, LegacyMusic, Deadline);
        }

        public Task<SpotifyWorkerJobSnapshot> FinishAsync(SpotifyNativeDownloadJobs jobs, SpotifyWorkerJobSnapshot job) =>
            new SpotifyWorkerJobMonitor(TimeSpan.FromMilliseconds(5)).WaitForCompletionAsync(job,
                (id, _) => Task.FromResult(jobs.Read(id)), cancellationToken: Deadline);

        public void Dispose()
        {
            _deadline.Dispose();
            Directory.Delete(_root, recursive: true);
        }
    }
}
