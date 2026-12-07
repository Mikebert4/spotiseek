using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests.Transport;

[TestClass]
public sealed class SoulseekIncomingConnectionsTests
{
    private const uint Token = 0x32106420;

    [TestMethod]
    public async Task CompetingValidSocketsCanOnlyBeClaimedOnce()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await using var listener = new SoulseekIncomingConnections();
        using var registration = listener.ExpectCallback(IPAddress.Loopback.MapToIPv6(), Token);
        Assert.ThrowsExactly<InvalidOperationException>(() => listener.ExpectCallback(IPAddress.Loopback, Token));
        var claim = registration.ClaimAsync(deadline.Token);
        using var first = await DialAsync(listener.Endpoint, deadline.Token);
        using var second = await DialAsync(listener.Endpoint, deadline.Token);
        await Task.WhenAll(
            SendCallbackAsync(first, Token, 1, deadline.Token),
            SendCallbackAsync(second, Token, 2, deadline.Token));

        using var accepted = await claim;
        var marker = new byte[1];
        await accepted.GetStream().ReadExactlyAsync(marker, deadline.Token);
        Assert.IsTrue(marker[0] is 1 or 2);
        await ExpectClosedAsync(marker[0] == 1 ? second : first, deadline.Token);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => registration.ClaimAsync(deadline.Token));
    }

    [TestMethod]
    public async Task CancelledRegistrationRejectsLateSocketsAndCannotBeReused()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        await using var listener = new SoulseekIncomingConnections();
        using var cancelled = listener.ExpectCallback(IPAddress.Loopback, Token);
        var wait = cancelled.ClaimAsync(cancellation.Token);
        using var late = await DialAsync(listener.Endpoint, deadline.Token);
        await late.WriteAsync(new byte[] { 5, 0, 0, 0, 0 }, deadline.Token);

        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => wait);
        cancelled.Dispose();
        Assert.ThrowsExactly<InvalidOperationException>(() => listener.ExpectCallback(IPAddress.Loopback, Token));
        var tokenBytes = new byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(tokenBytes, Token);
        await late.WriteAsync(tokenBytes, deadline.Token);
        await ExpectClosedAsync(late, deadline.Token);

        using var next = listener.ExpectCallback(IPAddress.Loopback, Token + 1);
        using var current = await DialAsync(listener.Endpoint, deadline.Token);
        await SendCallbackAsync(current, Token + 1, 3, deadline.Token);
        using var accepted = await next.ClaimAsync(deadline.Token);
        var marker = new byte[1];
        await accepted.GetStream().ReadExactlyAsync(marker, deadline.Token);
        Assert.AreEqual((byte)3, marker[0]);
    }

    [TestMethod]
    public async Task OversizedAndSlowHandshakesReleaseTheOnlyReaderSlot()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await using var listener = new SoulseekIncomingConnections(handshakeSlots: 1,
            handshakeTimeout: TimeSpan.FromMilliseconds(500));
        using var registration = listener.ExpectCallback(IPAddress.Loopback, Token);
        using (var oversized = await DialAsync(listener.Endpoint, deadline.Token))
        {
            await oversized.WriteAsync(new byte[] { 1, 128, 0, 0 }, deadline.Token);
            await ExpectClosedAsync(oversized, deadline.Token);
        }

        using var slow = await DialAsync(listener.Endpoint, deadline.Token);
        await slow.WriteAsync(new byte[] { 5, 0 }, deadline.Token);
        using var valid = await DialAsync(listener.Endpoint, deadline.Token);
        await SendCallbackAsync(valid, Token, 4, deadline.Token);
        using var accepted = await registration.ClaimAsync(deadline.Token);
        await ExpectClosedAsync(slow, deadline.Token);
        var marker = new byte[1];
        await accepted.GetStream().ReadExactlyAsync(marker, deadline.Token);
        Assert.AreEqual((byte)4, marker[0]);
    }

    [TestMethod]
    public async Task ShutdownClosesUnclaimedAndIncompleteSocketsButLeavesTheClaimedSocketWithItsOwner()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await using var listener = new SoulseekIncomingConnections(handshakeSlots: 1);
        using var unclaimed = listener.ExpectCallback(IPAddress.Loopback, Token);
        using var claimed = listener.ExpectCallback(IPAddress.Loopback, Token + 1);
        using var pending = listener.ExpectCallback(IPAddress.Loopback, Token + 2);
        var pendingClaim = pending.ClaimAsync(deadline.Token);

        using var unclaimedWire = await DialAsync(listener.Endpoint, deadline.Token);
        await SendCallbackAsync(unclaimedWire, Token, 5, deadline.Token);
        using var claimedWire = await DialAsync(listener.Endpoint, deadline.Token);
        await SendCallbackAsync(claimedWire, Token + 1, 6, deadline.Token);
        using var owner = await claimed.ClaimAsync(deadline.Token);
        using var incomplete = await DialAsync(listener.Endpoint, deadline.Token);
        await incomplete.WriteAsync(new byte[] { 5, 0 }, deadline.Token);

        await listener.DisposeAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => pendingClaim);
        await ExpectClosedAsync(unclaimedWire, deadline.Token);
        await ExpectClosedAsync(incomplete, deadline.Token);
        Assert.ThrowsExactly<ObjectDisposedException>(() => listener.ExpectCallback(IPAddress.Loopback, Token + 3));
        var marker = new byte[1];
        await owner.GetStream().ReadExactlyAsync(marker, deadline.Token);
        Assert.AreEqual((byte)6, marker[0]);
    }

    private static async Task<NetworkStream> DialAsync(IPEndPoint endpoint, CancellationToken cancellationToken)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(endpoint, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static Task SendCallbackAsync(Stream wire, uint token, byte marker, CancellationToken cancellationToken)
    {
        // One manually written frame followed by a marker that must remain unread by the listener.
        var bytes = new byte[] { 5, 0, 0, 0, 0, 0, 0, 0, 0, marker };
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(5), token);
        return wire.WriteAsync(bytes, cancellationToken).AsTask();
    }

    private static async Task ExpectClosedAsync(Stream wire, CancellationToken cancellationToken)
    {
        try { Assert.AreEqual(0, await wire.ReadAsync(new byte[1], cancellationToken)); }
        catch (IOException error) when (error.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset })
        {
            // Windows can report a reset when the rejected socket still has unread bytes.
        }
    }
}
