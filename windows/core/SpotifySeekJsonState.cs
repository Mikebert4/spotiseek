using System.Text.Json;
using System.Text.Json.Nodes;

namespace SpotifySeek.Native.Core;

internal static class SpotifySeekJsonState
{
    public static async Task WriteAsync(string filename, JsonObject document, JsonSerializerOptions options,
        CancellationToken cancellationToken, Action<Action>? commit = null)
    {
        var temporary = filename + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var ownsTemporary = false;
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous))
            {
                ownsTemporary = true;
                await JsonSerializer.SerializeAsync(stream, document, options, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            if (commit is not null) commit(Replace);
            else Replace();

            void Replace()
            {
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(temporary, filename, overwrite: true);
                ownsTemporary = false;
            }
        }
        finally
        {
            if (ownsTemporary) File.Delete(temporary);
        }
    }
}
