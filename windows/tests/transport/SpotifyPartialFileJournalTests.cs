using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests.Transport;

[TestClass]
public sealed class SpotifyPartialFileJournalTests
{
    private const string ChildRootParameter = "PartialCrashRoot";
    private const string ChildStageParameter = "PartialCrashStage";
    private const string SafetyMarker = "spotifyseek-native-crash-fixture";
    private static readonly byte[] CompletedBytes = [2, 3, 5, 7, 11, 13, 17, 19];

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task ANewHistoryOwnerRecoversOnlyJournalledPartialsAfterAbruptProcessExit()
    {
        if (TestContext.Properties.TryGetValue(ChildRootParameter, out var childRoot) && childRoot is string root)
        {
            if (!TestContext.Properties.TryGetValue(ChildStageParameter, out var childStage) || childStage is not string stage)
                throw new InvalidOperationException("The crash fixture requires a stage.");
            await RunCrashChildAsync(root, stage);
            return;
        }

        foreach (var stage in new[] { "empty", "streaming", "flushed", "renamed" })
        {
            using var fixture = new Fixture();
            var original = Path.Combine(fixture.Music, "Complete.mp3");
            var unrelated = Path.Combine(fixture.Music, SpotifyPartialFileJournal.PartialName(Guid.NewGuid()));
            await File.WriteAllBytesAsync(original, [42]);
            await File.WriteAllBytesAsync(unrelated, [99]);

            await StopChildAfterReadyAsync(fixture, stage);
            Assert.HasCount(1, Directory.GetFiles(fixture.Markers, "*.json"), stage);
            var staged = Directory.GetFiles(fixture.Music, "*.partial").SingleOrDefault(path => path != unrelated);
            if (stage == "renamed") Assert.IsNull(staged);
            else
            {
                Assert.IsNotNull(staged);
                var expectedLength = stage switch
                {
                    "empty" => 0,
                    "streaming" => 3,
                    _ => CompletedBytes.LongLength
                };
                Assert.AreEqual(expectedLength, new FileInfo(staged).Length, stage);
            }

            using (var restarted = SpotifyNativeDownloadHistory.Open(fixture.Paths))
            {
                Assert.AreEqual(new SpotifyPartialRecovery(stage == "renamed" ? 0 : 1, 0), restarted.Recovery, stage);
                Assert.IsEmpty(Directory.GetFiles(fixture.Markers));
                CollectionAssert.AreEqual(new[] { unrelated }, Directory.GetFiles(fixture.Music, "*.partial"));
                CollectionAssert.AreEqual(new byte[] { 42 }, await File.ReadAllBytesAsync(original));
                CollectionAssert.AreEqual(new byte[] { 99 }, await File.ReadAllBytesAsync(unrelated));
                if (stage == "renamed")
                    CollectionAssert.AreEqual(CompletedBytes, await File.ReadAllBytesAsync(fixture.Destination));
                else Assert.IsFalse(File.Exists(fixture.Destination));
            }

            using var openedAgain = SpotifyNativeDownloadHistory.Open(fixture.Paths);
            Assert.AreEqual(default, openedAgain.Recovery);
        }
    }

    [TestMethod]
    public async Task MatchingNameAndCreationTimeCannotMakeAReplacementFileEligibleForDeletion()
    {
        using var fixture = new Fixture();
        string partial;
        using (var history = SpotifyNativeDownloadHistory.Open(fixture.Paths))
            partial = await StageAsync(fixture, history.Partials);
        var displaced = partial + ".other";
        File.Move(partial, displaced);
        File.WriteAllBytes(partial, [99]);
        File.SetCreationTimeUtc(partial, File.GetCreationTimeUtc(displaced));

        using var restarted = SpotifyNativeDownloadHistory.Open(fixture.Paths);

        Assert.AreEqual(new SpotifyPartialRecovery(0, 1), restarted.Recovery);
        CollectionAssert.AreEqual(new byte[] { 99 }, await File.ReadAllBytesAsync(partial));
        CollectionAssert.AreEqual(CompletedBytes, await File.ReadAllBytesAsync(displaced));
        Assert.HasCount(1, Directory.GetFiles(fixture.Markers, "*.json"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AFileOrMarkerInUseRemainsPendingUntilTheNextSafeRestart(bool lockMarker)
    {
        using var fixture = new Fixture();
        string partial;
        using (var history = SpotifyNativeDownloadHistory.Open(fixture.Paths))
            partial = await StageAsync(fixture, history.Partials);
        var heldPath = lockMarker ? Directory.GetFiles(fixture.Markers, "*.json").Single() : partial;
        using (File.Open(heldPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var held = SpotifyNativeDownloadHistory.Open(fixture.Paths))
        {
            Assert.AreEqual(new SpotifyPartialRecovery(0, 1), held.Recovery);
            Assert.IsTrue(File.Exists(partial));
        }

        using var restarted = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        Assert.AreEqual(new SpotifyPartialRecovery(1, 0), restarted.Recovery);
        Assert.IsFalse(File.Exists(partial));
    }

    [TestMethod]
    public void AJournalEntryPointingToACompletedFilenameCannotAuthoriseDeletion()
    {
        using var fixture = new Fixture();
        Directory.CreateDirectory(fixture.Markers);
        File.WriteAllBytes(fixture.Destination, CompletedBytes);
        WindowsPartialIdentity? identity;
        using (var input = File.OpenRead(fixture.Destination))
            identity = WindowsPartialFile.ReadIdentity(input.SafeFileHandle);
        Assert.IsNotNull(identity);
        var marker = Path.Combine(fixture.Markers, $"{Guid.NewGuid():N}.json");
        File.WriteAllText(marker, JsonSerializer.Serialize(new SpotifyPartialFileJournal.Record(1, fixture.Destination, identity.Value)));
        var broken = Path.Combine(fixture.Markers, $"{Guid.NewGuid():N}.json");
        File.WriteAllText(broken, "{invalid");
        var oversized = Path.Combine(fixture.Markers, $"{Guid.NewGuid():N}.json");
        File.WriteAllBytes(oversized, new byte[256 * 1024 + 1]);

        using var restarted = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        Assert.AreEqual(new SpotifyPartialRecovery(0, 3), restarted.Recovery);
        Assert.HasCount(3, Directory.GetFiles(fixture.Markers));
        CollectionAssert.AreEqual(CompletedBytes, File.ReadAllBytes(fixture.Destination));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NormalCancellationAndSuccessfulPublicationBothClearTheirEntries(bool cancelled)
    {
        using var fixture = new Fixture();
        using var history = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        using var stop = new CancellationTokenSource();
        var publication = SpotifySongFilePublisher.PublishAsync(fixture.Destination, async (output, token) =>
        {
            Assert.HasCount(1, Directory.GetFiles(fixture.Markers, "*.json"));
            await output.WriteAsync(CompletedBytes, token);
            if (cancelled) stop.Cancel();
        }, stop.Token, journal: history.Partials);

        if (cancelled) await Assert.ThrowsAsync<OperationCanceledException>(() => publication);
        else Assert.AreEqual(SpotifyDownloadFileStatus.Downloaded, await publication);
        Assert.IsEmpty(Directory.GetFiles(fixture.Markers));
        Assert.IsEmpty(Directory.GetFiles(fixture.Music, "*.partial"));
        Assert.AreEqual(!cancelled, File.Exists(fixture.Destination));
    }

    [TestMethod]
    public async Task AJournalWriteFailureAbortsBeforeWritingAudioAndCleansItsOwnedPartial()
    {
        using var fixture = new Fixture();
        using var history = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        File.WriteAllBytes(fixture.Markers, [42]);
        var written = false;
        var publication = SpotifySongFilePublisher.PublishAsync(fixture.Destination, (_, _) =>
        {
            written = true;
            return Task.CompletedTask;
        }, CancellationToken.None, journal: history.Partials);

        await Assert.ThrowsAsync<IOException>(() => publication);
        Assert.IsFalse(written);
        Assert.IsEmpty(Directory.GetFiles(fixture.Music));
        CollectionAssert.AreEqual(new byte[] { 42 }, await File.ReadAllBytesAsync(fixture.Markers));
    }

    [TestMethod]
    public async Task AnOutsideWriterCannotSwapThePartialOrJournalMarkerDuringPublication()
    {
        using var fixture = new Fixture();
        using var history = SpotifyNativeDownloadHistory.Open(fixture.Paths);
        var replacement = Path.Combine(fixture.Music, "Other.mp3");
        File.WriteAllBytes(replacement, [42]);
        var status = await SpotifySongFilePublisher.PublishAsync(fixture.Destination,
            (output, token) => output.WriteAsync(CompletedBytes, token).AsTask(), CancellationToken.None,
            beforeCommit: () =>
            {
                var partial = Directory.GetFiles(fixture.Music, "*.partial").Single();
                var marker = Directory.GetFiles(fixture.Markers, "*.json").Single();
                foreach (var pinned in new[] { partial, marker })
                {
                    var failure = Assert.Throws<Exception>(() => File.Move(replacement, pinned, overwrite: true));
                    Assert.IsTrue(failure is IOException or UnauthorizedAccessException);
                }
            }, journal: history.Partials);

        Assert.AreEqual(SpotifyDownloadFileStatus.Downloaded, status);
        CollectionAssert.AreEqual(CompletedBytes, await File.ReadAllBytesAsync(fixture.Destination));
        CollectionAssert.AreEqual(new byte[] { 42 }, await File.ReadAllBytesAsync(replacement));
        Assert.IsEmpty(Directory.GetFiles(fixture.Markers));
    }

    private static async Task StopChildAfterReadyAsync(Fixture fixture, string stage)
    {
        var assembly = Assembly.GetEntryAssembly()?.Location ?? throw new InvalidOperationException("No test host executable.");
        var start = new ProcessStartInfo(Path.ChangeExtension(assembly, ".exe"))
        {
            WorkingDirectory = fixture.Root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("--filter");
        start.ArgumentList.Add("FullyQualifiedName~ANewHistoryOwnerRecoversOnlyJournalledPartialsAfterAbruptProcessExit");
        start.ArgumentList.Add("--test-parameter");
        start.ArgumentList.Add($"{ChildRootParameter}={fixture.Root}");
        start.ArgumentList.Add("--test-parameter");
        start.ArgumentList.Add($"{ChildStageParameter}={stage}");
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start the crash fixture.");
        var output = child.StandardOutput.ReadToEndAsync();
        var errors = child.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            while (!File.Exists(fixture.Ready) && !child.HasExited) await Task.Delay(20, deadline.Token);
            if (child.HasExited) Assert.Fail($"Crash fixture exited before the {stage} checkpoint. {await output} {await errors}");
            Assert.ThrowsExactly<IOException>(() => fixture.Paths.AcquireWorkerLease());
            child.Kill();
            await child.WaitForExitAsync(deadline.Token);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill();
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            await WaitForChildHandlesAsync(fixture);
        }
    }

    private static async Task WaitForChildHandlesAsync(Fixture fixture)
    {
        // Windows can signal the terminated process before all of its sharing restrictions have cleared.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var markers = Directory.Exists(fixture.Markers) ? Directory.GetFiles(fixture.Markers, "*.json") : [];
        foreach (var path in Directory.GetFiles(fixture.Music, "*.partial").Concat(markers).Append(fixture.Paths.WorkerLeasePath))
        {
            while (true)
            {
                try
                {
                    using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
                    break;
                }
                catch (FileNotFoundException) { break; }
                catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
                {
                    await Task.Delay(20, deadline.Token);
                }
            }
        }
    }

    private static async Task RunCrashChildAsync(string root, string stage)
    {
        var relative = Path.GetRelativePath(Path.GetTempPath(), Path.GetFullPath(root));
        if (!relative.StartsWith("spotifyseek-crash-fixture-", StringComparison.OrdinalIgnoreCase) ||
            relative.Contains(Path.DirectorySeparatorChar) || File.ReadAllText(Path.Combine(root, SafetyMarker)) != SafetyMarker)
            throw new InvalidOperationException("Crash fixtures must use an isolated test folder.");
        var paths = SpotifySeekDataPaths.FromArguments(root);
        var destination = Path.Combine(root, "Music", "New.mp3");
        var ready = Path.Combine(root, "ready");
        using var history = SpotifyNativeDownloadHistory.Open(paths);
        if (stage == "renamed")
        {
            // Simulate the precise persisted state after a rename and before the marker is removed.
            await StageAsync(Path.GetDirectoryName(destination)!, history.Partials, destination);
            await StopHereAsync();
            return;
        }
        if (stage is not ("empty" or "streaming" or "flushed")) throw new ArgumentOutOfRangeException(nameof(stage));
        await SpotifySongFilePublisher.PublishAsync(destination, async (output, token) =>
        {
            if (stage != "empty")
            {
                var count = stage == "streaming" ? 3 : CompletedBytes.Length;
                await output.WriteAsync(CompletedBytes.AsMemory(0, count), token);
                await output.FlushAsync(token);
            }
            if (stage != "flushed") await StopHereAsync();
        }, CancellationToken.None, beforeCommit: () => StopHereAsync().GetAwaiter().GetResult(), journal: history.Partials);

        async Task StopHereAsync()
        {
            File.WriteAllText(ready, stage);
            await Task.Delay(Timeout.InfiniteTimeSpan);
        }
    }

    private static Task<string> StageAsync(Fixture fixture, SpotifyPartialFileJournal journal) => StageAsync(fixture.Music, journal);

    private static async Task<string> StageAsync(string directory, SpotifyPartialFileJournal journal, string? destination = null)
    {
        var id = Guid.NewGuid();
        var path = Path.Combine(directory, SpotifyPartialFileJournal.PartialName(id));
        await using var output = WindowsPartialFile.CreateNew(path, 4096);
        var identity = WindowsPartialFile.ReadIdentity(output.SafeFileHandle);
        Assert.IsNotNull(identity);
        using var registration = await journal.RegisterAsync(id, path, identity.Value, CancellationToken.None);
        await output.WriteAsync(CompletedBytes);
        output.Flush(flushToDisk: true);
        if (destination is not null) WindowsPartialFile.Publish(output.SafeFileHandle, destination);
        return path;
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("spotifyseek-crash-fixture-").FullName;
        public string Music { get; }
        public SpotifySeekDataPaths Paths { get; }
        public string Markers => Path.Combine(Paths.Root, "native-partials");
        public string Ready => Path.Combine(Root, "ready");
        public string Destination => Path.Combine(Music, "New.mp3");

        public Fixture()
        {
            Music = Directory.CreateDirectory(Path.Combine(Root, "Music")).FullName;
            Paths = SpotifySeekDataPaths.FromArguments(Root);
            File.WriteAllText(Path.Combine(Root, SafetyMarker), SafetyMarker);
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
