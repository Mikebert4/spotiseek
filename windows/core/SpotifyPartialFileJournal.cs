using System.Text.Json;

namespace SpotifySeek.Native.Core;

internal readonly record struct SpotifyPartialRecovery(int Removed, int Pending);

// The owning history session holds the exclusive data-root lease during recovery and publication.
internal sealed class SpotifyPartialFileJournal(string dataRoot)
{
    private const int MaximumRecordBytes = 256 * 1024;
    private const int Version = 1;
    private readonly string _directory = Path.Combine(dataRoot, "native-partials");

    public static string PartialName(Guid id) => $".spotifyseek-{id:N}.partial";

    public async Task<Registration> RegisterAsync(Guid id, string partial, WindowsPartialIdentity identity,
        CancellationToken cancellationToken)
    {
        if (!identity.IsValid || !string.Equals(Path.GetFileName(partial), PartialName(id), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Only an owned song partial can be registered.", nameof(partial));
        Directory.CreateDirectory(_directory);
        if (File.GetAttributes(_directory).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("The native partial journal must use an ordinary directory.");
        var marker = Path.Combine(_directory, $"{id:N}.json");
        var temporary = marker + ".tmp";
        var record = new Record(Version, partial, identity);
        var stream = WindowsPartialFile.CreateNew(temporary, 4096);
        try
        {
            await JsonSerializer.SerializeAsync(stream, record, cancellationToken: cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            stream.Flush(flushToDisk: true);
            cancellationToken.ThrowIfCancellationRequested();
            WindowsPartialFile.Publish(stream.SafeFileHandle, marker);
            return new Registration(stream);
        }
        catch
        {
            WindowsPartialFile.MarkForDeletion(stream.SafeFileHandle);
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public SpotifyPartialRecovery Recover()
    {
        if (!Directory.Exists(_directory)) return default;
        if (File.GetAttributes(_directory).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("The native partial journal must use an ordinary directory.");
        var removed = 0;
        var pending = 0;
        foreach (var marker in Directory.EnumerateFiles(_directory, "*.json"))
        {
            using var handle = WindowsPartialFile.OpenForRecovery(marker, readContents: true, out var missing);
            if (handle.IsInvalid)
            {
                if (!missing) pending++;
                continue;
            }
            using var input = new FileStream(handle, FileAccess.Read);
            var record = ReadRecord(input, marker);
            if (record is null)
            {
                pending++;
                continue;
            }
            var result = WindowsPartialFile.Remove(record.Path, record.Identity);
            if (result == PartialRemoval.Removed) removed++;
            if (result == PartialRemoval.Pending || !WindowsPartialFile.MarkForDeletion(handle)) pending++;
        }
        return new(removed, pending);
    }

    private static Record? ReadRecord(FileStream input, string marker)
    {
        if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(marker), "N", out var id)) return null;
        try
        {
            if (File.GetAttributes(input.SafeFileHandle).HasFlag(FileAttributes.ReparsePoint)) return null;
            if (input.Length is 0 or > MaximumRecordBytes) return null;
            var record = JsonSerializer.Deserialize<Record>(input);
            if (record is not { Schema: Version } || !record.Identity.IsValid || !Path.IsPathFullyQualified(record.Path) ||
                record.Path.StartsWith(@"\\.\", StringComparison.Ordinal) ||
                record.Path.StartsWith(@"\\?\GLOBALROOT\", StringComparison.OrdinalIgnoreCase) ||
                Path.GetFullPath(record.Path) != record.Path ||
                !string.Equals(Path.GetFileName(record.Path), PartialName(id), StringComparison.OrdinalIgnoreCase))
                return null;
            return record;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    internal sealed record Record(int Schema, string Path, WindowsPartialIdentity Identity);

    internal sealed class Registration(FileStream stream) : IDisposable
    {
        public void Retire() => WindowsPartialFile.MarkForDeletion(stream.SafeFileHandle);
        public void Dispose() => stream.Dispose();
    }
}
