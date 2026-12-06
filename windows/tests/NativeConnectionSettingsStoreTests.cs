using System.Text;
using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests;

[TestClass]
public sealed class NativeConnectionSettingsStoreTests
{
    [TestMethod]
    public async Task EmptyStoreAllowsFirstRunThenPersistsValidSettingsOnlyForTheCurrentWindowsUser()
    {
        using var fixture = new Fixture();
        Assert.IsNull(await fixture.Store.LoadAsync());
        Assert.AreEqual(0, fixture.Legacy.Reads);
        Assert.ThrowsExactly<ArgumentException>(() => new NativeConnectionSettings(" ", "fixture-user", "fixture-password"));
        Assert.ThrowsExactly<ArgumentException>(() => new NativeConnectionSettings("fixture-client", "fixture-user", "fixture\0password"));
        await fixture.Store.SaveAsync(new(" fixture-client ", " fixture-user ", " fixture-password "));

        var encrypted = await File.ReadAllBytesAsync(fixture.Paths.NativeConnectionSettings);
        foreach (var value in new[] { "fixture-client", "fixture-user", "fixture-password" })
            Assert.IsFalse(Encoding.UTF8.GetString(encrypted).Contains(value, StringComparison.Ordinal));

        var loaded = await new NativeConnectionSettingsStore(fixture.Paths, fixture.Legacy).LoadAsync();
        Assert.IsNotNull(loaded);
        Assert.AreEqual("fixture-client", loaded.SpotifyClientId);
        Assert.AreEqual("fixture-user", loaded.SoulseekUser);
        Assert.AreEqual(" fixture-password ", loaded.SoulseekPassword);
        CollectionAssert.AreEquivalent(new[] { "SLSK_USER", "SLSK_PW" }, loaded.GetWorkerCredentials().Keys.ToArray());
        Assert.AreEqual(0, fixture.Legacy.Reads);
    }

    [TestMethod]
    public async Task PrefersNativeSettingsAndKeepsLegacyFallbackFileIntact()
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(fixture.Paths.EncryptedCredentials, "fixture legacy content");
        Assert.AreEqual("fixture-legacy-client", (await fixture.Store.LoadAsync())?.SpotifyClientId);
        Assert.AreEqual(1, fixture.Legacy.Reads);
        Assert.IsFalse(File.Exists(fixture.Paths.NativeConnectionSettings));

        await fixture.Store.SaveAsync(new("fixture-new-client", "fixture-user", "fixture-password"));
        Assert.AreEqual("fixture-new-client", (await fixture.Store.LoadAsync())?.SpotifyClientId);
        Assert.AreEqual(1, fixture.Legacy.Reads);
        Assert.AreEqual("fixture legacy content", await File.ReadAllTextAsync(fixture.Paths.EncryptedCredentials));
    }

    [TestMethod]
    public async Task FailedSavePreservesOldSettingsAndCorruptFileDoesNotSilentlyUseLegacyCredentials()
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(fixture.Paths.EncryptedCredentials, "fixture legacy content");
        await fixture.Store.SaveAsync(new("fixture-client", "fixture-user", "fixture-password"));
        var before = await File.ReadAllBytesAsync(fixture.Paths.NativeConnectionSettings);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            () => fixture.Store.SaveAsync(new("fixture-replacement", "fixture-user", "fixture-password"), cancelled.Token));
        CollectionAssert.AreEqual(before, await File.ReadAllBytesAsync(fixture.Paths.NativeConnectionSettings));
        Assert.AreEqual(0, Directory.GetFiles(fixture.Paths.Root, "*.tmp").Length);

        before[^1] ^= 1;
        await File.WriteAllBytesAsync(fixture.Paths.NativeConnectionSettings, before);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => fixture.Store.LoadAsync());
        Assert.AreEqual(0, fixture.Legacy.Reads);
    }

    private sealed class Fixture : IDisposable
    {
        public SpotifySeekDataPaths Paths { get; } = SpotifySeekDataPaths.FromArguments(
            Path.Combine(Path.GetTempPath(), $"SpotifySeek-connection-test-{Guid.NewGuid():N}"));
        public LegacyReader Legacy { get; } = new();
        public NativeConnectionSettingsStore Store => new(Paths, Legacy);

        public Fixture() => Directory.CreateDirectory(Paths.Root);

        public void Dispose() => Directory.Delete(Path.GetDirectoryName(Paths.Root)!, recursive: true);
    }

    private sealed class LegacyReader : ICredentialReader
    {
        public int Reads { get; private set; }

        public Task<IReadOnlyDictionary<string, string>> ReadAsync(string settingsPath, CancellationToken cancellationToken = default)
        {
            Reads++;
            return Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>
            {
                ["SPOTIFY_CLIENT_ID"] = "fixture-legacy-client",
                ["SLSK_USER"] = "fixture-user",
                ["SLSK_PW"] = "fixture-password"
            });
        }
    }
}
