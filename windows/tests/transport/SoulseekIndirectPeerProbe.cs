using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests.Transport;

// The scripted server connection is dedicated to a single pending request.
internal sealed record SoulseekTestRendezvous(TcpClient Server, uint ConnectionToken, bool RegisterBeforeDirect = false);

internal static class SoulseekIndirectPeerProbe
{
    private const uint ConnectToPeer = 18;
    private const uint CantConnectToPeer = 1001;
    private const uint GetPeerAddress = 3;
    private const byte PierceFirewall = 0;

    public static async Task<IPEndPoint> RegisterAndResolveAsync(
        SoulseekTestRendezvous rendezvous, IPAddress expectedAddress, string expectedPeer, CancellationToken cancellationToken)
    {
        var signalling = GetSignalling(rendezvous);
        await RegisterAsync(signalling, rendezvous.ConnectionToken, expectedPeer, cancellationToken);
        await SoulseekTestWire.WriteAsync(signalling, writer =>
        {
            writer.Write(GetPeerAddress);
            SoulseekTestWire.WriteText(writer, expectedPeer);
        }, cancellationToken);

        while (true)
        {
            var body = await SoulseekTestWire.ReadAsync(signalling, sizeof(uint), cancellationToken);
            ThrowIfRefused(body, rendezvous.ConnectionToken);
            if (BinaryPrimitives.ReadUInt32LittleEndian(body) != GetPeerAddress) continue;
            using var reader = new BinaryReader(new MemoryStream(body, writable: false));
            _ = reader.ReadUInt32();
            if (SoulseekTestWire.ReadText(reader) != expectedPeer) continue;
            var address = ReadIPv4(reader);
            var port = reader.ReadUInt32();
            if (!SameAddress(address, expectedAddress) || port is 0 or > ushort.MaxValue)
                throw new InvalidDataException("The server returned an unexpected fixture endpoint.");
            return new IPEndPoint(address, (int)port);
        }
    }

    public static async Task<TcpClient> RespondToFileRequestAsync(
        SoulseekTestRendezvous rendezvous, IPAddress expectedAddress, string expectedPeer, uint transferToken,
        CancellationToken cancellationToken)
    {
        var signalling = GetSignalling(rendezvous);
        while (true)
        {
            var body = await SoulseekTestWire.ReadAsync(signalling, sizeof(uint), cancellationToken);
            if (BinaryPrimitives.ReadUInt32LittleEndian(body) != ConnectToPeer) continue;
            using var reader = new BinaryReader(new MemoryStream(body, writable: false));
            _ = reader.ReadUInt32();
            if (SoulseekTestWire.ReadText(reader) != expectedPeer || SoulseekTestWire.ReadText(reader) != "F") continue;
            if (body.Length - reader.BaseStream.Position != 5 * sizeof(uint) + sizeof(byte)) continue;
            var address = ReadIPv4(reader);
            var port = reader.ReadUInt32();
            var callbackToken = reader.ReadUInt32();
            var privileged = reader.ReadByte();
            var obfuscation = reader.ReadUInt32();
            _ = reader.ReadUInt32(); // The obfuscated port is unused in this plain-connection probe.
            if (!SameAddress(address, expectedAddress) || port is 0 or > ushort.MaxValue || callbackToken == 0 ||
                privileged > 1 || obfuscation != 0)
                continue;

            var client = new TcpClient(AddressFamily.InterNetwork);
            var accepted = false;
            try
            {
                try { await client.ConnectAsync(new IPEndPoint(address, (int)port), cancellationToken); }
                catch (SocketException)
                {
                    await SoulseekTestWire.WriteAsync(signalling, writer =>
                    {
                        writer.Write(CantConnectToPeer);
                        writer.Write(callbackToken);
                        SoulseekTestWire.WriteText(writer, expectedPeer);
                    }, cancellationToken);
                    continue;
                }
                var wire = client.GetStream();
                await SoulseekTestWire.WriteAsync(wire, writer =>
                {
                    writer.Write(PierceFirewall);
                    writer.Write(callbackToken);
                }, cancellationToken);
                await SoulseekTestWire.ExpectFileTransferTokenAsync(wire, transferToken, cancellationToken);
                accepted = true;
                return client;
            }
            catch (Exception error) when (error is IOException or InvalidDataException)
            {
                // A failed callback does not invalidate the concurrent direct file attempt.
            }
            finally
            {
                if (!accepted) client.Dispose();
            }
        }
    }

    public static async Task<TcpClient> ConnectAsync(
        SoulseekTestRendezvous rendezvous, TcpListener? listener, IPAddress expectedAddress, string expectedPeer,
        CancellationToken cancellationToken, SoulseekIncomingConnections.Registration? callback = null)
    {
        var signalling = GetSignalling(rendezvous);
        if (!rendezvous.RegisterBeforeDirect)
            await RegisterAsync(signalling, rendezvous.ConnectionToken, expectedPeer, cancellationToken);

        using var race = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var incoming = callback?.ClaimAsync(race.Token) ??
            AcceptCallbackAsync(listener!, expectedAddress, rendezvous.ConnectionToken, race.Token);
        var refusal = WaitForRefusalAsync(signalling, rendezvous.ConnectionToken, race.Token);
        TcpClient? control = null;
        try
        {
            if (await Task.WhenAny(incoming, refusal) == refusal)
                await refusal;

            control = await incoming;
            return control;
        }
        finally
        {
            race.Cancel();
            if (control is null)
            {
                try { (await incoming).Dispose(); }
                catch (Exception) { } // Preserve the selected operation's exception.
            }
            try { await refusal; }
            catch (Exception) { } // Observe the losing operation before returning.
        }
    }

    internal static bool SameAddress(IPAddress first, IPAddress second) =>
        first.MapToIPv6().Equals(second.MapToIPv6());

    internal static bool IsCallback(byte[] body) =>
        body.Length == sizeof(byte) + sizeof(uint) && body[0] == PierceFirewall;

    private static IPAddress ReadIPv4(BinaryReader reader)
    {
        Span<byte> address = stackalloc byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32BigEndian(address, reader.ReadUInt32());
        return new IPAddress(address);
    }

    private static NetworkStream GetSignalling(SoulseekTestRendezvous rendezvous)
    {
        if (rendezvous.ConnectionToken == 0 ||
            rendezvous.Server.Client.RemoteEndPoint is not IPEndPoint server || !IPAddress.IsLoopback(server.Address) ||
            rendezvous.Server.Client.LocalEndPoint is not IPEndPoint local || !IPAddress.IsLoopback(local.Address))
            throw new ArgumentException("Indirect transfer fixtures require a loopback server and a nonzero token.");
        return rendezvous.Server.GetStream();
    }

    private static Task RegisterAsync(Stream signalling, uint token, string peer, CancellationToken cancellationToken) =>
        SoulseekTestWire.WriteAsync(signalling, writer =>
        {
            writer.Write(ConnectToPeer);
            writer.Write(token);
            SoulseekTestWire.WriteText(writer, peer);
            SoulseekTestWire.WriteText(writer, "P");
        }, cancellationToken);

    private static async Task<TcpClient> AcceptCallbackAsync(
        TcpListener listener, IPAddress expectedAddress, uint token, CancellationToken cancellationToken)
    {
        while (true)
        {
            var client = await listener.AcceptTcpClientAsync(cancellationToken);
            var accepted = false;
            try
            {
                if (client.Client.RemoteEndPoint is not IPEndPoint remote || !SameAddress(remote.Address, expectedAddress))
                    continue;

                var body = await SoulseekTestWire.ReadAsync(client.GetStream(), sizeof(byte), cancellationToken);
                accepted = IsCallback(body) &&
                    BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(sizeof(byte))) == token;
                if (accepted) return client;
            }
            catch (Exception error) when (error is IOException or InvalidDataException)
            {
                // A closed or malformed candidate does not end the request for our peer.
            }
            finally
            {
                if (!accepted) client.Dispose();
            }
        }
    }

    private static async Task WaitForRefusalAsync(Stream signalling, uint token, CancellationToken cancellationToken)
    {
        while (true)
        {
            var body = await SoulseekTestWire.ReadAsync(signalling, sizeof(uint), cancellationToken);
            ThrowIfRefused(body, token);
        }
    }

    private static void ThrowIfRefused(byte[] body, uint token)
    {
        if (BinaryPrimitives.ReadUInt32LittleEndian(body) != CantConnectToPeer) return;
        if (body.Length != 2 * sizeof(uint))
            throw new InvalidDataException("The server sent a malformed peer refusal.");
        if (BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(sizeof(uint))) == token)
            throw new IOException("The server reported that the peer could not connect.");
    }
}
