using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace SpotifySeek.Native.Tests.Transport;

internal sealed record SoulseekPeerFile(string RemotePath, ulong Size, uint? Bitrate, uint? DurationSeconds);

internal sealed record SoulseekPeerSearchReply(
    string Peer, uint Token, bool SlotsAvailable, uint UploadSpeed, uint QueuedUploads,
    IReadOnlyList<SoulseekPeerFile> PublicFiles);

// Offline protocol experiment. Its input is one already-established peer stream.
internal static class SoulseekPeerSearchProbe
{
    private const uint FileSearchResponse = 9;
    private const int ZlibEnvelopeBytes = 6;
    private const int MaximumDecodedBytes = 4 * 1024 * 1024;
    private const int MaximumTextBytes = 16 * 1024;
    private const int MaximumFiles = 5000;
    private const int MaximumAttributes = 128;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    public static async Task<SoulseekPeerSearchReply?> ReadAsync(
        Stream wire, string expectedPeer, uint expectedToken, CancellationToken cancellationToken,
        int decodedByteLimit = MaximumDecodedBytes)
    {
        if (decodedByteLimit is < 1 or > MaximumDecodedBytes)
            throw new ArgumentOutOfRangeException(nameof(decodedByteLimit));

        var frame = await SoulseekFrameReader.ReadAsync(wire, sizeof(uint) + ZlibEnvelopeBytes, cancellationToken);
        if (BinaryPrimitives.ReadUInt32LittleEndian(frame) != FileSearchResponse)
            throw new InvalidDataException("The peer sent an unexpected message type.");

        using var decoded = new MemoryStream();
        Inflate(frame, decoded, decodedByteLimit, cancellationToken);
        decoded.Position = 0;
        using var reader = new BinaryReader(decoded, Utf8);

        var peer = ReadText(reader);
        var token = reader.ReadUInt32();
        if (!string.Equals(peer, expectedPeer, StringComparison.Ordinal) || token != expectedToken)
            return null;

        var fileCount = ReadCount(reader, MaximumFiles);
        var files = new SoulseekPeerFile[fileCount];
        for (var index = 0; index < files.Length; index++)
            files[index] = ReadFile(reader);

        var slots = reader.ReadByte() switch
        {
            0 => false,
            1 => true,
            _ => throw new InvalidDataException("The peer sent an invalid slot flag.")
        };
        var speed = reader.ReadUInt32();
        var queued = reader.ReadUInt32();

        if (decoded.Position < decoded.Length)
        {
            _ = reader.ReadUInt32(); // Obsolete field, optional on earlier clients.
            if (decoded.Position < decoded.Length)
            {
                var privateCount = ReadCount(reader, MaximumFiles - fileCount);
                for (var index = 0; index < privateCount; index++) _ = ReadFile(reader);
            }
        }
        if (decoded.Position != decoded.Length)
            throw new InvalidDataException("The peer included data beyond the search response.");

        return new SoulseekPeerSearchReply(peer, token, slots, speed, queued, files);
    }

    private static SoulseekPeerFile ReadFile(BinaryReader reader)
    {
        // Version 1.1.0 of the existing Node client sends marker zero.
        if (reader.ReadByte() is not (0 or 1))
            throw new InvalidDataException("The peer sent an unknown file marker.");

        var remotePath = ReadText(reader);
        if (string.IsNullOrWhiteSpace(remotePath))
            throw new InvalidDataException("The peer sent an empty file path.");
        var size = reader.ReadUInt64();
        _ = ReadText(reader); // Historical extension field.
        var attributeCount = ReadCount(reader, MaximumAttributes);
        uint? bitrate = null;
        uint? duration = null;
        for (var index = 0; index < attributeCount; index++)
        {
            var attribute = reader.ReadUInt32();
            var value = reader.ReadUInt32();
            if (attribute == 0) bitrate = value == 0 ? null : value;
            if (attribute == 1) duration = value == 0 ? null : value;
        }

        return new SoulseekPeerFile(remotePath, size, bitrate, duration);
    }

    private static string ReadText(BinaryReader reader)
    {
        var length = ReadCount(reader, MaximumTextBytes);
        if (length > reader.BaseStream.Length - reader.BaseStream.Position)
            throw new InvalidDataException("The peer sent a truncated string.");
        try { return Utf8.GetString(reader.ReadBytes(length)); }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException("The peer sent a string that is invalid UTF-8.", exception);
        }
    }

    private static int ReadCount(BinaryReader reader, int maximum)
    {
        var value = reader.ReadUInt32();
        if (value > maximum)
            throw new InvalidDataException("The peer response exceeds its field budget.");
        return (int)value;
    }

    private static void Inflate(byte[] frame, MemoryStream decoded, int byteLimit, CancellationToken cancellationToken)
    {
        using var compressed = new MemoryStream(frame, sizeof(uint), frame.Length - sizeof(uint), writable: false);
        using var zlib = new ZLibStream(compressed, CompressionMode.Decompress);
        var buffer = new byte[16 * 1024];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = zlib.Read(buffer);
            if (read == 0) break;
            if (read > byteLimit - decoded.Length)
                throw new InvalidDataException("The decoded peer response exceeds its byte budget.");
            decoded.Write(buffer, 0, read);
        }

        // A truncated zlib stream can reach EOF without the inflater seeing its trailer.
        var expectedChecksum = BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(frame.Length - sizeof(uint)));
        if (Adler32(decoded.GetBuffer().AsSpan(0, (int)decoded.Length)) != expectedChecksum)
            throw new InvalidDataException("The peer response's zlib checksum is missing or invalid.");
    }

    private static uint Adler32(ReadOnlySpan<byte> data)
    {
        const uint modulus = 65521;
        uint a = 1, b = 0;
        foreach (var value in data)
        {
            a = (a + value) % modulus;
            b = (b + a) % modulus;
        }
        return (b << 16) | a;
    }
}
