using AwAUI;
using AwAUI.Graphics;

namespace Octopus.Mobile.Common.Ui;

/// <summary>
/// Wraps a GPU <see cref="RenderBackend"/> (such as iOS Metal) so that no GPU frame submission occurs while the
/// application is backgrounded. Prevents iOS from terminating the process if a <c>CADisplayLink</c> tick fires
/// after <c>DidEnterBackground</c> before the OS suspends the app.
/// </summary>
public sealed class BackgroundGuardedRenderBackend : RenderBackend
{
    private readonly RenderBackend _inner;
    private readonly Func<bool>? _externalBackgroundCheck;
    private volatile bool _isBackgrounded;
    private int _skippedFrameCount;

    public BackgroundGuardedRenderBackend(RenderBackend inner, Func<bool>? externalBackgroundCheck = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _externalBackgroundCheck = externalBackgroundCheck;
        _inner.Degraded += OnInnerDegraded;
    }

    public bool IsBackgrounded => _isBackgrounded || (_externalBackgroundCheck?.Invoke() ?? false);

    public int SkippedFrameCount => Volatile.Read(ref _skippedFrameCount);

    public void SetBackgrounded(bool backgrounded) => _isBackgrounded = backgrounded;

    public int ConsumeSkippedFrames() => Interlocked.Exchange(ref _skippedFrameCount, 0);

    public override string Name => _inner.Name;

    public override BackendCapabilities Capabilities => _inner.Capabilities;

    public override RenderTarget CreateRenderTarget(NativeSurface surface) =>
        new GuardedRenderTarget(_inner.CreateRenderTarget(surface), this);

    public override RenderTarget CreateOffscreenTarget(PixelSize size, double scale) =>
        new GuardedRenderTarget(_inner.CreateOffscreenTarget(size, scale), this);

    public override void InvalidateDeviceResources() => _inner.InvalidateDeviceResources();

    public override void TrimMemory(bool aggressive = false) => _inner.TrimMemory(aggressive);

    public override void ConfigureCacheOptions(RenderCacheOptions options) => _inner.ConfigureCacheOptions(options);

    public override RenderCacheMetrics? GetCacheMetrics() => _inner.GetCacheMetrics();

    public override T? GetFeature<T>() where T : class => _inner.GetFeature<T>();

    public override void Dispose()
    {
        _inner.Degraded -= OnInnerDegraded;
        _inner.Dispose();
        base.Dispose();
    }

    private void OnInnerDegraded(string message) => ReportDegradation(message);

    private void NoteSkippedFrame() => Interlocked.Increment(ref _skippedFrameCount);

    private sealed class GuardedRenderTarget(RenderTarget inner, BackgroundGuardedRenderBackend owner) : RenderTarget
    {
        public override PixelSize PixelSize => inner.PixelSize;

        public override double Scale => inner.Scale;

        // Return true while backgrounded so UIHost does not spin-loop RequestFrame() in the background.
        public override bool LastFramePresented => owner.IsBackgrounded || inner.LastFramePresented;

        public override void Resize(PixelSize size, double scale) => inner.Resize(size, scale);

        public override void Render(DisplayList content, in RenderOptions options)
        {
            if (owner.IsBackgrounded)
            {
                owner.NoteSkippedFrame();
                return;
            }
            inner.Render(content, in options);
        }

        public override void ReadPixels(PixelRect rect, Span<byte> destination, PixelFormat format)
        {
            if (owner.IsBackgrounded)
            {
                destination.Clear();
                return;
            }
            inner.ReadPixels(rect, destination, format);
        }

        public override T? GetFeature<T>() where T : class => inner.GetFeature<T>();

        public override void Dispose()
        {
            inner.Dispose();
            base.Dispose();
        }
    }
}
