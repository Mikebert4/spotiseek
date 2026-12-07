using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests.Transport;

[TestClass]
public sealed class SoulseekSearchSessionTests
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
        await using var broker = new SpotifySeekSearchBroker(session, new SpotifySeekSearchPacer());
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

    private sealed class SearchFixture : IAsyncDisposable
    {
        private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(10));
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private TcpClient? _server;
        private SoulseekSearchSession? _session;
        private IPEndPoint? _advertised;

        public CancellationToken Deadline => _deadline.Token;
        public NetworkStream ServerWire => _server!.GetStream();

        public SearchFixture() => _listener.Start();

        public async Task<SoulseekSearchSession> ConnectAsync(TimeSpan? handshakeTimeout = null)
        {
            var start = await StartLoginAsync(success: true, handshakeTimeout);
            using var port = await ReadServerMessageAsync();
            Assert.AreEqual(2U, port.ReadUInt32());
            var advertisedPort = port.ReadUInt32();
            Assert.IsTrue(advertisedPort is > 0 and <= ushort.MaxValue);
            Assert.AreEqual(port.BaseStream.Length, port.BaseStream.Position);
            _advertised = new IPEndPoint(IPAddress.Loopback, (int)advertisedPort);
            return _session = await start;
        }

        public async Task<Task<SoulseekSearchSession>> StartLoginAsync(bool success, TimeSpan? handshakeTimeout = null)
        {
            var start = SoulseekSearchSession.ConnectLocalAsync((IPEndPoint)_listener.LocalEndpoint,
                "fixture", "fixture-password", 177, 1, Deadline, peerHandshakeTimeout: handshakeTimeout);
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
                SoulseekTestWire.WriteText(writer, success ? "fixture welcome" : "fixture rejection");
                if (success)
                {
                    writer.Write(0x7F000001U);
                    SoulseekTestWire.WriteText(writer, "fixture-checksum");
                    writer.Write((byte)0);
                }
            }, Deadline);
            return start;
        }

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

        public async Task<PeerSocket> OpenSocketAsync()
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(_advertised!, Deadline);
                return new PeerSocket(socket);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        public async Task<PeerSocket> OpenPeerAsync()
        {
            var peer = await OpenSocketAsync();
            try
            {
                await SoulseekTestWire.WriteAsync(peer.Wire, writer =>
                {
                    writer.Write((byte)1);
                    SoulseekTestWire.WriteText(writer, Peer);
                    SoulseekTestWire.WriteText(writer, "P");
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
            await InviteAsync((IPEndPoint)uploader.LocalEndpoint, 0x12A4B6C8);
            var peer = new PeerSocket(await uploader.AcceptSocketAsync(Deadline));
            try
            {
                var handshake = await SoulseekTestWire.ReadAsync(peer.Wire, sizeof(byte), Deadline);
                CollectionAssert.AreEqual(new byte[] { 0, 0xC8, 0xB6, 0xA4, 0x12 }, handshake);
                return peer;
            }
            catch
            {
                peer.Dispose();
                throw;
            }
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

        private async Task<BinaryReader> ReadServerMessageAsync() =>
            new(new MemoryStream(await SoulseekTestWire.ReadAsync(ServerWire, sizeof(uint), Deadline), writable: false));

        private static string ReadText(BinaryReader reader) =>
            System.Text.Encoding.UTF8.GetString(reader.ReadBytes(checked((int)reader.ReadUInt32())));

        public async ValueTask DisposeAsync()
        {
            if (_session is not null) await _session.DisposeAsync();
            _server?.Dispose();
            _listener.Stop();
            _deadline.Dispose();
        }
    }

    private sealed class PeerSocket(Socket socket) : IDisposable
    {
        public Socket Socket { get; } = socket;
        public NetworkStream Wire { get; } = new(socket, ownsSocket: true);
        public void Dispose() => Wire.Dispose();
    }
}
