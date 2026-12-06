using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests;

[TestClass]
public sealed class SpotifyTrackSearchCoordinatorTests
{
    private static readonly SpotifyTrackMetadata Teardrop = new("Massive Attack", "Teardrop", 330_000, "Mezzanine");

    [TestMethod]
    public async Task AutomaticMatchUsesLiteralFirstQueryAndStopsFallbacks()
    {
        var source = Source("LUCO - Superstar.mp3", 210);
        var client = new ScriptedClient(query => query == "LUCØ Superstar"
            ? [source]
            : []);
        await using var broker = CreateBroker(client);
        var coordinator = new SpotifyTrackSearchCoordinator(broker);

        var outcome = await coordinator.SearchAsync(new SpotifyTrackSearchRequest(
            new SpotifyTrackMetadata("LUCØ", "Superstar", 210_000), ".mp3"));

        Assert.IsTrue(outcome.Selected);
        Assert.AreEqual(SpotifyTrackMatcher.SourceKey(source), SpotifyTrackMatcher.SourceKey(outcome.SelectedSource!));
        Assert.AreEqual(".mp3", outcome.SelectedSource!.FileType);
        Assert.AreEqual("LUCØ Superstar", outcome.SelectedQuery);
        Assert.IsTrue(outcome.Match!.AutoDownloadEligible);
        CollectionAssert.AreEqual(new[] { "LUCØ Superstar" }, client.Queries.ToArray());
    }

    [TestMethod]
    public async Task ExistingContextDeduplicatesRepeatedSourcesBeforeChoosing()
    {
        var existing = Source("Massive Attack - Teardrop.mp3", 330);
        var duplicate = existing with { User = "peer", File = "massive attack - teardrop.mp3" };
        var client = new ScriptedClient(_ => []);
        await using var broker = CreateBroker(client);
        var coordinator = new SpotifyTrackSearchCoordinator(broker);

        var outcome = await coordinator.SearchAsync(new SpotifyTrackSearchRequest(Teardrop, ".mp3",
            Context: new SpotifyTrackSearchContext(Results: [existing, duplicate])));

        Assert.IsTrue(outcome.Selected);
        Assert.AreEqual(0, client.Queries.Count, "A prior exact match should be reused without another network search.");
        Assert.AreEqual(1, outcome.Results.Count, "Source identity should be stable across case-only differences.");
    }

    [TestMethod]
    public async Task HighConfidenceCandidatesWithFreeSlotsAreReturnedForReview()
    {
        var fuzzy = Source("Massive Attack - Teardropx.mp3", null);
        var client = new ScriptedClient(_ => [fuzzy]);
        await using var broker = CreateBroker(client);
        var coordinator = new SpotifyTrackSearchCoordinator(broker);

        var outcome = await coordinator.SearchAsync(new SpotifyTrackSearchRequest(Teardrop, ".mp3"));

        Assert.IsFalse(outcome.Selected);
        Assert.AreEqual("MATCH_REVIEW", outcome.FailureCode);
        Assert.IsFalse(outcome.ReviewOnly);
        Assert.AreEqual(1, outcome.Candidates.Count);
        Assert.AreEqual(86, outcome.Candidates[0].Score);
        Assert.AreEqual(SpotifyTrackQueryPlanner.Build(Teardrop).Count, client.Queries.Count);
    }

    [TestMethod]
    public async Task ReviewOnlyCandidatesRemainAvailableWhenBelowDownloadThreshold()
    {
        var uncertain = Source("Massive Attack - Teardr.mp3", null);
        var client = new ScriptedClient(_ => [uncertain]);
        await using var broker = CreateBroker(client);
        var coordinator = new SpotifyTrackSearchCoordinator(broker);

        var outcome = await coordinator.SearchAsync(new SpotifyTrackSearchRequest(Teardrop, ".mp3"));

        Assert.AreEqual("MATCH_REVIEW", outcome.FailureCode);
        Assert.IsTrue(outcome.ReviewOnly);
        Assert.AreEqual(1, outcome.Candidates.Count);
        Assert.IsTrue(outcome.Candidates[0].Score is >= 60 and < 75);
    }

    [TestMethod]
    public async Task ExactMatchWithoutPeerSlotsReturnsPeersBusy()
    {
        var busy = Source("Massive Attack - Teardrop.mp3", 330, slots: false);
        var client = new ScriptedClient(_ => [busy]);
        await using var broker = CreateBroker(client);
        var coordinator = new SpotifyTrackSearchCoordinator(broker);

        var outcome = await coordinator.SearchAsync(new SpotifyTrackSearchRequest(Teardrop, ".mp3"));

        Assert.AreEqual("PEERS_BUSY", outcome.FailureCode);
        Assert.AreEqual(100, outcome.Candidates[0].Score);
    }

    [TestMethod]
    public async Task ExcludedPeersAreComparedCaseInsensitively()
    {
        var excluded = Source("Massive Attack - Teardrop.mp3", 330, user: "BlockedPeer");
        var client = new ScriptedClient(_ => [excluded]);
        await using var broker = CreateBroker(client);
        var coordinator = new SpotifyTrackSearchCoordinator(broker);

        var outcome = await coordinator.SearchAsync(new SpotifyTrackSearchRequest(Teardrop, ".mp3",
            Context: new SpotifyTrackSearchContext(ExcludedPeers: new HashSet<string>(["blockedpeer"]))));

        Assert.AreEqual("NOT_FOUND", outcome.FailureCode);
        Assert.IsFalse(outcome.Selected);
    }

    [TestMethod]
    public async Task BusyPeerFilePairIsExcludedWithoutExcludingAnotherPeer()
    {
        var busy = Source("Massive Attack - Teardrop.mp3", 330, user: "PeerA");
        var available = Source("Massive Attack - Teardrop.mp3", 330, user: "PeerB");
        var client = new ScriptedClient(_ => [busy, available]);
        await using var broker = CreateBroker(client);
        var coordinator = new SpotifyTrackSearchCoordinator(broker);

        var outcome = await coordinator.SearchAsync(new SpotifyTrackSearchRequest(Teardrop, ".mp3",
            Context: new SpotifyTrackSearchContext(BusySourceKeys: new HashSet<string>([
                SpotifyTrackMatcher.SourceKey(busy)]))));

        Assert.IsTrue(outcome.Selected);
        Assert.AreEqual("PeerB", outcome.SelectedSource!.User);
    }

    [TestMethod]
    public async Task PacedQueueMayOutlastSearchBudgetAndStillComplete()
    {
        var exact = Source("Massive Attack - Teardrop.mp3", 330);
        var client = new ScriptedClient(_ => [exact]);
        await using var broker = CreateBroker(client);
        broker.SetConnected(false);
        var coordinator = new SpotifyTrackSearchCoordinator(broker, new SpotifyTrackSearchCoordinatorOptions
        {
            MaximumSearchTime = TimeSpan.FromMilliseconds(60),
            PacedQueueWaitIsUnbounded = true,
        });

        var search = coordinator.SearchAsync(new SpotifyTrackSearchRequest(Teardrop, ".mp3"));
        await Task.Delay(120);
        Assert.IsFalse(search.IsCompleted, "Pacing or reconnect wait should not consume the response-time allowance.");
        broker.SetConnected(true);

        var outcome = await search.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.IsTrue(outcome.Selected);
        Assert.AreEqual(1, client.Queries.Count);
    }

    [TestMethod]
    public async Task FailedQueuedQueryReportsQueueTimeInItsDetail()
    {
        var client = new ScriptedClient(_ => []);
        await using var broker = CreateBroker(client);
        broker.SetConnected(false);
        var coordinator = new SpotifyTrackSearchCoordinator(broker, new SpotifyTrackSearchCoordinatorOptions
        {
            MaximumSearchTime = TimeSpan.FromSeconds(1),
            MaximumQueueTime = TimeSpan.FromMilliseconds(30),
            PacedQueueWaitIsUnbounded = false,
        });

        var outcome = await coordinator.SearchAsync(new SpotifyTrackSearchRequest(Teardrop, ".mp3"));

        Assert.AreEqual("SEARCH_INCOMPLETE", outcome.FailureCode);
        Assert.IsTrue(outcome.Details.Count > 0);
        Assert.IsTrue(outcome.Details.All(detail => detail.QueueTime > TimeSpan.Zero));
        Assert.IsTrue(outcome.Details.All(detail => detail.SearchTime == TimeSpan.Zero));
        Assert.AreEqual(outcome.Details.Aggregate(TimeSpan.Zero, (total, detail) => total + detail.QueueTime), outcome.QueueTime);
    }

    [TestMethod]
    public async Task FailedStartedQueryReportsSearchTimeInItsDetail()
    {
        var client = new ScriptedClient(async query =>
        {
            if (query == "Massive Attack Teardrop")
            {
                await Task.Delay(35);
                throw new IOException("synthetic transport failure");
            }
            return [];
        });
        await using var broker = CreateBroker(client);
        var coordinator = new SpotifyTrackSearchCoordinator(broker);

        var outcome = await coordinator.SearchAsync(new SpotifyTrackSearchRequest(Teardrop, ".mp3"));

        var failed = outcome.Details.Single(item => item.ErrorCode == "SEARCH_ERROR");
        Assert.IsTrue(failed.SearchTime > TimeSpan.Zero);
        Assert.AreEqual(outcome.Details.Aggregate(TimeSpan.Zero, (total, item) => total + item.SearchTime), outcome.SearchTime);
        Assert.AreEqual(outcome.Details.Aggregate(TimeSpan.Zero, (total, item) => total + item.QueueTime), outcome.QueueTime);
    }

    [TestMethod]
    public async Task FullyCompletedEmptyPlanIsNotFoundAndReportsEveryPlannedQuery()
    {
        var client = new ScriptedClient(_ => []);
        await using var broker = CreateBroker(client);
        var coordinator = new SpotifyTrackSearchCoordinator(broker);
        var progress = new List<SpotifyTrackSearchProgress>();

        var outcome = await coordinator.SearchAsync(new SpotifyTrackSearchRequest(Teardrop, ".mp3"), progress.Add);

        Assert.AreEqual("NOT_FOUND", outcome.FailureCode);
        Assert.AreEqual(SpotifyTrackQueryPlanner.Build(Teardrop).Count, outcome.Details.Count);
        Assert.AreEqual(outcome.Details.Count, client.Queries.Count);
        Assert.IsTrue(progress.Count >= client.Queries.Count);
        Assert.IsTrue(progress.Any(item => item.State == "searching"));
        Assert.IsTrue(outcome.Details.All(item => item.ErrorCode is null));
    }

    [TestMethod]
    public async Task FailedFallbackQueryMakesOtherwiseExhaustedSearchIncomplete()
    {
        var client = new ScriptedClient(query => query == "Massive Attack Teardrop"
            ? Task.FromException<IReadOnlyList<SoulseekTrackSource>>(new IOException("synthetic transport failure"))
            : Task.FromResult<IReadOnlyList<SoulseekTrackSource>>([]));
        await using var broker = CreateBroker(client);
        var coordinator = new SpotifyTrackSearchCoordinator(broker);

        var outcome = await coordinator.SearchAsync(new SpotifyTrackSearchRequest(Teardrop, ".mp3"));

        Assert.AreEqual("SEARCH_INCOMPLETE", outcome.FailureCode);
        Assert.IsTrue(outcome.Details.Any(item => item.ErrorCode == "SEARCH_ERROR"));
    }

    [TestMethod]
    public async Task CancellationBeforeSearchDoesNotDispatchAnyQuery()
    {
        var client = new ScriptedClient(_ => []);
        await using var broker = CreateBroker(client);
        var coordinator = new SpotifyTrackSearchCoordinator(broker);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var error = await Assert.ThrowsExactlyAsync<SpotifySeekSearchException>(async () =>
            await coordinator.SearchAsync(new SpotifyTrackSearchRequest(Teardrop, ".mp3"), cancellationToken: cancellation.Token));

        Assert.AreEqual("CANCELLED", error.Code);
        Assert.AreEqual(0, client.Queries.Count);
    }

    [TestMethod]
    public async Task CancellationBetweenFallbackQueriesUsesConsistentSearchError()
    {
        var client = new ScriptedClient(_ => []);
        await using var broker = CreateBroker(client);
        var coordinator = new SpotifyTrackSearchCoordinator(broker);
        using var cancellation = new CancellationTokenSource();

        var error = await Assert.ThrowsExactlyAsync<SpotifySeekSearchException>(async () =>
            await coordinator.SearchAsync(new SpotifyTrackSearchRequest(Teardrop, ".mp3"), progress =>
            {
                if (progress.Details.Count > 0)
                    cancellation.Cancel();
            }, cancellation.Token));

        Assert.AreEqual("CANCELLED", error.Code);
        Assert.AreEqual(1, client.Queries.Count);
    }

    private static SpotifySeekSearchBroker CreateBroker(ISoulseekSearchClient client) => new(
        client,
        new SpotifySeekSearchPacer(intervalMilliseconds: 1),
        new SpotifySeekSearchBrokerOptions
        {
            Concurrency = 2,
            ResponseGrace = TimeSpan.FromMilliseconds(20),
            QueueUpdateInterval = TimeSpan.FromMilliseconds(5),
        });

    private static SoulseekTrackSource Source(string file, double? duration, string user = "Peer", bool slots = true) =>
        new(user, file, 100, duration, SlotsAvailable: slots, Speed: 100);

    private sealed class ScriptedClient(Func<string, Task<IReadOnlyList<SoulseekTrackSource>>> script) : ISoulseekSearchClient
    {
        public List<string> Queries { get; } = [];

        public ScriptedClient(Func<string, IReadOnlyList<SoulseekTrackSource>> syncScript)
            : this(query => Task.FromResult(syncScript(query))) { }

        public Task<IReadOnlyList<SoulseekTrackSource>> SearchAsync(string query, TimeSpan timeout, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Queries.Add(query);
            return script(query);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
