using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests.Transport;

[TestClass]
public sealed class SoulseekPeerSearchProbeTests
{
    private const string Peer = "fixture-peer-é";
    private const uint Token = 0x12345678;

    // Synthetic modern response parsed separately by slsk-client 1.1.0 and search-metadata.js.
    internal const string ReferenceReply =
        "A100000009000000789CE367606048CBAC28292D4AD52D484D2DD23DBCB222CC44888981818151968181C1B7B4383339C627D4F9F00C85470D9315824B0B528B8A4B128BF4720B8C19181C186080094A3B303230303230305C0299208930213F2F5DA1283539BF2825332F5D2F2D27315919AA120418A1780B8866BEC9C0C0822C21C1C0C0105094599658921AE3975FA2909F96965A949A02368541810105000061DF29B0";

    [TestMethod]
    public async Task ReadsReferenceReplyWithUnicodeAttributesExactFileSizesAndOnlyPublicMatches()
    {
        var frame = Convert.FromHexString(ReferenceReply);
        using var wire = new MemoryStream([.. frame, .. frame]);
        var reply = await SoulseekPeerSearchProtocol.ReadAsync(wire, Peer, Token, default);

        Assert.IsNotNull(reply);
        Assert.AreEqual((long)frame.Length, wire.Position);
        Assert.AreEqual(Token, reply.Token);
        Assert.AreEqual(Peer, reply.Peer);
        Assert.IsTrue(reply.SlotsAvailable);
        Assert.AreEqual(55555U, reply.UploadSpeed);
        Assert.AreEqual(4U, reply.QueuedUploads);
        CollectionAssert.AreEqual(new[]
        {
            new SoulseekPeerFile(@"Music\LUCØ – Superstar.mp3", 4194304, 320, 210),
            new SoulseekPeerFile(@"Music\Long recording.flac", 0x100000123UL, null, 180)
        }, reply.PublicFiles.ToArray());

        var file = reply.PublicFiles[0];
        var candidate = new SoulseekTrackSource(reply.Peer, file.RemotePath, file.Size, file.DurationSeconds,
            reply.SlotsAvailable, reply.UploadSpeed, file.Bitrate?.ToString(CultureInfo.InvariantCulture));
        var match = SpotifyTrackMatcher.ScoreCandidate(candidate, new SpotifyTrackMetadata("LUCØ", "Superstar", 210_000));
        Assert.IsTrue(match.AutoDownloadEligible, match.Reason);
        Assert.AreEqual(0d, match.DurationDifferenceSeconds);
    }

    [TestMethod]
    [DataRow("fixture-peer-é", 1U)]
    [DataRow("another-fixture-peer", Token)]
    public async Task DoesNotReturnResultsForAnUnrelatedPeerOrQuery(string expectedPeer, uint expectedToken)
    {
        var frame = Convert.FromHexString(ReferenceReply);
        using var wire = new MemoryStream([.. frame, .. frame]);
        Assert.IsNull(await SoulseekPeerSearchProtocol.ReadAsync(wire, expectedPeer, expectedToken, default));
        Assert.AreEqual((long)frame.Length, wire.Position);
        Assert.IsNotNull(await SoulseekPeerSearchProtocol.ReadAsync(wire, Peer, Token, default));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReadsLegacyRecordsWithNoPrivateTailAndHonoursTheLastDuplicateAttribute(bool obsoleteField)
    {
        const string path = @"Music\Night 🌙.mp3";
        using var wire = new MemoryStream(Frame(writer =>
        {
            WriteReplyHeader(writer, 1);
            WriteFileHeader(writer, 0, path, 9999);
            writer.Write(4U);
            writer.Write(0U);
            writer.Write(128U);
            writer.Write(0U);
            writer.Write(256U);
            writer.Write(1U);
            writer.Write(190U);
            writer.Write(999U);
            writer.Write(12U);
            WriteQueue(writer, slots: 0);
            if (obsoleteField) writer.Write(0U);
        }));

        var reply = await SoulseekPeerSearchProtocol.ReadAsync(wire, Peer, Token, default);

        Assert.IsNotNull(reply);
        Assert.IsFalse(reply.SlotsAvailable);
        CollectionAssert.AreEqual(new[] { new SoulseekPeerFile(path, 9999, 256, 190) }, reply.PublicFiles.ToArray());
    }

    [TestMethod]
    public async Task APrivateOnlyResponseOffersNoPublicCandidates()
    {
        using var wire = new MemoryStream(Frame(writer =>
        {
            WriteReplyHeader(writer, 0);
            WriteQueue(writer);
            writer.Write(0U);
            writer.Write(1U);
            WriteFileHeader(writer, 1, "Fixture private.mp3", 99);
            writer.Write(0U);
        }));
        var reply = await SoulseekPeerSearchProtocol.ReadAsync(wire, Peer, Token, default);
        Assert.IsNotNull(reply);
        Assert.HasCount(0, reply.PublicFiles);
    }

    [TestMethod]
    public async Task RejectsAFrameLengthAboveTheCompressedBudgetBeforeReadingItsBody()
    {
        using var wire = new MemoryStream(Convert.FromHexString("01001000"));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => SoulseekPeerSearchProtocol.ReadAsync(wire, Peer, Token, default));
        Assert.AreEqual(4L, wire.Position);
    }

    [TestMethod]
    public async Task AppliesTheDecodedByteBudgetBeforeParsingTheResponse()
    {
        // A reduced test budget lets us exercise the same guard with the ordinary reference frame.
        using var wire = new MemoryStream(Convert.FromHexString(ReferenceReply));
        var exception = await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            SoulseekPeerSearchProtocol.ReadAsync(wire, Peer, Token, default, decodedByteLimit: 64));
        StringAssert.Contains(exception.Message, "byte budget");
    }

    [TestMethod]
    [DataRow("bad trailer")]
    [DataRow("missing trailer")]
    [DataRow("extra compressed byte")]
    public async Task RejectsAnInvalidCompressedEnvelope(string fault)
    {
        var original = Convert.FromHexString(ReferenceReply);
        byte[] frame = fault switch
        {
            "missing trailer" => original[..^4],
            "extra compressed byte" => [.. original, 42],
            _ => original
        };
        if (fault == "bad trailer") frame[^1] ^= 1;
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)(frame.Length - sizeof(uint)));
        await VerifyInvalidAsync(frame);
    }

    [TestMethod]
    [DataRow("text length")]
    [DataRow("UTF-8")]
    [DataRow("public file count")]
    [DataRow("file marker")]
    [DataRow("attribute count")]
    [DataRow("slot flag")]
    [DataRow("private file count")]
    [DataRow("extra decoded byte")]
    public async Task RejectsMalformedOrOverBudgetFields(string field)
    {
        var packet = Frame(writer =>
        {
            switch (field)
            {
                case "text length":
                    writer.Write(uint.MaxValue);
                    return;
                case "UTF-8":
                    writer.Write(1U);
                    writer.Write((byte)0xFF);
                    return;
                case "public file count":
                    WriteReplyHeader(writer, 5001);
                    return;
                case "file marker":
                    WriteReplyHeader(writer, 1);
                    writer.Write((byte)2);
                    return;
                case "attribute count":
                    WriteReplyHeader(writer, 1);
                    WriteFileHeader(writer, 1, "Fixture.mp3", 42);
                    writer.Write(129U);
                    return;
            }

            WriteReplyHeader(writer, 0);
            WriteQueue(writer, slots: field == "slot flag" ? (byte)2 : (byte)1);
            writer.Write(0U);
            writer.Write(field == "private file count" ? 5001U : 0U);
            if (field == "extra decoded byte") writer.Write((byte)0);
        });
        await VerifyInvalidAsync(packet);
    }

    [TestMethod]
    public async Task RejectsAPartialOptionalTail()
    {
        using var wire = new MemoryStream(Frame(writer =>
        {
            WriteReplyHeader(writer, 0);
            WriteQueue(writer);
            writer.Write((byte)0);
        }));
        await Assert.ThrowsExactlyAsync<EndOfStreamException>(() => SoulseekPeerSearchProtocol.ReadAsync(wire, Peer, Token, default));
    }

    private static async Task VerifyInvalidAsync(byte[] frame)
    {
        using var wire = new MemoryStream(frame);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => SoulseekPeerSearchProtocol.ReadAsync(wire, Peer, Token, default));
    }

    private static byte[] Frame(Action<BinaryWriter> writePayload)
    {
        using var framed = new MemoryStream();
        using var header = new BinaryWriter(framed, Encoding.UTF8, leaveOpen: true);
        header.Write(0U);
        header.Write(9U);
        using (var zipped = new ZLibStream(framed, CompressionLevel.Fastest, leaveOpen: true))
        using (var payload = new BinaryWriter(zipped, Encoding.UTF8, leaveOpen: false))
            writePayload(payload);
        framed.Position = 0;
        header.Write((uint)(framed.Length - sizeof(uint)));
        return framed.ToArray();
    }

    private static void WriteReplyHeader(BinaryWriter writer, uint fileCount)
    {
        WriteText(writer, Peer);
        writer.Write(Token);
        writer.Write(fileCount);
    }

    private static void WriteFileHeader(BinaryWriter writer, byte marker, string path, ulong size)
    {
        writer.Write(marker);
        WriteText(writer, path);
        writer.Write(size);
        WriteText(writer, "");
    }

    private static void WriteQueue(BinaryWriter writer, byte slots = 1)
    {
        writer.Write(slots);
        writer.Write(0U);
        writer.Write(0U);
    }

    private static void WriteText(BinaryWriter writer, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        writer.Write((uint)bytes.Length);
        writer.Write(bytes);
    }
}
