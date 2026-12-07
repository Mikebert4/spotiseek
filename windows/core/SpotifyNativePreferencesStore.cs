using System.Text.Json;

namespace SpotifySeek.Native.Core;

public sealed record SpotifyNativePreferences(string FileTypePreference = ".mp3", string ExistingAction = "copy");
public sealed record SpotifyDownloadOptions(string FileTypePreference, string ExistingAction, int ParallelDownloads);

/// <summary>Stores native-only choices separately from the frozen Node settings schema.</summary>
public sealed class SpotifyNativePreferencesStore(string path)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly HashSet<string> Formats = new(StringComparer.Ordinal) { ".mp3", ".flac", ".m4a", ".aiff" };
    private static readonly HashSet<string> ExistingActions = new(StringComparer.Ordinal) { "copy", "skip", "download" };

    public async Task<SpotifyNativePreferences> LoadAsync(CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path)) return new();
        try
        {
            await using var stream = File.OpenRead(path);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("version", out var version) ||
                version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var fileVersion) || fileVersion != 1)
                throw new InvalidDataException("The native settings file has an unsupported version. It has been left unchanged.");
            var preferences = new SpotifyNativePreferences(ReadString(root, "fileTypePreference"), ReadString(root, "existingAction"));
            Validate(preferences);
            return preferences;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The native settings file is unreadable. It has been left unchanged.", exception);
        }
    }

    public async Task SaveAsync(SpotifyNativePreferences preferences, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        Validate(preferences);
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var temporaryPath = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
                await JsonSerializer.SerializeAsync(stream, new { version = 1, preferences.FileTypePreference, preferences.ExistingAction }, JsonOptions, cancellationToken).ConfigureAwait(false);
            File.Move(temporaryPath, fullPath, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporaryPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static string ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.String ? node.GetString() ?? string.Empty : string.Empty;

    internal static void Validate(SpotifyNativePreferences preferences)
    {
        if (!Formats.Contains(preferences.FileTypePreference))
            throw new InvalidDataException("The native audio format setting is invalid. It has been left unchanged.");
        if (!ExistingActions.Contains(preferences.ExistingAction))
            throw new InvalidDataException("The native existing-file setting is invalid. It has been left unchanged.");
    }
}
