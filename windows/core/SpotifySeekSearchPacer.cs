using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SpotifySeek.Native.Core;

public sealed record SpotifySeekSearchPolicySnapshot(
    long IntervalMilliseconds,
    long NextStartAt,
    long? PausedUntil,
    string PauseReason);

/// <summary>Serialises Soulseek search starts and persists cooldowns across app restarts.</summary>
public sealed class SpotifySeekSearchPacer : IDisposable
{
    public const long DefaultIntervalMilliseconds = 8_000;
    private const long MaximumSafeInteger = 9_007_199_254_740_991;

    private readonly object gate = new();
    private readonly Func<long> now;
    private readonly string? filename;
    private Mutex? policyMutex;
    private long nextStartAt;
    private long pausedUntil;
    private string pauseReason = string.Empty;
    private bool disposed;

    public SpotifySeekSearchPacer(
        string? filename = null,
        long intervalMilliseconds = DefaultIntervalMilliseconds,
        Func<long>? unixMillisecondsNow = null)
    {
        if (intervalMilliseconds <= 0 || intervalMilliseconds > MaximumSafeInteger)
            throw new ArgumentOutOfRangeException(nameof(intervalMilliseconds));

        this.filename = filename is null ? null : Path.GetFullPath(filename);
        IntervalMilliseconds = intervalMilliseconds;
        now = unixMillisecondsNow ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        if (this.filename is not null)
        {
            policyMutex = new Mutex(initiallyOwned: false, CreateMutexName(this.filename));
            try
            {
                UnderPolicyMutex(() =>
                {
                    Load(this.filename);
                    // A restart is not a way to bypass the last reserved interval.
                    nextStartAt = Math.Max(nextStartAt, SafeAdd(now(), intervalMilliseconds));
                });
            }
            catch
            {
                policyMutex.Dispose();
                policyMutex = null;
                throw;
            }
        }
    }

    public long IntervalMilliseconds { get; }

    public long WaitMilliseconds
    {
        get
        {
            lock (gate)
            {
                ThrowIfDisposed();
                return UnderPolicyMutex(() =>
                {
                    ReloadAndMerge();
                    var current = now();
                    return Math.Max(0, Math.Max(nextStartAt - current, pausedUntil - current));
                });
            }
        }
    }

    /// <summary>Reserves the next shared search slot; callers must not send unless this returns true.</summary>
    public bool TryReserve()
    {
        lock (gate)
        {
            ThrowIfDisposed();
            return UnderPolicyMutex(() =>
            {
                ReloadAndMerge();
                var current = now();
                if (Math.Max(nextStartAt - current, pausedUntil - current) > 0)
                    return false;

                nextStartAt = SafeAdd(current, IntervalMilliseconds);
                Save(); // A failed persistence write must fail closed before any query is sent.
                return true;
            });
        }
    }

    public void PauseUntil(long unixMilliseconds, string reason)
    {
        if (unixMilliseconds < 0 || unixMilliseconds > MaximumSafeInteger)
            throw new ArgumentOutOfRangeException(nameof(unixMilliseconds));

        lock (gate)
        {
            ThrowIfDisposed();
            UnderPolicyMutex(() =>
            {
                ReloadAndMerge();
                if (unixMilliseconds <= pausedUntil)
                    return;

                pausedUntil = unixMilliseconds;
                pauseReason = reason ?? string.Empty;
                Save();
            });
        }
    }

    public SpotifySeekSearchPolicySnapshot Snapshot()
    {
        lock (gate)
        {
            ThrowIfDisposed();
            return UnderPolicyMutex(() =>
            {
                ReloadAndMerge();
                var current = now();
                var activePause = pausedUntil > current;
                return new SpotifySeekSearchPolicySnapshot(
                    IntervalMilliseconds,
                    Math.Max(nextStartAt, pausedUntil),
                    activePause ? pausedUntil : null,
                    activePause ? pauseReason : string.Empty);
            });
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            policyMutex?.Dispose();
            policyMutex = null;
        }
    }

    private void Load(string path)
    {
        JsonDocument document;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            document = JsonDocument.Parse(stream);
        }
        catch (FileNotFoundException)
        {
            return;
        }
        catch (DirectoryNotFoundException)
        {
            return;
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException("The saved search pacing state is unreadable. Keep search-policy.json for recovery.", exception);
        }

        using (document)
        {
            try
            {
                var root = document.RootElement;
                if (!TrySafeInteger(root, "version", out var version) || version != 1
                    || !TrySafeInteger(root, "nextStartAt", out var loadedNextStartAt)
                    || !TrySafeInteger(root, "pausedUntil", out var loadedPausedUntil))
                    throw new InvalidDataException("The saved search pacing state is unreadable. Keep search-policy.json for recovery.");

                nextStartAt = loadedNextStartAt;
                pausedUntil = loadedPausedUntil;
                pauseReason = root.TryGetProperty("pauseReason", out var reason) && reason.ValueKind == JsonValueKind.String
                    ? reason.GetString() ?? string.Empty
                    : string.Empty;
            }
            catch (InvalidDataException)
            {
                throw;
            }
            catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException or FormatException)
            {
                throw new InvalidDataException("The saved search pacing state is unreadable. Keep search-policy.json for recovery.", exception);
            }
        }
    }

    private void ReloadAndMerge()
    {
        if (filename is null)
            return;

        var localNextStartAt = nextStartAt;
        var localPausedUntil = pausedUntil;
        var localPauseReason = pauseReason;
        Load(filename);
        if (localNextStartAt > nextStartAt)
            nextStartAt = localNextStartAt;
        if (localPausedUntil > pausedUntil)
        {
            pausedUntil = localPausedUntil;
            pauseReason = localPauseReason;
        }
    }

    private T UnderPolicyMutex<T>(Func<T> action)
    {
        if (policyMutex is null)
            return action();

        var acquired = false;
        try
        {
            try
            {
                acquired = policyMutex.WaitOne(TimeSpan.FromSeconds(10));
            }
            catch (AbandonedMutexException)
            {
                // The previous process exited while holding the mutex. Reload the
                // atomically replaced policy under ownership before proceeding.
                acquired = true;
            }

            if (!acquired)
                throw new TimeoutException("Timed out waiting to coordinate the shared search policy.");
            return action();
        }
        finally
        {
            if (acquired)
                policyMutex.ReleaseMutex();
        }
    }

    private void UnderPolicyMutex(Action action) => UnderPolicyMutex(() =>
    {
        action();
        return true;
    });

    private void Save()
    {
        if (filename is null)
            return;

        var directory = Path.GetDirectoryName(Path.GetFullPath(filename))!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $"{Path.GetFileName(filename)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var json = JsonSerializer.Serialize(new
            {
                version = 1,
                nextStartAt,
                pausedUntil,
                pauseReason,
            });
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream))
            {
                writer.Write(json);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, filename, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private static bool TrySafeInteger(JsonElement root, string property, out long value)
    {
        value = 0;
        return root.TryGetProperty(property, out var element)
            && element.ValueKind == JsonValueKind.Number
            && element.TryGetDouble(out var number)
            && double.IsFinite(number)
            && number >= 0
            // 2^53 is the first unsafe JavaScript integer. Use its exact double
            // representation as an exclusive ceiling; converting the long max
            // safe integer to double would round it up to the same value.
            && number < 9_007_199_254_740_992d
            && Math.Truncate(number) == number
            && (value = (long)number) >= 0
            && value <= MaximumSafeInteger;
    }

    private static long SafeAdd(long left, long right)
    {
        if (left < 0 || left > MaximumSafeInteger - right)
            throw new InvalidOperationException("The system clock is outside the supported search-policy range.");
        return left + right;
    }

    internal static string CreateMutexName(string path)
    {
        var identity = Path.GetFullPath(path).ToUpperInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        return $"Local\\SpotifySeek.SearchPolicy.{hash}";
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(disposed, this);
}
