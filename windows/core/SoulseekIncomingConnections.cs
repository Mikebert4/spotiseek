using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace SpotifySeek.Native.Core;

// The native transport prototype binds only to loopback. Live peer traffic still uses the worker.
internal sealed class SoulseekIncomingConnections : IAsyncDisposable
{
    private const byte PierceFirewall = 0;
    private const byte PeerInit = 1;
    private const int MaximumHandshakeBytes = 32 * 1024;
    private const int MaximumRegisteredRoutes = 65536;

    private readonly object _gate = new();
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<Route, Registration> _pending = new();
    private readonly HashSet<Route> _seen = new();
    private readonly Task[] _readers;
    private readonly TimeSpan _handshakeTimeout;
    private readonly Func<Stream, string, CancellationToken, Task>? _receivePeerSearch;
    private Task? _shutdown;
    private bool _closing;

    public IPEndPoint Endpoint { get; }
    internal static bool SameAddress(IPAddress first, IPAddress second) => first.MapToIPv6().Equals(second.MapToIPv6());

    public SoulseekIncomingConnections(int handshakeSlots = 8, TimeSpan? handshakeTimeout = null,
        Func<Stream, string, CancellationToken, Task>? receivePeerSearch = null, IPAddress? loopbackAddress = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(handshakeSlots, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(handshakeSlots, 32);
        _handshakeTimeout = handshakeTimeout ?? TimeSpan.FromSeconds(5);
        if (_handshakeTimeout <= TimeSpan.Zero || _handshakeTimeout > TimeSpan.FromMinutes(1))
            throw new ArgumentOutOfRangeException(nameof(handshakeTimeout));
        _receivePeerSearch = receivePeerSearch;

        var address = loopbackAddress ?? IPAddress.Loopback;
        if (!IPAddress.IsLoopback(address))
            throw new ArgumentException("The native listener requires a loopback address.", nameof(loopbackAddress));
        _listener = new TcpListener(address, 0);
        _listener.Start(backlog: handshakeSlots * 2);
        Endpoint = (IPEndPoint)_listener.LocalEndpoint;
        _readers = new Task[handshakeSlots];
        for (var index = 0; index < _readers.Length; index++) _readers[index] = ReadConnectionsAsync();
    }

    public Registration ExpectFile(IPAddress address, string peer, uint transferToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(peer);
        return Expect(new Route(address.MapToIPv6(), peer, transferToken));
    }

    public Registration ExpectCallback(IPAddress address, uint callbackToken)
    {
        ArgumentOutOfRangeException.ThrowIfZero(callbackToken);
        return Expect(new Route(address.MapToIPv6(), null, callbackToken));
    }

    private Registration Expect(Route route)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            // The incoming wire has no generation field. A route cannot be recycled on this listener.
            if (_seen.Count >= MaximumRegisteredRoutes)
                throw new InvalidOperationException("The connection listener has exhausted its route budget.");
            if (!_seen.Add(route))
                throw new InvalidOperationException("The peer and token have already been registered on this listener.");
            var registration = new Registration(this, route);
            _pending.Add(route, registration);
            return registration;
        }
    }

    private async Task ReadConnectionsAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                var handedOff = false;
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    deadline.CancelAfter(_handshakeTimeout);
                    var route = await ReadRouteAsync(client, deadline.Token);
                    lock (_gate)
                    {
                        if (route is { } key && _pending.TryGetValue(key, out var registration))
                            handedOff = registration.TryOffer(client);
                    }
                }
                catch (Exception error) when (error is IOException or InvalidDataException or SocketException or OperationCanceledException)
                {
                    // An incomplete or malformed socket expires independently of the registered transfer.
                }
                finally
                {
                    if (!handedOff) client.Dispose();
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private async Task<Route?> ReadRouteAsync(TcpClient client, CancellationToken cancellationToken)
    {
        if (client.Client.RemoteEndPoint is not IPEndPoint remote) return null;
        var address = remote.Address.MapToIPv6();
        var wire = client.GetStream();
        var init = await SoulseekWireReader.ReadFrameAsync(wire, sizeof(byte), MaximumHandshakeBytes, cancellationToken);
        if (init[0] == PierceFirewall && init.Length == sizeof(byte) + sizeof(uint))
            return new Route(address, null, BinaryPrimitives.ReadUInt32LittleEndian(init.AsSpan(sizeof(byte))));
        if (init[0] != PeerInit) return null;

        using var reader = new BinaryReader(new MemoryStream(init, writable: false));
        _ = reader.ReadByte();
        var peer = SoulseekWireReader.ReadText(reader);
        var type = SoulseekWireReader.ReadText(reader);
        if (string.IsNullOrEmpty(peer) || init.Length - reader.BaseStream.Position != sizeof(uint))
            return null;
        if (type == "P" && _receivePeerSearch is not null)
        {
            // The peer reader owns its own lifetime once the handshake is complete.
            await _receivePeerSearch(wire, peer, _stop.Token).ConfigureAwait(false);
            return null;
        }
        if (type != "F") return null;
        var transferToken = await SoulseekWireReader.ReadUInt32Async(wire, cancellationToken);
        return new Route(address, peer, transferToken);
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate) return new ValueTask(_shutdown ??= StopAsync());
    }

    private async Task StopAsync()
    {
        _closing = true;
        foreach (var registration in _pending.Values.ToArray()) registration.Dispose();
        _seen.Clear();
        _stop.Cancel();
        try { await Task.WhenAll(_readers); }
        finally
        {
            _listener.Stop();
            _stop.Dispose();
        }
    }

    // A null peer marks a server callback. A direct file socket always identifies an uploader.
    internal readonly record struct Route(IPAddress Address, string? Peer, uint Token);

    internal sealed class Registration(SoulseekIncomingConnections owner, Route route) : IDisposable
    {
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TcpClient? _unclaimed;
        private int _waiting;
        private bool _closed;

        public async Task<TcpClient> ClaimAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _waiting, 1) != 0)
                throw new InvalidOperationException("Only one consumer can claim this connection.");
            await _ready.Task.WaitAsync(cancellationToken);
            lock (owner._gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_closed) throw new OperationCanceledException("The connection registration was closed.");
                var claimed = _unclaimed!;
                _unclaimed = null;
                return claimed;
            }
        }

        // Caller holds the listener gate. A lease stays registered through the transfer so duplicates cannot claim it.
        internal bool TryOffer(TcpClient client)
        {
            if (_ready.Task.IsCompleted) return false;
            _unclaimed = client;
            _ready.SetResult();
            return true;
        }

        public void Dispose()
        {
            lock (owner._gate)
            {
                if (_closed) return;
                _closed = true;
                owner._pending.Remove(route);
                _unclaimed?.Dispose();
                _unclaimed = null;
                _ready.TrySetCanceled();
            }
        }
    }
}
