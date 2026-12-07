using System.Globalization;
using System.Text.Json.Nodes;

namespace SpotifySeek.Native.Core;

internal sealed class SpotifyWrongVersionException(string code, string message) : IOException(message)
{
    public string Code { get; } = code;
}

internal sealed partial class SpotifyNativeDownloadHistory
{
    public async Task<string> ArchiveWrongVersionAsync(SpotifyNativeDownloadIdentity identity, SpotifyTrackSearchRequest request,
        string expectedRevision, CancellationToken cancellationToken, Action<Action> commit)
    {
        var directory = SpotifyNativeDownloadPaths.NormaliseParent(identity.Directory);
        var preference = request.PreferredFormat;
        var key = Key(identity.Uri, preference);
        using var playlistFolder = WindowsPartialFile.OpenArchiveDirectory(directory);
        var records = await ReadRecordsAsync(key, cancellationToken).ConfigureAwait(false);
        string original;
        using (var known = await FindFileAsync(directory, request with { Feedback = null }, records, includeElsewhere: false,
                   cancellationToken).ConfigureAwait(false))
        {
            if (known is null)
                throw new SpotifyWrongVersionException("FILE_CHANGED", "No completed song was found in this folder. Refresh the song list.");
            original = known.Stream.Name;
            if (ReadRevision(known.Stream, known.Stamp) != expectedRevision) throw FileChanged();
        }

        // The read-only lookup is advisory. Hold the exact non-reparse object exclusively while hashing, saving and moving it.
        await using var file = WindowsPartialFile.OpenSongForMove(original, 64 * 1024);
        var stamp = FileStamp.Read(file);
        if (ReadRevision(file, stamp) != expectedRevision) throw FileChanged();
        var hash = await SpotifySongFilePublisher.ReadHashAsync(file, cancellationToken).ConfigureAwait(false);
        if (FileStamp.Read(file) != stamp) throw FileChanged();
        var matched = records.FirstOrDefault(record => SamePath(RecordPath(record), original) && stamp.Matches(record));
        var source = matched is null ? null : ReadSource(matched);

        // A crash or failed feedback save before the rename leaves the original marked as rejected.
        // Retry checks the original revision again. A completed rename always has both durable records.
        await RecordRejectionAsync(key, original, stamp, source, cancellationToken, commit).ConfigureAwait(false);
        await MatchReviews.RejectVersionAsync(identity, preference, source, hash, cancellationToken, commit).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var archiveRoot = Path.Combine(WindowsPartialFile.ResolveOpenPath(playlistFolder), "Rejected versions");
        Directory.CreateDirectory(archiveRoot);
        using var root = WindowsPartialFile.OpenArchiveDirectory(archiveRoot);
        var folder = Path.Combine(WindowsPartialFile.ResolveOpenPath(root), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        using var archive = WindowsPartialFile.OpenArchiveDirectory(folder);
        // Keep all directory handles open during the supported absolute-path rename.
        var destination = Path.Combine(WindowsPartialFile.ResolveOpenPath(archive), Path.GetFileName(original));
        commit(() => WindowsPartialFile.Publish(file.SafeFileHandle, destination));
        return destination;
    }

    private async Task RecordRejectionAsync(string key, string path, FileStamp stamp, SoulseekTrackSource? source,
        CancellationToken cancellationToken, Action<Action> commit)
    {
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var previous = _tracks[key];
            var next = previous?.DeepClone() as JsonArray ?? new JsonArray();
            var record = next.OfType<JsonObject>().FirstOrDefault(item => SamePath(RecordPath(item), path));
            if (record is null)
            {
                record = new JsonObject { ["path"] = path };
                next.Add(record);
            }
            else if (!stamp.Matches(record))
            {
                record.Remove("source");
                record.Remove("match");
            }
            record["size"] = stamp.Size;
            record["mtimeMs"] = stamp.ModifiedMilliseconds;
            record["rejected"] = true;
            if (source is not null)
            {
                var signature = SpotifyTrackMatcher.Signature(source);
                foreach (var item in next.OfType<JsonObject>())
                    if (ReadSource(item) is { } candidate && SpotifyTrackMatcher.Signature(candidate) == signature)
                        item["rejected"] = true;
            }

            _tracks[key] = next;
            try
            {
                await SpotifySeekJsonState.WriteAsync(_filename, _document, JsonOptions, cancellationToken, commit).ConfigureAwait(false);
            }
            catch
            {
                if (previous is null) _tracks.Remove(key);
                else _tracks[key] = previous;
                throw;
            }
        }
        finally { _stateGate.Release(); }
    }

    private static string? ReadRevision(FileStream file, FileStamp stamp) =>
        WindowsPartialFile.ReadIdentity(file.SafeFileHandle) is { } identity
            ? string.Create(CultureInfo.InvariantCulture,
                $"{stamp.Revision}:{identity.Volume:X16}:{identity.FileIdLow:X16}:{identity.FileIdHigh:X16}:{identity.CreationTicks}")
            : null;

    private static SpotifyWrongVersionException FileChanged() =>
        new("FILE_CHANGED", "The local file has changed since this row was loaded. Refresh the song list before flagging it.");
}
