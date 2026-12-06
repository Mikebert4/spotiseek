using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace SpotifySeek.Native.Tests.Transport;

[TestClass]
public sealed class SoulseekServerProbeTests
{
    // Frames captured from the locked slsk-client 1.1.0 encoder with synthetic data.
    // The login frame uses the experimental version pair 177/1 for this loopback fixture.
    private const string ExpectedLogin =
        "52000000010000000A000000666978747572652DC3A910000000666978747572652D70617373776F7264" +
        "B100000020000000363337303931393836613164333364613561646632323435383237386662323501000000";
    private const string ExpectedSearch = "1D0000001A00000078563412110000004C5543C39820E280932046697874757265";
    private const string AcceptedReply =
        "340000000100000001020000004F4B0100007F20000000633862623932633763656130633530376235363963663264646337333839366300";

    [TestMethod]
    public async Task SendsReferenceLoginAndSearchFramesAcrossLoopback()
    {
        using var server = StartServer();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var probe = StartProbe(server, timeout.Token);
        using var peer = await server.AcceptTcpClientAsync(timeout.Token);
        await using var wire = peer.GetStream();

        await ExpectFrameAsync(wire, ExpectedLogin, timeout.Token);
        var reply = Convert.FromHexString(AcceptedReply);
        await wire.WriteAsync(reply.AsMemory(0, 2), timeout.Token);
        await wire.WriteAsync(reply.AsMemory(2, 6), timeout.Token);
        await wire.WriteAsync(reply.AsMemory(8), timeout.Token);
        await ExpectFrameAsync(wire, ExpectedSearch, timeout.Token);
        Assert.IsTrue(await probe);
    }

    [TestMethod]
    public async Task ReadsTwoByteChunksWithoutConsumingTheFollowingFrame()
    {
        var reply = Convert.FromHexString(AcceptedReply);
        var nextFrame = Convert.FromHexString("050000000100000000");
        await using var wire = new TwoByteReadsStream([.. reply, .. nextFrame]);
        Assert.IsTrue(await SoulseekServerProbe.ReadLoginResultAsync(wire, default));
        Assert.AreEqual((long)reply.Length, wire.Position);
    }

    [TestMethod]
    [DataRow("1400000001000000000B000000494E56414C494450415353")] // INVALIDPASS
    [DataRow("1700000001000000000E000000494E56414C494456455253494F4E")] // INVALIDVERSION
    public async Task ARejectedLoginClosesTheConnectionBeforeSendingAnySearch(string reply)
    {
        using var server = StartServer();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var probe = StartProbe(server, timeout.Token);
        using var peer = await server.AcceptTcpClientAsync(timeout.Token);
        await using var wire = peer.GetStream();

        await ExpectFrameAsync(wire, ExpectedLogin, timeout.Token);
        await wire.WriteAsync(Convert.FromHexString(reply), timeout.Token);
        Assert.IsFalse(await probe);
        Assert.AreEqual(0, await wire.ReadAsync(new byte[1], timeout.Token));
    }

    [TestMethod]
    [DataRow("04000000")] // Too short for a code and status flag.
    [DataRow("01001000")] // Larger than the probe's one MiB budget.
    [DataRow("FFFFFFFF")] // Unsigned size that cannot fit in a signed buffer length.
    [DataRow("050000001A00000000")] // Different message while login is pending.
    [DataRow("050000000100000002")] // Invalid login flag.
    [DataRow("09000000010000000064000000")] // The string runs past the end of the frame.
    public async Task RejectsMalformedLoginFramesWithoutSendingASearch(string reply)
    {
        using var server = StartServer();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var probe = StartProbe(server, timeout.Token);
        using var peer = await server.AcceptTcpClientAsync(timeout.Token);
        await using var wire = peer.GetStream();

        await ExpectFrameAsync(wire, ExpectedLogin, timeout.Token);
        await wire.WriteAsync(Convert.FromHexString(reply), timeout.Token);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => probe);
        Assert.AreEqual(0, await wire.ReadAsync(new byte[1], timeout.Token));
    }

    [TestMethod]
    public async Task DetectsDisconnectDuringTheReply()
    {
        using var server = StartServer();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var probe = StartProbe(server, timeout.Token);
        using var peer = await server.AcceptTcpClientAsync(timeout.Token);
        await using var wire = peer.GetStream();

        await ExpectFrameAsync(wire, ExpectedLogin, timeout.Token);
        await wire.WriteAsync(Convert.FromHexString("130000000100"), timeout.Token);
        peer.Client.Shutdown(SocketShutdown.Send);
        await Assert.ThrowsExactlyAsync<EndOfStreamException>(() => probe);
    }

    [TestMethod]
    public async Task CancellationDuringTheReplyClosesTheSocket()
    {
        using var server = StartServer();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var probe = StartProbe(server, cancel.Token);
        using var peer = await server.AcceptTcpClientAsync(timeout.Token);
        await using var wire = peer.GetStream();

        await ExpectFrameAsync(wire, ExpectedLogin, timeout.Token);
        await wire.WriteAsync(Convert.FromHexString("130000000100"), timeout.Token);
        cancel.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => probe);
        try { Assert.AreEqual(0, await wire.ReadAsync(new byte[1], timeout.Token)); }
        catch (IOException exception) when (exception.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset })
        {
            // Closing a socket with unread TCP data can send a reset instead of an EOF.
        }
    }

    [TestMethod]
    public async Task RejectsNonLoopbackEndpointsBeforeOpeningAConnection()
    {
        var nonLoopback = new IPEndPoint(IPAddress.Parse("192.0.2.1"), 1234);
        await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
            SoulseekServerProbe.SendSearchAfterLoginAsync(nonLoopback, "fixture", "fixture-password", 177, 1, 1, "Fixture", default));
    }

    private sealed class TwoByteReadsStream(byte[] data) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(2, buffer.Length)], cancellationToken);
    }

    private static TcpListener StartServer()
    {
        var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        return server;
    }

    private static Task<bool> StartProbe(TcpListener server, CancellationToken cancellationToken) =>
        SoulseekServerProbe.SendSearchAfterLoginAsync((IPEndPoint)server.LocalEndpoint,
            "fixture-é", "fixture-password", 177, 1, 0x12345678, "LUCØ – Fixture", cancellationToken);

    private static async Task ExpectFrameAsync(Stream wire, string expectedHex, CancellationToken cancellationToken)
    {
        var expected = Convert.FromHexString(expectedHex);
        var actual = new byte[expected.Length];
        await wire.ReadExactlyAsync(actual, cancellationToken);
        CollectionAssert.AreEqual(expected, actual);
        Assert.AreEqual(actual.Length - sizeof(uint), (int)BinaryPrimitives.ReadUInt32LittleEndian(actual));
    }
}
