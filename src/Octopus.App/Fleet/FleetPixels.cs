using System.Runtime.CompilerServices;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Render;
using Octopus.App.Composition;
using Octopus.Platform;

namespace Octopus.App.Fleet;

/// <summary>
/// Keep rasterized pictures in their own pages so their memory can return to the system when released.
/// </summary>
internal static class FleetPixels
{
    // A list of drawing commands may hold the bitmap longer than anybody else. The memory stays for as long as the bitmap is reachable.
    private static readonly ConditionalWeakTable<Bitmap, Block> Blocks = [];

    public static Bitmap Render(DisplayList list, PixelSize size, Color background)
    {
        var block = new Block(AwAppHost.TryGet<IMemoryPages>() ?? HeapMemoryPages.Instance, (long)size.Width * size.Height * 4);
        try
        {
            var bitmap = Bitmap.Wrap(block.Address, size, size.Width * 4, PixelFormat.Rgba8888);
            Blocks.Add(bitmap, block);
            Paint(list, bitmap, background);
            return bitmap;
        }
        catch
        {
            block.Dispose();
            throw;
        }
    }

    /// <summary>Gives the memory back. Nothing may draw the bitmap at that moment; what still refers to it later skips it.</summary>
    public static void Release(Bitmap? bitmap)
    {
        if (bitmap is null) return;
        // First the bitmap: from then on nobody reads the memory.
        bitmap.Dispose();
        if (Blocks.TryGetValue(bitmap, out var block))
        {
            _ = Blocks.Remove(bitmap);
            block.Dispose();
        }
    }

    /// <summary>Fills the shapes straight into the bitmap, on the calling thread.</summary>
    public static void Paint(DisplayList list, Bitmap bitmap, Color background)
    {
        using var backend = new SoftwareRenderBackend { RasterThreads = 2 };
        using var target = backend.CreateRenderTarget(new Surface(bitmap));
        target.Render(list, new RenderOptions(background));
    }

    private sealed class Block(IMemoryPages pages, long bytes) : IDisposable
    {
        private IntPtr _address = pages.Allocate(bytes);

        ~Block() => Free();

        public IntPtr Address => _address;

        public void Dispose()
        {
            Free();
            GC.SuppressFinalize(this);
        }

        private void Free()
        {
            if (Interlocked.Exchange(ref _address, IntPtr.Zero) is var address && address != IntPtr.Zero) pages.Free(address, bytes);
        }
    }

    private sealed class Surface(Bitmap bitmap) : NativeSurface, IFramebufferSurface, ILockedFramebuffer
    {
        public override PixelSize Size => bitmap.Size;

        public override double Scale => 1;

        public IntPtr Address => bitmap.Address;

        public int RowBytes => bitmap.RowBytes;

        public PixelFormat Format => bitmap.Format;

        public ILockedFramebuffer Lock() => this;

        public void Dispose() => bitmap.Invalidate();
    }
}
