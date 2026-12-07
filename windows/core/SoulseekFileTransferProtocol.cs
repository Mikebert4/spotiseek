namespace SpotifySeek.Native.Core;

internal static class SoulseekFileTransferProtocol
{
    private const uint TransferRequest = 40;
    private const uint TransferResponse = 41;
    private const uint QueueUpload = 43;
    private const uint UploadFailed = 46;
    private const uint UploadDenied = 50;
    private const int MaximumControlFrame = 1024 * 1024;

    public static Task WritePeerInitAsync(Stream wire, string localUser, CancellationToken cancellationToken) =>
        SoulseekWireWriter.WriteFrameAsync(wire, writer =>
        {
            writer.Write((byte)1);
            SoulseekWireWriter.WriteText(writer, localUser);
            SoulseekWireWriter.WriteText(writer, "P");
            writer.Write(0U);
        }, cancellationToken);

    public static Task WriteQueueUploadAsync(Stream wire, string remotePath, CancellationToken cancellationToken) =>
        SoulseekWireWriter.WriteFrameAsync(wire, writer =>
        {
            writer.Write(QueueUpload);
            SoulseekWireWriter.WriteText(writer, remotePath);
        }, cancellationToken);

    public static async Task<uint> ReadOfferAsync(Stream wire, string path, ulong size, CancellationToken cancellationToken)
    {
        while (true)
        {
            var body = await SoulseekWireReader.ReadFrameAsync(wire, sizeof(uint), MaximumControlFrame, cancellationToken)
                .ConfigureAwait(false);
            using var reader = new BinaryReader(new MemoryStream(body, writable: false));
            var code = reader.ReadUInt32();
            if (code is UploadDenied or UploadFailed && SoulseekWireReader.ReadText(reader) == path)
                throw new SoulseekPeerTransferException(SoulseekPeerFailure.Error, "The source could not upload the selected file.");
            if (code != TransferRequest) continue;
            if (reader.ReadUInt32() != 1) throw new InvalidDataException("Expected a peer upload request.");
            var token = reader.ReadUInt32();
            if (SoulseekWireReader.ReadText(reader) != path || reader.ReadUInt64() != size ||
                reader.BaseStream.Position != body.Length)
                throw new InvalidDataException("The upload offer does not match the selected file and size.");
            return token;
        }
    }

    public static Task WriteAllowedAsync(Stream wire, uint token, CancellationToken cancellationToken) =>
        SoulseekWireWriter.WriteFrameAsync(wire, writer =>
        {
            writer.Write(TransferResponse);
            writer.Write(token);
            writer.Write((byte)1);
        }, cancellationToken);

    public static Task WriteCallbackAsync(Stream wire, uint token, CancellationToken cancellationToken) =>
        SoulseekWireWriter.WriteFrameAsync(wire, writer =>
        {
            writer.Write((byte)0);
            writer.Write(token);
        }, cancellationToken);

    public static async Task ExpectFileTokenAsync(Stream wire, uint expectedToken, CancellationToken cancellationToken)
    {
        if (await SoulseekWireReader.ReadUInt32Async(wire, cancellationToken).ConfigureAwait(false) != expectedToken)
            throw new InvalidDataException("The file connection has the wrong transfer token.");
    }
}
