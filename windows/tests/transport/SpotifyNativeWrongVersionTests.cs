using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests.Transport;

[TestClass]
public sealed class SpotifyNativeWrongVersionTests
{
    private const string Format = ".mp3";
    private const string Uri = "spotify:track:wrong-version-fixture";
    private const string OldName = "Fixture Artist - Song.flac";
    private const string ChildRootParameter = "WrongVersionCrashRoot";
    private const string ChildStageParameter = "WrongVersionCrashStage";
    private const string SafetyMarker = "spotifyseek-wrong-version-crash-fixture";
    private static readonly SpotifyPlaylist Playlist = new("archive-fixture", "Fixture playlist", "owner", false, 1);
    private static readonly byte[] OldBytes = [1, 2, 3, 4, 5, 6, 7, 8];
    private static readonly byte[] NewBytes = [8, 7, 6, 5, 4, 3, 2, 1];
    private static readonly string OldHash = Convert.ToHexStringLower(SHA256.HashData(OldBytes));
    private static readonly SpotifyTrackMetadata Metadata = new("Fixture Artist", "Song", 200_000);
    private static readonly SoulseekTrackSource Old = new("old-peer", "Fixture Artist - Song.flac", OldBytes.Length, 200, true, 300);
    private static readonly SoulseekTrackSource Alias = new("alias-peer", @"Live Folder\01 Fixture Artist - Song.mp3", OldBytes.Length, 200, true, 200);
    private static readonly SoulseekTrackSource Replacement = new("new-peer", @"Other Folder\Fixture Artist - Song.mp3", NewBytes.Length, 200, true, 100);

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task WrongVersionArchivesTheExactOriginalAndRetriesWhenAnotherPeerSendsTheRejectedBytes()
    {
        using var fixture = new Fixture();
        using var history = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        var original = fixture.CreateOriginal();
        using var verificationHandle = File.OpenRead(original);
        var originalId = WindowsPartialFile.ReadIdentity(verificationHandle.SafeFileHandle);
        verificationHandle.Dispose();
        Assert.IsNotNull(originalId);
        await history.RecordCompletedAsync(Uri, Format, original, Old, null);
        var usedPeers = new ConcurrentQueue<string>();
        await using var jobs = await fixture.OpenJobsAsync(history, usedPeers);
        var plan = fixture.Plan(jobs);
        var preview = (await jobs.PreviewAsync(plan, fixture.Deadline)).Rows.Single();
        Assert.AreEqual("exists", preview.State);
        var result = await fixture.WaitAsync(jobs, jobs.FlagWrongVersion(plan, Uri, preview.FileRevision!));

        Assert.AreEqual("complete", result.Tracks.Single().State, result.Tracks.Single().Message);
        StringAssert.Contains(result.Tracks.Single().Message, "Previous version preserved");
        CollectionAssert.AreEqual(new[] { Alias.User, Replacement.User }, usedPeers.ToArray());
        Assert.IsFalse(File.Exists(original));
        var archive = fixture.ArchivedFiles().Single();
        Assert.AreEqual(OldName, Path.GetFileName(archive));
        CollectionAssert.AreEqual(OldBytes, File.ReadAllBytes(archive));
        using var archivedHandle = File.OpenRead(archive);
        Assert.AreEqual(originalId, WindowsPartialFile.ReadIdentity(archivedHandle.SafeFileHandle));
        CollectionAssert.AreEqual(NewBytes, File.ReadAllBytes(Path.Combine(fixture.PlaylistFolder, "Fixture Artist - Song.mp3")));
        Assert.IsEmpty(Directory.GetFiles(fixture.PlaylistFolder, "*.partial"));
        var feedback = history.MatchReviews.ReadFeedback(Uri);
        Assert.AreEqual(OldHash, feedback.Hashes?.Single());
        Assert.AreEqual(SpotifyTrackMatcher.SourceKey(Old), feedback.Rejected?.Single().Key);

        var stale = await fixture.WaitAsync(jobs, jobs.FlagWrongVersion(plan, Uri, preview.FileRevision!));
        Assert.AreEqual("failed", stale.Tracks.Single().State);
        Assert.HasCount(1, fixture.ArchivedFiles());
    }

    [TestMethod]
    public async Task ReplacingTheFileWithTheSameSizeAndTimestampInvalidatesTheOldPreview()
    {
        using var fixture = new Fixture();
        using var history = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        var original = fixture.CreateOriginal();
        var usedPeers = new ConcurrentQueue<string>();
        await using var jobs = await fixture.OpenJobsAsync(history, usedPeers);
        var plan = fixture.Plan(jobs);
        var expected = (await jobs.PreviewAsync(plan, fixture.Deadline)).Rows.Single().FileRevision!;
        var replacement = Path.Combine(fixture.Music, "Replacement.flac");
        await File.WriteAllBytesAsync(replacement, NewBytes, fixture.Deadline);
        File.SetLastWriteTimeUtc(replacement, File.GetLastWriteTimeUtc(original));
        File.Move(replacement, original, overwrite: true);
        var current = (await jobs.PreviewAsync(plan, fixture.Deadline)).Rows.Single().FileRevision!;
        CollectionAssert.AreEqual(expected.Split(':').Take(2).ToArray(), current.Split(':').Take(2).ToArray());
        Assert.AreNotEqual(expected, current);

        var result = await fixture.WaitAsync(jobs, jobs.FlagWrongVersion(plan, Uri, expected));
        Assert.AreEqual("failed", result.Tracks.Single().State);
        StringAssert.Contains(result.Tracks.Single().Message, "local file has changed");
        CollectionAssert.AreEqual(NewBytes, File.ReadAllBytes(original));
        Assert.IsEmpty(fixture.ArchivedFiles());
        Assert.IsEmpty(usedPeers);
        Assert.IsFalse(File.Exists(fixture.Paths.TrackMatches));
        Assert.IsFalse(File.Exists(fixture.Paths.DownloadHistory));
    }

    [TestMethod]
    public async Task ARejectedFeedbackWriteLeavesTheOriginalAndCanBeRetriedAfterRestart()
    {
        using var fixture = new Fixture();
        var original = fixture.CreateOriginal();
        await File.WriteAllTextAsync(fixture.Paths.TrackMatches, """{"version":1,"tracks":{},"reviews":[]}""", fixture.Deadline);
        using (var history = SpotifyNativeDownloadHistory.Open(fixture.Paths))
        {
            var usedPeers = new ConcurrentQueue<string>();
            await using var jobs = await fixture.OpenJobsAsync(history, usedPeers);
            var plan = fixture.Plan(jobs);
            var revision = (await jobs.PreviewAsync(plan, fixture.Deadline)).Rows.Single().FileRevision!;
            using (File.Open(fixture.Paths.TrackMatches, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var result = await fixture.WaitAsync(jobs, jobs.FlagWrongVersion(plan, Uri, revision));
                Assert.AreEqual("failed", result.Tracks.Single().State);
                StringAssert.Contains(result.Tracks.Single().Message, "kept in place");
            }
            Assert.IsEmpty(usedPeers);
            CollectionAssert.AreEqual(OldBytes, File.ReadAllBytes(original));
            Assert.IsEmpty(fixture.ArchivedFiles());
        }

        using var reopened = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        await using var restarted = await fixture.OpenJobsAsync(reopened, new());
        var resumed = fixture.Plan(restarted);
        var pending = (await restarted.PreviewAsync(resumed, fixture.Deadline)).Rows.Single();
        Assert.AreEqual("wrong_version", pending.State, pending.Message);
        Assert.IsTrue(File.Exists(original));
        var finished = await fixture.WaitAsync(restarted, restarted.FlagWrongVersion(resumed, Uri, pending.FileRevision!));
        Assert.AreEqual("complete", finished.Tracks.Single().State, finished.Tracks.Single().Message);
        Assert.AreEqual(OldHash, reopened.MatchReviews.ReadFeedback(Uri).Hashes?.Single());
        CollectionAssert.AreEqual(OldBytes, File.ReadAllBytes(fixture.ArchivedFiles().Single()));
    }

    [TestMethod]
    public async Task KnownCopiesWithTheSameRejectedBytesAreIgnoredAcrossPlaylists()
    {
        using var fixture = new Fixture();
        var original = fixture.CreateOriginal();
        using var history = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        var duplicate = Path.Combine(fixture.Music, "Copy from another peer.mp3");
        await File.WriteAllBytesAsync(duplicate, OldBytes, fixture.Deadline);
        await history.RecordCompletedAsync(Uri, Format, duplicate, Alias, null);
        var usedPeers = new ConcurrentQueue<string>();
        await using var jobs = await fixture.OpenJobsAsync(history, usedPeers, []);
        var plan = fixture.Plan(jobs);
        var here = (await jobs.PreviewAsync(plan, fixture.Deadline)).Rows.Single();
        var archived = await fixture.WaitAsync(jobs, jobs.FlagWrongVersion(plan, Uri, here.FileRevision!));
        Assert.AreEqual("not_found", archived.Tracks.Single().State, archived.Tracks.Single().Message);
        Assert.IsFalse(File.Exists(original));

        var another = jobs.Prepare(Playlist with { Id = "another" }, [fixture.Track], new(Format, "copy"));
        var preview = await jobs.PreviewAsync(another, fixture.Deadline);
        Assert.AreEqual("ready", preview.Rows.Single().State);
        var searched = await fixture.WaitAsync(jobs, jobs.Start(another));
        Assert.AreEqual("not_found", searched.Tracks.Single().State);
        Assert.IsEmpty(Directory.GetFiles(another.Directory));
        Assert.IsEmpty(usedPeers);
        CollectionAssert.AreEqual(OldBytes, File.ReadAllBytes(duplicate));
        CollectionAssert.AreEqual(OldBytes, File.ReadAllBytes(fixture.ArchivedFiles().Single()));
    }

    [TestMethod]
    public async Task RejectedBytesAppearingAtTheDestinationDuringSearchDoNotCountAsExists()
    {
        using var fixture = new Fixture();
        using var history = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        fixture.CreateOriginal();
        await using (var first = await fixture.OpenJobsAsync(history, new(), []))
        {
            var plan = fixture.Plan(first);
            var preview = (await first.PreviewAsync(plan, fixture.Deadline)).Rows.Single();
            var archived = await fixture.WaitAsync(first, first.FlagWrongVersion(plan, Uri, preview.FileRevision!));
            Assert.AreEqual("not_found", archived.Tracks.Single().State);
        }

        var broker = new ScriptedBroker((_, _) => Task.FromResult(new SpotifySeekSearchResponse([Replacement],
            TimeSpan.Zero, TimeSpan.Zero, false)));
        var batch = new SpotifyNativeDownloadBatch(new SpotifyTrackSearchCoordinator(broker),
            async (_, destination, _, _, token, journal, commit, hashes) =>
            {
                await File.WriteAllBytesAsync(destination, OldBytes, token);
                return await SpotifySongFilePublisher.PublishAsync(destination,
                    (_, _) => throw new InvalidOperationException("The completed destination should be checked first."),
                    token, journal: journal, commit: commit, rejectedHashes: hashes);
            }, history: history);
        await using var restarted = await SpotifyNativeDownloadJobs.OpenLibraryAsync(batch, fixture.Music, fixture.Music, fixture.Deadline);
        var current = await fixture.WaitAsync(restarted, restarted.Start(fixture.Plan(restarted)));

        Assert.AreEqual("wrong_version", current.Tracks.Single().State);
        CollectionAssert.AreEqual(OldBytes, File.ReadAllBytes(Path.Combine(fixture.PlaylistFolder, "Fixture Artist - Song.mp3")));
        CollectionAssert.AreEqual(OldBytes, File.ReadAllBytes(fixture.ArchivedFiles().Single()));
    }

    [TestMethod]
    public async Task BusyAndSkippedSongsArePreserved()
    {
        using var fixture = new Fixture();
        using var history = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        var original = fixture.CreateOriginal();
        var peers = new ConcurrentQueue<string>();
        await using var jobs = await fixture.OpenJobsAsync(history, peers);
        var plan = fixture.Plan(jobs);
        var revision = (await jobs.PreviewAsync(plan, fixture.Deadline)).Rows.Single().FileRevision!;
        await using (history.SkippedSongs.TryAdmit(Uri, fixture.Deadline)!)
        {
            var busy = await fixture.WaitAsync(jobs, jobs.FlagWrongVersion(plan, Uri, revision));
            Assert.AreEqual("failed", busy.Tracks.Single().State);
            StringAssert.Contains(busy.Tracks.Single().Message, "Wait for this song");
        }
        await using (history.SkippedSongs.TryAdmit(Uri, fixture.Deadline, requireIdle: true)!)
        {
            var conflict = await fixture.WaitAsync(jobs, jobs.Start(plan));
            Assert.AreEqual("failed", conflict.Tracks.Single().State);
            StringAssert.Contains(conflict.Tracks.Single().Message, "Wait for this song");
        }
        await jobs.SetSkippedAsync(fixture.Track, true, fixture.Deadline);
        Assert.ThrowsExactly<InvalidOperationException>(() => jobs.FlagWrongVersion(plan, Uri, revision));
        Assert.IsEmpty(fixture.ArchivedFiles());
        Assert.IsEmpty(peers);
        CollectionAssert.AreEqual(OldBytes, File.ReadAllBytes(original));
    }

    [TestMethod]
    public async Task TheArchiveMoveCannotOverwriteAnExistingFile()
    {
        using var fixture = new Fixture();
        var original = fixture.CreateOriginal();
        var targetPath = Directory.CreateDirectory(Path.Combine(fixture.Music, "Archive fixture")).FullName;
        var existing = Path.Combine(targetPath, OldName);
        await File.WriteAllBytesAsync(existing, NewBytes, fixture.Deadline);
        using (var target = WindowsPartialFile.OpenArchiveDirectory(targetPath))
        await using (var file = WindowsPartialFile.OpenSongForMove(original, 4096))
        {
            var error = Assert.ThrowsExactly<IOException>(() => WindowsPartialFile.Publish(file.SafeFileHandle, existing));
            Assert.IsTrue(error.InnerException is Win32Exception { NativeErrorCode: 80 or 183 });
        }
        CollectionAssert.AreEqual(OldBytes, File.ReadAllBytes(original));
        CollectionAssert.AreEqual(NewBytes, File.ReadAllBytes(existing));
    }

    [TestMethod]
    [DataRow(2)]
    [DataRow(3)]
    public async Task ACommittedSkipBeforeTheMoveRetainsTheOriginalEvenAfterRejectionWrites(int blockedCommit)
    {
        using var fixture = new Fixture();
        var original = fixture.CreateOriginal();
        using var history = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        var identity = new SpotifyNativeDownloadIdentity(Uri, fixture.PlaylistFolder);
        var request = new SpotifyTrackSearchRequest(Metadata, Format);
        var expected = (await history.InspectAsync(identity, request, fixture.Deadline))!.Revision!;
        var activity = history.SkippedSongs.TryAdmit(Uri, fixture.Deadline, requireIdle: true)!;
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commits = 0;
        var correction = Task.Run(async () =>
        {
            await using (activity)
            {
                return await history.WithTrackAsync(Uri, Format, () =>
                    history.ArchiveWrongVersionAsync(identity, request, expected, activity.Token, publish =>
                    {
                        if (++commits == blockedCommit)
                        {
                            reached.TrySetResult();
                            release.Task.WaitAsync(fixture.Deadline).GetAwaiter().GetResult();
                        }
                        activity.Commit(publish);
                    }), activity.Token);
            }
        });

        try
        {
            await reached.Task.WaitAsync(fixture.Deadline);
            var saved = history.SkippedSongs.SetAsync(Uri, "Fixture Artist", "Song", true, fixture.Deadline);
            while (!history.SkippedSongs.Contains(Uri)) await Task.Delay(5, fixture.Deadline);
            Assert.IsFalse(saved.IsCompleted);
            release.TrySetResult();
            await Assert.ThrowsAsync<OperationCanceledException>(async () => await correction);
            Assert.AreEqual(Uri, (await saved.WaitAsync(fixture.Deadline)).Tracks.Single().Uri);
            CollectionAssert.AreEqual(OldBytes, File.ReadAllBytes(original));
            Assert.IsEmpty(fixture.ArchivedFiles());
            Assert.IsTrue((await history.InspectAsync(identity, request, fixture.Deadline))!.Rejected);
            Assert.AreEqual(blockedCommit == 3 ? OldHash : null, history.MatchReviews.ReadFeedback(Uri).Hashes?.Single());
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    public async Task WrongVersionPreservesTheOnlyCopyAcrossAnAbruptProcessExit()
    {
        if (TestContext.Properties.TryGetValue(ChildRootParameter, out var path) && path is string root)
        {
            await CrashChildAsync(root, (string)TestContext.Properties[ChildStageParameter]!);
            return;
        }
        foreach (var stage in new[] { "between-writes", "before-move", "after-move" })
        {
            using var fixture = new Fixture();
            var original = fixture.CreateOriginal();
            await StopCrashChildAsync(fixture, stage);
            using var history = SpotifyNativeDownloadHistory.Open(fixture.Paths);
            await using var restarted = await fixture.OpenJobsAsync(history, new(), []);
            var plan = fixture.Plan(restarted);
            var preview = (await restarted.PreviewAsync(plan, fixture.Deadline)).Rows.Single();
            Assert.AreEqual(stage == "between-writes" ? null : OldHash, history.MatchReviews.ReadFeedback(Uri).Hashes?.Single(), stage);
            if (stage != "after-move")
            {
                Assert.AreEqual("wrong_version", preview.State, preview.Message);
                CollectionAssert.AreEqual(OldBytes, File.ReadAllBytes(original));
                Assert.IsEmpty(fixture.ArchivedFiles());
                var retry = await fixture.WaitAsync(restarted, restarted.FlagWrongVersion(plan, Uri, preview.FileRevision!));
                Assert.AreEqual("not_found", retry.Tracks.Single().State, retry.Tracks.Single().Message);
            }
            else
            {
                Assert.AreEqual("ready", preview.State, preview.Message);
                Assert.IsFalse(File.Exists(original));
            }
            Assert.IsFalse(File.Exists(original));
            Assert.AreEqual(OldHash, history.MatchReviews.ReadFeedback(Uri).Hashes?.Single());
            CollectionAssert.AreEqual(OldBytes, File.ReadAllBytes(fixture.ArchivedFiles().Single()));
        }
    }

    private static async Task CrashChildAsync(string root, string stage)
    {
        var relative = Path.GetRelativePath(Path.GetTempPath(), Path.GetFullPath(root));
        if (!relative.StartsWith(SafetyMarker + "-", StringComparison.OrdinalIgnoreCase) ||
            relative.Contains(Path.DirectorySeparatorChar) || File.ReadAllText(Path.Combine(root, "fixture.marker")) != SafetyMarker ||
            stage is not ("between-writes" or "before-move" or "after-move"))
            throw new InvalidOperationException("The archive interruption requires a marked, isolated fixture.");
        var paths = SpotifySeekDataPaths.FromArguments(root);
        using var history = SpotifyNativeDownloadHistory.Open(paths);
        var identity = new SpotifyNativeDownloadIdentity(Uri, Folder(Path.Combine(root, "Music")));
        var search = new SpotifyTrackSearchRequest(Metadata, Format);
        var known = await history.InspectAsync(identity, search, CancellationToken.None);
        var commits = 0;
        await history.WithTrackAsync(Uri, Format, () =>
            history.ArchiveWrongVersionAsync(identity, search, known!.Revision!, CancellationToken.None, move =>
            {
                commits++;
                if (commits == 2 && stage == "between-writes") StopHere();
                var archiveCommit = commits == 3;
                if (archiveCommit && stage == "before-move") StopHere();
                move();
                if (archiveCommit && stage == "after-move") StopHere();
            }), CancellationToken.None);

        void StopHere()
        {
            File.WriteAllText(Path.Combine(root, "ready"), stage);
            Thread.Sleep(Timeout.Infinite);
        }
    }

    private static async Task StopCrashChildAsync(Fixture fixture, string stage)
    {
        var assembly = Assembly.GetEntryAssembly()?.Location ?? throw new InvalidOperationException("No test host executable.");
        var start = new ProcessStartInfo(Path.ChangeExtension(assembly, ".exe"))
        {
            WorkingDirectory = fixture.Root, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in new[]
        {
            "--filter", "FullyQualifiedName~WrongVersionPreservesTheOnlyCopyAcrossAnAbruptProcessExit",
            "--test-parameter", $"{ChildRootParameter}={fixture.Root}", "--test-parameter", $"{ChildStageParameter}={stage}"
        }) start.ArgumentList.Add(argument);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not launch the archive fixture.");
        var output = child.StandardOutput.ReadToEndAsync();
        var errors = child.StandardError.ReadToEndAsync();
        try
        {
            while (!File.Exists(Path.Combine(fixture.Root, "ready")) && !child.HasExited)
                await Task.Delay(20, fixture.Deadline);
            if (child.HasExited) Assert.Fail($"Archive fixture exited before {stage}. {await output} {await errors}");
            Assert.ThrowsExactly<IOException>(() => fixture.Paths.AcquireWorkerLease());
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            await child.WaitForExitAsync(fixture.Deadline);
        }

        // Exit signalling can precede release of the Windows sharing restrictions.
        while (true)
        {
            try
            {
                using var lease = fixture.Paths.AcquireWorkerLease();
                break;
            }
            catch (IOException) { await Task.Delay(20, fixture.Deadline); }
        }
    }

    private static string Folder(string music) => SpotifyNativeDownloadPaths.PlaylistDirectory(music, Playlist);

    private sealed class Fixture : IDisposable
    {
        private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(20));
        public string Root { get; } = Directory.CreateTempSubdirectory(SafetyMarker + "-").FullName;
        public SpotifySeekDataPaths Paths { get; }
        public string Music => Path.Combine(Root, "Music");
        public string PlaylistFolder => Folder(Music);
        public string ArchiveFolder => Path.Combine(PlaylistFolder, "Rejected versions");
        public SpotifyPlaylistTrack Track { get; } = new(Uri, "Fixture Artist", "Song", "", 200_000);
        public CancellationToken Deadline => _deadline.Token;

        public Fixture()
        {
            Paths = SpotifySeekDataPaths.FromArguments(Root);
            Directory.CreateDirectory(Paths.Root);
            Directory.CreateDirectory(PlaylistFolder);
            File.WriteAllText(Path.Combine(Root, "fixture.marker"), SafetyMarker);
        }

        public string CreateOriginal()
        {
            var file = Path.Combine(PlaylistFolder, OldName);
            File.WriteAllBytes(file, OldBytes);
            return file;
        }

        public string[] ArchivedFiles() => Directory.Exists(ArchiveFolder)
            ? Directory.GetFiles(ArchiveFolder, "*", SearchOption.AllDirectories) : [];

        public SpotifyNativePlaylistPlan Plan(SpotifyNativeDownloadJobs jobs) => jobs.Prepare(Playlist, [Track], new());

        public Task<SpotifyNativeDownloadJobs> OpenJobsAsync(SpotifyNativeDownloadHistory history,
            ConcurrentQueue<string> usedPeers, IReadOnlyList<SoulseekTrackSource>? sources = null)
        {
            var broker = new ScriptedBroker((_, _) => Task.FromResult(new SpotifySeekSearchResponse(sources ?? [Old, Alias, Replacement],
                TimeSpan.Zero, TimeSpan.Zero, false)));
            var batch = new SpotifyNativeDownloadBatch(new SpotifyTrackSearchCoordinator(broker),
                (source, path, _, _, token, journal, commit, hashes) =>
                {
                    usedPeers.Enqueue(source.User!);
                    return SpotifySongFilePublisher.PublishAsync(path, (file, stop) =>
                        file.WriteAsync(source.User == Replacement.User ? NewBytes : OldBytes, stop).AsTask(),
                        token, journal: journal, commit: commit, rejectedHashes: hashes);
                }, history: history);
            // The fixture uses the same synthetic directory for the legacy and new defaults.
            return SpotifyNativeDownloadJobs.OpenLibraryAsync(batch, Music, Music, Deadline);
        }

        public Task<SpotifyWorkerJobSnapshot> WaitAsync(SpotifyNativeDownloadJobs jobs, SpotifyWorkerJobSnapshot job) =>
            new SpotifyWorkerJobMonitor(TimeSpan.FromMilliseconds(5)).WaitForCompletionAsync(job,
                (id, _) => Task.FromResult(jobs.Read(id)), cancellationToken: Deadline);

        public void Dispose()
        {
            _deadline.Dispose();
            Directory.Delete(Root, recursive: true);
        }
    }
}
