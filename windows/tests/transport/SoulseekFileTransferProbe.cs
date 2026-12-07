using System.Net;
using System.Net.Sockets;
using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests.Transport;

// Test-only peer transfer. The scripted uploader supplies a separate file connection.
internal static class SoulseekFileTransferProbe
{
    private const byte PeerInit = 1;
    private const uint TransferRequest = 40;
    private const uint TransferResponse = 41;
    private const uint QueueUpload = 43;
    private const ulong MaximumFixtureBytes = 16 * 1024 * 1024;

    public static async Task<SpotifyDownloadFileStatus> DownloadAsync(
        IPEndPoint peerEndpoint, TcpListener? fileListener, string localUser,
        string expectedPeer, SoulseekPeerFile source, string destination, Action<long>? progress,
        CancellationToken cancellationToken, SoulseekTestRendezvous? rendezvous = null,
        SoulseekIncomingConnections? sharedListener = null, SoulseekTransferBudget? budget = null,
        bool budgetAlreadyActive = false, SpotifyPartialFileJournal? journal = null)
    {
        if ((sharedListener is null) == (fileListener is null) || !IPAddress.IsLoopback(peerEndpoint.Address) ||
            (sharedListener?.Endpoint ?? fileListener!.LocalEndpoint) is not IPEndPoint fileEndpoint ||
            !IPAddress.IsLoopback(fileEndpoint.Address))
            throw new ArgumentException("The transfer probe is limited to loopback fixtures.");
        using var ownedFileListener = fileListener; // One dedicated listener per fixture transfer.
        if (source.Size is 0 or > MaximumFixtureBytes)
            throw new ArgumentOutOfRangeException(nameof(source), "The file exceeds the fixture size budget.");
        cancellationToken.ThrowIfCancellationRequested();
        var destinationPath = GetFixtureDestination(destination);
        if (SpotifySongFilePublisher.ExistingDestination(destinationPath))
            return SpotifyDownloadFileStatus.Exists;

        var transferBudget = budget ?? new SoulseekTransferBudget();
        return budgetAlreadyActive
            ? await TransferAsync(cancellationToken)
            : await transferBudget.RunAttemptAsync(TransferAsync, cancellationToken);

        async Task<SpotifyDownloadFileStatus> TransferAsync(CancellationToken attemptToken)
        {
            using var controlClient = await ConnectControlAsync(
                peerEndpoint, ownedFileListener, localUser, expectedPeer, rendezvous, sharedListener, attemptToken);
            using var control = controlClient.GetStream();
            await SoulseekTestWire.WriteAsync(control, writer =>
            {
                writer.Write(QueueUpload);
                SoulseekTestWire.WriteText(writer, source.RemotePath);
            }, attemptToken);

            var token = await ReadUploadRequestAsync(control, source, attemptToken);
            using var registration = sharedListener?.ExpectFile(peerEndpoint.Address, expectedPeer, token);
            await SoulseekTestWire.WriteAsync(control, writer =>
            {
                writer.Write(TransferResponse);
                writer.Write(token);
                writer.Write((byte)1);
            }, attemptToken);

            using var fileClient = await OpenFileSocketAsync(
                ownedFileListener, peerEndpoint.Address, expectedPeer, token, rendezvous, registration, attemptToken);
            using var bytes = fileClient.GetStream();
            await bytes.WriteAsync(new byte[sizeof(ulong)], attemptToken); // Start at offset zero.
            return await SoulseekFileReceiver.ReceiveAsync(bytes, (long)source.Size, destinationPath,
                transferBudget, progress, attemptToken, journal);
        }
    }

    private static async Task<TcpClient> ConnectControlAsync(
        IPEndPoint endpoint, TcpListener? listener, string localUser, string expectedPeer,
        SoulseekTestRendezvous? rendezvous, SoulseekIncomingConnections? sharedListener,
        CancellationToken cancellationToken)
    {
        using var callback = rendezvous is null ? null :
            sharedListener?.ExpectCallback(endpoint.Address, rendezvous.ConnectionToken);
        if (rendezvous is { RegisterBeforeDirect: true })
            endpoint = await SoulseekIndirectPeerProbe.RegisterAndResolveAsync(
                rendezvous, endpoint.Address, expectedPeer, cancellationToken);
        var direct = new TcpClient(endpoint.AddressFamily);
        try
        {
            try { await direct.ConnectAsync(endpoint, cancellationToken); }
            catch (SocketException error) when (rendezvous is not null && error.SocketErrorCode == SocketError.ConnectionRefused)
            {
                direct.Dispose();
                return await SoulseekIndirectPeerProbe.ConnectAsync(
                    rendezvous, listener, endpoint.Address, expectedPeer, cancellationToken, callback);
            }

            await SoulseekTestWire.WriteAsync(direct.GetStream(), writer =>
            {
                writer.Write(PeerInit);
                SoulseekTestWire.WriteText(writer, localUser);
                SoulseekTestWire.WriteText(writer, "P");
                writer.Write(0U);
            }, cancellationToken);
            return direct;
        }
        catch
        {
            direct.Dispose();
            throw;
        }
    }

    private static async Task<uint> ReadUploadRequestAsync(
        Stream control, SoulseekPeerFile source, CancellationToken cancellationToken)
    {
        var body = await SoulseekTestWire.ReadAsync(control, sizeof(uint), cancellationToken);
        using var reader = new BinaryReader(new MemoryStream(body, writable: false));
        if (reader.ReadUInt32() != TransferRequest || reader.ReadUInt32() != 1)
            throw new InvalidDataException("Expected a peer upload request.");
        var token = reader.ReadUInt32();
        var remotePath = SoulseekTestWire.ReadText(reader);
        var size = reader.ReadUInt64();
        if (!string.Equals(remotePath, source.RemotePath, StringComparison.Ordinal) ||
            size != source.Size || reader.BaseStream.Position != body.Length)
            throw new InvalidDataException("The upload request does not match the selected file and size.");
        return token;
    }

    private static async Task<TcpClient> AcceptFileSocketAsync(
        TcpListener listener, IPAddress expectedAddress, string expectedPeer, uint expectedToken,
        CancellationToken cancellationToken, bool allowOtherCandidates = false)
    {
        while (true)
        {
            var client = await listener.AcceptTcpClientAsync(cancellationToken);
            var accepted = false;
            try
            {
                if (client.Client.RemoteEndPoint is not IPEndPoint remote ||
                    !SoulseekIndirectPeerProbe.SameAddress(remote.Address, expectedAddress))
                    throw new InvalidDataException("The file connection came from an unexpected address.");
                var wire = client.GetStream();
                var init = await SoulseekTestWire.ReadAsync(wire, sizeof(byte), cancellationToken);
                // An inbound callback on this listener belongs to the earlier control setup.
                if (SoulseekIndirectPeerProbe.IsCallback(init)) continue;
                ValidateFileInit(init, expectedPeer);
                await SoulseekTestWire.ExpectFileTransferTokenAsync(wire, expectedToken, cancellationToken);
                accepted = true;
                return client;
            }
            catch (Exception error) when (allowOtherCandidates && error is (IOException or InvalidDataException))
            {
                // Reject this socket while the independently signalled file attempt remains eligible.
            }
            finally
            {
                if (!accepted) client.Dispose();
            }
        }
    }

    private static async Task<TcpClient> OpenFileSocketAsync(
        TcpListener? listener, IPAddress expectedAddress, string expectedPeer, uint transferToken,
        SoulseekTestRendezvous? rendezvous, SoulseekIncomingConnections.Registration? registration,
        CancellationToken cancellationToken)
    {
        if (rendezvous is null)
            return await WaitForDirectSocketAsync(cancellationToken);

        using var attempts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var direct = WaitForDirectSocketAsync(attempts.Token);
        var reverse = SoulseekIndirectPeerProbe.RespondToFileRequestAsync(
            rendezvous, expectedAddress, expectedPeer, transferToken, attempts.Token);
        var first = await Task.WhenAny(direct, reverse);
        try
        {
            try { return await first; }
            catch (Exception error) when (first == reverse && error is (IOException or InvalidDataException))
            {
                // Loss of the signalling channel leaves the already offered direct upload eligible.
                first = direct;
                return await direct;
            }
        }
        finally
        {
            attempts.Cancel();
            var other = first == direct ? reverse : direct;
            try { (await other).Dispose(); }
            catch (Exception) { } // Preserve the selected operation's outcome.
        }

        Task<TcpClient> WaitForDirectSocketAsync(CancellationToken token) =>
            registration?.ClaimAsync(token) ?? AcceptFileSocketAsync(
                listener!, expectedAddress, expectedPeer, transferToken, token, allowOtherCandidates: rendezvous is not null);
    }

    private static void ValidateFileInit(byte[] init, string expectedPeer)
    {
        using var reader = new BinaryReader(new MemoryStream(init, writable: false));
        if (reader.ReadByte() != PeerInit ||
            !string.Equals(SoulseekTestWire.ReadText(reader), expectedPeer, StringComparison.Ordinal) ||
            SoulseekTestWire.ReadText(reader) != "F")
            throw new InvalidDataException("The file connection has the wrong peer or type.");
        _ = reader.ReadUInt32(); // PeerInit's field is distinct from the file-transfer token.
        if (reader.BaseStream.Position != init.Length)
            throw new InvalidDataException("The file connection contains an invalid initialisation frame.");
    }

    private static string GetFixtureDestination(string destination)
    {
        if (!Path.IsPathFullyQualified(destination))
            throw new ArgumentException("The fixture destination must be absolute.", nameof(destination));
        var fullPath = Path.GetFullPath(destination);
        var parent = Path.GetDirectoryName(fullPath);
        if (parent is null ||
            Path.GetFileName(fullPath).IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("The fixture destination must be a valid file.", nameof(destination));
        var relative = Path.GetRelativePath(Path.GetTempPath(), parent);
        if (!relative.StartsWith("spotifyseek-file-probe-", StringComparison.OrdinalIgnoreCase) ||
            relative.Contains(Path.DirectorySeparatorChar) ||
            File.GetAttributes(parent).HasFlag(FileAttributes.ReparsePoint))
            throw new ArgumentException("The probe writes only to an isolated test folder.", nameof(destination));
        return fullPath;
    }
}
