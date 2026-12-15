using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests.Transport;

[TestClass]
public sealed partial class SoulseekSearchSessionTests
{
    private const string Peer = "fixture-peer-é";
    private static readonly TimeSpan SearchWindow = TimeSpan.FromMilliseconds(1_200);

    [TestMethod]
    public async Task ConcurrentSearchesReceiveOnlyTheirOwnPeerRepliesOnOneSession()
    {
        await using var fixture = new SearchFixture();
        var session = await fixture.ConnectAsync();
        var first = session.SearchAsync("LUCØ Superstar", SearchWindow, fixture.Deadline);
        var second = session.SearchAsync("Artist Second", SearchWindow, fixture.Deadline);
        var sent = new[] { await fixture.ReadSearchAsync(), await fixture.ReadSearchAsync() };
        var firstToken = sent.Single(request => request.Query == "LUCØ Superstar").Token;
        var secondToken = sent.Single(request => request.Query == "Artist Second").Token;
        Assert.AreNotEqual(firstToken, secondToken);

        using var peer = await fixture.OpenPeerAsync();
        await fixture.SendResultAsync(peer, secondToken, "Artist - Second.mp3");
        await fixture.SendResultAsync(peer, uint.MaxValue, "Unrequested.mp3");
        await fixture.SendResultAsync(peer, firstToken, "Wrong peer.mp3", claimedPeer: "another-fixture");
        await fixture.SendResultAsync(peer, firstToken, "LUCØ – Superstar.flac", size: 4_294_967_587);
        await fixture.SendResultAsync(peer, firstToken, "LUCØ – Superstar.flac", size: 4_294_967_587);
        await fixture.SendResultAsync(peer, firstToken, "Unsafe size.flac", size: 9_007_199_254_740_993);
        await fixture.FinishPeerAsync(peer);

        var firstMatch = (await first).Single();
        Assert.AreEqual(Peer, firstMatch.User);
        Assert.AreEqual("LUCØ – Superstar.flac", firstMatch.File);
        Assert.AreEqual(4_294_967_587d, firstMatch.Size);
        Assert.AreEqual(210d, firstMatch.DurationSeconds);
        Assert.AreEqual(32_000d, firstMatch.Speed);
        Assert.IsTrue(firstMatch.SlotsAvailable);
        Assert.AreEqual("Artist - Second.mp3", (await second).Single().File);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LateReplyCannotEnterAnotherSearchAfterTimeoutOrCancellation(bool cancel)
    {
        await using var fixture = new SearchFixture();
        var session = await fixture.ConnectAsync();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(fixture.Deadline);
        var retiredSearch = session.SearchAsync("Retired", cancel ? SearchWindow : TimeSpan.FromMilliseconds(250), stop.Token);
        var retired = await fixture.ReadSearchAsync();
        if (cancel)
        {
            stop.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => retiredSearch);
        }
        else Assert.IsEmpty(await retiredSearch);

        var currentSearch = session.SearchAsync("Current", SearchWindow, fixture.Deadline);
        var current = await fixture.ReadSearchAsync();
        Assert.AreNotEqual(retired.Token, current.Token);
        using var peer = await fixture.OpenPeerAsync();
        await fixture.SendResultAsync(peer, retired.Token, "Old response.mp3");
        await fixture.SendResultAsync(peer, current.Token, "Current response.mp3");
        await fixture.FinishPeerAsync(peer);
        Assert.AreEqual("Current response.mp3", (await currentSearch).Single().File);
    }

    [TestMethod]
    [DataRow("disconnect", "BACKEND_DISCONNECTED")]
    [DataRow("relogged", "RELOGGED")]
    [DataRow("close", "BACKEND_DISCONNECTED")]
    public async Task ShutdownCompletesAllWaitersAndClosesAnIncompletePeerSocket(string reason, string expectedCode)
    {
        await using var fixture = new SearchFixture();
        var session = await fixture.ConnectAsync();
        var first = session.SearchAsync("First", TimeSpan.FromSeconds(6), fixture.Deadline);
        var second = session.SearchAsync("Second", TimeSpan.FromSeconds(6), fixture.Deadline);
        await fixture.ReadSearchAsync();
        await fixture.ReadSearchAsync();
        using var incomplete = await fixture.OpenSocketAsync();
        await incomplete.Wire.WriteAsync(new byte[] { 12, 0 }, fixture.Deadline);

        if (reason == "relogged") await fixture.SendReloggedAsync();
        else if (reason == "disconnect") fixture.CloseServer();
        else await session.DisposeAsync();

        foreach (var pending in new[] { first, second })
        {
            var failure = await Assert.ThrowsExactlyAsync<SpotifySeekSearchException>(
                () => pending.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.AreEqual(expectedCode, failure.Code);
        }
        await session.DisposeAsync();
        await fixture.ExpectClosedAsync(incomplete.Wire);
        var later = await Assert.ThrowsExactlyAsync<SpotifySeekSearchException>(
            () => session.SearchAsync("Too late", SearchWindow, fixture.Deadline));
        Assert.AreEqual(expectedCode, later.Code);
        await Assert.ThrowsAsync<SocketException>(() => fixture.OpenSocketAsync());
    }

    [TestMethod]
    public async Task RejectedLoginDoesNotAdvertiseAListenerOrSendASearch()
    {
        await using var fixture = new SearchFixture();
        var start = await fixture.StartLoginAsync(success: false);
        var error = await Assert.ThrowsExactlyAsync<SpotifySeekSearchException>(() => start);
        Assert.AreEqual("LOGIN_REJECTED", error.Code);
        await fixture.ExpectClosedAsync(fixture.ServerWire);
    }

    [TestMethod]
    public async Task TimedRestrictionClearsCachedAndQueuedSearchesAndPreventsLoginAcrossRestart()
    {
        using var policy = new LibraryFixture();
        var clock = new WallClock();
        await using var fixture = new SearchFixture(policy.Paths.SearchPolicy, clock);
        var session = await fixture.ConnectAsync();
        await using var broker = new SpotifySeekSearchBroker(session, fixture.Pacer);
        clock.Advance(TimeSpan.FromSeconds(8));
        var cached = new SpotifySeekSearchRequest("Cached", TimeSpan.FromMilliseconds(700));
        var populate = broker.SearchAsync(cached, fixture.Deadline);
        var first = await fixture.ReadSearchAsync();
        using (var peer = await fixture.OpenPeerAsync())
        {
            await fixture.SendResultAsync(peer, first.Token, "Cached.mp3");
            await fixture.FinishPeerAsync(peer);
        }
        Assert.HasCount(1, (await populate).Sources);
        Assert.IsTrue((await broker.SearchAsync(cached, fixture.Deadline)).CacheHit);

        clock.Advance(TimeSpan.FromSeconds(8));
        var active = broker.SearchAsync(new("Active", TimeSpan.FromSeconds(5)), fixture.Deadline);
        Assert.AreEqual("Active", (await fixture.ReadSearchAsync()).Query);
        var paced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = broker.SearchAsync(new("Queued", SearchWindow, OnQueued: update =>
        {
            if (update.Reason == SpotifySeekSearchWaitReason.Pacing) paced.TrySetResult();
        }), fixture.Deadline);
        await paced.Task.WaitAsync(fixture.Deadline);

        var timestamp = clock.GetUtcNow().AddSeconds(-10).ToUnixTimeSeconds();
        var until = timestamp * 1000 + 30 * 60_000L;
        await fixture.SendNoticeAsync(81, (uint)timestamp, "server", "You have been banned for 30 minutes.");
        await fixture.ExpectAcknowledgementAsync(81);
        await fixture.ExpectClosedAsync(fixture.ServerWire);
        Func<Task>[] requests = [() => active, () => queued, () => broker.SearchAsync(cached, fixture.Deadline)];
        foreach (var request in requests)
        {
            var failure = await Assert.ThrowsExactlyAsync<SpotifySeekSearchException>(request);
            Assert.AreEqual("SEARCH_RESTRICTED", failure.Code);
            Assert.AreEqual(until, failure.RetryAtUnixMilliseconds);
        }
        var status = broker.GetStatus();
        Assert.IsFalse(status.Connected);
        Assert.AreEqual(0, status.CachedQueries);
        Assert.AreEqual(until, status.Policy.PausedUntil);

        await using var restarted = new SearchFixture(policy.Paths.SearchPolicy, clock);
        var refused = await Assert.ThrowsExactlyAsync<SpotifySeekSearchException>(() => restarted.StartLocalAsync());
        Assert.AreEqual("SEARCH_RESTRICTED", refused.Code);
        Assert.AreEqual(until, refused.RetryAtUnixMilliseconds);
        Assert.IsFalse(restarted.HasPendingLogin);
        clock.Advance(TimeSpan.FromMilliseconds(until - clock.GetUtcNow().ToUnixTimeMilliseconds()));
        await restarted.ConnectAsync();
    }

    [TestMethod]
    public async Task BannedLoginPersistsTheLegacyThirtyMinuteDeadlineWithoutAdvertisingAPort()
    {
        using var policy = new LibraryFixture();
        var clock = new WallClock();
        await using var fixture = new SearchFixture(policy.Paths.SearchPolicy, clock);
        var login = await fixture.StartLoginAsync(success: false, rejection: "BANNED");
        var rejected = await Assert.ThrowsExactlyAsync<SpotifySeekSearchException>(() => login);
        var until = clock.GetUtcNow().AddMinutes(30).ToUnixTimeMilliseconds();
        Assert.AreEqual("SEARCH_RESTRICTED", rejected.Code);
        Assert.AreEqual(until, rejected.RetryAtUnixMilliseconds);
        await fixture.ExpectClosedAsync(fixture.ServerWire);

        await using var restarted = new SearchFixture(policy.Paths.SearchPolicy, clock);
        var blocked = await Assert.ThrowsExactlyAsync<SpotifySeekSearchException>(() => restarted.StartLocalAsync());
        Assert.AreEqual(until, blocked.RetryAtUnixMilliseconds);
        Assert.IsFalse(restarted.HasPendingLogin);
    }

    [TestMethod]
    public async Task ASavedConnectionCooldownIsNotReportedAsAServerRestriction()
    {
        using var policy = new LibraryFixture();
        var clock = new WallClock();
        var until = clock.GetUtcNow().AddSeconds(30).ToUnixTimeMilliseconds();
        using (var previous = new SpotifySeekSearchPacer(policy.Paths.SearchPolicy,
            unixMillisecondsNow: () => clock.GetUtcNow().ToUnixTimeMilliseconds()))
            previous.PauseUntil(until, "Connection lost. Waiting before reconnecting.");
        await using var fixture = new SearchFixture(policy.Paths.SearchPolicy, clock);

        var paused = await Assert.ThrowsExactlyAsync<SpotifySeekSearchException>(() => fixture.StartLocalAsync());
        Assert.AreEqual("SEARCH_PAUSED", paused.Code);
        Assert.AreEqual(until, paused.RetryAtUnixMilliseconds);
        Assert.IsFalse(fixture.HasPendingLogin);
    }

    [TestMethod]
    public async Task StaleServerNoticeIsAcknowledgedAndAPeerNoticeCannotPauseSearches()
    {
        var clock = new WallClock();
        await using var fixture = new SearchFixture(clock: clock);
        var session = await fixture.ConnectAsync();
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        await fixture.SendNoticeAsync(8, (uint)now, "fixture-peer", "You have been banned for 30 minutes.");
        await fixture.SendNoticeAsync(9, (uint)(now - 120), "Server", "You have been banned for 1 minute.");
        // Only the recognised notice receives an ACK. Its deadline has already expired.
        await fixture.ExpectAcknowledgementAsync(9);
        Assert.IsNull(session.TerminalFailure);
        Assert.IsNull(fixture.Pacer.Snapshot().PausedUntil);

        var search = session.SearchAsync("Still connected", SearchWindow, fixture.Deadline);
        var sent = await fixture.ReadSearchAsync();
        using var peer = await fixture.OpenPeerAsync();
        await fixture.SendResultAsync(peer, sent.Token, "Still connected.mp3");
        await fixture.FinishPeerAsync(peer);
        Assert.AreEqual("Still connected.mp3", (await search).Single().File);
    }

    [TestMethod]
    public async Task PersistenceFailureClosesTheSessionInsteadOfAcknowledgingAnUnsavedRestriction()
    {
        using var policy = new LibraryFixture();
        var clock = new WallClock();
        await using var fixture = new SearchFixture(policy.Paths.SearchPolicy, clock);
        var session = await fixture.ConnectAsync();
        clock.Advance(TimeSpan.FromSeconds(8));
        Assert.IsTrue(fixture.Pacer.TryReserve());
        var original = await File.ReadAllBytesAsync(policy.Paths.SearchPolicy, fixture.Deadline);

        using (File.Open(policy.Paths.SearchPolicy, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await fixture.SendNoticeAsync(33, 0, "server", "You have been banned for 30 minutes.");
            await fixture.ExpectClosedAsync(fixture.ServerWire);
            Assert.AreEqual("SEARCH_POLICY_UNAVAILABLE", session.TerminalFailure?.Code);
        }
        CollectionAssert.AreEqual(original, await File.ReadAllBytesAsync(policy.Paths.SearchPolicy, fixture.Deadline));
        Assert.IsFalse(fixture.Pacer.TryReserve());
    }

    [TestMethod]
    public async Task ClosingDuringASaveStillReportsWhenTheRestrictionCannotBeSaved()
    {
        using var policy = new LibraryFixture();
        var clock = new WallClock();
        await using var fixture = new SearchFixture(policy.Paths.SearchPolicy, clock);
        var session = await fixture.ConnectAsync();
        var terminal = new TaskCompletionSource<SpotifySeekSearchException>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.SessionClosed += failure => terminal.TrySetResult(failure);
        clock.Advance(TimeSpan.FromSeconds(8));
        Assert.IsTrue(fixture.Pacer.TryReserve());
        var policyPath = policy.Paths.SearchPolicy;
        using var preventReplace = File.Open(policyPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var reachedMutex = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseMutex = new ManualResetEventSlim();
        var holding = Task.Run(() =>
        {
            using var mutex = new Mutex(false, SpotifySeekSearchPacer.CreateMutexName(policyPath));
            if (!mutex.WaitOne(TimeSpan.FromSeconds(5))) throw new TimeoutException("Fixture could not lock the pacing state.");
            try
            {
                reachedMutex.SetResult();
                Assert.IsTrue(releaseMutex.Wait(TimeSpan.FromSeconds(8)));
            }
            finally { mutex.ReleaseMutex(); }
        });
        try
        {
            await reachedMutex.Task.WaitAsync(fixture.Deadline);
            var search = session.SearchAsync("Cancelled while policy is saving", TimeSpan.FromSeconds(5), fixture.Deadline);
            await fixture.ReadSearchAsync();
            await fixture.SendNoticeAsync(82, 0, "server", "You have been banned for 30 minutes.");
            var stopped = await Assert.ThrowsExactlyAsync<SpotifySeekSearchException>(() => search);
            Assert.AreEqual("SEARCH_RESTRICTED", stopped.Code);

            var closing = fixture.DisposeSessionAsync().AsTask();
            Assert.IsFalse(closing.IsCompleted);
            Assert.IsFalse(terminal.Task.IsCompleted, "The session must wait for the final policy outcome.");
            releaseMutex.Set();
            var failure = await Assert.ThrowsExactlyAsync<SpotifySeekSearchException>(() => closing);
            Assert.AreEqual("SEARCH_POLICY_UNAVAILABLE", failure.Code);
            Assert.AreEqual(failure.Code, (await terminal.Task.WaitAsync(fixture.Deadline)).Code);
            Assert.AreEqual(failure.Code, session.TerminalFailure?.Code);
        }
        finally
        {
            releaseMutex.Set();
            await holding;
        }
    }

    [TestMethod]
    public async Task IndirectSearchPeerReceivesTheConnectionTokenAndReturnsTheDistinctSearchToken()
    {
        await using var fixture = new SearchFixture();
        var session = await fixture.ConnectAsync();
        var search = session.SearchAsync("Indirect", SearchWindow, fixture.Deadline);
        var sent = await fixture.ReadSearchAsync();
        using var ignored = new TcpListener(IPAddress.Loopback, 0);
        using var uploader = new TcpListener(IPAddress.Loopback, 0);
        ignored.Start();
        uploader.Start();
        const uint callbackToken = 0x12A4B6C8;
        await fixture.InviteAsync((IPEndPoint)ignored.LocalEndpoint, callbackToken, "F");
        await fixture.InviteAsync((IPEndPoint)uploader.LocalEndpoint, callbackToken);
        using var peer = new PeerSocket(await uploader.AcceptSocketAsync(fixture.Deadline));
        var handshake = await SoulseekTestWire.ReadAsync(peer.Wire, sizeof(byte), fixture.Deadline);
        CollectionAssert.AreEqual(new byte[] { 0, 0xC8, 0xB6, 0xA4, 0x12 }, handshake);
        await fixture.SendResultAsync(peer, callbackToken, "Connection token is not a search.mp3");
        await fixture.SendResultAsync(peer, sent.Token, "Indirect.mp3");
        await fixture.FinishPeerAsync(peer);

        Assert.AreEqual("Indirect.mp3", (await search).Single().File);
        Assert.IsFalse(ignored.Pending());
    }

    [TestMethod]
    public async Task OneQueryRetainsOnlyItsConfiguredMaximumNumberOfResults()
    {
        await using var fixture = new SearchFixture();
        var session = await fixture.ConnectAsync();
        var search = session.SearchAsync("Many results", SearchWindow, fixture.Deadline);
        var sent = await fixture.ReadSearchAsync();
        using var peer = await fixture.OpenPeerAsync();
        var files = Enumerable.Range(0, 1100).Select(index => ($"Fixture {index:D4}.mp3", 8UL)).ToArray();
        await fixture.SendResultsAsync(peer, sent.Token, files);
        await fixture.FinishPeerAsync(peer);
        var result = await search;

        Assert.HasCount(1000, result);
        Assert.AreEqual("Fixture 0000.mp3", result[0].File);
        Assert.AreEqual("Fixture 0999.mp3", result[^1].File);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EstablishedPeerCanReturnAnotherLiveResultAfterTheHandshakeDeadline(bool indirect)
    {
        await using var fixture = new SearchFixture();
        var session = await fixture.ConnectAsync(TimeSpan.FromMilliseconds(250));
        var first = session.SearchAsync("Early", TimeSpan.FromMilliseconds(600), fixture.Deadline);
        var second = session.SearchAsync("Later", TimeSpan.FromSeconds(2.5), fixture.Deadline);
        var queries = new[] { await fixture.ReadSearchAsync(), await fixture.ReadSearchAsync() };
        using var peer = indirect ? await fixture.OpenIndirectPeerAsync() : await fixture.OpenPeerAsync();
        await fixture.SendResultAsync(peer, queries.Single(query => query.Query == "Early").Token, "Early.mp3");
        Assert.AreEqual("Early.mp3", (await first).Single().File);
        await Task.Delay(350, fixture.Deadline);
        await fixture.SendResultAsync(peer, queries.Single(query => query.Query == "Later").Token, "Later.mp3");
        await fixture.FinishPeerAsync(peer);
        Assert.AreEqual("Later.mp3", (await second).Single().File);
    }

    [TestMethod]
    public async Task TheExistingBrokerKeepsASecondWireSearchQueuedUntilThePacerAllowsIt()
    {
        await using var fixture = new SearchFixture();
        var session = await fixture.ConnectAsync();
        await using var broker = new SpotifySeekSearchBroker(session, fixture.Pacer);
        var first = broker.SearchAsync(new SpotifySeekSearchRequest("First", SearchWindow), fixture.Deadline);
        var search = await fixture.ReadSearchAsync();
        using var stopQueued = CancellationTokenSource.CreateLinkedTokenSource(fixture.Deadline);
        var queued = new TaskCompletionSource<SpotifySeekSearchQueueInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = broker.SearchAsync(new SpotifySeekSearchRequest("Second", SearchWindow,
            OnQueued: info =>
            {
                if (info.Reason == SpotifySeekSearchWaitReason.Pacing) queued.TrySetResult(info);
            }), stopQueued.Token);
        Assert.AreEqual(SpotifySeekSearchWaitReason.Pacing, (await queued.Task.WaitAsync(fixture.Deadline)).Reason);
        stopQueued.Cancel();
        var cancelled = await Assert.ThrowsExactlyAsync<SpotifySeekSearchException>(() => second);
        Assert.AreEqual("CANCELLED", cancelled.Code);

        using var peer = await fixture.OpenPeerAsync();
        await fixture.SendResultAsync(peer, search.Token, "First.mp3");
        await fixture.FinishPeerAsync(peer);
        Assert.AreEqual("First.mp3", (await first).Sources.Single().File);
        await broker.DisposeAsync();
        await fixture.ExpectClosedAsync(fixture.ServerWire);
    }

    [TestMethod]
    [DataRow(false, "complete")]
    [DataRow(true, "complete")]
    [DataRow(false, "cancel")]
    [DataRow(false, "skip")]
    [DataRow(false, "restriction")]
    public async Task BatchSearchesAndReceivesAFileThroughTheSameNativeSession(bool indirect, string outcome)
    {
        const string uri = "spotify:track:fixture";
        const string remotePath = "Music\\LUCØ – Superstar.mp3";
        const uint transferToken = 0x1122AABB;
        const uint fileCallbackToken = 0x4CB2D506;
        await using var fixture = new SearchFixture();
        using var library = new LibraryFixture();
        using var history = SpotifyNativeDownloadHistory.Open(library.Paths);
        var session = await fixture.ConnectAsync();
        await using var broker = new SpotifySeekSearchBroker(session, fixture.Pacer);
        var batch = new SpotifyNativeDownloadBatch(new SpotifyTrackSearchCoordinator(broker), session.DownloadAsync,
            history: history);
        var track = new SpotifyTrackMetadata("LUCØ", "Superstar", 210_000);
        var item = new SpotifyNativeDownloadItem(new SpotifyTrackSearchRequest(track, ".mp3"),
            Identity: new SpotifyNativeDownloadIdentity(uri, library.Music));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(fixture.Deadline);
        var startedWriting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = batch.RunAsync([item], 1, (_, progress) =>
        {
            if (progress.Transfer is { ReceivedBytes: > 0 }) startedWriting.TrySetResult();
        }, stop.Token);

        var sent = await fixture.ReadSearchAsync();
        Assert.AreEqual("LUCØ Superstar", sent.Query);
        using (var resultPeer = await fixture.OpenPeerAsync())
        {
            await fixture.SendResultAsync(resultPeer, sent.Token, remotePath);
            await fixture.FinishPeerAsync(resultPeer);
        }

        using var uploader = new TcpListener(IPAddress.Loopback, 0);
        uploader.Start();
        using var unavailable = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
            { ExclusiveAddressUse = true };
        unavailable.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var uploadAddress = (IPEndPoint)uploader.LocalEndpoint;
        await fixture.ExpectAddressQueryAsync();
        await fixture.SendPeerAddressAsync(indirect ? (IPEndPoint)unavailable.LocalEndPoint! : uploadAddress);

        using var control = indirect
            ? await fixture.OpenControlCallbackAsync(sent.Token)
            : new PeerSocket(await uploader.AcceptSocketAsync(fixture.Deadline));
        if (!indirect) await fixture.ExpectPeerInitAsync(control.Wire, "fixture", "P");
        await fixture.ExpectQueueUploadAsync(control.Wire, remotePath);
        await fixture.SendOfferAsync(control.Wire, remotePath, transferToken, 8);
        await fixture.ExpectAllowedAsync(control.Wire, transferToken);

        using var directFile = await fixture.OpenPeerAsync("F");
        if (indirect)
        {
            using var wrongFile = await fixture.OpenIndirectPeerAsync(uploader, fileCallbackToken + 1, "F");
            var wrongToken = new byte[sizeof(uint)];
            BinaryPrimitives.WriteUInt32LittleEndian(wrongToken, fileCallbackToken + 1);
            await wrongFile.Wire.WriteAsync(wrongToken, fixture.Deadline);
            await fixture.ExpectClosedAsync(wrongFile.Wire);
        }
        using var reverseFile = indirect
            ? await fixture.OpenIndirectPeerAsync(uploader, fileCallbackToken, "F") : null;
        var file = reverseFile ?? directFile;
        var rawToken = new byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(rawToken, transferToken);
        await file.Wire.WriteAsync(rawToken, fixture.Deadline);
        var offset = new byte[sizeof(ulong)];
        await file.Wire.ReadExactlyAsync(offset, fixture.Deadline);
        CollectionAssert.AreEqual(new byte[sizeof(ulong)], offset);
        if (indirect)
        {
            // The reverse socket has won. A direct socket finishing its handshake now gets no offset.
            await directFile.Wire.WriteAsync(rawToken, fixture.Deadline);
            await fixture.ExpectClosedAsync(directFile.Wire);
        }
        var payload = new byte[] { 3, 4, 8, 9, 15, 16, 23, 42 };

        if (outcome != "complete")
        {
            await file.Wire.WriteAsync(payload.AsMemory(0, 3), fixture.Deadline);
            await startedWriting.Task.WaitAsync(fixture.Deadline);
            if (outcome == "restriction")
            {
                await fixture.SendNoticeAsync(24, 0, "server", "You have been banned for 30 minutes.");
                await fixture.ExpectAcknowledgementAsync(24);
                Assert.AreEqual("SEARCH_RESTRICTED", (await run).Single().Error?.Code);
            }
            else
            {
                if (outcome == "skip")
                {
                    var saved = await history.SkippedSongs.SetAsync(uri, track.Artist, track.Title, true, fixture.Deadline);
                    Assert.AreEqual(uri, saved.Tracks.Single().Uri);
                    Assert.AreEqual(SpotifyDownloadFileStatus.Skipped, (await run).Single().Receipt);
                }
                else
                {
                    stop.Cancel();
                    await Assert.ThrowsAsync<OperationCanceledException>(() => run);
                }
                var stillConnected = session.SearchAsync("After cancellation", SearchWindow, fixture.Deadline);
                var after = await fixture.ReadSearchAsync();
                using var peer = await fixture.OpenPeerAsync();
                await fixture.SendResultAsync(peer, after.Token, "Other song.mp3");
                await fixture.FinishPeerAsync(peer);
                Assert.AreEqual("Other song.mp3", (await stillConnected).Single().File);
            }
            Assert.IsEmpty(Directory.GetFiles(library.Music));
            Assert.IsFalse(File.Exists(library.Paths.DownloadHistory));
        }
        else
        {
            await file.Wire.WriteAsync(payload, fixture.Deadline);
            var completed = (await run).Single();
            Assert.AreEqual(SpotifyDownloadFileStatus.Downloaded, completed.Receipt);
            Assert.AreEqual(1, completed.Attempts);
            Assert.AreEqual(Peer, completed.Search?.SelectedSource?.User);
            Assert.AreEqual(Path.Combine(library.Music, "LUCØ - Superstar.mp3"), completed.Path);
            CollectionAssert.AreEqual(payload, await File.ReadAllBytesAsync(completed.Path!, fixture.Deadline));
            Assert.IsTrue(File.Exists(library.Paths.DownloadHistory));
            await using var jobs = new SpotifyNativeDownloadJobs(batch);
            var playlist = new SpotifyPlaylist("loopback-playlist", "Loopback playlist", "fixture", false, 1);
            var repeat = jobs.Start(playlist, [new(uri, item)], 1);
            var snapshot = await new SpotifyWorkerJobMonitor(TimeSpan.FromMilliseconds(5))
                .WaitForCompletionAsync(repeat, (id, _) => Task.FromResult(jobs.Read(id)),
                    cancellationToken: fixture.Deadline);
            Assert.AreEqual("completed", snapshot.State);
            Assert.AreEqual(1, snapshot.Processed);
            Assert.AreEqual("exists", snapshot.Tracks.Single().State);
            Assert.AreEqual(100, snapshot.Tracks.Single().Percent);
            CollectionAssert.AreEqual(payload, await File.ReadAllBytesAsync(completed.Path!, fixture.Deadline));
        }

        await fixture.ExpectClosedAsync(file.Wire);
        await fixture.ExpectClosedAsync(control.Wire);
    }

    [TestMethod]
    public async Task CancellingAnAddressWaiterDoesNotResendOrReassignItsOutstandingReply()
    {
        const string path = "Music\\Fixture.mp3";
        await using var fixture = new SearchFixture();
        using var library = new LibraryFixture();
        Directory.CreateDirectory(library.Music);
        var session = await fixture.ConnectAsync();
        var source = new SoulseekTrackSource(Peer, path, 8, SlotsAvailable: true);
        using var stopFirst = CancellationTokenSource.CreateLinkedTokenSource(fixture.Deadline);
        var first = session.DownloadAsync(source, Path.Combine(library.Music, "First.mp3"), new SoulseekTransferBudget(),
            _ => { }, stopFirst.Token, null);
        await fixture.ExpectAddressQueryAsync();
        stopFirst.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => first);

        var second = session.DownloadAsync(source, Path.Combine(library.Music, "Second.mp3"), new SoulseekTransferBudget(),
            _ => { }, fixture.Deadline, null);
        using var uploader = new TcpListener(IPAddress.Loopback, 0);
        uploader.Start();
        await fixture.SendPeerAddressAsync((IPEndPoint)uploader.LocalEndpoint);
        using var control = new PeerSocket(await uploader.AcceptSocketAsync(fixture.Deadline));
        await fixture.ExpectPeerInitAsync(control.Wire, "fixture", "P");
        await fixture.ExpectQueueUploadAsync(control.Wire, path);

        using var stopQueued = CancellationTokenSource.CreateLinkedTokenSource(fixture.Deadline);
        var queued = session.DownloadAsync(source, Path.Combine(library.Music, "Third.mp3"), new SoulseekTransferBudget(),
            _ => { }, stopQueued.Token, null);
        stopQueued.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => queued);
        await SoulseekTestWire.WriteAsync(control.Wire, writer =>
        {
            writer.Write(50U);
            SoulseekTestWire.WriteText(writer, path);
            SoulseekTestWire.WriteText(writer, "Fixture refused");
        }, fixture.Deadline);
        await Assert.ThrowsExactlyAsync<SoulseekPeerTransferException>(() => second);
        await fixture.ExpectClosedAsync(control.Wire);
        await session.DisposeAsync();
        await fixture.ExpectClosedAsync(fixture.ServerWire);
        Assert.IsEmpty(Directory.GetFiles(library.Music));
    }

    [TestMethod]
    public async Task EngineOverviewTracksActualQueuedWorkAndTheSavedRestrictionWithoutRepeatingEvents()
    {
        var clock = new WallClock();
        await using var server = new SearchFixture(clock: clock);
        using var library = new LibraryFixture();
        await using var engine = await server.ConnectEngineAsync(library.Paths, library.Music);
        var first = await engine.GetOverviewAsync(server.Deadline);
        Assert.IsTrue(first.Search!.Connected);
        Assert.AreEqual(0, first.Uploads?.AllowedConnections);
        Assert.AreEqual(0, first.Uploads?.ActiveConnections);
        Assert.AreEqual(false, first.Uploads?.Supported);
        Assert.AreEqual("Soulseek connected.", first.Activity.Single().Message);
        Assert.ThrowsExactly<IOException>(() => library.Paths.AcquireWorkerLease());
        var plan = engine.Jobs.Prepare(new SpotifyPlaylist("queue-fixture", "Queue fixture", "", false, 1),
            [new SpotifyPlaylistTrack("spotify:track:queue", "Fixture Artist", "Queue song", "", 120_000)], new());
        var started = engine.Jobs.Start(plan);

        var queued = await WaitForOverviewAsync(overview => overview.Search?.Queued == 1 &&
            overview.Jobs.Single().Tracks.Single().Search?.Wait?.Reason == SpotifySeekSearchWaitReason.Pacing);
        Assert.AreEqual(0, queued.Search!.Active);
        Assert.IsTrue(queued.Search.Policy.NextStartAt > clock.GetUtcNow().ToUnixTimeMilliseconds());
        Assert.AreEqual("Waiting for the next search allowance.", queued.Jobs.Single().Tracks.Single().Message);

        await server.SendNoticeAsync(36, 0, "server", "You have been banned for 30 minutes.");
        await server.ExpectAcknowledgementAsync(36);
        var paused = await WaitForOverviewAsync(overview => overview.Search?.Connected == false &&
            overview.Jobs.Single().State == "completed" &&
            overview.Activity.Any(entry => entry.Message == "Soulseek restricted this connection. Searches are paused."));
        Assert.AreEqual(started.Id, paused.Jobs.Single().Id);
        Assert.AreEqual("failed", paused.Jobs.Single().Tracks.Single().State);
        Assert.AreEqual("SEARCH_RESTRICTED", paused.Search!.ConnectionFailureCode);
        Assert.AreEqual(clock.GetUtcNow().AddMinutes(30).ToUnixTimeMilliseconds(), paused.Search.Policy.PausedUntil);
        Assert.AreEqual(0, paused.Search.Queued);
        Assert.IsFalse(paused.Activity.Any(entry => entry.Message.Contains("No suitable match", StringComparison.Ordinal)));
        var second = await engine.GetOverviewAsync(server.Deadline);
        CollectionAssert.AreEqual(paused.Activity.Select(entry => entry.Id).ToArray(), second.Activity.Select(entry => entry.Id).ToArray());

        await engine.DisposeAsync();
        await server.ExpectClosedAsync(server.ServerWire);
        using (library.Paths.AcquireWorkerLease()) { }
        var blocked = await Assert.ThrowsExactlyAsync<SpotifySeekSearchException>(
            () => server.StartEngineAsync(library.Paths, library.Music));
        Assert.AreEqual("SEARCH_RESTRICTED", blocked.Code);
        Assert.IsFalse(server.HasPendingLogin);
        using (library.Paths.AcquireWorkerLease()) { }

        async Task<SpotifyWorkerOverview> WaitForOverviewAsync(Func<SpotifyWorkerOverview, bool> test)
        {
            while (true)
            {
                var current = await engine.GetOverviewAsync(server.Deadline);
                if (test(current)) return current;
                await Task.Delay(5, server.Deadline);
            }
        }
    }

    [TestMethod]
    public async Task DownloadCommandsRejectAStalePreviewBeforeAdmittingAnySong()
    {
        using var library = new LibraryFixture();
        await using var fixture = new SearchFixture();
        var paths = library.Paths;
        await using var engine = await fixture.ConnectEngineAsync(paths, library.Music);
        ISpotifyDownloadClient client = new SpotifyNativeDownloadClient(engine);
        var playlist = new SpotifyPlaylist("fixture", "Fixture playlist", "", false, 1);
        var tracks = new[] { new SpotifyPlaylistTrack("spotify:track:fixture", "Fixture Artist", "Fixture song", "", 210_000) };

        var preview = await client.PreviewAsync(playlist, tracks, ".mp3", cancellationToken: fixture.Deadline);
        var settings = await client.UpdateSettingsAsync(parallelDownloads: 2, cancellationToken: fixture.Deadline);
        Assert.AreNotEqual(preview.SettingsRevision, settings.Revision);
        Assert.AreEqual(library.Music, settings.ParentFolder);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            client.StartDownloadAsync(playlist, tracks, ".mp3", 2, cancellationToken: fixture.Deadline,
                previewSettingsRevision: preview.SettingsRevision));
        Assert.IsEmpty(engine.Jobs.ReadRecent(), "A stale preview must be rejected before a job is admitted.");

        await client.SetSkippedAsync(tracks[0], true, fixture.Deadline);
        var fresh = await client.PreviewAsync(playlist, tracks, ".mp3", cancellationToken: fixture.Deadline);
        Assert.AreEqual("skipped", fresh.Rows.Single().State);
        var job = await client.StartDownloadAsync(playlist, tracks, ".mp3", 2, cancellationToken: fixture.Deadline,
            previewSettingsRevision: fresh.SettingsRevision);
        while (job.State == "running")
        {
            await Task.Delay(10, fixture.Deadline);
            job = (await client.GetJobAsync(job.Id, fixture.Deadline))!;
        }
        Assert.AreEqual("completed", job.State);
        Assert.AreEqual("skipped", job.Tracks.Single().State);
        await client.CancelAsync(job.Id, fixture.Deadline);
        Assert.AreEqual("completed", (await client.GetJobAsync(job.Id, fixture.Deadline))!.State);
    }

    private sealed class SearchFixture : IAsyncDisposable
    {
        private readonly CancellationTokenSource _deadline;
        private readonly TcpListener _listener;
        private readonly TimeProvider? _clock;
        private TcpClient? _server;
        private SoulseekSearchSession? _session;
        private IPEndPoint? _advertised;

        public CancellationToken Deadline => _deadline.Token;
        public NetworkStream ServerWire => _server!.GetStream();
        public SpotifySeekSearchPacer Pacer { get; }

        public SearchFixture(string? policyPath = null, TimeProvider? clock = null, TimeSpan? timeout = null,
            IPAddress? address = null)
        {
            _clock = clock;
            _deadline = new(timeout ?? TimeSpan.FromSeconds(10));
            _listener = new TcpListener(address ?? IPAddress.Loopback, 0);
            Pacer = new SpotifySeekSearchPacer(policyPath, unixMillisecondsNow: clock is null
                ? null : () => clock.GetUtcNow().ToUnixTimeMilliseconds());
            _listener.Start();
        }

        public async Task<SoulseekSearchSession> ConnectAsync(TimeSpan? handshakeTimeout = null)
        {
            var start = await StartLoginAsync(success: true, handshakeTimeout);
            await ReadAdvertisedPortAsync();
            return _session = await start;
        }

        public Task<SpotifyNativeEngine> StartEngineAsync(SpotifySeekDataPaths paths, string music) =>
            SpotifyNativeEngine.OpenLoopbackAsync(paths, (IPEndPoint)_listener.LocalEndpoint,
                new("synthetic-client", "fixture", "fixture-password"), 177, 1, music, music, Deadline, _clock);

        public async Task<SpotifyNativeEngine> ConnectEngineAsync(SpotifySeekDataPaths paths, string music)
        {
            var start = StartEngineAsync(paths, music);
            await ReplyToLoginAsync(success: true, "fixture rejection");
            await ReadAdvertisedPortAsync();
            return await start;
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public async Task ReceiveDesktopLoginAsync()
        {
            await ReplyToLoginAsync(success: true, "fixture rejection");
            await ReadAdvertisedPortAsync();
        }

        private async Task ReadAdvertisedPortAsync()
        {
            using var port = await ReadServerMessageAsync();
            Assert.AreEqual(2U, port.ReadUInt32());
            var advertisedPort = port.ReadUInt32();
            Assert.IsTrue(advertisedPort is > 0 and <= ushort.MaxValue);
            Assert.AreEqual(port.BaseStream.Length, port.BaseStream.Position);
            _advertised = new IPEndPoint(IPAddress.Loopback, (int)advertisedPort);
        }

        public async Task<Task<SoulseekSearchSession>> StartLoginAsync(bool success, TimeSpan? handshakeTimeout = null,
            string rejection = "fixture rejection")
        {
            var start = StartLocalAsync(handshakeTimeout);
            await ReplyToLoginAsync(success, rejection);
            return start;
        }

        private async Task ReplyToLoginAsync(bool success, string rejection)
        {
            _server = await _listener.AcceptTcpClientAsync(Deadline);
            using (var login = await ReadServerMessageAsync())
            {
                Assert.AreEqual(1U, login.ReadUInt32());
                Assert.AreEqual("fixture", ReadText(login));
                Assert.AreEqual("fixture-password", ReadText(login));
                Assert.AreEqual(177U, login.ReadUInt32());
                Assert.AreEqual(32, ReadText(login).Length);
                Assert.AreEqual(1U, login.ReadUInt32());
            }
            await SoulseekTestWire.WriteAsync(ServerWire, writer =>
            {
                writer.Write(1U);
                writer.Write((byte)(success ? 1 : 0));
                SoulseekTestWire.WriteText(writer, success ? "fixture welcome" : rejection);
                if (success)
                {
                    writer.Write(0x7F000001U);
                    SoulseekTestWire.WriteText(writer, "fixture-checksum");
                    writer.Write((byte)0);
                }
            }, Deadline);

        }

        public bool HasPendingLogin => _listener.Pending();

        public Task<SoulseekSearchSession> StartLocalAsync(TimeSpan? handshakeTimeout = null) =>
            SoulseekSearchSession.ConnectLocalAsync((IPEndPoint)_listener.LocalEndpoint,
                "fixture", "fixture-password", 177, 1, Pacer, Deadline, _clock, handshakeTimeout);

        public async Task<(uint Token, string Query)> ReadSearchAsync()
        {
            using var reader = await ReadServerMessageAsync();
            Assert.AreEqual(26U, reader.ReadUInt32());
            var token = reader.ReadUInt32();
            Assert.AreNotEqual(0U, token);
            var query = ReadText(reader);
            Assert.AreEqual(reader.BaseStream.Length, reader.BaseStream.Position);
            return (token, query);
        }

        public async Task<PeerSocket> AcceptPeerConnectionAsync() =>
            new(await _listener.AcceptSocketAsync(Deadline));

        public async Task<PeerSocket> OpenSocketAsync(IPEndPoint? endpoint = null)
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                socket.Bind(new IPEndPoint(((IPEndPoint)_listener.LocalEndpoint).Address, 0));
                await socket.ConnectAsync(endpoint ?? _advertised!, Deadline);
                return new PeerSocket(socket);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        public async Task<PeerSocket> OpenPeerAsync(string type = "P", IPEndPoint? endpoint = null, string username = Peer)
        {
            var peer = await OpenSocketAsync(endpoint);
            try
            {
                await SoulseekTestWire.WriteAsync(peer.Wire, writer =>
                {
                    writer.Write((byte)1);
                    SoulseekTestWire.WriteText(writer, username);
                    SoulseekTestWire.WriteText(writer, type);
                    writer.Write(0U);
                }, Deadline);
                return peer;
            }
            catch
            {
                peer.Dispose();
                throw;
            }
        }

        public async Task<PeerSocket> OpenIndirectPeerAsync()
        {
            using var uploader = new TcpListener(IPAddress.Loopback, 0);
            uploader.Start();
            return await OpenIndirectPeerAsync(uploader, 0x12A4B6C8, "P");
        }

        public async Task<PeerSocket> OpenIndirectPeerAsync(TcpListener uploader, uint callbackToken, string type)
        {
            await InviteAsync((IPEndPoint)uploader.LocalEndpoint, callbackToken, type);
            var peer = new PeerSocket(await uploader.AcceptSocketAsync(Deadline));
            try
            {
                using var handshake = await ReadMessageAsync(peer.Wire, sizeof(byte));
                Assert.AreEqual(0, handshake.ReadByte());
                Assert.AreEqual(callbackToken, handshake.ReadUInt32());
                Assert.AreEqual(handshake.BaseStream.Length, handshake.BaseStream.Position);
                return peer;
            }
            catch
            {
                peer.Dispose();
                throw;
            }
        }

        public async Task<PeerSocket> OpenControlCallbackAsync(uint searchToken)
        {
            using var request = await ReadServerMessageAsync();
            Assert.AreEqual(18U, request.ReadUInt32());
            var callbackToken = request.ReadUInt32();
            Assert.AreNotEqual(searchToken, callbackToken);
            Assert.AreEqual(Peer, ReadText(request));
            Assert.AreEqual("P", ReadText(request));
            Assert.AreEqual(request.BaseStream.Length, request.BaseStream.Position);
            var peer = await OpenSocketAsync();
            try
            {
                await SoulseekTestWire.WriteAsync(peer.Wire, writer =>
                {
                    writer.Write((byte)0);
                    writer.Write(callbackToken);
                }, Deadline);
                return peer;
            }
            catch
            {
                peer.Dispose();
                throw;
            }
        }

        public async Task ExpectAddressQueryAsync()
        {
            using var request = await ReadServerMessageAsync();
            Assert.AreEqual(3U, request.ReadUInt32());
            Assert.AreEqual(Peer, ReadText(request));
            Assert.AreEqual(request.BaseStream.Length, request.BaseStream.Position);
        }

        public Task SendPeerAddressAsync(IPEndPoint endpoint) =>
            SoulseekTestWire.WriteAsync(ServerWire, writer =>
            {
                writer.Write(3U);
                SoulseekTestWire.WriteText(writer, Peer);
                writer.Write(0x7F000001U);
                writer.Write((uint)endpoint.Port);
                writer.Write(0U);
                writer.Write((ushort)0);
            }, Deadline);

        public async Task ExpectPeerInitAsync(Stream wire, string user, string type)
        {
            using var request = await ReadMessageAsync(wire, sizeof(byte));
            Assert.AreEqual(1, request.ReadByte());
            Assert.AreEqual(user, ReadText(request));
            Assert.AreEqual(type, ReadText(request));
            Assert.AreEqual(0U, request.ReadUInt32());
            Assert.AreEqual(request.BaseStream.Length, request.BaseStream.Position);
        }

        public async Task ExpectQueueUploadAsync(Stream wire, string path)
        {
            using var request = await ReadMessageAsync(wire, sizeof(uint));
            Assert.AreEqual(43U, request.ReadUInt32());
            Assert.AreEqual(path, ReadText(request));
            Assert.AreEqual(request.BaseStream.Length, request.BaseStream.Position);
        }

        public Task SendOfferAsync(Stream wire, string path, uint transferToken, ulong size) =>
            SoulseekTestWire.WriteAsync(wire, writer =>
            {
                writer.Write(40U);
                writer.Write(1U);
                writer.Write(transferToken);
                SoulseekTestWire.WriteText(writer, path);
                writer.Write(size);
            }, Deadline);

        public async Task ExpectAllowedAsync(Stream wire, uint transferToken)
        {
            using var response = await ReadMessageAsync(wire, sizeof(uint));
            Assert.AreEqual(41U, response.ReadUInt32());
            Assert.AreEqual(transferToken, response.ReadUInt32());
            Assert.AreEqual(1, response.ReadByte());
            Assert.AreEqual(response.BaseStream.Length, response.BaseStream.Position);
        }

        public Task SendResultAsync(PeerSocket socket, uint token, string path, ulong size = 8, string claimedPeer = Peer) =>
            SendResultsAsync(socket, token, [(path, size)], claimedPeer);

        public Task SendResultsAsync(PeerSocket socket, uint token, IReadOnlyList<(string Path, ulong Size)> files,
            string claimedPeer = Peer)
        {
            using var body = new MemoryStream();
            using (var zip = new ZLibStream(body, CompressionMode.Compress, leaveOpen: true))
            using (var writer = new BinaryWriter(zip))
            {
                SoulseekTestWire.WriteText(writer, claimedPeer);
                writer.Write(token);
                writer.Write((uint)files.Count);
                foreach (var file in files)
                {
                    writer.Write((byte)1);
                    SoulseekTestWire.WriteText(writer, file.Path);
                    writer.Write(file.Size);
                    SoulseekTestWire.WriteText(writer, "audio");
                    writer.Write(2U);
                    writer.Write(0U);
                    writer.Write(320U);
                    writer.Write(1U);
                    writer.Write(210U);
                }
                writer.Write((byte)1);
                writer.Write(32_000U);
                writer.Write(0U);
            }
            var compressed = body.ToArray();
            return SoulseekTestWire.WriteAsync(socket.Wire, writer =>
            {
                writer.Write(9U);
                writer.Write(compressed);
            }, Deadline);
        }

        public async Task FinishPeerAsync(PeerSocket peer)
        {
            peer.Socket.Shutdown(SocketShutdown.Send);
            await ExpectClosedAsync(peer.Wire);
        }

        public Task SendReloggedAsync() =>
            SoulseekTestWire.WriteAsync(ServerWire, writer => writer.Write(41U), Deadline);

        public Task SendNoticeAsync(uint id, uint timestamp, string from, string message) =>
            SoulseekTestWire.WriteAsync(ServerWire, writer =>
            {
                writer.Write(22U);
                writer.Write(id);
                writer.Write(timestamp);
                SoulseekTestWire.WriteText(writer, from);
                SoulseekTestWire.WriteText(writer, message);
                writer.Write((byte)1);
            }, Deadline);

        public async Task ExpectAcknowledgementAsync(uint id)
        {
            using var message = await ReadServerMessageAsync();
            Assert.AreEqual(23U, message.ReadUInt32());
            Assert.AreEqual(id, message.ReadUInt32());
            Assert.AreEqual(message.BaseStream.Length, message.BaseStream.Position);
        }

        public Task InviteAsync(IPEndPoint endpoint, uint callbackToken, string type = "P") =>
            SoulseekTestWire.WriteAsync(ServerWire, writer =>
            {
                writer.Write(18U);
                SoulseekTestWire.WriteText(writer, Peer);
                SoulseekTestWire.WriteText(writer, type);
                writer.Write(0x7F000001U);
                writer.Write((uint)endpoint.Port);
                writer.Write(callbackToken);
                writer.Write((byte)0);
                writer.Write(0U);
                writer.Write(0U);
            }, Deadline);

        public void CloseServer() => _server?.Dispose();

        public async Task ExpectClosedAsync(Stream wire)
        {
            try { Assert.AreEqual(0, await wire.ReadAsync(new byte[1], Deadline)); }
            catch (IOException error) when (error.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset })
            {
                // A socket closed with an incomplete frame can be reset.
            }
        }

        private Task<BinaryReader> ReadServerMessageAsync() => ReadMessageAsync(ServerWire, sizeof(uint));

        private async Task<BinaryReader> ReadMessageAsync(Stream wire, int minimumBodyLength) =>
            new(new MemoryStream(await SoulseekTestWire.ReadAsync(wire, minimumBodyLength, Deadline), writable: false));

        private static string ReadText(BinaryReader reader) =>
            System.Text.Encoding.UTF8.GetString(reader.ReadBytes(checked((int)reader.ReadUInt32())));

        public ValueTask DisposeSessionAsync()
        {
            var session = _session;
            _session = null;
            return session is null ? ValueTask.CompletedTask : session.DisposeAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await DisposeSessionAsync();
            _server?.Dispose();
            _listener.Stop();
            Pacer.Dispose();
            _deadline.Dispose();
        }
    }

    private sealed class PeerSocket(Socket socket) : IDisposable
    {
        public Socket Socket { get; } = socket;
        public NetworkStream Wire { get; } = new(socket, ownsSocket: true);
        public void Dispose() => Wire.Dispose();
    }

    private sealed class LibraryFixture : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("spotifyseek-session-library-").FullName;
        public string Music => Path.Combine(_root, "Music");
        public SpotifySeekDataPaths Paths => SpotifySeekDataPaths.FromArguments(_root);
        public void Dispose() => Directory.Delete(_root, recursive: true);
    }

    private sealed class WallClock : TimeProvider
    {
        private long _ticks = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero).Ticks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        public void Advance(TimeSpan amount) => Interlocked.Add(ref _ticks, amount.Ticks);
    }
}
