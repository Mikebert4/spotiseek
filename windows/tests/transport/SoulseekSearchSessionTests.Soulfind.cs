using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests.Transport;

public sealed partial class SoulseekSearchSessionTests
{
    [TestMethod]
    [TestCategory("Soulfind")]
    [DoNotParallelize]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DownloadsThroughAnIndependentSoulfindServer(bool indirectResult)
    {
        if (!TestContext.Properties.TryGetValue("SoulfindPort", out var value))
        {
            Assert.Inconclusive("Run the private Soulfind integration runner to exercise an independent server.");
            return;
        }
        Assert.IsTrue(int.TryParse(value as string, out var port) && port is > 0 and <= ushort.MaxValue);
        // Soulfind substitutes a LAN address for exactly 127.0.0.1. Keep both peers on a separate loopback address.
        var address = IPAddress.Parse("127.0.0.2");
        var server = new IPEndPoint(address, port);
        const string downloader = "fixture-downloader";
        const string uploader = "fixture-uploader";
        const string password = "fixture-password";
        const string path = @"Fixture share\Fixture Artist - Integration song.mp3";
        const uint transferToken = 861U;

        using var library = new LibraryFixture();
        await using var peer = new SearchFixture(timeout: TimeSpan.FromSeconds(30), address: address);
        using var uploaderClient = new TcpClient(new IPEndPoint(address, 0));
        await uploaderClient.ConnectAsync(server, peer.Deadline);
        var uploaderServer = uploaderClient.GetStream();
        await SoulseekServerProtocol.WriteLoginAsync(uploaderServer, uploader, password, 177U, 1U, peer.Deadline);
        Assert.IsTrue((await SoulseekServerProtocol.ReadLoginResultAsync(uploaderServer, peer.Deadline)).Accepted);
        await SoulseekServerProtocol.WriteListenPortAsync(uploaderServer, peer.Port, peer.Deadline);
        await SoulseekServerProtocol.WritePeerAddressQueryAsync(uploaderServer, uploader, peer.Deadline);
        var ownAddress = SoulseekServerProtocol.ReadPeerAddress(await ReadServerMessageAsync(3));
        Assert.AreEqual(uploader, ownAddress.Peer);
        Assert.AreEqual(new IPEndPoint(address, peer.Port), ownAddress.Endpoint);

        await using var engine = await SpotifyNativeEngine.OpenLoopbackAsync(library.Paths, server,
            new("synthetic-client", downloader, password), 177U, 1U, library.Music, library.Music, peer.Deadline);
        var client = new SpotifyNativeDownloadClient(engine);
        var playlist = new SpotifyPlaylist("private-fixture", "Private fixture", "", false, 1);
        var tracks = new[] { new SpotifyPlaylistTrack("spotify:track:fixture", "Fixture Artist", "Integration song", "", 210_000) };
        var preview = await client.PreviewAsync(playlist, tracks, ".mp3", cancellationToken: peer.Deadline);
        var settings = await client.GetSettingsAsync(peer.Deadline);
        var job = await client.StartDownloadAsync(playlist, tracks, ".mp3", settings.ParallelDownloads,
            cancellationToken: peer.Deadline, previewSettingsRevision: preview.SettingsRevision);

        using var query = new BinaryReader(new MemoryStream(await ReadServerMessageAsync(26), writable: false));
        Assert.AreEqual(26U, query.ReadUInt32());
        Assert.AreEqual(downloader, SoulseekWireReader.ReadText(query));
        var searchToken = query.ReadUInt32();
        Assert.AreNotEqual(0U, searchToken);
        Assert.AreEqual("Fixture Artist Integration song", SoulseekWireReader.ReadText(query));
        Assert.AreEqual(query.BaseStream.Length, query.BaseStream.Position);

        await SoulseekServerProtocol.WritePeerAddressQueryAsync(uploaderServer, downloader, peer.Deadline);
        var downloadAddress = SoulseekServerProtocol.ReadPeerAddress(await ReadServerMessageAsync(3));
        Assert.AreEqual(downloader, downloadAddress.Peer);
        Assert.IsNotNull(downloadAddress.Endpoint);
        Assert.AreEqual(address, downloadAddress.Endpoint.Address);
        using (var result = indirectResult
            ? await ReceiveSearchCallbackAsync()
            : await peer.OpenPeerAsync(endpoint: downloadAddress.Endpoint, username: uploader))
        {
            await peer.SendResultAsync(result, searchToken, path, claimedPeer: uploader);
            await peer.FinishPeerAsync(result);
        }

        using var control = await peer.AcceptPeerConnectionAsync();
        await peer.ExpectPeerInitAsync(control.Wire, downloader, "P");
        await peer.ExpectQueueUploadAsync(control.Wire, path);
        await peer.SendOfferAsync(control.Wire, path, transferToken, 8);
        await peer.ExpectAllowedAsync(control.Wire, transferToken);

        using var file = await peer.OpenPeerAsync("F", downloadAddress.Endpoint, uploader);
        var raw = new byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(raw, transferToken);
        await file.Wire.WriteAsync(raw, peer.Deadline);
        var offset = new byte[sizeof(ulong)];
        await file.Wire.ReadExactlyAsync(offset, peer.Deadline);
        CollectionAssert.AreEqual(new byte[sizeof(ulong)], offset);
        byte[] bytes = [2, 3, 5, 7, 11, 13, 17, 19];
        await file.Wire.WriteAsync(bytes, peer.Deadline);
        await peer.ExpectClosedAsync(file.Wire);
        await peer.ExpectClosedAsync(control.Wire);

        job = await new SpotifyWorkerJobMonitor(TimeSpan.FromMilliseconds(15)).WaitForCompletionAsync(job,
            client.GetJobAsync, _ => { }, _ => { }, peer.Deadline);
        Assert.AreEqual("completed", job.State);
        Assert.AreEqual("complete", job.Tracks.Single().State);
        Assert.AreEqual(100, job.Tracks.Single().Percent);
        CollectionAssert.AreEqual(bytes, await File.ReadAllBytesAsync(
            Path.Combine(preview.Directory, "Fixture Artist - Integration song.mp3"), peer.Deadline));

        await engine.DisposeAsync();
        for (var attempt = 0; ; attempt++)
        {
            await SoulseekServerProtocol.WritePeerAddressQueryAsync(uploaderServer, downloader, peer.Deadline);
            var disconnected = SoulseekServerProtocol.ReadPeerAddress(await ReadServerMessageAsync(3));
            Assert.AreEqual(downloader, disconnected.Peer);
            if (disconnected.Endpoint is null) break;
            Assert.IsLessThan(20, attempt, "Soulfind still reports the closed native session as online.");
            await Task.Delay(50, peer.Deadline);
        }
        using var lease = library.Paths.AcquireWorkerLease();
        using var probe = new TcpClient(AddressFamily.InterNetwork);
        await Assert.ThrowsExactlyAsync<SocketException>(() => probe.ConnectAsync(downloadAddress.Endpoint, peer.Deadline).AsTask());

        async Task<PeerSocket> ReceiveSearchCallbackAsync()
        {
            var callbackToken = searchToken == 653U ? 654U : 653U;
            await SoulseekServerProtocol.WritePeerCallbackRequestAsync(uploaderServer, downloader, callbackToken, peer.Deadline);
            var socket = await peer.AcceptPeerConnectionAsync();
            try
            {
                using var handshake = new BinaryReader(new MemoryStream(
                    await SoulseekTestWire.ReadAsync(socket.Wire, sizeof(byte), peer.Deadline), writable: false));
                Assert.AreEqual(0, handshake.ReadByte());
                Assert.AreEqual(callbackToken, handshake.ReadUInt32());
                Assert.AreEqual(handshake.BaseStream.Length, handshake.BaseStream.Position);
                return socket;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        async Task<byte[]> ReadServerMessageAsync(uint code)
        {
            while (true)
            {
                var frame = await SoulseekTestWire.ReadAsync(uploaderServer, sizeof(uint), peer.Deadline);
                if (BinaryPrimitives.ReadUInt32LittleEndian(frame) == code) return frame;
            }
        }
    }
}
