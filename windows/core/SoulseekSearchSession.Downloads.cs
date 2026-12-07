using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace SpotifySeek.Native.Core;

internal sealed partial class SoulseekSearchSession
{
    private const int MaximumTransfers = 32;
    private const int MaximumAddressRequests = 256;
    private readonly Dictionary<string, TaskCompletionSource<IPEndPoint?>> _addresses = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, TaskCompletionSource> _peerRefusals = new();
    private readonly Dictionary<string, PendingFile> _reverseFiles = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _peerControls = new(StringComparer.OrdinalIgnoreCase);
    private int _activeTransfers;

    public async Task<SpotifyDownloadFileStatus> DownloadAsync(
        SoulseekTrackSource source, string destination, SoulseekTransferBudget budget, Action<long> progress,
        CancellationToken cancellationToken, SpotifyPartialFileJournal? partials, Action<Action>? commit = null,
        IReadOnlyList<string>? rejectedHashes = null)
    {
        if (string.IsNullOrWhiteSpace(source.User) || string.IsNullOrWhiteSpace(source.File) ||
            !double.IsFinite(source.Size) || source.Size <= 0 || source.Size > MaximumSafeFileSize ||
            source.Size != Math.Truncate(source.Size))
            throw new ArgumentException("The peer result does not describe a downloadable file.", nameof(source));
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_closed || _restrictionUntil is not null) throw ClosedError();
            if (_activeTransfers >= MaximumTransfers)
                throw new InvalidOperationException("The native session has exhausted its transfer capacity.");
            _activeTransfers++;
        }

        try
        {
            using var transfer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _workStop.Token);
            var token = transfer.Token;
            var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            while (true)
            {
                var owner = _peerControls.GetOrAdd(source.User, released);
                if (ReferenceEquals(owner, released)) break;
                await owner.Task.WaitAsync(token).ConfigureAwait(false);
            }
            try
            {
                token.ThrowIfCancellationRequested();
                if (SpotifySongFilePublisher.ExistingDestination(destination)) return SpotifyDownloadFileStatus.Exists;
                var address = await ResolvePeerAsync(source.User, token).ConfigureAwait(false);
                using var controlClient = await ConnectControlAsync(source.User, address, token).ConfigureAwait(false);
                var control = controlClient.GetStream();
                await SoulseekFileTransferProtocol.WriteQueueUploadAsync(control, source.File, token).ConfigureAwait(false);
                var transferToken = await SoulseekFileTransferProtocol.ReadOfferAsync(control, source.File, (ulong)source.Size, token)
                    .ConfigureAwait(false);

                using var file = await AcceptOfferAsync(control, source.User, address.Address, transferToken, token)
                    .ConfigureAwait(false);
                var bytes = file.GetStream();
                await bytes.WriteAsync(new byte[sizeof(ulong)], token).ConfigureAwait(false);
                return await SoulseekFileReceiver.ReceiveAsync(bytes, (long)source.Size, destination, budget,
                    progress, token, partials, commit, rejectedHashes).ConfigureAwait(false);
            }
            finally
            {
                _peerControls.TryRemove(source.User, out _);
                released.TrySetResult();
            }
        }
        catch (OperationCanceledException) when (_workStop.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw ClosedError();
        }
        catch (SpotifySeekSearchException) when (cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
        catch (ObjectDisposedException) when (_stop.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw PeerUnavailable();
        }
        finally
        {
            lock (_gate)
            {
                _activeTransfers--;
                SignalDrainedLocked();
            }
        }
    }

    private async Task<TcpClient> AcceptOfferAsync(Stream control, string peer, IPAddress address, uint transferToken,
        CancellationToken cancellationToken)
    {
        using var direct = _incoming.ExpectFile(address, peer, transferToken);
        var pending = new PendingFile(address);
        lock (_gate)
        {
            if (_closed || _restrictionUntil is not null) throw ClosedError();
            _reverseFiles.Add(peer, pending);
        }
        try
        {
            // Both routes must exist before acknowledging the upload. Retire them before receipt starts.
            await SoulseekFileTransferProtocol.WriteAllowedAsync(control, transferToken, cancellationToken).ConfigureAwait(false);
            return await ClaimFileAsync(direct, pending, transferToken, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate) _reverseFiles.Remove(peer);
            pending.Invitations.Writer.TryComplete();
        }
    }

    private async Task<IPEndPoint> ResolvePeerAsync(string peer, CancellationToken cancellationToken)
    {
        TaskCompletionSource<IPEndPoint?> pending;
        bool send;
        lock (_gate)
        {
            if (_closed || _restrictionUntil is not null) throw ClosedError();
            send = !_addresses.TryGetValue(peer, out pending!);
            if (send)
            {
                if (_addresses.Count >= MaximumAddressRequests) throw PeerUnavailable();
                pending = new TaskCompletionSource<IPEndPoint?>(TaskCreationOptions.RunContinuationsAsynchronously);
                _addresses.Add(peer, pending);
            }
        }

        // Code 3 carries no request token. Keep the slot until the reply arrives even if its waiter leaves.
        if (send)
            await WriteServerAsync(ct => SoulseekServerProtocol.WritePeerAddressQueryAsync(_wire, peer, ct),
                _stop.Token).ConfigureAwait(false);
        try
        {
            return await pending.Task.WaitAsync(ServerIoTimeout, _clock, cancellationToken).ConfigureAwait(false)
                ?? throw PeerUnavailable();
        }
        catch (TimeoutException) { throw PeerUnavailable(); }
    }

    private async Task<TcpClient> ConnectControlAsync(string peer, IPEndPoint address, CancellationToken cancellationToken)
    {
        TcpClient? direct = new TcpClient(address.AddressFamily);
        try
        {
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            handshake.CancelAfter(_peerHandshakeTimeout);
            try { await direct.ConnectAsync(address, handshake.Token).ConfigureAwait(false); }
            catch (Exception error) when (error is SocketException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                direct.Dispose();
                direct = null;
                return await ConnectControlCallbackAsync(peer, address.Address, cancellationToken).ConfigureAwait(false);
            }
            await SoulseekFileTransferProtocol.WritePeerInitAsync(direct.GetStream(), _localUser, handshake.Token).ConfigureAwait(false);
            var connected = direct;
            direct = null;
            return connected;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw PeerUnavailable();
        }
        finally { direct?.Dispose(); }
    }

    private async Task<TcpClient> ConnectControlCallbackAsync(string peer, IPAddress address, CancellationToken cancellationToken)
    {
        uint token;
        var refused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_closed || _restrictionUntil is not null) throw ClosedError();
            token = NextTokenLocked();
            _peerRefusals.Add(token, refused);
        }
        try
        {
            using var registration = _incoming.ExpectCallback(address, token);
            await WriteServerAsync(ct => SoulseekServerProtocol.WritePeerCallbackRequestAsync(_wire, peer, token, ct),
                cancellationToken).ConfigureAwait(false);
            using var race = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var callback = registration.ClaimAsync(race.Token);
            if (await Task.WhenAny(callback, refused.Task).ConfigureAwait(false) == callback)
                return await callback.ConfigureAwait(false);
            race.Cancel();
            await CloseUnselectedAsync(callback).ConfigureAwait(false);
            throw PeerUnavailable();
        }
        finally { lock (_gate) _peerRefusals.Remove(token); }
    }

    private async Task<TcpClient> ClaimFileAsync(
        SoulseekIncomingConnections.Registration direct, PendingFile pending, uint transferToken, CancellationToken cancellationToken)
    {
        using var race = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var inbound = direct.ClaimAsync(race.Token);
        var outbound = ConnectReverseFileAsync(pending, transferToken, race.Token);
        var winner = await Task.WhenAny(inbound, outbound).ConfigureAwait(false);
        try { return await winner.ConfigureAwait(false); }
        finally
        {
            race.Cancel();
            await CloseUnselectedAsync(winner == inbound ? outbound : inbound).ConfigureAwait(false);
        }
    }

    private async Task<TcpClient> ConnectReverseFileAsync(PendingFile pending, uint transferToken, CancellationToken cancellationToken)
    {
        while (true)
        {
            var invitation = await pending.Invitations.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            TcpClient? client = new TcpClient(invitation.Endpoint.AddressFamily);
            try
            {
                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                handshake.CancelAfter(_peerHandshakeTimeout);
                try { await client.ConnectAsync(invitation.Endpoint, handshake.Token).ConfigureAwait(false); }
                catch (SocketException)
                {
                    await WriteServerAsync(ct => SoulseekServerProtocol.WritePeerRefusalAsync(_wire, invitation, ct),
                        cancellationToken).ConfigureAwait(false);
                    continue;
                }
                var wire = client.GetStream();
                await SoulseekFileTransferProtocol.WriteCallbackAsync(wire, invitation.CallbackToken, handshake.Token)
                    .ConfigureAwait(false);
                await SoulseekFileTransferProtocol.ExpectFileTokenAsync(wire, transferToken, handshake.Token)
                    .ConfigureAwait(false);
                var connected = client;
                client = null;
                return connected;
            }
            catch (Exception error) when (error is IOException or InvalidDataException ||
                error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                // The direct file registration remains eligible after a bad reverse candidate.
            }
            finally { client?.Dispose(); }
        }
    }

    private static async Task CloseUnselectedAsync(Task<TcpClient> task)
    {
        try { (await task.ConfigureAwait(false)).Dispose(); }
        catch (Exception error) when (error is OperationCanceledException or IOException or InvalidDataException or
            SocketException or SpotifySeekSearchException) { }
    }

    private void ReceiveTransferSignal(uint code, byte[] frame)
    {
        try
        {
            if (code == SoulseekServerProtocol.GetPeerAddress)
            {
                var (peer, endpoint) = SoulseekServerProtocol.ReadPeerAddress(frame);
                lock (_gate)
                {
                    if (_addresses.Remove(peer, out var pending))
                        pending.TrySetResult(endpoint is not null && IPAddress.IsLoopback(endpoint.Address) ? endpoint : null);
                }
            }
            else if (frame.Length == 2 * sizeof(uint))
            {
                var token = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(sizeof(uint)));
                lock (_gate)
                    if (_peerRefusals.TryGetValue(token, out var pending)) pending.TrySetResult();
            }
        }
        catch (Exception error) when (error is InvalidDataException or EndOfStreamException) { }
    }

    private void ReceiveFileInvitation(SoulseekPeerInvitation invitation)
    {
        lock (_gate)
            if (_reverseFiles.TryGetValue(invitation.Peer, out var pending) &&
                SoulseekIncomingConnections.SameAddress(invitation.Endpoint.Address, pending.Address))
                pending.Invitations.Writer.TryWrite(invitation);
    }

    private static SoulseekPeerTransferException PeerUnavailable() =>
        new(SoulseekPeerFailure.Unavailable, "The native session could not reach the selected peer.");

    private sealed record PendingFile(IPAddress Address)
    {
        public Channel<SoulseekPeerInvitation> Invitations { get; } = Channel.CreateBounded<SoulseekPeerInvitation>(4);
    }
}
