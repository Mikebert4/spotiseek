using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests;

[TestClass]
public sealed class SpotifySeekSearchPacerTests
{
    [TestMethod]
    public void DefaultPolicyAllowsOneSearchThenWaitsEightSeconds()
    {
        long now = 1_000_000;
        using var pacer = new SpotifySeekSearchPacer(unixMillisecondsNow: () => now);

        Assert.AreEqual(8_000, pacer.IntervalMilliseconds);
        Assert.AreEqual(0, pacer.WaitMilliseconds);
        Assert.IsTrue(pacer.TryReserve());
        Assert.IsFalse(pacer.TryReserve());
        Assert.AreEqual(8_000, pacer.WaitMilliseconds);
        Assert.AreEqual(now + 8_000, pacer.Snapshot().NextStartAt);

        now += 8_000;
        Assert.IsTrue(pacer.TryReserve());
    }

    [TestMethod]
    public void PersistentPolicyKeepsSavedDelayAndAddsFullIntervalAfterRestart()
    {
        using var fixture = new PacerFixture();
        File.WriteAllText(fixture.PolicyPath,
            "{\"version\":1,\"nextStartAt\":100500,\"pausedUntil\":0,\"pauseReason\":\"\"}");
        using var pacer = new SpotifySeekSearchPacer(fixture.PolicyPath, unixMillisecondsNow: () => 100_000);

        Assert.AreEqual(108_000, pacer.Snapshot().NextStartAt);
        Assert.AreEqual(8_000, pacer.WaitMilliseconds);
        Assert.IsFalse(pacer.TryReserve());

        using var later = new SpotifySeekSearchPacer(fixture.PolicyPath, unixMillisecondsNow: () => 101_000);
        Assert.AreEqual(109_000, later.Snapshot().NextStartAt);
    }

    [TestMethod]
    public void PersistedNumbersFollowJavaScriptSafeIntegerParsing()
    {
        using var fixture = new PacerFixture();
        File.WriteAllText(fixture.PolicyPath,
            "{\"version\":1.0,\"nextStartAt\":100500.0,\"pausedUntil\":0e0}");

        using var pacer = new SpotifySeekSearchPacer(fixture.PolicyPath, unixMillisecondsNow: () => 1_000);

        Assert.AreEqual(100_500, pacer.Snapshot().NextStartAt);
        Assert.IsFalse(pacer.TryReserve());
    }

    [TestMethod]
    public void ReservationsPersistVersionOneStateAndLeaveNoTemporaryFile()
    {
        using var fixture = new PacerFixture();
        long now = 123_456;
        using var pacer = new SpotifySeekSearchPacer(fixture.PolicyPath, unixMillisecondsNow: () => now);

        Assert.AreEqual(8_000, pacer.WaitMilliseconds, "Starting with persistent policy state must observe the restart delay.");
        now += 8_000;
        Assert.IsTrue(pacer.TryReserve());

        using var saved = System.Text.Json.JsonDocument.Parse(File.ReadAllText(fixture.PolicyPath));
        var root = saved.RootElement;
        Assert.AreEqual(1, root.GetProperty("version").GetInt32());
        Assert.AreEqual(now + 8_000, root.GetProperty("nextStartAt").GetInt64());
        Assert.AreEqual(0, root.GetProperty("pausedUntil").GetInt64());
        Assert.AreEqual(string.Empty, root.GetProperty("pauseReason").GetString());
        Assert.AreEqual(1, Directory.GetFiles(fixture.DirectoryPath).Length);
    }

    [TestMethod]
    public void RestrictionPauseOverridesSpacingAndOnlyLongerPausesReplaceIt()
    {
        using var fixture = new PacerFixture();
        long now = 200_000;
        using var pacer = new SpotifySeekSearchPacer(fixture.PolicyPath, unixMillisecondsNow: () => now);

        pacer.PauseUntil(now + 1_800_000, "Soulseek restriction");
        pacer.PauseUntil(now + 60_000, "Shorter notice");
        Assert.IsFalse(pacer.TryReserve());
        Assert.AreEqual(1_800_000, pacer.WaitMilliseconds);
        Assert.AreEqual("Soulseek restriction", pacer.Snapshot().PauseReason);

        pacer.PauseUntil(now + 1_900_000, "Extended restriction");
        Assert.AreEqual(now + 1_900_000, pacer.Snapshot().PausedUntil);
        Assert.AreEqual("Extended restriction", pacer.Snapshot().PauseReason);

        now += 1_900_000;
        Assert.IsNull(pacer.Snapshot().PausedUntil);
        Assert.IsTrue(pacer.TryReserve());
    }

    [TestMethod]
    public void PersistedPauseSurvivesRestartAndRestoresReason()
    {
        using var fixture = new PacerFixture();
        long now = 400_000;
        using var first = new SpotifySeekSearchPacer(fixture.PolicyPath, unixMillisecondsNow: () => now);
        first.PauseUntil(now + 90_000, "fixture cooldown");

        using var restarted = new SpotifySeekSearchPacer(fixture.PolicyPath, unixMillisecondsNow: () => now);

        Assert.AreEqual(now + 90_000, restarted.Snapshot().PausedUntil);
        Assert.AreEqual("fixture cooldown", restarted.Snapshot().PauseReason);
        Assert.AreEqual(now + 90_000, restarted.Snapshot().NextStartAt);
        Assert.IsFalse(restarted.TryReserve());
    }

    [TestMethod]
    [DataRow("{}")]
    [DataRow("{\"version\":2,\"nextStartAt\":0,\"pausedUntil\":0}")]
    [DataRow("{\"version\":1,\"nextStartAt\":-1,\"pausedUntil\":0}")]
    [DataRow("{\"version\":1,\"nextStartAt\":1.5,\"pausedUntil\":0}")]
    [DataRow("{\"version\":1,\"nextStartAt\":9007199254740992,\"pausedUntil\":0}")]
    [DataRow("not json")]
    public void InvalidPolicyFailsClosedAndDoesNotRewriteTheSource(string value)
    {
        using var fixture = new PacerFixture();
        File.WriteAllText(fixture.PolicyPath, value);

        Assert.ThrowsExactly<InvalidDataException>(() =>
            new SpotifySeekSearchPacer(fixture.PolicyPath, unixMillisecondsNow: () => 1_000));
        Assert.AreEqual(value, File.ReadAllText(fixture.PolicyPath));
    }

    [TestMethod]
    public void FailedPersistencePreventsReservationAndCleansTemporaryFile()
    {
        using var fixture = new PacerFixture();
        File.WriteAllText(fixture.PolicyPath, "blocker");
        var impossiblePolicyPath = Path.Combine(fixture.PolicyPath, "nested", "search-policy.json");
        long now = 500_000;
        using var pacer = new SpotifySeekSearchPacer(impossiblePolicyPath, unixMillisecondsNow: () => now);
        now += 8_000; // Let the persistent-state restart delay expire before provoking the write failure.

        Assert.ThrowsExactly<IOException>(() => pacer.TryReserve());
        Assert.AreEqual(1, Directory.GetFileSystemEntries(fixture.DirectoryPath).Length);
        Assert.IsFalse(pacer.TryReserve(), "The failed reservation must not immediately permit a network query.");
    }

    [TestMethod]
    public void FailedCooldownSaveKeepsTheProcessPausedAndDoesNotPermitSearches()
    {
        using var fixture = new PacerFixture();
        File.WriteAllText(fixture.PolicyPath, "blocker");
        var impossiblePolicyPath = Path.Combine(fixture.PolicyPath, "nested", "search-policy.json");
        long now = 550_000;
        using var pacer = new SpotifySeekSearchPacer(impossiblePolicyPath, unixMillisecondsNow: () => now);
        now += 8_000;

        Assert.ThrowsExactly<IOException>(() => pacer.PauseUntil(now + 1_800_000, "restriction"));

        Assert.AreEqual(now + 1_800_000, pacer.Snapshot().PausedUntil);
        Assert.IsFalse(pacer.TryReserve());
    }

    [TestMethod]
    public void ConcurrentReservationsCannotSpendTheSameSearchSlotTwice()
    {
        long now = 600_000;
        using var pacer = new SpotifySeekSearchPacer(unixMillisecondsNow: () => now);
        var reservations = new bool[64];

        Parallel.For(0, reservations.Length, index => reservations[index] = pacer.TryReserve());

        Assert.AreEqual(1, reservations.Count(value => value));
    }

    [TestMethod]
    public void MultiplePersistentInstancesCannotReserveTheSameSharedSlot()
    {
        using var fixture = new PacerFixture();
        long now = 700_000;
        var pacers = Enumerable.Range(0, 16)
            .Select(_ => new SpotifySeekSearchPacer(fixture.PolicyPath, unixMillisecondsNow: () => now))
            .ToArray();
        try
        {
            now += 8_000;
            var reservations = new bool[pacers.Length];
            Parallel.For(0, pacers.Length, index => reservations[index] = pacers[index].TryReserve());

            Assert.AreEqual(1, reservations.Count(value => value));
            Assert.IsTrue(pacers.All(pacer => pacer.WaitMilliseconds == 8_000));
        }
        finally
        {
            foreach (var pacer in pacers)
                pacer.Dispose();
        }
    }

    [TestMethod]
    public void ExistingNonFilePolicyFailsClosedInsteadOfBeingTreatedAsMissing()
    {
        using var fixture = new PacerFixture();
        Directory.CreateDirectory(fixture.PolicyPath);

        Assert.ThrowsExactly<InvalidDataException>(() =>
            new SpotifySeekSearchPacer(fixture.PolicyPath, unixMillisecondsNow: () => 800_000));
        Assert.IsTrue(Directory.Exists(fixture.PolicyPath));
        Assert.AreEqual(0, Directory.GetFileSystemEntries(fixture.PolicyPath).Length);
    }

    [TestMethod]
    public void InvalidIntervalsAndPauseTimestampsAreRejected()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new SpotifySeekSearchPacer(intervalMilliseconds: 0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new SpotifySeekSearchPacer(intervalMilliseconds: 9_007_199_254_740_992));

        using var pacer = new SpotifySeekSearchPacer(unixMillisecondsNow: () => 1_000);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => pacer.PauseUntil(-1, "invalid"));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => pacer.PauseUntil(9_007_199_254_740_992, "invalid"));
    }

    private sealed class PacerFixture : IDisposable
    {
        public PacerFixture()
        {
            DirectoryPath = Path.Combine(Path.GetTempPath(), $"SpotifySeek-search-pacer-{Guid.NewGuid():N}");
            Directory.CreateDirectory(DirectoryPath);
            PolicyPath = Path.Combine(DirectoryPath, "search-policy.json");
        }

        public string DirectoryPath { get; }
        public string PolicyPath { get; }

        public void Dispose()
        {
            if (Directory.Exists(DirectoryPath))
                Directory.Delete(DirectoryPath, recursive: true);
        }
    }
}
