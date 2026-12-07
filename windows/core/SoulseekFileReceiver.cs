namespace SpotifySeek.Native.Core;

internal enum SoulseekFileReceipt
{
    Downloaded,
    Exists,
}

internal static class SoulseekFileReceiver
{
    private const int BufferSize = 64 * 1024;

    public static bool ExistingDestination(string destination)
    {
        ValidateDestination(destination);
        try
        {
            var attributes = File.GetAttributes(destination);
            if (!attributes.HasFlag(FileAttributes.Directory) && new FileInfo(destination).Length > 0)
                return true;
            throw new IOException("The destination is empty or is not a song file.");
        }
        catch (FileNotFoundException) { return false; }
    }

    // The caller has authenticated the transfer and selected the full destination path.
    public static async Task<SoulseekFileReceipt> ReceiveAsync(
        Stream wire, long length, string destination, SoulseekTransferBudget budget, Action<long>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);
        cancellationToken.ThrowIfCancellationRequested();
        if (ExistingDestination(destination)) return SoulseekFileReceipt.Exists;
        budget.ThrowIfExpired();

        var partial = Path.Combine(Path.GetDirectoryName(destination)!, $".spotifyseek-{Guid.NewGuid():N}.partial");
        var ownsPartial = false;
        try
        {
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                ownsPartial = true;
                var buffer = new byte[BufferSize];
                long received = 0;
                while (received < length)
                {
                    var remaining = length - received;
                    var readLength = remaining < buffer.Length ? (int)remaining + 1 : buffer.Length;
                    var count = await wire.ReadAsync(buffer.AsMemory(0, readLength), cancellationToken).ConfigureAwait(false);
                    if (count == 0) throw new EndOfStreamException("The source disconnected before the file was complete.");
                    if (count > remaining) throw new InvalidDataException("The source sent more data than it advertised.");
                    budget.ThrowIfExpired();
                    await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                    received += count;
                    budget.RecordProgress(received);
                    progress?.Invoke(received);
                }
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            budget.ThrowIfExpired();
            try { File.Move(partial, destination, overwrite: false); }
            catch (IOException) when (ExistingDestination(destination)) { return SoulseekFileReceipt.Exists; }
            ownsPartial = false;
            return SoulseekFileReceipt.Downloaded;
        }
        finally
        {
            if (ownsPartial) File.Delete(partial);
        }
    }

    private static void ValidateDestination(string destination)
    {
        if (!Path.IsPathFullyQualified(destination) || string.IsNullOrEmpty(Path.GetFileName(destination)))
            throw new ArgumentException("The destination must be an absolute file path.", nameof(destination));
    }
}
