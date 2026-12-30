using System.Buffers.Binary;
using System.Collections.Concurrent;
using AwAUI.Graphics;
using AwAUI.Imaging;
using AwAUI.Platform;

namespace Octopus.App.AgentGui;

/// <summary>An image taken from the clipboard: the PNG file itself when the source app offers one, otherwise its pixels.</summary>
internal sealed record AwPastedImage(byte[]? Png, Bitmap? Bitmap) : IDisposable
{
    public void Dispose() => Bitmap?.Dispose();
}

/// <summary>
/// Turns pasted images into files without blocking the UI thread. Encoding a full-screen Retina capture takes about
/// two seconds of CPU time, so the attachment chip shows up at once and whoever reads the file first awaits
/// <see cref="WhenSavedAsync"/>.
/// </summary>
internal static class AwPastedImages
{
    // X11 names clipboard targets by MIME type, macOS by uniform type identifier. A platform without them returns nothing.
    private static readonly string[] PngFormats = ["image/png", "public.png"];

    private static readonly ConcurrentDictionary<string, Task<bool>> Saving = new(StringComparer.Ordinal);

    /// <summary>
    /// Reads the clipboard image, or null when there is none. The original PNG is preferred: it needs neither decoding
    /// here nor encoding again. Completes synchronously when the platform clipboard does.
    /// </summary>
    public static async Task<AwPastedImage?> ReadAsync(Clipboard clipboard)
    {
        ArgumentNullException.ThrowIfNull(clipboard);
        foreach (var format in PngFormats)
        {
            if (await clipboard.GetDataAsync(format).ConfigureAwait(false) is { } data && IsSupportedPng(data))
            {
                return new AwPastedImage(data, null);
            }
        }

        return await clipboard.GetImageAsync().ConfigureAwait(false) is { } bitmap ? new AwPastedImage(null, bitmap) : null;
    }

    /// <summary>
    /// Starts writing <paramref name="image"/> to a new file and takes ownership of it.
    /// <c>Saved</c> never throws for I/O problems; it yields false when there is no file.
    /// </summary>
    public static (string Path, Task<bool> Saved) Save(AwPastedImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        var path = Path.Combine(Path.GetTempPath(), "octopus-pasted-images", $"paste-{Guid.NewGuid():N}.png");
        return (path, Track(path, () => Write(image, path)));
    }

    /// <summary>Runs <paramref name="write"/> in the background; <paramref name="path"/> counts as being saved until it returns.</summary>
    internal static Task<bool> Track(string path, Func<bool> write)
    {
        var saved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Saving[path] = saved.Task;
        _ = Task.Run(() =>
        {
            var ok = false;
            try
            {
                ok = write();
            }
            finally
            {
                // Removed before the waiters run, so that they already see the finished state.
                Saving.TryRemove(path, out _);
                saved.TrySetResult(ok);
            }
        });
        return saved.Task;
    }

    /// <summary>The running save of <paramref name="path"/>, or null when nothing is being written there.</summary>
    public static Task<bool>? FindSave(string? path) =>
        path is not null && Saving.TryGetValue(path, out var saving) ? saving : null;

    /// <summary>Waits until every pasted image among <paramref name="attachments"/> is on disk.</summary>
    public static Task WhenSavedAsync(IReadOnlyList<AwAttachmentChip>? attachments, CancellationToken cancellationToken)
    {
        if (attachments is not { Count: > 0 } || Saving.IsEmpty)
        {
            return Task.CompletedTask;
        }

        var pending = attachments.Select(static a => FindSave(a.FullPath)).OfType<Task<bool>>().ToList();
        return pending.Count == 0 ? Task.CompletedTask : Task.WhenAll(pending).WaitAsync(cancellationToken);
    }

    /// <summary>Waits until every pasted image among <paramref name="paths"/> is on disk.</summary>
    public static Task WhenPathsSavedAsync(IReadOnlyList<string>? paths, CancellationToken cancellationToken)
    {
        if (paths is not { Count: > 0 } || Saving.IsEmpty)
        {
            return Task.CompletedTask;
        }

        var pending = paths.Select(FindSave).OfType<Task<bool>>().ToList();
        return pending.Count == 0 ? Task.CompletedTask : Task.WhenAll(pending).WaitAsync(cancellationToken);
    }

    private static bool Write(AwPastedImage image, string path)
    {
        try
        {
            using (image)
            {
                var png = image.Png ?? (image.Bitmap is { } bitmap ? PngCodec.Encode(bitmap) : []);
                if (png.Length == 0)
                {
                    return false;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                // Renamed into place: nothing may pick up a half-written image.
                var partial = path + ".part";
                File.WriteAllBytes(partial, png);
                File.Move(partial, path);
            }

            // Reads the file into the cache here, so that the thumbnail does not do it on the UI thread.
            AwAgentGuiStyles.TryLoadAttachmentImage(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>The decoder behind the thumbnails cannot read interlaced files; those take the pixel path instead.</summary>
    internal static bool IsSupportedPng(ReadOnlySpan<byte> data) =>
        data.Length > 33
        && PngCodec.CanDecode(data)
        && data.Slice(12, 4).SequenceEqual("IHDR"u8)
        && BinaryPrimitives.ReadUInt32BigEndian(data[16..]) > 0
        && BinaryPrimitives.ReadUInt32BigEndian(data[20..]) > 0
        && data[28] == 0;
}
