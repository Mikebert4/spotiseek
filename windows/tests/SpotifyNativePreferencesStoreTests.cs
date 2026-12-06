using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests;

[TestClass]
public sealed class SpotifyNativePreferencesStoreTests
{
    [TestMethod]
    public async Task MissingFileUsesTheEstablishedMp3AndCopyDefaults()
    {
        var root = NewTemporaryDirectory();
        try
        {
            var preferences = await new SpotifyNativePreferencesStore(Path.Combine(root, "native-preferences.json")).LoadAsync();
            Assert.AreEqual(".mp3", preferences.FileTypePreference);
            Assert.AreEqual("copy", preferences.ExistingAction);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public async Task SavesAndReloadsNativeChoicesWithoutTouchingWorkerSettings()
    {
        var root = NewTemporaryDirectory();
        try
        {
            var workerSettings = Path.Combine(root, "download-settings.json");
            await File.WriteAllTextAsync(workerSettings, "synthetic-worker-settings");
            var before = await File.ReadAllBytesAsync(workerSettings);
            var store = new SpotifyNativePreferencesStore(Path.Combine(root, "native-preferences.json"));
            await store.SaveAsync(new(".flac", "skip"));
            var result = await store.LoadAsync();

            Assert.AreEqual(".flac", result.FileTypePreference);
            Assert.AreEqual("skip", result.ExistingAction);
            CollectionAssert.AreEqual(before, await File.ReadAllBytesAsync(workerSettings));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public async Task InvalidFileIsReportedAndPreservedForRecovery()
    {
        var root = NewTemporaryDirectory();
        try
        {
            var path = Path.Combine(root, "native-preferences.json");
            const string invalid = "{ invalid preferences";
            await File.WriteAllTextAsync(path, invalid);
            var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => new SpotifyNativePreferencesStore(path).LoadAsync());
            Assert.IsTrue(error.Message.Contains("left unchanged", StringComparison.Ordinal));
            Assert.AreEqual(invalid, await File.ReadAllTextAsync(path));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public async Task RejectsUnknownFormatsAndActionsWithoutReplacingSavedPreferences()
    {
        var root = NewTemporaryDirectory();
        try
        {
            var path = Path.Combine(root, "native-preferences.json");
            var store = new SpotifyNativePreferencesStore(path);
            await store.SaveAsync(new(".mp3", "copy"));
            var before = await File.ReadAllBytesAsync(path);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => store.SaveAsync(new(".wav", "copy")));
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => store.SaveAsync(new(".mp3", "overwrite")));
            CollectionAssert.AreEqual(before, await File.ReadAllBytesAsync(path));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static string NewTemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "SpotifySeek-native-preferences-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
