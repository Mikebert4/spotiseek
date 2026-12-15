using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace SpotifySeek.Native.Core;

// A native transport candidate behind the existing paced search broker. Loopback is mandatory
// until server, reachability and traffic policy checks can be made against the live network.
internal sealed partial class SoulseekSearchSession : ISoulseekSearchClient, ISoulseekSearchSessionStatus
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
    private readonly SpotifySeekSearchPacer _pacer;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _peerHandshakeTimeout;
    private readonly SoulseekIncomingConnections _incoming;
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationTokenSource _workStop = new();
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
    private long? _restrictionUntil;
    private bool _handlingRestriction;
    private bool _terminalPublished;
    private Exception? _restrictionPolicyFailure;

    private SoulseekSearchSession(TcpClient client, string localUser, SpotifySeekSearchPacer pacer,
        TimeProvider clock, TimeSpan peerHandshakeTimeout)
    {
        _client = client;
        _wire = client.GetStream();
        _localUser = localUser;
        _pacer = pacer;
        _clock = clock;
        _peerHandshakeTimeout = peerHandshakeTimeout;
        _incoming = new SoulseekIncomingConnections(handshakeTimeout: peerHandshakeTimeout, receivePeerSearch: ReceivePeerSearchAsync,
            loopbackAddress: ((IPEndPoint)client.Client.LocalEndPoint!).Address);
        _callbackReaders = Enumerable.Range(0, 4).Select(_ => ReadCallbacksAsync()).ToArray();
        _readingServer = ReadServerAsync();
    }

    public static async Task<SoulseekSearchSession> ConnectLocalAsync(
        IPEndPoint server, string user, string password, uint majorVersion, uint minorVersion,
        SpotifySeekSearchPacer pacer, CancellationToken cancellationToken, TimeProvider? timeProvider = null,
        TimeSpan? peerHandshakeTimeout = null)
    {
        if (!IPAddress.IsLoopback(server.Address))
            throw new ArgumentException("The native search session currently accepts loopback servers only.", nameof(server));
        cancellationToken.ThrowIfCancellationRequested();
        var saved = ReadPolicy(pacer);
        if (saved.PausedUntil is { } pausedUntil)
            throw saved.PauseReason == SoulseekServerRestriction.Reason
                ? RestrictionError(pausedUntil)
                : new SpotifySeekSearchException("SEARCH_PAUSED", "The saved network cooldown is still active.",
                    retryAtUnixMilliseconds: pausedUntil);
        var clock = timeProvider ?? TimeProvider.System;
        var client = new TcpClient(server.AddressFamily);
        SoulseekSearchSession? session = null;
        try
        {
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            startup.CancelAfter(ServerIoTimeout);
            client.Client.Bind(new IPEndPoint(server.Address, 0));
            await client.ConnectAsync(server, startup.Token).ConfigureAwait(false);
            var wire = client.GetStream();
            await SoulseekServerProtocol.WriteLoginAsync(wire, user, password, majorVersion, minorVersion, startup.Token)
                .ConfigureAwait(false);
            var login = await SoulseekServerProtocol.ReadLoginResultAsync(wire, startup.Token).ConfigureAwait(false);
            if (login.Restricted)
            {
                var until = clock.GetUtcNow().ToUnixTimeMilliseconds() + SoulseekServerRestriction.LoginBanMilliseconds;
                try { pacer.PauseUntil(until, SoulseekServerRestriction.Reason); }
                catch (Exception error) when (IsPolicyFailure(error)) { throw PolicyError(error); }
                throw RestrictionError(ReadPolicy(pacer).PausedUntil ?? until);
            }
            if (!login.Accepted)
                throw new SpotifySeekSearchException("LOGIN_REJECTED", "The Soulseek server rejected the login.");

            session = new SoulseekSearchSession(client, user, pacer, clock, peerHandshakeTimeout ?? ServerIoTimeout);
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

    public event Action<SpotifySeekSearchException>? SessionClosed;

    public SpotifySeekSearchException? TerminalFailure
    {
        get { lock (_gate) return _closed || _restrictionUntil is not null ? ClosedError() : null; }
    }

    SpotifySeekSearchException? ISoulseekSearchSessionStatus.PublishedFailure
    {
        get { lock (_gate) return _terminalPublished ? ClosedError() : null; }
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
            if (_closed || _restrictionUntil is not null) throw ClosedError();
            if (_pending.Count >= MaximumSearches)
                throw new InvalidOperationException("The native search session has exhausted its search capacity.");
            token = NextTokenLocked();
            _peerWindow ??= new CancellationTokenSource();
            _pending.Add(token, request);
        }

        try
        {
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _workStop.Token);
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
                if (_closed || _restrictionUntil is not null) throw ClosedError();
                return request.Results.Values.ToArray();
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && _workStop.IsCancellationRequested)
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

    private async Task WriteServerAsync(Func<CancellationToken, Task> write, CancellationToken waiting, Action? onStarted = null,
        bool acknowledgement = false)
    {
        await _writer.WaitAsync(waiting).ConfigureAwait(false);
        try
        {
            waiting.ThrowIfCancellationRequested();
            lock (_gate)
                if (_closed || _restrictionUntil is not null && !acknowledgement) throw ClosedError();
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
                if (code == SoulseekServerProtocol.PrivateMessage && await HandleServerNoticeAsync(frame).ConfigureAwait(false))
                    return;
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
            OperationCanceledException or ObjectDisposedException or SpotifySeekSearchException)
        {
            Close();
        }
        finally
        {
            await _incoming.DisposeAsync().ConfigureAwait(false);
            await Task.WhenAll(_callbackReaders).ConfigureAwait(false);
        }
    }

    private async Task<bool> HandleServerNoticeAsync(byte[] frame)
    {
        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        if (SoulseekServerRestriction.ReadNotice(frame, now) is not { } notice) return false;
        if (notice.UntilUnixMilliseconds <= now)
        {
            await AcknowledgeNoticeAsync(notice.MessageId).ConfigureAwait(false);
            return false;
        }
        lock (_gate)
        {
            if (_closed) return true;
            _restrictionUntil = notice.UntilUnixMilliseconds;
            _closeCode = "SEARCH_RESTRICTED";
            _handlingRestriction = true;
        }

        Exception? policyFailure = null;
        try
        {
            _workStop.Cancel();
            try
            {
                _pacer.PauseUntil(notice.UntilUnixMilliseconds, SoulseekServerRestriction.Reason);
                var pausedUntil = _pacer.Snapshot().PausedUntil ?? notice.UntilUnixMilliseconds;
                lock (_gate) _restrictionUntil = pausedUntil;
            }
            catch (Exception error) when (IsPolicyFailure(error))
            {
                policyFailure = error;
                return true;
            }
            await AcknowledgeNoticeAsync(notice.MessageId).ConfigureAwait(false);
            return true;
        }
        finally { Close(policyError: policyFailure, completesRestriction: true); }
    }

    private Task AcknowledgeNoticeAsync(uint messageId) =>
        WriteServerAsync(ct => SoulseekServerProtocol.WriteMessageAcknowledgementAsync(_wire, messageId, ct),
            _stop.Token, acknowledgement: true);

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
                    using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(_workStop.Token))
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
                    await ReceivePeerSearchAsync(client.GetStream(), invitation.Peer, _workStop.Token).ConfigureAwait(false);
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
                if (_closed || _restrictionUntil is not null ||
                    !_pending.TryGetValue(reply.Token, out var request) || !request.IsAccepting(_clock)) continue;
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
            return _closed || _restrictionUntil is not null || _peerWindow is null
                ? null
                : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _peerWindow.Token);
    }

    private bool HasPendingSearches()
    {
        lock (_gate) return !_closed && _restrictionUntil is null && _pending.Values.Any(request => request.IsAccepting(_clock));
    }

    private bool ExpectsSearchToken(uint token)
    {
        lock (_gate) return !_closed && _restrictionUntil is null && _pending.TryGetValue(token, out var request) && request.IsAccepting(_clock);
    }

    private bool Close(string code = "BACKEND_DISCONNECTED", Exception? policyError = null, bool completesRestriction = false)
    {
        SpotifySeekSearchException? failure = null;
        bool stop;
        bool awaitingPolicy;
        lock (_gate)
        {
            if (completesRestriction) _handlingRestriction = false;
            awaitingPolicy = _handlingRestriction;
            stop = !_closed;
            if (stop)
            {
                _closed = true;
                if (_restrictionUntil is null) _closeCode = code;
                SignalDrainedLocked();
            }
            if (policyError is not null)
            {
                _restrictionPolicyFailure = policyError;
                _closeCode = "SEARCH_POLICY_UNAVAILABLE";
            }
            if (!awaitingPolicy && !_terminalPublished)
            {
                _terminalPublished = true;
                failure = ClosedError();
            }
        }
        if (stop)
        {
            _callbacks.Writer.TryComplete();
            _workStop.Cancel();
            _stop.Cancel();
            _client.Dispose();
        }
        if (failure is not null)
            try { SessionClosed?.Invoke(failure); } catch (Exception) { }
        return awaitingPolicy;
    }

    private SpotifySeekSearchException ClosedError()
    {
        lock (_gate)
            return _closeCode switch
            {
                "SEARCH_RESTRICTED" => RestrictionError(_restrictionUntil!.Value),
                "SEARCH_POLICY_UNAVAILABLE" => PolicyError(_restrictionPolicyFailure),
                "RELOGGED" => new(_closeCode, "The server closed this session after another login."),
                _ => new(_closeCode, "The Soulseek session is closed.")
            };
    }

    private static SpotifySeekSearchException RestrictionError(long until) =>
        new("SEARCH_RESTRICTED", SoulseekServerRestriction.Reason, retryAtUnixMilliseconds: until);

    private static SpotifySeekSearchException PolicyError(Exception? inner = null) =>
        new("SEARCH_POLICY_UNAVAILABLE", "The Soulseek search policy could not be read or saved. The session is stopped.", inner);

    private static bool IsPolicyFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidDataException or TimeoutException;

    private static SpotifySeekSearchPolicySnapshot ReadPolicy(SpotifySeekSearchPacer pacer)
    {
        try { return pacer.Snapshot(); }
        catch (Exception error) when (IsPolicyFailure(error)) { throw PolicyError(error); }
    }

    private uint NextTokenLocked() => _lastToken < uint.MaxValue
        ? ++_lastToken
        : throw new InvalidOperationException("The session has exhausted its connection and search tokens.");

    private void SignalDrainedLocked()
    {
        if (_closed && _pending.Count == 0 && _activeTransfers == 0) _drained.TrySetResult();
    }

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource completion;
        lock (_gate)
        {
            if (_disposal is not null) return new ValueTask(_disposal);
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _disposal = completion.Task;
        }
        _ = DisposeCoreAsync(completion);
        return new ValueTask(completion.Task);
    }

    private async Task DisposeCoreAsync(TaskCompletionSource completion)
    {
        try
        {
            var awaitingPolicy = Close();
            await _readingServer.ConfigureAwait(false);
            await _drained.Task.ConfigureAwait(false);
            _writer.Dispose();
            _workStop.Dispose();
            _stop.Dispose();
            if (awaitingPolicy && _restrictionPolicyFailure is { } error)
                throw PolicyError(error);
            completion.TrySetResult();
        }
        catch (Exception error) { completion.TrySetException(error); }
    }

    private sealed class PendingSearch(TimeSpan timeout, CancellationToken cancellationToken)
    {
        public long? Started { get; set; }
        public Dictionary<string, SoulseekTrackSource> Results { get; } = new(StringComparer.Ordinal);
        public bool IsAccepting(TimeProvider clock) => Started is { } start && !cancellationToken.IsCancellationRequested &&
            clock.GetElapsedTime(start) < timeout;
    }
}
