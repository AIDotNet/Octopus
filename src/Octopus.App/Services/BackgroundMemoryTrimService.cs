using System.Runtime;
using Avalonia.Threading;
using Octopus.App.Shell;
using Octopus.App.Workspace;
using Octopus.FileSystem;
using Octopus.Platform;
using SkiaSharp;

namespace Octopus.App.Services;

/// <summary>
/// Reclaims transient GUI memory in two stages while the desktop window is hidden in the system tray or minimized:
/// <list type="number">
/// <item><description><b>Light trim</b> (default 20 s): clears the L1 Markdown bitmap RAM cache (L2 disk cache stays intact), clears decoded terminal inline-image bitmaps, detaches off-screen local/remote Agent GUI views, trims off-screen resident dock layouts, unrealizes inactive <see cref="Common.DeferredContent"/> panels, trims non-current explorer LRU caches, and purges Skia's GPU resource cache.</description></item>
/// <item><description><b>Deep trim</b> (default 3 min): also releases clean unmodified file tabs back to deferred placeholders, detaches all resident layouts, clears all explorer and workspace file-index caches, purges Skia's font cache, runs an off-UI-thread compacting GC (including LOH), and hints the OS allocator/working set to release freed pages.</description></item>
/// </list>
/// Restoring the window cancels all pending trim timers and re-hydrates active panes immediately.
/// </summary>
public sealed class BackgroundMemoryTrimService : IDisposable
{
    public static readonly TimeSpan DefaultLightTrimDelay = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan DefaultDeepTrimDelay = TimeSpan.FromMinutes(3);

    private readonly WorkspaceViewModel _workspace;
    private readonly ITabContentRegistry _tabs;
    private readonly MarkdownImageCacheService? _markdownImages;
    private readonly IWorkspaceFileIndex _fileIndex;
    private readonly IMemoryTrimmer _memoryTrimmer;
    private readonly TimeSpan _lightTrimDelay;
    private readonly TimeSpan _deepTrimDelay;
    private readonly Action<bool> _purgeSkia;
    private readonly Action _collectAndTrimNative;

    private ShellView? _shellView;
    private DispatcherTimer? _timer;
    private TrimStage _pendingStage = TrimStage.None;
    private bool _isWindowVisible = true;
    private int _visibilityGeneration;
    private bool _disposed;

    private enum TrimStage
    {
        None,
        Light,
        Deep,
    }

    public BackgroundMemoryTrimService(
        WorkspaceViewModel workspace,
        ITabContentRegistry tabs,
        MarkdownImageCacheService? markdownImages = null,
        IWorkspaceFileIndex? fileIndex = null,
        IMemoryTrimmer? memoryTrimmer = null)
        : this(
            workspace,
            tabs,
            markdownImages,
            fileIndex,
            memoryTrimmer,
            DefaultLightTrimDelay,
            DefaultDeepTrimDelay,
            purgeSkia: null,
            collectAndTrimNative: null)
    {
    }

    internal BackgroundMemoryTrimService(
        WorkspaceViewModel workspace,
        ITabContentRegistry tabs,
        MarkdownImageCacheService? markdownImages,
        IWorkspaceFileIndex? fileIndex,
        IMemoryTrimmer? memoryTrimmer,
        TimeSpan lightTrimDelay,
        TimeSpan deepTrimDelay,
        Action<bool>? purgeSkia = null,
        Action? collectAndTrimNative = null)
    {
        _workspace = workspace;
        _tabs = tabs;
        _markdownImages = markdownImages;
        _fileIndex = fileIndex ?? WorkspaceFileIndex.Shared;
        _memoryTrimmer = memoryTrimmer ?? NoMemoryTrimmer.Instance;
        _lightTrimDelay = lightTrimDelay;
        _deepTrimDelay = deepTrimDelay;
        _purgeSkia = purgeSkia ?? DefaultPurgeSkia;
        _collectAndTrimNative = collectAndTrimNative ?? DefaultCollectAndTrimNative;
    }

    internal bool IsWindowVisible => _isWindowVisible;
    internal int LightTrimCount { get; private set; }
    internal int DeepTrimCount { get; private set; }

    internal void AttachShellView(ShellView? view) => _shellView = view;

    /// <summary>Updates window visibility and schedules or cancels background memory trimming.</summary>
    public void NotifyWindowVisible(bool visible)
    {
        if (_disposed || _isWindowVisible == visible)
        {
            return;
        }
        _isWindowVisible = visible;
        Interlocked.Increment(ref _visibilityGeneration);
        StopTimer();

        if (visible)
        {
            _shellView?.RestoreFromBackground();
            _workspace.SetWindowVisible(true);
            return;
        }

        _workspace.SetWindowVisible(false);
        ScheduleStage(TrimStage.Light, _lightTrimDelay);
    }

    /// <summary>Executes Stage 1 (light background trim) immediately if the window is currently hidden.</summary>
    internal void RunLightTrimNow()
    {
        if (_disposed || _isWindowVisible) return;
        StopTimer();
        ExecuteLightTrim();
        if (!_disposed && !_isWindowVisible)
        {
            ScheduleStage(TrimStage.Deep, _deepTrimDelay);
        }
    }

    /// <summary>Executes Stage 2 (deep background trim) immediately if the window is currently hidden.</summary>
    internal void RunDeepTrimNow(bool runCompactionSynchronously = false)
    {
        if (_disposed || _isWindowVisible) return;
        StopTimer();
        ExecuteDeepTrim(runCompactionSynchronously);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Interlocked.Increment(ref _visibilityGeneration);
        StopTimer();
        _shellView = null;
    }

    private void ScheduleStage(TrimStage stage, TimeSpan delay)
    {
        if (_disposed || _isWindowVisible) return;
        _pendingStage = stage;
        if (delay <= TimeSpan.Zero)
        {
            OnTimerTick(null, EventArgs.Empty);
            return;
        }
        if (_timer is null)
        {
            _timer = new DispatcherTimer();
            _timer.Tick += OnTimerTick;
        }
        _timer.Stop();
        _timer.Interval = delay;
        _timer.Start();
    }

    private void StopTimer()
    {
        _pendingStage = TrimStage.None;
        if (_timer is null) return;
        _timer.Stop();
        _timer.Tick -= OnTimerTick;
        _timer = null;
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        var stage = _pendingStage;
        StopTimer();
        if (_disposed || _isWindowVisible) return;

        switch (stage)
        {
            case TrimStage.Light:
                ExecuteLightTrim();
                if (!_disposed && !_isWindowVisible)
                {
                    ScheduleStage(TrimStage.Deep, _deepTrimDelay);
                }
                break;
            case TrimStage.Deep:
                ExecuteDeepTrim(runCompactionSynchronously: false);
                break;
        }
    }

    private void ExecuteLightTrim()
    {
        StartupTrace.Log("memory-trim:light:begin");
        try
        {
            _markdownImages?.ClearMemoryCache();
            _tabs.TrimVisualCaches();
            var detached = _workspace.TrimForBackground(includeCleanFiles: false);
            _shellView?.TrimForBackground(deep: false);
            _purgeSkia(false);
            LightTrimCount++;
            StartupTrace.Log("memory-trim:light:end", $"detached={detached}");
        }
        catch (Exception ex)
        {
            StartupTrace.LogException("memory-trim:light:error", ex);
        }
    }

    private void ExecuteDeepTrim(bool runCompactionSynchronously)
    {
        var generation = Volatile.Read(ref _visibilityGeneration);
        StartupTrace.Log("memory-trim:deep:begin");
        try
        {
            _markdownImages?.ClearMemoryCache();
            _tabs.TrimVisualCaches();
            var detached = _workspace.TrimForBackground(includeCleanFiles: true);
            _shellView?.TrimForBackground(deep: true);
            _fileIndex.Trim(keepRoot: null);
            _purgeSkia(true);
            DeepTrimCount++;
            StartupTrace.Log("memory-trim:deep:ui-end", $"detached={detached}");
        }
        catch (Exception ex)
        {
            StartupTrace.LogException("memory-trim:deep:error", ex);
            return;
        }

        if (runCompactionSynchronously)
        {
            RunCompactionIfStillHidden(generation);
        }
        else
        {
            _ = Task.Run(() => RunCompactionIfStillHidden(generation));
        }
    }

    private void RunCompactionIfStillHidden(int expectedGeneration)
    {
        if (_disposed || Volatile.Read(ref _visibilityGeneration) != expectedGeneration)
        {
            return;
        }
        try
        {
            StartupTrace.Log("memory-trim:gc:begin");
            _collectAndTrimNative();
            StartupTrace.Log("memory-trim:gc:end");
        }
        catch (Exception ex)
        {
            StartupTrace.LogException("memory-trim:gc:error", ex);
        }
    }

    private static void DefaultPurgeSkia(bool includeFontCache)
    {
        try
        {
            SKGraphics.PurgeResourceCache();
            if (includeFontCache)
            {
                SKGraphics.PurgeFontCache();
            }
        }
        catch (Exception)
        {
            // Non-critical hint; ignore on environments without Skia initialized.
        }
    }

    private void DefaultCollectAndTrimNative()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        _memoryTrimmer.TrimProcessMemory();
    }
}
