using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests.Transport;

[TestClass]
public sealed class SoulseekFileTransferProbeTests
{
    private const string PeerName = "fixture-peer-é";
    private const string Title = "LUCØ – Superstar.mp3";
    private const uint TransferToken = 0x76543210;
    private const uint FileCallbackToken = 0x912B3A4C;
    private static readonly string RemotePath = "Music" + (char)92 + Title;
    private static readonly SoulseekPeerFile SmallSource = new(RemotePath, 8, 320, 210);

    [TestMethod]
    public async Task DownloadsTheDecodedSearchResultWithoutExposingAPartialUnderItsFinalName()
    {
        using var search = new MemoryStream(Convert.FromHexString(SoulseekPeerSearchProbeTests.ReferenceReply));
        var result = await SoulseekPeerSearchProtocol.ReadAsync(search, PeerName, 0x12345678, default);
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
        Assert.AreEqual(SpotifyDownloadFileStatus.Downloaded, await fixture.Download);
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

        Assert.AreEqual(SpotifyDownloadFileStatus.Exists, await fixture.Download);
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
        Assert.AreEqual(SpotifyDownloadFileStatus.Exists, await fixture.Download);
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
    public async Task EmptyDestinationIsPreservedAndNeverContactsThePeer()
    {
        await using var fixture = new TransferFixture();
        await File.WriteAllBytesAsync(fixture.Destination, [], fixture.Deadline);
        fixture.StartDownload(SmallSource);

        await Assert.ThrowsExactlyAsync<IOException>(() => fixture.Download);
        Assert.IsFalse(fixture.ControlListener.Pending());
        Assert.AreEqual(0L, new FileInfo(fixture.Destination).Length);
    }

    [TestMethod]
    [DataRow("offer")]
    [DataRow("file handshake")]
    [DataRow("first byte")]
    [DataRow("stalled")]
    public async Task BudgetExpiryCancelsSocketIoAndRemovesOnlyTheOwnedPartial(string phase)
    {
        await using var fixture = new TransferFixture();
        var unrelatedFile = Path.Combine(fixture.Root, "keep.partial");
        await File.WriteAllBytesAsync(unrelatedFile, [42], fixture.Deadline);
        var budget = new SoulseekTransferBudget(new SoulseekTransferTiming(
            phase == "stalled" ? TimeSpan.FromSeconds(6) : TimeSpan.FromMilliseconds(1_500),
            TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(1)));
        fixture.StartDownload(SmallSource, budget: budget);
        await fixture.AcceptDirectAsync();
        NetworkStream? file = null;
        if (phase != "offer")
        {
            await fixture.OfferAsync(SmallSource);
            file = await fixture.OpenFileAsync(token: phase == "file handshake" ? null : TransferToken);
            if (phase != "file handshake")
                await fixture.ExpectOffsetAsync(file);
            if (phase == "stalled")
            {
                await file.WriteAsync(new byte[] { 1, 2, 3 }, fixture.Deadline);
                await fixture.WaitForProgressAsync();
                Assert.HasCount(2, Directory.GetFiles(fixture.Root, "*.partial"));
            }
        }

        // The first byte must wake the monitor. The idle timeout is well before the original first-byte deadline.
        var failure = await Assert.ThrowsExactlyAsync<SoulseekTransferTimeoutException>(
            () => fixture.Download.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.AreEqual(phase == "stalled" ? SoulseekTransferTimeout.Stalled : SoulseekTransferTimeout.NoProgress,
            failure.Reason);
        Assert.IsFalse(fixture.Stop.IsCancellationRequested);
        if (file is not null) await ExpectClosedAsync(file, fixture.Deadline);
        await ExpectClosedAsync(fixture.ControlWire, fixture.Deadline);
        CollectionAssert.AreEqual(new[] { unrelatedFile }, Directory.GetFiles(fixture.Root));
        CollectionAssert.AreEqual(new byte[] { 42 }, await File.ReadAllBytesAsync(unrelatedFile, fixture.Deadline));
    }

    [TestMethod]
    public async Task BytesArrivingAfterTheDeadlineCannotPublishEvenIfTheMonitorHasNotWoken()
    {
        await using var fixture = new TransferFixture();
        var clock = new ManualTransferClock();
        var budget = new SoulseekTransferBudget(timeProvider: clock);
        fixture.StartDownload(SmallSource, budget: budget);
        await fixture.AcceptDirectAsync();
        await fixture.OfferAsync(SmallSource);
        var wire = await fixture.OpenFileAsync();
        await fixture.ExpectOffsetAsync(wire);

        clock.Advance(90_000);
        await wire.WriteAsync(new byte[(int)SmallSource.Size], fixture.Deadline);
        var failure = await Assert.ThrowsExactlyAsync<SoulseekTransferTimeoutException>(() => fixture.Download);
        Assert.AreEqual(SoulseekTransferTimeout.NoProgress, failure.Reason);
        Assert.IsEmpty(fixture.Progress);
        Assert.IsEmpty(Directory.GetFiles(fixture.Root));
        await ExpectClosedAsync(wire, fixture.Deadline);
    }

    [TestMethod]
    public async Task AChunkLargerThanTheAdvertisedFileIsRejectedBeforePublication()
    {
        await using var fixture = new TransferFixture();
        using var wire = new MemoryStream(new byte[9]);
        var budget = new SoulseekTransferBudget();
        var transfer = budget.RunAttemptAsync(token => SoulseekFileReceiver.ReceiveAsync(wire, 8,
            fixture.Destination, budget, null, token), fixture.Deadline);

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => transfer);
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

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DirectRefusalUsesTheMatchingCallbackThenDownloadsOverASeparateFileSocket(bool registerBeforeDirect)
    {
        await using var fixture = new TransferFixture();
        using var server = await ServerFixture.OpenAsync(fixture.Deadline);
        using var refused = BindWithoutListening();
        var endpoint = (IPEndPoint)refused.LocalEndPoint!;
        fixture.StartDownload(SmallSource, endpoint: registerBeforeDirect ? null : endpoint,
            rendezvous: server.Rendezvous(registerBeforeDirect));
        await server.ExpectRegistrationAsync();
        if (registerBeforeDirect)
        {
            await server.ExpectAddressQueryAsync();
            Assert.IsFalse(fixture.ControlListener.Pending());
            await server.SendAddressAsync(endpoint.Port);
        }

        await server.RefuseAsync(ServerFixture.ConnectionToken + 1);
        using (var wrong = await fixture.OpenCallbackAsync(ServerFixture.ConnectionToken + 1))
            await ExpectClosedAsync(wrong, fixture.Deadline);
        using (var truncated = await fixture.OpenCallbackAsync(ServerFixture.ConnectionToken, truncate: true))
            await ExpectClosedAsync(truncated, fixture.Deadline);

        await fixture.AcceptCallbackAsync(ServerFixture.ConnectionToken);
        Assert.IsFalse(server.Wire.DataAvailable, "Only one registration is expected.");
        Assert.IsFalse(fixture.ControlListener.Pending(), "The modern transfer must use the server's endpoint.");
        await fixture.OfferAsync(SmallSource);
        using (var late = await fixture.OpenCallbackAsync(ServerFixture.ConnectionToken))
            await ExpectClosedAsync(late, fixture.Deadline);
        var file = await fixture.OpenFileAsync();
        await fixture.ExpectOffsetAsync(file);
        var payload = new byte[] { 2, 3, 5, 7, 11, 13, 17, 19 };
        await file.WriteAsync(payload, fixture.Deadline);
        await fixture.Download;

        CollectionAssert.AreEqual(payload, await File.ReadAllBytesAsync(fixture.Destination, fixture.Deadline));
        CollectionAssert.AreEqual(new[] { fixture.Destination }, Directory.GetFiles(fixture.Root));
        await ExpectClosedAsync(fixture.ControlWire, fixture.Deadline);
        await ExpectClosedAsync(file, fixture.Deadline);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DirectConnectionSuccessUsesPeerInitAndContinuesWithoutACallback(bool registerBeforeDirect)
    {
        await using var fixture = new TransferFixture();
        using var server = await ServerFixture.OpenAsync(fixture.Deadline);
        fixture.StartDownload(SmallSource, rendezvous: server.Rendezvous(registerBeforeDirect));
        if (registerBeforeDirect)
        {
            await server.ExpectRegistrationAsync();
            await server.ExpectAddressQueryAsync();
            await server.SendAddressAsync(((IPEndPoint)fixture.ControlListener.LocalEndpoint).Port);
        }
        await fixture.AcceptDirectAsync();
        Assert.IsFalse(server.Wire.DataAvailable);

        fixture.Stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => fixture.Download);
        await ExpectClosedAsync(fixture.ControlWire, fixture.Deadline);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RefusalOrCancellationWhileAwaitingCallbackClosesTheListenerAndPublishesNothing(bool cancel)
    {
        await using var fixture = new TransferFixture();
        using var server = await ServerFixture.OpenAsync(fixture.Deadline);
        using var refused = BindWithoutListening();
        fixture.StartDownload(SmallSource, endpoint: (IPEndPoint)refused.LocalEndPoint!,
            rendezvous: server.Rendezvous(registerBeforeDirect: false));
        await server.ExpectRegistrationAsync();
        if (cancel)
        {
            fixture.Stop.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => fixture.Download);
        }
        else
        {
            await server.RefuseAsync(ServerFixture.ConnectionToken);
            var refusal = await Assert.ThrowsExactlyAsync<IOException>(() => fixture.Download);
            Assert.AreEqual("The server reported that the peer could not connect.", refusal.Message);
        }
        Assert.IsFalse(fixture.FileListener.Server.IsBound);
        Assert.IsEmpty(Directory.GetFiles(fixture.Root));
    }

    [TestMethod]
    [DataRow(0x7F000001U, 0)]
    [DataRow(0x7F000002U, 12345)]
    public async Task ModernAddressReplyCannotRedirectTheProbeToAnUnapprovedEndpoint(uint address, int port)
    {
        await using var fixture = new TransferFixture();
        using var server = await ServerFixture.OpenAsync(fixture.Deadline);
        fixture.StartDownload(SmallSource, rendezvous: server.Rendezvous(registerBeforeDirect: true));
        await server.ExpectRegistrationAsync();
        await server.ExpectAddressQueryAsync();
        await server.SendAddressAsync(port, address);

        var refusal = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => fixture.Download);
        Assert.AreEqual("The server returned an unexpected fixture endpoint.", refusal.Message);
        Assert.IsFalse(fixture.ControlListener.Pending());
        Assert.IsFalse(fixture.FileListener.Server.IsBound);
        Assert.IsEmpty(Directory.GetFiles(fixture.Root));
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task OnlyTheValidatedDirectOrIndirectFileSocketReceivesAnOffset(bool indirectWins, bool directArrivesFirst)
    {
        await using var fixture = new TransferFixture();
        using var server = await ServerFixture.OpenAsync(fixture.Deadline);
        using var uploader = StartLoopbackListener();
        fixture.StartDownload(SmallSource, rendezvous: server.Rendezvous(registerBeforeDirect: false));
        await fixture.AcceptDirectAsync();
        await fixture.OfferAsync(SmallSource);

        var directWire = directArrivesFirst ? await fixture.OpenFileAsync(token: null) : null;
        await server.SendFileRequestAsync(uploader.LocalEndpoint);
        using var reverse = await uploader.AcceptTcpClientAsync(fixture.Deadline);
        var reverseWire = reverse.GetStream();
        await fixture.ExpectFileCallbackAsync(reverseWire);
        directWire ??= await fixture.OpenFileAsync(token: null);

        var winner = indirectWins ? reverseWire : directWire;
        var loser = indirectWins ? directWire : reverseWire;
        await fixture.SendFileTokenAsync(winner, TransferToken);
        await fixture.ExpectOffsetAsync(winner);
        await ExpectClosedAsync(loser, fixture.Deadline);
        Assert.IsFalse(File.Exists(fixture.Destination));
        var payload = new byte[] { 21, 34, 55, 89, 144, 233, 0, 1 };
        await winner.WriteAsync(payload, fixture.Deadline);
        await fixture.Download;

        CollectionAssert.AreEqual(payload, await File.ReadAllBytesAsync(fixture.Destination, fixture.Deadline));
        CollectionAssert.AreEqual(new[] { fixture.Destination }, Directory.GetFiles(fixture.Root));
        await ExpectClosedAsync(winner, fixture.Deadline);
    }

    [TestMethod]
    public async Task AForwardedFileRequestAfterDirectValidationDoesNotOpenAnotherSocket()
    {
        await using var fixture = new TransferFixture();
        using var server = await ServerFixture.OpenAsync(fixture.Deadline);
        using var uploader = StartLoopbackListener();
        fixture.StartDownload(SmallSource, rendezvous: server.Rendezvous(registerBeforeDirect: false));
        await fixture.AcceptDirectAsync();
        await fixture.OfferAsync(SmallSource);

        var direct = await fixture.OpenFileAsync();
        await fixture.ExpectOffsetAsync(direct);
        await server.SendFileRequestAsync(uploader.LocalEndpoint);
        var payload = new byte[] { 21, 34, 55, 89, 144, 233, 0, 1 };
        await direct.WriteAsync(payload, fixture.Deadline);
        await fixture.Download;

        Assert.IsFalse(uploader.Pending());
        CollectionAssert.AreEqual(payload, await File.ReadAllBytesAsync(fixture.Destination, fixture.Deadline));
    }

    [TestMethod]
    public async Task IndirectFileRequestMustMatchThePeerEndpointAndBothHandshakeTokens()
    {
        await using var fixture = new TransferFixture();
        using var server = await ServerFixture.OpenAsync(fixture.Deadline);
        using var ignored = StartLoopbackListener();
        using var uploader = StartLoopbackListener();
        using var refused = BindWithoutListening();
        fixture.StartDownload(SmallSource, endpoint: (IPEndPoint)refused.LocalEndPoint!,
            rendezvous: server.Rendezvous(registerBeforeDirect: false));
        await server.ExpectRegistrationAsync();
        await fixture.AcceptCallbackAsync(ServerFixture.ConnectionToken);
        await fixture.OfferAsync(SmallSource);

        await server.SendFileRequestAsync(ignored.LocalEndpoint, peer: "another-fixture");
        await server.SendFileRequestAsync(ignored.LocalEndpoint, type: "P");
        await server.SendFileRequestAsync(ignored.LocalEndpoint, address: 0x7F000002U);
        await server.SendFileRequestAsync(ignored.LocalEndpoint, callbackToken: 0);
        await server.SendFileRequestAsync(ignored.LocalEndpoint, obfuscation: 1);
        await server.SendFileRequestAsync(uploader.LocalEndpoint);
        using (var wrong = await uploader.AcceptTcpClientAsync(fixture.Deadline))
        {
            var wire = wrong.GetStream();
            await fixture.ExpectFileCallbackAsync(wire);
            await fixture.SendFileTokenAsync(wire, FileCallbackToken);
            await ExpectClosedAsync(wire, fixture.Deadline);
        }
        Assert.IsFalse(ignored.Pending());
        Assert.IsEmpty(Directory.GetFiles(fixture.Root));

        await server.SendFileRequestAsync(uploader.LocalEndpoint);
        using var correct = await uploader.AcceptTcpClientAsync(fixture.Deadline);
        var file = correct.GetStream();
        await fixture.ExpectFileCallbackAsync(file);
        await fixture.SendFileTokenAsync(file, TransferToken);
        await fixture.ExpectOffsetAsync(file);
        fixture.Stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => fixture.Download);
        await ExpectClosedAsync(file, fixture.Deadline);
        Assert.IsEmpty(Directory.GetFiles(fixture.Root));
    }

    [TestMethod]
    public async Task CancellingWhileBothFileHandshakesAreIncompleteClosesBothSockets()
    {
        await using var fixture = new TransferFixture();
        using var server = await ServerFixture.OpenAsync(fixture.Deadline);
        using var uploader = StartLoopbackListener();
        fixture.StartDownload(SmallSource, rendezvous: server.Rendezvous(registerBeforeDirect: false));
        await fixture.AcceptDirectAsync();
        await fixture.OfferAsync(SmallSource);

        var directWire = await fixture.OpenFileAsync(token: null);
        await server.SendFileRequestAsync(uploader.LocalEndpoint);
        using var reverse = await uploader.AcceptTcpClientAsync(fixture.Deadline);
        var reverseWire = reverse.GetStream();
        await fixture.ExpectFileCallbackAsync(reverseWire);
        fixture.Stop.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => fixture.Download);
        await ExpectClosedAsync(directWire, fixture.Deadline);
        await ExpectClosedAsync(reverseWire, fixture.Deadline);
        await ExpectClosedAsync(fixture.ControlWire, fixture.Deadline);
        Assert.IsFalse(fixture.FileListener.Server.IsBound);
        Assert.IsEmpty(Directory.GetFiles(fixture.Root));
    }

    [TestMethod]
    public async Task ARefusedFileCallbackReportsTheServerTokenAndLeavesTheDirectOfferEligible()
    {
        await using var fixture = new TransferFixture();
        using var server = await ServerFixture.OpenAsync(fixture.Deadline);
        using var refused = BindWithoutListening();
        fixture.StartDownload(SmallSource, rendezvous: server.Rendezvous(registerBeforeDirect: false));
        await fixture.AcceptDirectAsync();
        await fixture.OfferAsync(SmallSource);

        await server.SendFileRequestAsync(refused.LocalEndPoint!);
        await server.ExpectFileRefusalAsync();
        var direct = await fixture.OpenFileAsync();
        await fixture.ExpectOffsetAsync(direct);
        var payload = new byte[] { 21, 34, 55, 89, 144, 233, 0, 1 };
        await direct.WriteAsync(payload, fixture.Deadline);
        await fixture.Download;
        CollectionAssert.AreEqual(payload, await File.ReadAllBytesAsync(fixture.Destination, fixture.Deadline));
    }

    private static TcpListener StartLoopbackListener()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    [TestMethod]
    public async Task ConcurrentTransfersWithTheSameWireTokenReachTheirOwnFilesThroughOneListener()
    {
        await using var listener = new SoulseekIncomingConnections();
        await using var first = new TransferFixture("fixture-first", listener);
        await using var second = new TransferFixture("fixture-second", listener);
        await Task.WhenAll(first.BeginAsync(SmallSource), second.BeginAsync(SmallSource));
        await Task.WhenAll(first.OfferAsync(SmallSource), second.OfferAsync(SmallSource));

        var secondWire = await second.OpenFileAsync();
        var firstWire = await first.OpenFileAsync();
        await Task.WhenAll(first.ExpectOffsetAsync(firstWire), second.ExpectOffsetAsync(secondWire));
        var firstPayload = new byte[] { 2, 3, 5, 7, 11, 13, 17, 19 };
        await firstWire.WriteAsync(firstPayload.AsMemory(0, 4), first.Deadline);
        await first.WaitForProgressAsync();

        var secondPayload = new byte[] { 1, 1, 2, 3, 5, 8, 13, 21 };
        await secondWire.WriteAsync(secondPayload, second.Deadline);
        await second.Download;
        Assert.IsFalse(File.Exists(first.Destination));
        Assert.HasCount(1, Directory.GetFiles(first.Root, "*.partial"));

        await firstWire.WriteAsync(firstPayload.AsMemory(4), first.Deadline);
        await first.Download;
        CollectionAssert.AreEqual(firstPayload, await File.ReadAllBytesAsync(first.Destination, first.Deadline));
        CollectionAssert.AreEqual(secondPayload, await File.ReadAllBytesAsync(second.Destination, second.Deadline));
        await ExpectClosedAsync(firstWire, first.Deadline);
        await ExpectClosedAsync(secondWire, second.Deadline);
    }

    [TestMethod]
    public async Task ControlCallbackAndDirectFileCanUseTheSameTokenOnOneListener()
    {
        await using var listener = new SoulseekIncomingConnections();
        await using var fixture = new TransferFixture(sharedListener: listener);
        using var server = await ServerFixture.OpenAsync(fixture.Deadline);
        using var refused = BindWithoutListening();
        fixture.StartDownload(SmallSource, endpoint: (IPEndPoint)refused.LocalEndPoint!,
            rendezvous: server.Rendezvous(registerBeforeDirect: false, TransferToken));
        await server.ExpectRegistrationAsync(TransferToken);
        await fixture.AcceptCallbackAsync(TransferToken);
        await fixture.OfferAsync(SmallSource);

        using (var replay = await fixture.OpenCallbackAsync(TransferToken))
            await ExpectClosedAsync(replay, fixture.Deadline);
        var file = await fixture.OpenFileAsync();
        await fixture.ExpectOffsetAsync(file);
        var payload = new byte[] { 4, 2, 16, 8, 32, 64, 128, 0 };
        await file.WriteAsync(payload, fixture.Deadline);
        await fixture.Download;
        CollectionAssert.AreEqual(payload, await File.ReadAllBytesAsync(fixture.Destination, fixture.Deadline));
    }

    [TestMethod]
    public async Task MidFileDisconnectRetriesADifferentPeerAfterClosingAndRemovingThePartial()
    {
        const string replacement = "fixture-replacement";
        await using var listener = new SoulseekIncomingConnections();
        await using var first = new TransferFixture(PeerName, listener);
        await using var second = new TransferFixture(replacement, listener);
        var peers = new List<string?>();
        var broker = new ScriptedBroker();
        var batch = new SpotifyNativeDownloadBatch(new SpotifyTrackSearchCoordinator(broker),
            (source, destination, budget, report, token, partials, _, _) =>
            {
                peers.Add(source.User);
                var fixture = source.User == PeerName ? first : second;
                return fixture.RunBatchAttemptAsync(destination, budget, report, token, partials);
            });
        var track = new SpotifyTrackMetadata("LUCØ", "Superstar", 210_000);
        var initial = new SoulseekTrackSource(PeerName, RemotePath, 8, 210, true, 100, "320", ".mp3");
        var samePeer = initial with { User = PeerName.ToUpperInvariant(), File = "Other" + (char)92 + Title, Speed = 80 };
        var alternate = initial with { User = replacement, Speed = 50 };
        var run = batch.RunAsync([new SpotifyNativeDownloadItem(new SpotifyTrackSearchRequest(track, ".mp3",
            Context: new SpotifyTrackSearchContext(Results: [initial, samePeer, alternate])), _ => first.Destination)],
            1, cancellationToken: first.Deadline);

        await first.AcceptDirectAsync();
        await first.OfferAsync(SmallSource);
        var interrupted = await first.OpenFileAsync();
        await first.ExpectOffsetAsync(interrupted);
        await interrupted.WriteAsync(new byte[] { 91, 92, 93 }, first.Deadline);
        await first.WaitForProgressAsync();
        Assert.HasCount(1, Directory.GetFiles(first.Root, "*.partial"));
        first.CloseUploadSide();
        await second.AcceptDirectAsync();
        Assert.IsEmpty(Directory.GetFiles(first.Root));
        await ExpectClosedAsync(first.ControlWire, first.Deadline);
        await ExpectClosedAsync(interrupted, first.Deadline);

        await second.OfferAsync(SmallSource);
        var received = await second.OpenFileAsync();
        await second.ExpectOffsetAsync(received);
        var payload = new byte[] { 1, 1, 2, 3, 5, 8, 13, 21 };
        await received.WriteAsync(payload, second.Deadline);
        var result = (await run)[0];

        Assert.AreEqual(2, result.Attempts);
        Assert.AreEqual(SpotifyDownloadFileStatus.Downloaded, result.Receipt);
        Assert.AreEqual(replacement, result.Search?.SelectedSource?.User);
        CollectionAssert.AreEqual(new[] { PeerName, replacement }, peers);
        CollectionAssert.AreEqual(payload, await File.ReadAllBytesAsync(first.Destination, first.Deadline));
        CollectionAssert.AreEqual(new[] { first.Destination }, Directory.GetFiles(first.Root));
        Assert.AreEqual(0, broker.CallCount);
    }

    private static Socket BindWithoutListening()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            ExclusiveAddressUse = true
        };
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return socket;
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
        private readonly string _peerName;
        private readonly SoulseekIncomingConnections? _sharedListener;
        private NetworkStream? _peerControl;
        private TcpClient? _peerFile;
        private Task<SpotifyDownloadFileStatus>? _download;

        public string Root { get; } = Directory.CreateTempSubdirectory("spotifyseek-file-probe-").FullName;
        public string Destination => Path.Combine(Root, Title);
        public TcpListener ControlListener { get; } = StartLoopbackListener();
        public TcpListener FileListener { get; } = StartLoopbackListener();
        public NetworkStream ControlWire => _peerControl!;
        public CancellationTokenSource Stop { get; }
        public CancellationToken Deadline => _deadline.Token;
        public Task<SpotifyDownloadFileStatus> Download => _download ?? throw new InvalidOperationException("The fixture transfer has not started.");
        public List<long> Progress { get; } = new();

        public TransferFixture(string peerName = PeerName, SoulseekIncomingConnections? sharedListener = null)
        {
            _peerName = peerName;
            _sharedListener = sharedListener;
            Stop = CancellationTokenSource.CreateLinkedTokenSource(_deadline.Token);
        }

        private IPEndPoint FileEndpoint => _sharedListener?.Endpoint ?? (IPEndPoint)FileListener.LocalEndpoint;

        public void StartDownload(SoulseekPeerFile source, bool cancelAtFinalWrite = false, IPEndPoint? endpoint = null,
            SoulseekTestRendezvous? rendezvous = null, SoulseekTransferBudget? budget = null)
        {
            _download = SoulseekFileTransferProbe.DownloadAsync(endpoint ?? (IPEndPoint)ControlListener.LocalEndpoint,
                _sharedListener is null ? FileListener : null, "fixture-client", _peerName, source, Destination, received =>
                {
                    Progress.Add(received);
                    _firstWrite.TrySetResult();
                    if (cancelAtFinalWrite && received == (long)source.Size) Stop.Cancel();
                }, Stop.Token, rendezvous, _sharedListener, budget);
        }

        public Task<SpotifyDownloadFileStatus> RunBatchAttemptAsync(
            string destination, SoulseekTransferBudget budget, Action<long> report, CancellationToken cancellationToken,
            SpotifyPartialFileJournal? journal)
        {
            _download = SoulseekFileTransferProbe.DownloadAsync((IPEndPoint)ControlListener.LocalEndpoint,
                null, "fixture-client", _peerName, SmallSource, destination, received =>
                {
                    _firstWrite.TrySetResult();
                    report(received);
                }, cancellationToken, sharedListener: _sharedListener, budget: budget, budgetAlreadyActive: true, journal: journal);
            return _download;
        }

        public async Task BeginAsync(SoulseekPeerFile source, bool cancelAtFinalWrite = false)
        {
            StartDownload(source, cancelAtFinalWrite);
            await AcceptDirectAsync();
        }

        public async Task AcceptDirectAsync()
        {
            var client = await ControlListener.AcceptTcpClientAsync(Deadline);
            _peerControl = client.GetStream();
            await ExpectBytesAsync(ControlWire, ExpectedControlInit);
            await ExpectBytesAsync(ControlWire, ExpectedQueue);
        }

        public async Task<NetworkStream> OpenCallbackAsync(uint token, bool truncate = false)
        {
            var client = new TcpClient(AddressFamily.InterNetwork);
            try
            {
                await client.ConnectAsync(FileEndpoint, Deadline);
                var frame = Frame(writer =>
                {
                    writer.Write((byte)0);
                    writer.Write(token);
                });
                var wire = client.GetStream();
                await wire.WriteAsync(truncate ? frame.AsMemory(0, 6) : frame, Deadline);
                if (truncate) client.Client.Shutdown(SocketShutdown.Send);
                return wire;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        public async Task AcceptCallbackAsync(uint token)
        {
            _peerControl = await OpenCallbackAsync(token);
            // QueueUpload is the first outbound frame on the callback socket.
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

        public async Task<NetworkStream> OpenFileAsync(string? peer = null, string connectionType = "F",
            uint? token = TransferToken)
        {
            _peerFile = new TcpClient(AddressFamily.InterNetwork);
            await _peerFile.ConnectAsync(FileEndpoint, Deadline);
            var wire = _peerFile.GetStream();
            var init = Frame(writer =>
            {
                writer.Write((byte)1);
                WriteText(writer, peer ?? _peerName);
                WriteText(writer, connectionType);
                writer.Write(0xAABBCCDDU); // Deliberately distinct from the raw transfer token.
            });
            await wire.WriteAsync(init.AsMemory(0, 2), Deadline);
            var remainder = token is uint sentToken ? init[2..].Concat(EncodeToken(sentToken)).ToArray() : init[2..];
            await wire.WriteAsync(remainder, Deadline);
            return wire;
        }

        public Task SendFileTokenAsync(Stream wire, uint token) =>
            wire.WriteAsync(EncodeToken(token), Deadline).AsTask();

        private static byte[] EncodeToken(uint token)
        {
            var bytes = new byte[sizeof(uint)];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, token);
            return bytes;
        }

        public Task ExpectFileCallbackAsync(Stream wire) => ExpectBytesAsync(wire, "05000000004C3A2B91");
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

        public static byte[] Frame(Action<BinaryWriter> write)
        {
            using var stream = new MemoryStream();
            using var message = new BinaryWriter(stream);
            message.Write(0U);
            write(message);
            stream.Position = 0;
            message.Write((uint)(stream.Length - sizeof(uint)));
            return stream.ToArray();
        }

        public static void WriteText(BinaryWriter writer, string text)
        {
            var utf8 = Encoding.UTF8.GetBytes(text);
            writer.Write((uint)utf8.Length);
            writer.Write(utf8);
        }
    }

    private sealed class ServerFixture(TcpClient client, TcpClient peer, CancellationToken deadline) : IDisposable
    {
        public const uint ConnectionToken = 0x12A4B6C8;
        public NetworkStream Wire => peer.GetStream();

        public static async Task<ServerFixture> OpenAsync(CancellationToken deadline)
        {
            using var listener = StartLoopbackListener();
            var client = new TcpClient(AddressFamily.InterNetwork);
            try
            {
                await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, deadline);
                return new ServerFixture(client, await listener.AcceptTcpClientAsync(deadline), deadline);
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        public SoulseekTestRendezvous Rendezvous(bool registerBeforeDirect, uint token = ConnectionToken) =>
            new(client, token, registerBeforeDirect);

        public Task ExpectRegistrationAsync(uint token = ConnectionToken) => ExpectFrameAsync(writer =>
        {
            writer.Write(18U);
            writer.Write(token);
            TransferFixture.WriteText(writer, PeerName);
            TransferFixture.WriteText(writer, "P");
        });

        public Task ExpectAddressQueryAsync() => ExpectFrameAsync(writer =>
        {
            writer.Write(3U);
            TransferFixture.WriteText(writer, PeerName);
        });

        public Task ExpectFileRefusalAsync() => ExpectFrameAsync(writer =>
        {
            writer.Write(1001U);
            writer.Write(FileCallbackToken);
            TransferFixture.WriteText(writer, PeerName);
        });

        public Task SendAddressAsync(int port, uint address = 0x7F000001U) => SendFrameAsync(writer =>
        {
            writer.Write(3U);
            TransferFixture.WriteText(writer, PeerName);
            writer.Write(address);
            writer.Write((uint)port);
            writer.Write(0U); // Obfuscation type and port. The fixture uses plain connections.
            writer.Write((ushort)0);
        });

        public Task RefuseAsync(uint token) => SendFrameAsync(writer =>
        {
            writer.Write(1001U);
            writer.Write(token);
        });

        public Task SendFileRequestAsync(EndPoint uploader, string peer = PeerName, string type = "F",
            uint address = 0x7F000001U, uint callbackToken = FileCallbackToken, uint obfuscation = 0) => SendFrameAsync(writer =>
        {
            writer.Write(18U);
            TransferFixture.WriteText(writer, peer);
            TransferFixture.WriteText(writer, type);
            writer.Write(address);
            writer.Write((uint)((IPEndPoint)uploader).Port);
            writer.Write(callbackToken);
            writer.Write((byte)0);
            writer.Write(obfuscation);
            writer.Write(0U);
        });

        private Task SendFrameAsync(Action<BinaryWriter> write) =>
            Wire.WriteAsync(TransferFixture.Frame(write), deadline).AsTask();

        private async Task ExpectFrameAsync(Action<BinaryWriter> write)
        {
            var expected = TransferFixture.Frame(write);
            var actual = new byte[expected.Length];
            await Wire.ReadExactlyAsync(actual, deadline);
            CollectionAssert.AreEqual(expected, actual);
        }

        public void Dispose()
        {
            client.Dispose();
            peer.Dispose();
        }
    }
}
