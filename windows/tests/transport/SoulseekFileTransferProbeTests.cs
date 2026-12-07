using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SpotifySeek.Native.Tests.Transport;

[TestClass]
public sealed class SoulseekFileTransferProbeTests
{
    private const string PeerName = "fixture-peer-é";
    private const string Title = "LUCØ – Superstar.mp3";
    private const uint TransferToken = 0x76543210;
    private static readonly string RemotePath = "Music" + (char)92 + Title;
    private static readonly SoulseekPeerFile SmallSource = new(RemotePath, 8, 320, 210);

    [TestMethod]
    public async Task DownloadsTheDecodedSearchResultWithoutExposingAPartialUnderItsFinalName()
    {
        using var search = new MemoryStream(Convert.FromHexString(SoulseekPeerSearchProbeTests.ReferenceReply));
        var result = await SoulseekPeerSearchProbe.ReadAsync(search, PeerName, 0x12345678, default);
        Assert.IsNotNull(result);
        var source = result.PublicFiles[0];
        var payload = new byte[(int)source.Size];
        for (var index = 0; index < payload.Length; index++) payload[index] = (byte)(index % 251);

        await using var fixture = new TransferFixture();
        await fixture.BeginAsync(source);
        await fixture.OfferAsync(source);
        var wire = await fixture.OpenFileAsync();
        await fixture.ExpectOffsetAsync(wire);
        await wire.WriteAsync(payload.AsMemory(0, 70001), fixture.Deadline);
        await fixture.WaitForProgressAsync();
        Assert.IsFalse(File.Exists(fixture.Destination));
        Assert.HasCount(1, Directory.GetFiles(fixture.Root, "*.partial"));

        await wire.WriteAsync(payload.AsMemory(70001), fixture.Deadline);
        await fixture.Download;
        CollectionAssert.AreEqual(payload, await File.ReadAllBytesAsync(fixture.Destination, fixture.Deadline));
        Assert.AreEqual((long)payload.Length, fixture.Progress[^1]);
        Assert.IsTrue(fixture.Progress.Zip(fixture.Progress.Skip(1)).All(pair => pair.First < pair.Second));
        CollectionAssert.AreEqual(new[] { fixture.Destination }, Directory.GetFiles(fixture.Root));
        await ExpectClosedAsync(wire, fixture.Deadline);
        await ExpectClosedAsync(fixture.ControlWire, fixture.Deadline);
        Assert.IsFalse(fixture.FileListener.Server.IsBound);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RemovesItsPartialAndClosesBothConnectionsAfterEofOrCancellation(bool cancel)
    {
        await using var fixture = new TransferFixture();
        await fixture.BeginAsync(SmallSource);
        await fixture.OfferAsync(SmallSource);
        var wire = await fixture.OpenFileAsync();
        await fixture.ExpectOffsetAsync(wire);
        await wire.WriteAsync(new byte[] { 11, 22, 33 }, fixture.Deadline);
        await fixture.WaitForProgressAsync();
        Assert.HasCount(1, Directory.GetFiles(fixture.Root, "*.partial"));
        if (cancel)
        {
            fixture.Stop.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => fixture.Download);
        }
        else
        {
            fixture.CloseUploadSide();
            await Assert.ThrowsExactlyAsync<EndOfStreamException>(() => fixture.Download);
        }

        Assert.IsEmpty(Directory.GetFiles(fixture.Root));
        await ExpectClosedAsync(wire, fixture.Deadline);
        await ExpectClosedAsync(fixture.ControlWire, fixture.Deadline);
        Assert.IsFalse(fixture.FileListener.Server.IsBound);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CancelsCleanlyWhileQueuedOrWaitingForTheFileConnection(bool offered)
    {
        await using var fixture = new TransferFixture();
        await fixture.BeginAsync(SmallSource);
        if (offered) await fixture.OfferAsync(SmallSource);

        fixture.Stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => fixture.Download);
        Assert.IsEmpty(Directory.GetFiles(fixture.Root));
        await ExpectClosedAsync(fixture.ControlWire, fixture.Deadline);
        Assert.IsFalse(fixture.FileListener.Server.IsBound);
    }

    [TestMethod]
    public async Task CancellationAfterTheLastWritePreventsPublication()
    {
        await using var fixture = new TransferFixture();
        await fixture.BeginAsync(SmallSource, cancelAtFinalWrite: true);
        await fixture.OfferAsync(SmallSource);
        var wire = await fixture.OpenFileAsync();
        await fixture.ExpectOffsetAsync(wire);
        await wire.WriteAsync(new byte[(int)SmallSource.Size], fixture.Deadline);

        await Assert.ThrowsAsync<OperationCanceledException>(() => fixture.Download);
        Assert.AreEqual((long)SmallSource.Size, fixture.Progress[^1]);
        Assert.IsEmpty(Directory.GetFiles(fixture.Root));
        await ExpectClosedAsync(wire, fixture.Deadline);
    }

    [TestMethod]
    [DataRow("direction")]
    [DataRow("path")]
    [DataRow("size")]
    [DataRow("zero size")]
    public async Task RejectsAnUploadOfferThatDoesNotDescribeTheSelectedResult(string fault)
    {
        await using var fixture = new TransferFixture();
        await fixture.BeginAsync(SmallSource);
        var offered = fault switch
        {
            "path" => SmallSource with { RemotePath = "Other fixture.mp3" },
            "size" => SmallSource with { Size = SmallSource.Size + 1 },
            "zero size" => SmallSource with { Size = 0 },
            _ => SmallSource
        };

        await fixture.SendOfferAsync(offered, fault == "direction" ? 0U : 1U);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => fixture.Download);
        Assert.IsEmpty(Directory.GetFiles(fixture.Root));
        await ExpectClosedAsync(fixture.ControlWire, fixture.Deadline);
        Assert.IsFalse(fixture.FileListener.Server.IsBound);
    }

    [TestMethod]
    [DataRow("peer")]
    [DataRow("connection type")]
    [DataRow("transfer token")]
    public async Task RefusesMismatchedFileConnectionsBeforeSendingAnOffsetOrCreatingAFile(string fault)
    {
        await using var fixture = new TransferFixture();
        await fixture.BeginAsync(SmallSource);
        await fixture.OfferAsync(SmallSource);
        var wire = await fixture.OpenFileAsync(fault == "peer" ? "another-fixture" : PeerName,
            fault == "connection type" ? "P" : "F",
            fault == "transfer token" ? TransferToken + 1 : TransferToken);

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => fixture.Download);
        Assert.IsEmpty(Directory.GetFiles(fixture.Root));
        await ExpectClosedAsync(wire, fixture.Deadline);
        Assert.IsFalse(fixture.FileListener.Server.IsBound);
    }

    [TestMethod]
    public async Task PublicationDoesNotOverwriteAFileCreatedWhileTheTransferIsInProgress()
    {
        await using var fixture = new TransferFixture();
        await fixture.BeginAsync(SmallSource);
        await fixture.OfferAsync(SmallSource);
        var wire = await fixture.OpenFileAsync();
        await fixture.ExpectOffsetAsync(wire);
        await wire.WriteAsync(new byte[] { 1, 2, 3, 4 }, fixture.Deadline);
        await fixture.WaitForProgressAsync();
        var existing = new byte[] { 41, 42, 43 };
        await File.WriteAllBytesAsync(fixture.Destination, existing, fixture.Deadline);
        await wire.WriteAsync(new byte[] { 5, 6, 7, 8 }, fixture.Deadline);

        await Assert.ThrowsAsync<IOException>(() => fixture.Download);
        CollectionAssert.AreEqual(existing, await File.ReadAllBytesAsync(fixture.Destination, fixture.Deadline));
        CollectionAssert.AreEqual(new[] { fixture.Destination }, Directory.GetFiles(fixture.Root));
    }

    [TestMethod]
    public async Task AnExistingDestinationPreventsAnyPeerContact()
    {
        await using var fixture = new TransferFixture();
        var existing = new byte[] { 71, 72 };
        await File.WriteAllBytesAsync(fixture.Destination, existing, fixture.Deadline);
        fixture.StartDownload(SmallSource);
        await Assert.ThrowsAsync<IOException>(() => fixture.Download);
        Assert.IsFalse(fixture.ControlListener.Pending());
        CollectionAssert.AreEqual(existing, await File.ReadAllBytesAsync(fixture.Destination, fixture.Deadline));
    }

    [TestMethod]
    public async Task APreCancelledTransferOpensNoPeerConnection()
    {
        await using var fixture = new TransferFixture();
        fixture.Stop.Cancel();
        fixture.StartDownload(SmallSource);
        await Assert.ThrowsAsync<OperationCanceledException>(() => fixture.Download);
        Assert.IsFalse(fixture.ControlListener.Pending());
        Assert.IsFalse(fixture.FileListener.Server.IsBound);
        Assert.IsEmpty(Directory.GetFiles(fixture.Root));
    }

    [TestMethod]
    public async Task TheProbeRefusesANonLoopbackPeerBeforeContactingIt()
    {
        await using var fixture = new TransferFixture();
        var endpoint = new IPEndPoint(IPAddress.Parse("192.0.2.1"), 1234);
        fixture.StartDownload(SmallSource, endpoint: endpoint);
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => fixture.Download);
        Assert.IsEmpty(Directory.GetFiles(fixture.Root));
    }

    private static async Task ExpectClosedAsync(Stream wire, CancellationToken cancellationToken)
    {
        try { Assert.AreEqual(0, await wire.ReadAsync(new byte[1], cancellationToken)); }
        catch (IOException exception) when (exception.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset })
        {
            // Some cancellation sequences close with a reset.
        }
    }

    private sealed class TransferFixture : IAsyncDisposable
    {
        // P-init and positive response captured from slsk-client 1.1.0. QueueUpload uses the documented payload.
        private const string ExpectedControlInit = "1C000000010E000000666978747572652D636C69656E74010000005000000000";
        private const string ExpectedQueue = "250000002B0000001D0000004D757369635C4C5543C39820E28093205375706572737461722E6D7033";
        private const string ExpectedAllowed = "09000000290000001032547601";

        private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(8));
        private readonly TaskCompletionSource _firstWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TcpClient? _peerControl;
        private TcpClient? _peerFile;
        private Task? _download;

        public string Root { get; } = Directory.CreateTempSubdirectory("spotifyseek-file-probe-").FullName;
        public string Destination => Path.Combine(Root, Title);
        public TcpListener ControlListener { get; } = StartListener();
        public TcpListener FileListener { get; } = StartListener();
        public NetworkStream ControlWire => _peerControl!.GetStream();
        public CancellationTokenSource Stop { get; }
        public CancellationToken Deadline => _deadline.Token;
        public Task Download => _download ?? throw new InvalidOperationException("The fixture transfer has not started.");
        public List<long> Progress { get; } = new();

        public TransferFixture() => Stop = CancellationTokenSource.CreateLinkedTokenSource(_deadline.Token);

        public void StartDownload(SoulseekPeerFile source, bool cancelAtFinalWrite = false, IPEndPoint? endpoint = null)
        {
            _download = SoulseekFileTransferProbe.DownloadAsync(endpoint ?? (IPEndPoint)ControlListener.LocalEndpoint,
                FileListener, "fixture-client", PeerName, source, Destination, received =>
                {
                    Progress.Add(received);
                    _firstWrite.TrySetResult();
                    if (cancelAtFinalWrite && received == (long)source.Size) Stop.Cancel();
                }, Stop.Token);
        }

        public async Task BeginAsync(SoulseekPeerFile source, bool cancelAtFinalWrite = false)
        {
            StartDownload(source, cancelAtFinalWrite);
            _peerControl = await ControlListener.AcceptTcpClientAsync(Deadline);
            await ExpectBytesAsync(ControlWire, ExpectedControlInit);
            await ExpectBytesAsync(ControlWire, ExpectedQueue);
        }

        public Task SendOfferAsync(SoulseekPeerFile source, uint direction = 1) =>
            ControlWire.WriteAsync(Frame(writer =>
            {
                writer.Write(40U);
                writer.Write(direction);
                writer.Write(TransferToken);
                WriteText(writer, source.RemotePath);
                writer.Write(source.Size);
            }), Deadline).AsTask();

        public async Task OfferAsync(SoulseekPeerFile source)
        {
            await SendOfferAsync(source);
            await ExpectBytesAsync(ControlWire, ExpectedAllowed);
        }

        public async Task<NetworkStream> OpenFileAsync(string peer = PeerName, string connectionType = "F", uint token = TransferToken)
        {
            _peerFile = new TcpClient(AddressFamily.InterNetwork);
            await _peerFile.ConnectAsync((IPEndPoint)FileListener.LocalEndpoint, Deadline);
            var wire = _peerFile.GetStream();
            var init = Frame(writer =>
            {
                writer.Write((byte)1);
                WriteText(writer, peer);
                WriteText(writer, connectionType);
                writer.Write(0xAABBCCDDU); // Deliberately distinct from the raw transfer token.
            });
            var tokenBytes = new byte[sizeof(uint)];
            BinaryPrimitives.WriteUInt32LittleEndian(tokenBytes, token);
            await wire.WriteAsync(init.AsMemory(0, 2), Deadline);
            await wire.WriteAsync(init[2..].Concat(tokenBytes).ToArray(), Deadline);
            return wire;
        }

        public Task ExpectOffsetAsync(Stream wire) => ExpectBytesAsync(wire, "0000000000000000");
        public Task WaitForProgressAsync() => _firstWrite.Task.WaitAsync(Deadline);
        public void CloseUploadSide() => _peerFile!.Client.Shutdown(SocketShutdown.Send);

        public async ValueTask DisposeAsync()
        {
            Stop.Cancel();
            _peerFile?.Dispose();
            _peerControl?.Dispose();
            ControlListener.Stop();
            FileListener.Stop();
            if (_download is not null)
            {
                try { await _download.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (Exception) when (_download.IsCompleted) { } // Test assertions observe transfer failures.
            }
            Stop.Dispose();
            _deadline.Dispose();
            foreach (var file in Directory.GetFiles(Root)) File.Delete(file);
            Directory.Delete(Root);
        }

        private async Task ExpectBytesAsync(Stream wire, string hex)
        {
            var expected = Convert.FromHexString(hex);
            var actual = new byte[expected.Length];
            await wire.ReadExactlyAsync(actual, Deadline);
            CollectionAssert.AreEqual(expected, actual);
        }

        private static TcpListener StartListener()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return listener;
        }

        private static byte[] Frame(Action<BinaryWriter> write)
        {
            using var stream = new MemoryStream();
            using var message = new BinaryWriter(stream);
            message.Write(0U);
            write(message);
            stream.Position = 0;
            message.Write((uint)(stream.Length - sizeof(uint)));
            return stream.ToArray();
        }

        private static void WriteText(BinaryWriter writer, string text)
        {
            var utf8 = Encoding.UTF8.GetBytes(text);
            writer.Write((uint)utf8.Length);
            writer.Write(utf8);
        }
    }
}
