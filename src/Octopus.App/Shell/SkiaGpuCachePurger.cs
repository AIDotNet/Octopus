using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using Octopus.App.Services;

namespace Octopus.App.Shell;

/// <summary>
/// One-pixel invalidation-only host that reaches the live Skia GPU context from inside Avalonia's render pass.
/// A custom operation is emitted only after <see cref="RequestPurge"/>; ordinary frames contain no operation.
/// </summary>
public sealed class SkiaGpuCachePurger : Control
{
    private const int NoPurge = 0;
    private const int LightPurge = 1;
    private const int AggressivePurge = 2;

    private int _pendingPurge;

    public SkiaGpuCachePurger()
    {
        Width = 1;
        Height = 1;
        IsHitTestVisible = false;
        Focusable = false;
    }

    internal int GpuPurgeOperationCountForTests { get; private set; }

    public void RequestPurge(bool aggressive)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            QueuePurge(aggressive);
        }
        else
        {
            Dispatcher.UIThread.Post(() => QueuePurge(aggressive));
        }
    }

    private void QueuePurge(bool aggressive)
    {
        var requested = aggressive ? AggressivePurge : LightPurge;
        while (true)
        {
            var current = Volatile.Read(ref _pendingPurge);
            if (current >= requested || Interlocked.CompareExchange(ref _pendingPurge, requested, current) == current)
            {
                break;
            }
        }
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var purge = Interlocked.Exchange(ref _pendingPurge, NoPurge);
        if (purge == NoPurge) return;
        GpuPurgeOperationCountForTests++;
        context.Custom(new GpuPurgeDrawOperation(new Rect(0, 0, 1, 1), aggressive: purge == AggressivePurge, owner: this));
    }

    private void ClearRetainedOperation()
    {
        if (Volatile.Read(ref _pendingPurge) == NoPurge)
        {
            InvalidateVisual();
        }
    }

    internal static GpuPurgeDrawOperation CreateOperationForTests(bool aggressive, Action<bool> onExecute) =>
        new(new Rect(0, 0, 1, 1), aggressive, owner: null, onExecuteForTests: onExecute);

    internal sealed class GpuPurgeDrawOperation(
        Rect bounds,
        bool aggressive,
        SkiaGpuCachePurger? owner,
        Action<bool>? onExecuteForTests = null) : ICustomDrawOperation
    {
        private int _executed;

        public Rect Bounds => bounds;
        public bool Equals(ICustomDrawOperation? other) => false;
        public bool HitTest(Point p) => false;
        public void Dispose() { }

        internal void ExecuteForTests()
        {
            if (Interlocked.Exchange(ref _executed, 1) != 0) return;
            onExecuteForTests?.Invoke(aggressive);
        }

        public void Render(ImmediateDrawingContext context)
        {
            // Avalonia's compositor retains the draw list until the visual is invalidated again;
            // execute each purge operation at most once across any retained replays.
            if (Interlocked.Exchange(ref _executed, 1) != 0) return;
            try
            {
                if (onExecuteForTests is not null)
                {
                    onExecuteForTests(aggressive);
                    return;
                }
                var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
                if (leaseFeature is null) return;
                using var lease = leaseFeature.Lease();
                if (lease.GrContext is not { IsAbandoned: false } gr) return;

                gr.GetResourceCacheUsage(out var beforeCount, out var beforeBytes);
                gr.Flush();
                if (aggressive)
                {
                    gr.PurgeResources();
                }
                else
                {
                    gr.PurgeUnlockedResources(scratchResourcesOnly: false);
                }
                gr.GetResourceCacheUsage(out var afterCount, out var afterBytes);
                StartupTrace.Log("skia:purge-gpu-cache", $"aggressive={aggressive} before={beforeCount}/{beforeBytes} after={afterCount}/{afterBytes}");
            }
            catch (Exception ex)
            {
                StartupTrace.LogException("skia:purge-gpu-cache:error", ex);
            }
            finally
            {
                if (owner is not null)
                {
                    Dispatcher.UIThread.Post(owner.ClearRetainedOperation, DispatcherPriority.Background);
                }
            }
        }
    }
}
