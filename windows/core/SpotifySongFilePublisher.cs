namespace SpotifySeek.Native.Core;

internal enum SpotifyDownloadFileStatus
{
    Downloaded,
    Exists,
    Copied,
    ExistsElsewhere
}

internal static class SpotifySongFilePublisher
{
    private const int BufferSize = 64 * 1024;

    public static bool ExistingDestination(string destination)
    {
        if (!Path.IsPathFullyQualified(destination) || string.IsNullOrEmpty(Path.GetFileName(destination)))
            throw new ArgumentException("The destination must be an absolute file path.", nameof(destination));
        try
        {
            var attributes = File.GetAttributes(destination);
            if (!attributes.HasFlag(FileAttributes.Directory) && new FileInfo(destination).Length > 0) return true;
            throw new IOException("The destination is empty or is not a song file.");
        }
        catch (FileNotFoundException) { return false; }
    }

    public static async Task<SpotifyDownloadFileStatus> PublishAsync(
        string destination, Func<FileStream, CancellationToken, Task> write,
        CancellationToken cancellationToken, Action? beforeCommit = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ExistingDestination(destination)) return SpotifyDownloadFileStatus.Exists;
        var partial = Path.Combine(Path.GetDirectoryName(destination)!, $".spotifyseek-{Guid.NewGuid():N}.partial");
        var ownsPartial = false;
        try
        {
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                ownsPartial = true;
                await write(output, cancellationToken).ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            beforeCommit?.Invoke();
            try { File.Move(partial, destination, overwrite: false); }
            catch (IOException) when (ExistingDestination(destination)) { return SpotifyDownloadFileStatus.Exists; }
            ownsPartial = false;
            return SpotifyDownloadFileStatus.Downloaded;
        }
        finally
        {
            if (ownsPartial) File.Delete(partial);
        }
    }
}
