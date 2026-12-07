using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace SpotifySeek.Native.Tests.Transport;

public sealed partial class SoulseekSearchSessionTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task DriveWinUiNativeEngineFixture()
    {
        if (!TestContext.Properties.TryGetValue("WinUiEngineFixtureRoot", out var path) || path is not string root)
        {
            Assert.ThrowsExactly<InvalidOperationException>(() => ValidateDesktopFixtureRoot(Path.GetTempPath()));
            return;
        }

        ValidateDesktopFixtureRoot(root);
        await using var fixture = new SearchFixture(timeout: TimeSpan.FromSeconds(65));
        using var uploader = new TcpListener(IPAddress.Loopback, 0);
        uploader.Start();
        var portPath = Path.Combine(root, "engine-port.txt");
        await File.WriteAllTextAsync(portPath + ".tmp", fixture.Port.ToString(), fixture.Deadline);
        File.Move(portPath + ".tmp", portPath);
        await fixture.ReceiveDesktopLoginAsync();
        await ServeSongAsync("Ready", complete: true);
        await ServeSongAsync("Held", complete: false);
        await fixture.ExpectClosedAsync(fixture.ServerWire);

        async Task ServeSongAsync(string title, bool complete)
        {
            var sent = await fixture.ReadSearchAsync();
            Assert.AreEqual($"Fixture Artist {title} fixture song", sent.Query);
            var remotePath = $@"Music\Fixture Artist - {title} fixture song.mp3";
            using (var results = await fixture.OpenPeerAsync())
            {
                await fixture.SendResultAsync(results, sent.Token, remotePath);
                await fixture.FinishPeerAsync(results);
            }

            await fixture.ExpectAddressQueryAsync();
            await fixture.SendPeerAddressAsync((IPEndPoint)uploader.LocalEndpoint);
            using var control = new PeerSocket(await uploader.AcceptSocketAsync(fixture.Deadline));
            await fixture.ExpectPeerInitAsync(control.Wire, "fixture", "P");
            await fixture.ExpectQueueUploadAsync(control.Wire, remotePath);
            var transferToken = complete ? 101U : 102U;
            await fixture.SendOfferAsync(control.Wire, remotePath, transferToken, 8);
            await fixture.ExpectAllowedAsync(control.Wire, transferToken);

            using var file = await fixture.OpenPeerAsync("F");
            var rawToken = new byte[sizeof(uint)];
            BinaryPrimitives.WriteUInt32LittleEndian(rawToken, transferToken);
            await file.Wire.WriteAsync(rawToken, fixture.Deadline);
            var offset = new byte[sizeof(ulong)];
            await file.Wire.ReadExactlyAsync(offset, fixture.Deadline);
            CollectionAssert.AreEqual(new byte[sizeof(ulong)], offset);

            var payload = new byte[] { 3, 4, 8, 9, 15, 16, 23, 42 };
            await file.Wire.WriteAsync(payload.AsMemory(0, complete ? payload.Length : 3), fixture.Deadline);
            await fixture.ExpectClosedAsync(file.Wire);
            await fixture.ExpectClosedAsync(control.Wire);
        }
    }

    private static void ValidateDesktopFixtureRoot(string root)
    {
        const string prefix = "SpotifySeek-native-smoke-";
        var relative = Path.GetRelativePath(Path.GetTempPath(), root);
        var data = Path.Combine(root, "data");
        var marker = Path.Combine(data, "native-engine-fixture.txt");
        if (!relative.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParseExact(relative[prefix.Length..], "N", out _) ||
            !Directory.Exists(root) || !Directory.Exists(data) ||
            (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0 ||
            (File.GetAttributes(data) & FileAttributes.ReparsePoint) != 0 ||
            !File.Exists(marker) || (File.GetAttributes(marker) & FileAttributes.ReparsePoint) != 0 ||
            File.ReadAllText(marker).Trim() != "synthetic only")
            throw new InvalidOperationException("The desktop fixture requires an isolated and marked data directory.");
    }
}
