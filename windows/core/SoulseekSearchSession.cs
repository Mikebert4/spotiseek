using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace SpotifySeek.Native.Core;

// A native transport candidate behind the existing paced search broker. Loopback is mandatory
// until server, reachability and traffic policy checks can be made against the live network.
internal sealed partial class SoulseekSearchSession : ISoulseekSearchClient
{
    private const uint Relogged = 41;
    private const int MaximumSearches = 32;
    private const int MaximumResults = 1000;
    private const int MaximumQueryBytes = 1024;
    private const long MaximumSafeFileSize = 9_007_199_254_740_991;
    private static readonly TimeSpan ServerIoTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaximumSearchWindow = TimeSpan.FromMinutes(1);

    private readonly TcpClient _client;
    private readonly NetworkStream _wire;
    private readonly string _localUser;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _peerHandshakeTimeout;
    private readonly SoulseekIncomingConnections _incoming;
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly Dictionary<uint, PendingSearch> _pending = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<SoulseekPeerInvitation> _callbacks = Channel.CreateBounded<SoulseekPeerInvitation>(16);
    private readonly Task[] _callbackReaders;
    private readonly Task _readingServer;
    private Task? _disposal;
    private CancellationTokenSource? _peerWindow;
    private uint _lastToken;
    private bool _closed;
    private string _closeCode = "BACKEND_DISCONNECTED";

    private SoulseekSearchSession(TcpClient client, string localUser, TimeProvider clock, TimeSpan peerHandshakeTimeout)
    {
        _client = client;
        _wire = client.GetStream();
        _localUser = localUser;
        _clock = clock;
        _peerHandshakeTimeout = peerHandshakeTimeout;
        _incoming = new SoulseekIncomingConnections(handshakeTimeout: peerHandshakeTimeout, receivePeerSearch: ReceivePeerSearchAsync);
        _callbackReaders = Enumerable.Range(0, 4).Select(_ => ReadCallbacksAsync()).ToArray();
        _readingServer = ReadServerAsync();
    }

    public static async Task<SoulseekSearchSession> ConnectLocalAsync(
        IPEndPoint server, string user, string password, uint majorVersion, uint minorVersion,
        CancellationToken cancellationToken, TimeProvider? timeProvider = null, TimeSpan? peerHandshakeTimeout = null)
    {
        if (!IPAddress.IsLoopback(server.Address))
            throw new ArgumentException("The native search session currently accepts loopback servers only.", nameof(server));
        var client = new TcpClient(server.AddressFamily);
        SoulseekSearchSession? session = null;
        try
        {
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            startup.CancelAfter(ServerIoTimeout);
            await client.ConnectAsync(server, startup.Token).ConfigureAwait(false);
            var wire = client.GetStream();
            await SoulseekServerProtocol.WriteLoginAsync(wire, user, password, majorVersion, minorVersion, startup.Token)
                .ConfigureAwait(false);
            if (!await SoulseekServerProtocol.ReadLoginResultAsync(wire, startup.Token).ConfigureAwait(false))
                throw new SpotifySeekSearchException("LOGIN_REJECTED", "The Soulseek server rejected the login.");

            session = new SoulseekSearchSession(client, user, timeProvider ?? TimeProvider.System, peerHandshakeTimeout ?? ServerIoTimeout);
            await SoulseekServerProtocol.WriteListenPortAsync(wire, session._incoming.Endpoint.Port, startup.Token)
                .ConfigureAwait(false);
            return session;
        }
        catch
        {
            if (session is null) client.Dispose();
            else await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<IReadOnlyList<SoulseekTrackSource>> SearchAsync(
        string query, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        if (Encoding.UTF8.GetByteCount(query) > MaximumQueryBytes)
            throw new ArgumentException("The search query is too long.", nameof(query));
        if (timeout <= TimeSpan.Zero || timeout > MaximumSearchWindow)
            throw new ArgumentOutOfRangeException(nameof(timeout));
        cancellationToken.ThrowIfCancellationRequested();

        uint token;
        var request = new PendingSearch(timeout, cancellationToken);
        lock (_gate)
        {
            if (_closed) throw ClosedError();
            if (_pending.Count >= MaximumSearches)
                throw new InvalidOperationException("The native search session has exhausted its search capacity.");
            token = NextTokenLocked();
            _peerWindow ??= new CancellationTokenSource();
            _pending.Add(token, request);
        }

        try
        {
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
            await WriteServerAsync(ct => SoulseekServerProtocol.WriteSearchAsync(_wire, token, query, ct), waiting.Token, () =>
            {
                lock (_gate) request.Started = _clock.GetTimestamp();
            }).ConfigureAwait(false);

            var remaining = timeout - _clock.GetElapsedTime(request.Started!.Value);
            if (remaining > TimeSpan.Zero)
                await Task.Delay(remaining, _clock, waiting.Token).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (_closed) throw ClosedError();
                return request.Results.Values.ToArray();
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && _stop.IsCancellationRequested)
        {
            throw ClosedError();
        }
        catch (SpotifySeekSearchException) when (cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
        finally
        {
            CancellationTokenSource? ended = null;
            lock (_gate)
            {
                _pending.Remove(token);
                if (_pending.Count == 0)
                {
                    ended = _peerWindow;
                    _peerWindow = null;
                    SignalDrainedLocked();
                }
            }
            ended?.Cancel();
            ended?.Dispose();
        }
    }

    private async Task WriteServerAsync(Func<CancellationToken, Task> write, CancellationToken waiting, Action? onStarted = null)
    {
        await _writer.WaitAsync(waiting).ConfigureAwait(false);
        try
        {
            waiting.ThrowIfCancellationRequested();
            onStarted?.Invoke();
            // Once a frame starts, finish it or close the session. Caller cancellation cannot truncate it.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            deadline.CancelAfter(ServerIoTimeout);
            try { await write(deadline.Token).ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
            {
                Close();
                throw ClosedError();
            }
        }
        finally { _writer.Release(); }
    }

    private async Task ReadServerAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var frame = await SoulseekWireReader.ReadFrameAsync(_wire, sizeof(uint), SoulseekServerProtocol.MaximumServerFrame,
                    _stop.Token).ConfigureAwait(false);
                var code = BinaryPrimitives.ReadUInt32LittleEndian(frame);
                if (code == Relogged)
                {
                    Close("RELOGGED");
                    return;
                }
                if (code == SoulseekServerProtocol.ConnectToPeer) ReceiveInvitation(frame);
                else if (code is SoulseekServerProtocol.GetPeerAddress or SoulseekServerProtocol.CantConnectToPeer)
                    ReceiveTransferSignal(code, frame);
            }
        }
        catch (Exception error) when (error is IOException or SocketException or InvalidDataException or
            OperationCanceledException or ObjectDisposedException)
        {
            Close();
        }
        finally
        {
            await _incoming.DisposeAsync().ConfigureAwait(false);
            await Task.WhenAll(_callbackReaders).ConfigureAwait(false);
        }
    }

    private void ReceiveInvitation(byte[] frame)
    {
        try
        {
            if (SoulseekServerProtocol.ReadPeerInvitation(frame) is not { } invitation ||
                !IPAddress.IsLoopback(invitation.Endpoint.Address))
                return;
            if (invitation.Type == "P" && HasPendingSearches())
                _callbacks.Writer.TryWrite(invitation);
            else if (invitation.Type == "F")
                ReceiveFileInvitation(invitation);
        }
        catch (Exception error) when (error is InvalidDataException or EndOfStreamException)
        {
            // A malformed peer invitation cannot poison the server stream or request an outbound connection.
        }
    }

    private async Task ReadCallbacksAsync()
    {
        try
        {
            await foreach (var invitation in _callbacks.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
            {
                if (!HasPendingSearches()) continue;
                using var client = new TcpClient(invitation.Endpoint.AddressFamily);
                try
                {
                    using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
                    {
                        handshake.CancelAfter(_peerHandshakeTimeout);
                        try { await client.ConnectAsync(invitation.Endpoint, handshake.Token).ConfigureAwait(false); }
                        catch (SocketException)
                        {
                            await WriteServerAsync(ct => SoulseekServerProtocol.WritePeerRefusalAsync(_wire, invitation, ct),
                                _stop.Token).ConfigureAwait(false);
                            continue;
                        }
                        await SoulseekFileTransferProtocol.WriteCallbackAsync(client.GetStream(), invitation.CallbackToken,
                            handshake.Token).ConfigureAwait(false);
                    }
                    await ReceivePeerSearchAsync(client.GetStream(), invitation.Peer, _stop.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or SocketException or InvalidDataException or
                    OperationCanceledException or SpotifySeekSearchException)
                {
                    // Each advertised callback owns its own socket and deadline.
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private async Task ReceivePeerSearchAsync(Stream wire, string peer, CancellationToken cancellationToken)
    {
        using var lifetime = OpenPeerWindow(cancellationToken);
        if (lifetime is null) return;
        while (HasPendingSearches())
        {
            lifetime.CancelAfter(MaximumSearchWindow);
            var reply = await SoulseekPeerSearchProtocol.ReadAsync(wire, peer, ExpectsSearchToken, lifetime.Token)
                .ConfigureAwait(false);
            if (reply is null) continue;
            lock (_gate)
            {
                if (_closed || !_pending.TryGetValue(reply.Token, out var request) || !request.IsAccepting(_clock)) continue;
                foreach (var file in reply.PublicFiles)
                {
                    if (request.Results.Count >= MaximumResults) break;
                    if (file.Size is 0 or > MaximumSafeFileSize) continue;
                    var source = new SoulseekTrackSource(reply.Peer, file.RemotePath, file.Size, file.DurationSeconds,
                        reply.SlotsAvailable, reply.UploadSpeed, file.Bitrate?.ToString(CultureInfo.InvariantCulture));
                    request.Results[SpotifyTrackMatcher.SourceKey(source)] = source;
                }
            }
        }
    }

    private CancellationTokenSource? OpenPeerWindow(CancellationToken cancellationToken)
    {
        lock (_gate)
            return _closed || _peerWindow is null
                ? null
                : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _peerWindow.Token);
    }

    private bool HasPendingSearches()
    {
        lock (_gate) return !_closed && _pending.Values.Any(request => request.IsAccepting(_clock));
    }

    private bool ExpectsSearchToken(uint token)
    {
        lock (_gate) return !_closed && _pending.TryGetValue(token, out var request) && request.IsAccepting(_clock);
    }

    private void Close(string code = "BACKEND_DISCONNECTED")
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            _closeCode = code;
            SignalDrainedLocked();
        }
        _callbacks.Writer.TryComplete();
        _stop.Cancel();
        _client.Dispose();
    }

    private SpotifySeekSearchException ClosedError() => new(_closeCode,
        _closeCode == "RELOGGED" ? "The server closed this session after another login." : "The Soulseek search session is closed.");

    private uint NextTokenLocked() => _lastToken < uint.MaxValue
        ? ++_lastToken
        : throw new InvalidOperationException("The session has exhausted its connection and search tokens.");

    private void SignalDrainedLocked()
    {
        if (_closed && _pending.Count == 0 && _activeTransfers == 0) _drained.TrySetResult();
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate) return new ValueTask(_disposal ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        Close();
        await _readingServer.ConfigureAwait(false);
        await _drained.Task.ConfigureAwait(false);
        _writer.Dispose();
        _stop.Dispose();
    }

    private sealed class PendingSearch(TimeSpan timeout, CancellationToken cancellationToken)
    {
        public long? Started { get; set; }
        public Dictionary<string, SoulseekTrackSource> Results { get; } = new(StringComparer.Ordinal);
        public bool IsAccepting(TimeProvider clock) => Started is { } start && !cancellationToken.IsCancellationRequested &&
            clock.GetElapsedTime(start) < timeout;
    }
}
