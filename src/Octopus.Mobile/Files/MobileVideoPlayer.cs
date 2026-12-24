using AwA.Arc.Video;
using AwAUI;
using AwAUI.Graphics;

namespace Octopus.Mobile.Files;

/// <summary>Adapts native BGRA frames to the bitmap retained by the Arc video surface.</summary>
public abstract class MobileVideoPlayer(IVideoBackend backend) : VideoPlayerBase(backend)
{
    private Bitmap? _frame;
    private string? _temporaryFile;

    protected async Task<Uri> MaterializeAsync(VideoSource source, CancellationToken cancellationToken)
    {
        ClearTemporaryFile();
        if (source is UriVideoSource location) return location.Uri;
        if (source is not BytesVideoSource bytes) throw new NotSupportedException();
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.mp4");
        _temporaryFile = path;
        await File.WriteAllBytesAsync(path, bytes.Data, cancellationToken).ConfigureAwait(false);
        return new Uri(path);
    }

    protected VideoFrameLease PresentFrame(long sequence, TimeSpan time, PixelSize size, ReadOnlySpan<byte> pixels, int rotation)
    {
        var target = rotation is 90 or 270 ? new PixelSize(size.Height, size.Width) : size;
        if (_frame is null || _frame.Width != target.Width || _frame.Height != target.Height)
        {
            _frame?.Dispose();
            _frame = new Bitmap(target, PixelFormat.Bgra8888);
        }
        for (var y = 0; y < target.Height; y++)
        {
            var row = _frame.GetRow(y);
            if (rotation == 0)
            {
                pixels.Slice(y * size.Width * 4, size.Width * 4).CopyTo(row);
                continue;
            }
            for (var x = 0; x < target.Width; x++)
            {
                var index = rotation switch
                {
                    90 => (size.Height - 1 - x) * size.Width + y,
                    180 => (size.Height - 1 - y) * size.Width + size.Width - 1 - x,
                    270 => x * size.Width + size.Width - 1 - y,
                    _ => y * size.Width + x,
                };
                pixels.Slice(index * 4, 4).CopyTo(row[(x * 4)..]);
            }
        }
        return new VideoFrameLease(sequence, time, _frame);
    }

    private void ClearTemporaryFile()
    {
        if (_temporaryFile is not { } path) return;
        _temporaryFile = null;
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { System.Diagnostics.Debug.WriteLine(e); }
    }

    protected override void Dispose(bool disposing)
    {
        _frame?.Dispose();
        ClearTemporaryFile();
        base.Dispose(disposing);
    }
}
