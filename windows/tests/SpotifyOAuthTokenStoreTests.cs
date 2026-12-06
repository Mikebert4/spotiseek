using System.Text;
using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests;

[TestClass]
public sealed class SpotifyOAuthTokenStoreTests
{
    [TestMethod]
    public async Task RoundTripsTokensEncryptedAndClearRemovesOnlyTheTokenFile()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("The Spotify token store uses Windows DPAPI.");
        var root = Path.Combine(Path.GetTempPath(), "SpotifySeek-token-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var tokenPath = Path.Combine(root, "spotify-token.dat");
        var unrelated = Path.Combine(root, "music-fixture.mp3");
        await File.WriteAllTextAsync(unrelated, "keep");
        var store = new SpotifyOAuthTokenStore(tokenPath);
        var expected = new SpotifyOAuthToken("synthetic-access-value", "synthetic-refresh-value",
            DateTimeOffset.UtcNow.AddMinutes(55), "Bearer", "playlist-read-private user-library-read");
        try
        {
            Assert.IsNull(await store.LoadAsync());
            await store.SaveAsync(expected);
            Assert.IsTrue(File.Exists(tokenPath));
            var encrypted = await File.ReadAllBytesAsync(tokenPath);
            var diskText = Encoding.UTF8.GetString(encrypted);
            Assert.IsFalse(diskText.Contains(expected.AccessToken, StringComparison.Ordinal));
            Assert.IsFalse(diskText.Contains(expected.RefreshToken!, StringComparison.Ordinal));

            var loaded = await store.LoadAsync();
            Assert.IsNotNull(loaded);
            Assert.AreEqual(expected.AccessToken, loaded.AccessToken);
            Assert.AreEqual(expected.RefreshToken, loaded.RefreshToken);
            Assert.AreEqual(expected.TokenType, loaded.TokenType);
            Assert.AreEqual(expected.Scope, loaded.Scope);
            Assert.AreEqual(expected.ExpiresAt, loaded.ExpiresAt);

            Assert.IsNull(await store.LoadAsync(clientId: "fixture-client"));
            await store.SaveAsync(expected, clientId: "fixture-client");
            Assert.IsNull(await store.LoadAsync(clientId: "other-fixture-client"));
            Assert.AreEqual(expected.AccessToken, (await store.LoadAsync(clientId: "fixture-client"))?.AccessToken);
            Assert.IsTrue(File.Exists(tokenPath), "A client mismatch leaves the encrypted cache on disk.");

            await store.ClearAsync();
            Assert.IsNull(await store.LoadAsync());
            Assert.IsTrue(File.Exists(unrelated));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task RejectsCorruptOrWronglyProtectedTokenDataWithoutReturningItsContents()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("The Spotify token store uses Windows DPAPI.");
        var root = Path.Combine(Path.GetTempPath(), "SpotifySeek-token-corrupt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var tokenPath = Path.Combine(root, "spotify-token.dat");
        try
        {
            await File.WriteAllTextAsync(tokenPath, "synthetic-not-encrypted");
            var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => new SpotifyOAuthTokenStore(tokenPath).LoadAsync());
            Assert.IsFalse(error.Message.Contains("synthetic-not-encrypted", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
