using System.Security.Cryptography;

namespace SpotifySeek.Native.Core;

internal enum SpotifyDownloadFileStatus
{
    Downloaded,
    Exists,
    Copied,
    Skipped,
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
        CancellationToken cancellationToken, Action? beforeCommit = null, SpotifyPartialFileJournal? journal = null,
        Action<Action>? commit = null, IReadOnlyList<string>? rejectedHashes = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ExistingDestination(destination)) return SpotifyDownloadFileStatus.Exists;
        var id = Guid.NewGuid();
        var partial = Path.Combine(Path.GetDirectoryName(destination)!, SpotifyPartialFileJournal.PartialName(id));
        var published = false;
        var deleteOnClose = false;
        SpotifyPartialFileJournal.Registration? registration = null;
        try
        {
            await using var output = WindowsPartialFile.CreateNew(partial, BufferSize);
            try
            {
                if (journal is not null)
                {
                    var identity = WindowsPartialFile.ReadIdentity(output.SafeFileHandle)
                        ?? throw new IOException("Windows could not identify the new partial for crash recovery.");
                    registration = await journal.RegisterAsync(id, partial, identity, cancellationToken).ConfigureAwait(false);
                }
                await write(output, cancellationToken).ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                if (await IsRejectedContentAsync(output, rejectedHashes, cancellationToken).ConfigureAwait(false))
                    throw new SoulseekPeerTransferException(SoulseekPeerFailure.RejectedContent,
                        "This audio was previously marked as the wrong version.");
                output.Flush(flushToDisk: true);
                beforeCommit?.Invoke();
                try
                {
                    if (commit is not null) commit(Publish);
                    else Publish();
                    return SpotifyDownloadFileStatus.Downloaded;
                }
                catch (IOException) when (ExistingDestination(destination)) { return SpotifyDownloadFileStatus.Exists; }

                void Publish()
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    WindowsPartialFile.Publish(output.SafeFileHandle, destination);
                    published = true;
                }
            }
            finally
            {
                if (!published) deleteOnClose = WindowsPartialFile.MarkForDeletion(output.SafeFileHandle);
            }
        }
        finally
        {
            using (registration)
            {
                if (published || deleteOnClose) registration?.Retire();
            }
        }
    }

    public static async Task<bool> IsRejectedContentAsync(FileStream file, IReadOnlyList<string>? hashes,
        CancellationToken cancellationToken)
    {
        if (hashes is not { Count: > 0 }) return false;
        var hash = await ReadHashAsync(file, cancellationToken).ConfigureAwait(false);
        return hashes.Contains(hash, StringComparer.OrdinalIgnoreCase);
    }

    public static async Task<string> ReadHashAsync(FileStream file, CancellationToken cancellationToken)
    {
        var position = file.Position;
        try
        {
            file.Position = 0;
            return Convert.ToHexStringLower(await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false));
        }
        finally { file.Position = position; }
    }
}
