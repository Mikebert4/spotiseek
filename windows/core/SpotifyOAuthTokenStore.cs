using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SpotifySeek.Native.Core;

/// <summary>Stores OAuth tokens encrypted with CurrentUser DPAPI, keeping refresh tokens out of plaintext AppData.</summary>
public sealed class SpotifyOAuthTokenStore(string filename)
{
    private const int CurrentSchemaVersion = 1;

    public async Task<SpotifyOAuthToken?> LoadAsync(CancellationToken cancellationToken = default)
    {
        ValidatePath();
        if (!File.Exists(filename)) return null;
        var encrypted = await File.ReadAllBytesAsync(filename, cancellationToken).ConfigureAwait(false);
        byte[]? plaintext = null;
        try
        {
            plaintext = WindowsDpapi.Unprotect(encrypted);
            var saved = JsonSerializer.Deserialize<StoredToken>(plaintext);
            if (saved is null || saved.SchemaVersion != CurrentSchemaVersion ||
                string.IsNullOrWhiteSpace(saved.AccessToken) || string.IsNullOrWhiteSpace(saved.TokenType) ||
                !string.Equals(saved.TokenType, "Bearer", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Spotify's saved sign-in is invalid. Connect to Spotify again.");
            return new(saved.AccessToken, saved.RefreshToken, saved.ExpiresAt, saved.TokenType, saved.Scope ?? string.Empty);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Spotify's saved sign-in could not be read. Connect to Spotify again.", exception);
        }
        catch (Win32Exception exception)
        {
            throw new InvalidDataException("Spotify's saved sign-in could not be decrypted for this Windows account. Connect to Spotify again.", exception);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encrypted);
            if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public async Task SaveAsync(SpotifyOAuthToken token, CancellationToken cancellationToken = default)
    {
        ValidatePath();
        ArgumentNullException.ThrowIfNull(token);
        if (string.IsNullOrWhiteSpace(token.AccessToken) || !string.Equals(token.TokenType, "Bearer", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("A valid Spotify bearer token is required.", nameof(token));

        var plaintext = JsonSerializer.SerializeToUtf8Bytes(new StoredToken(
            CurrentSchemaVersion, token.AccessToken, token.RefreshToken, token.ExpiresAt, token.TokenType, token.Scope));
        byte[]? encrypted = null;
        var directory = Path.GetDirectoryName(Path.GetFullPath(filename))!;
        var temporary = Path.Combine(directory, Path.GetFileName(filename) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            encrypted = WindowsDpapi.Protect(plaintext);
            Directory.CreateDirectory(directory);
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                await stream.WriteAsync(encrypted, cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, filename, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            if (encrypted is not null) CryptographicOperations.ZeroMemory(encrypted);
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch (IOException) { }
        }
    }

    public Task ClearAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidatePath();
        if (File.Exists(filename)) File.Delete(filename);
        return Task.CompletedTask;
    }

    private void ValidatePath()
    {
        if (string.IsNullOrWhiteSpace(filename) || !Path.IsPathFullyQualified(filename))
            throw new ArgumentException("The Spotify token file path must be absolute.", nameof(filename));
    }

    private sealed record StoredToken(int SchemaVersion, string AccessToken, string? RefreshToken, DateTimeOffset ExpiresAt, string TokenType, string? Scope);

    private static class WindowsDpapi
    {
        private const uint UiForbidden = 0x1;
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("SpotifySeek native OAuth token cache v1");

        public static byte[] Protect(byte[] plaintext) => Transform(plaintext, protect: true);
        public static byte[] Unprotect(byte[] ciphertext) => Transform(ciphertext, protect: false);

        private static byte[] Transform(byte[] data, bool protect)
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("Spotify token protection requires Windows DPAPI.");
            var dataHandle = GCHandle.Alloc(data, GCHandleType.Pinned);
            var entropyHandle = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
            var input = new DataBlob(data.Length, dataHandle.AddrOfPinnedObject());
            var entropy = new DataBlob(Entropy.Length, entropyHandle.AddrOfPinnedObject());
            DataBlob output = default;
            try
            {
                var success = protect
                    ? CryptProtectData(ref input, null, ref entropy, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output)
                    : CryptUnprotectData(ref input, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output);
                if (!success) throw new Win32Exception(Marshal.GetLastWin32Error());
                var result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, result.Length);
                return result;
            }
            finally
            {
                if (output.Data != IntPtr.Zero) _ = LocalFree(output.Data);
                entropyHandle.Free();
                dataHandle.Free();
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob(int size, IntPtr data)
        {
            public int Size = size;
            public IntPtr Data = data;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptProtectData(ref DataBlob input, string? description, ref DataBlob entropy,
            IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);

        [DllImport("crypt32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, ref DataBlob entropy,
            IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);
    }
}
