using System.IO.Pipes;
using System.ComponentModel;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SpotifySeek.Native.Core;

/// <summary>One private connection namespace for a native app and its supervised worker.</summary>
public sealed class SpotifyWorkerPipeSession
{
    public const string NameVariable = "SPOTIFYSEEK_PIPE_NAME";
    public const string KeyVariable = "SPOTIFYSEEK_PIPE_KEY";
    public const string KeyHeader = "X-SpotifySeek-Worker-Key";

    public string Name { get; } = "SpotifySeek-" + Guid.NewGuid().ToString("N");
    private readonly string _key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    public void ConfigureChild(IDictionary<string, string?> environment, ICollection<string> sensitiveValues)
    {
        environment[NameVariable] = Name;
        environment[KeyVariable] = _key;
        sensitiveValues.Add(_key);
    }

    public HttpClient CreateClient()
    {
        var workerUri = SpotifyWorkerApiClient.WorkerRoot;
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            UseCookies = false,
            AllowAutoRedirect = false,
            MaxConnectionsPerServer = 4,
            ConnectTimeout = TimeSpan.FromSeconds(2),
            ConnectCallback = async (context, token) =>
            {
                if (context.DnsEndPoint.Host != workerUri.Host || context.DnsEndPoint.Port != workerUri.Port)
                    throw new HttpRequestException("The worker connection requires its private endpoint.");

                return await AcceptWorkerAsync(token).ConfigureAwait(false);
            }
        };
        var client = new HttpClient(handler)
        {
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
            // Worker mutations can include slow filesystem work. Each operation owns its cancellation.
            Timeout = Timeout.InfiniteTimeSpan
        };
        client.DefaultRequestHeaders.Add(KeyHeader, _key);
        return client;
    }

    private async Task<Stream> AcceptWorkerAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The worker requires Windows named pipes.");
        var security = new PipeSecurity();
        var logonSid = ReadLogonSid();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(logonSid, PipeAccessRights.FullControl, AccessControlType.Allow));

        var pipe = NamedPipeServerStreamAcl.Create(Name, PipeDirection.InOut, 4, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 0, 0, security);
        try
        {
            await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
            var expected = Encoding.ASCII.GetBytes(_key + "\n");
            var proof = new byte[expected.Length];
            await pipe.ReadExactlyAsync(proof, cancellationToken).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(expected, proof))
                throw new IOException("The process that connected to the worker pipe could not authenticate.");
            return pipe;
        }
        catch
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private static SecurityIdentifier ReadLogonSid()
    {
        const int tokenLogonSid = 28;
        const int insufficientBuffer = 122;
        using var identity = WindowsIdentity.GetCurrent();
        // WindowsIdentity.Groups omits the special logon SID used by this DACL.
        GetTokenInformation(identity.AccessToken, tokenLogonSid, IntPtr.Zero, 0, out var bytes);
        if (Marshal.GetLastWin32Error() != insufficientBuffer || bytes < Marshal.SizeOf<TokenLogonGroup>())
            throw new Win32Exception("The app could not read the Windows logon information.");
        var buffer = Marshal.AllocHGlobal(bytes);
        try
        {
            if (!GetTokenInformation(identity.AccessToken, tokenLogonSid, buffer, bytes, out _))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "The app could not read the current Windows logon.");
            var group = Marshal.PtrToStructure<TokenLogonGroup>(buffer);
            if (group.GroupCount != 1 || group.Sid == IntPtr.Zero || (group.Attributes & 0xC0000000) != 0xC0000000)
                throw new InvalidOperationException("The Windows token did not contain a logon SID.");
            return new SecurityIdentifier(group.Sid);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenLogonGroup
    {
        public uint GroupCount;
        public IntPtr Sid;
        public uint Attributes;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass,
        IntPtr information, int informationLength, out int returnLength);
}
