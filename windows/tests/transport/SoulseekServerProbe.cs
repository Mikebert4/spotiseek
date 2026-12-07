using System.Net;
using System.Net.Sockets;
using SpotifySeek.Native.Core;

namespace SpotifySeek.Native.Tests.Transport;

internal static class SoulseekServerProbe
{
    public static async Task<bool> SendSearchAfterLoginAsync(
        IPEndPoint server, string user, string password, uint majorVersion, uint minorVersion,
        uint token, string query, CancellationToken cancellationToken)
    {
        if (!IPAddress.IsLoopback(server.Address))
            throw new ArgumentException("The transport probe is limited to loopback fixtures.", nameof(server));
        using var client = new TcpClient(server.AddressFamily);
        await client.ConnectAsync(server, cancellationToken);
        using var wire = client.GetStream();
        await SoulseekServerProtocol.WriteLoginAsync(wire, user, password, majorVersion, minorVersion, cancellationToken);
        if (!await ReadLoginResultAsync(wire, cancellationToken)) return false;
        await SoulseekServerProtocol.WriteSearchAsync(wire, token, query, cancellationToken);
        return true;
    }

    internal static async Task<bool> ReadLoginResultAsync(Stream wire, CancellationToken cancellationToken) =>
        (await SoulseekServerProtocol.ReadLoginResultAsync(wire, cancellationToken)).Accepted;
}
