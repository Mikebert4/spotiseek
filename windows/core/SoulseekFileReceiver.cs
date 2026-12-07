namespace SpotifySeek.Native.Core;

internal static class SoulseekFileReceiver
{
    private const int BufferSize = 64 * 1024;

    // The caller has authenticated the transfer and selected the full destination path.
    public static Task<SpotifyDownloadFileStatus> ReceiveAsync(
        Stream wire, long length, string destination, SoulseekTransferBudget budget, Action<long>? progress,
        CancellationToken cancellationToken, SpotifyPartialFileJournal? journal = null, Action<Action>? commit = null,
        IReadOnlyList<string>? rejectedHashes = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);
        return SpotifySongFilePublisher.PublishAsync(destination, async (output, token) =>
        {
            budget.ThrowIfExpired();
            var buffer = new byte[BufferSize];
            long received = 0;
            while (received < length)
            {
                var remaining = length - received;
                var readLength = remaining < buffer.Length ? (int)remaining + 1 : buffer.Length;
                var count = await wire.ReadAsync(buffer.AsMemory(0, readLength), token).ConfigureAwait(false);
                if (count == 0) throw new EndOfStreamException("The source disconnected before the file was complete.");
                if (count > remaining) throw new InvalidDataException("The source sent more data than it advertised.");
                budget.ThrowIfExpired();
                await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                received += count;
                budget.RecordProgress(received);
                progress?.Invoke(received);
            }
        }, cancellationToken, commit is null ? budget.ThrowIfExpired : null, journal,
            commit is null ? null : publish => commit(() =>
            {
                budget.ThrowIfExpired();
                publish();
            }), rejectedHashes);
    }
}
