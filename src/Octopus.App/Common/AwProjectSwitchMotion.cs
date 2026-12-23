using AwA.Arc;
using AwA.Arc.Motion;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.Sidebar;

namespace Octopus.App.Common;

/// <summary>
/// Shared motion language for project switching across the workspace, project panel, right explorer panel,
/// and explorer tab content stage (1:1 AwAUI counterpart of Avalonia <c>ProjectSwitchMotion</c>).
/// Runs on the frame pipeline with <see cref="ArcSpring.Settle"/> (<c>0.33s</c>, bounce <c>0</c>)
/// and honors <see cref="ArcMotionLevel"/> (Full: bounce-free spring glide + fade, Reduced: 150ms opacity-only
/// enter fade, Off / headless without an explicit manual clock: immediate snap).
/// </summary>
public static class AwProjectSwitchMotion
{
    /// <summary>Bounce-free spring matching Octopus's panel and tab motion (<see cref="ArcSpring.Settle"/>, ~0.33 s).</summary>
    public const ArcSpring SwitchSpring = ArcSpring.Settle;

    /// <summary>Duration of opacity-only transitions under <see cref="ArcMotionLevel.Reduced"/>.</summary>
    public static readonly TimeSpan ReducedDuration = TimeSpan.FromMilliseconds(150);

    /// <summary>Vertical entry travel (px) for the incoming workspace dock layout.</summary>
    public const double WorkspaceEnterOffset = 16.0;

    /// <summary>Vertical entry travel (px) for the left project panel and right explorer panel.</summary>
    public const double SidePanelEnterOffset = 12.0;

    /// <summary>Subtle horizontal entry travel (px) for explorer tab content stage switches.</summary>
    public const double TabStageEnterOffset = 10.0;

    /// <summary>
    /// Resolves the effective <see cref="ArcMotionLevel"/> for an AwAUI component, snapping immediately when
    /// running under a headless window without an explicit <see cref="ManualUIClock"/> or override so unit
    /// tests stay deterministic and never stall waiting on real wall-clock timers.
    /// </summary>
    internal static ArcMotionLevel ResolveEffectiveMotionLevel(
        UIRoot? root,
        Func<ArcMotionLevel>? overrideProvider = null,
        UIClock? clockOverride = null)
    {
        if (overrideProvider is not null)
        {
            return overrideProvider();
        }

        var globalLevel = ArcThemeManager.MotionLevel;
        if (globalLevel == ArcMotionLevel.Off)
        {
            return ArcMotionLevel.Off;
        }

        if (clockOverride is ManualUIClock)
        {
            return globalLevel;
        }

        var effectiveClock = clockOverride ?? root?.Clock;
        if (effectiveClock is null)
        {
            return ArcMotionLevel.Off;
        }

        if (IsHeadlessHost(root))
        {
            return ArcMotionLevel.Off;
        }

        return globalLevel;
    }

    internal static bool IsHeadlessHost(UIRoot? root)
    {
        if (root?.Host?.Window?.GetType().Name.Contains("Headless", StringComparison.OrdinalIgnoreCase) == true)
        {
            return true;
        }

        if (Application.Current is OctopusAwApplication app && IsHeadlessPlatform(app.PlatformServices?.Platform))
        {
            return true;
        }

        return false;
    }

    private static bool IsHeadlessPlatform(PlatformBackend? platform) =>
        platform is not null
        && (platform.GetType().Name.Contains("Headless", StringComparison.OrdinalIgnoreCase)
            || platform.Name.Contains("Headless", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Computes the vertical switch direction matching the visual order of projects on the rail:
    /// <c>+1</c> when moving down the rail, <c>-1</c> when moving up, and <c>0</c> when order cannot be determined.
    /// </summary>
    public static int ResolveDirection(AwSidebarState? state, string? previousProjectId, string? nextProjectId)
    {
        if (state is null
            || string.IsNullOrEmpty(previousProjectId)
            || string.IsNullOrEmpty(nextProjectId)
            || string.Equals(previousProjectId, nextProjectId, StringComparison.Ordinal))
        {
            return 0;
        }

        var visible = state.VisibleProjectsForCurrentDevice();
        var hidden = state.HiddenProjectsForCurrentDevice();
        var groups = state.Groups;

        var orderedIds = new List<string>(visible.Count + hidden.Count);

        // Visual order matches AwProjectRailView: ungrouped visible projects, grouped visible projects by group order, then hidden projects.
        for (var i = 0; i < visible.Count; i++)
        {
            if (string.IsNullOrEmpty(visible[i].GroupId))
            {
                orderedIds.Add(visible[i].Id);
            }
        }

        for (var g = 0; g < groups.Count; g++)
        {
            var groupId = groups[g].Id;
            for (var i = 0; i < visible.Count; i++)
            {
                if (string.Equals(visible[i].GroupId, groupId, StringComparison.Ordinal))
                {
                    orderedIds.Add(visible[i].Id);
                }
            }
        }

        for (var i = 0; i < hidden.Count; i++)
        {
            orderedIds.Add(hidden[i].Id);
        }

        return ResolveDirection(orderedIds, previousProjectId, nextProjectId);
    }

    /// <summary>Computes the switch direction from an arbitrary ordered list of IDs.</summary>
    public static int ResolveDirection(IReadOnlyList<string> orderedIds, string? previousId, string? nextId)
    {
        ArgumentNullException.ThrowIfNull(orderedIds);

        if (string.IsNullOrEmpty(previousId)
            || string.IsNullOrEmpty(nextId)
            || string.Equals(previousId, nextId, StringComparison.Ordinal))
        {
            return 0;
        }

        var prevIndex = -1;
        var nextIndex = -1;
        for (var i = 0; i < orderedIds.Count; i++)
        {
            var id = orderedIds[i];
            if (prevIndex < 0 && string.Equals(id, previousId, StringComparison.Ordinal))
            {
                prevIndex = i;
            }

            if (nextIndex < 0 && string.Equals(id, nextId, StringComparison.Ordinal))
            {
                nextIndex = i;
            }

            if (prevIndex >= 0 && nextIndex >= 0)
            {
                break;
            }
        }

        if (prevIndex < 0 || nextIndex < 0 || prevIndex == nextIndex)
        {
            return 0;
        }

        return nextIndex > prevIndex ? 1 : -1;
    }

    /// <summary>Evaluates Arc's Enter cubic-bezier curve <c>(0.16, 1.0, 0.3, 1.0)</c> for <paramref name="t"/> in <c>[0, 1]</c>.</summary>
    internal static double EvaluateEnterEasing(double t)
    {
        if (t <= 0.0)
        {
            return 0.0;
        }

        if (t >= 1.0)
        {
            return 1.0;
        }

        const double x1 = 0.16;
        const double y1 = 1.0;
        const double x2 = 0.30;
        const double y2 = 1.0;

        // Solve BezierX(u) = t via Newton-Raphson with bisection fallback.
        var low = 0.0;
        var high = 1.0;
        var u = t;
        for (var i = 0; i < 8; i++)
        {
            var inv = 1.0 - u;
            var x = (3.0 * inv * inv * u * x1) + (3.0 * inv * u * u * x2) + (u * u * u);
            var err = x - t;
            if (Math.Abs(err) < 1e-5)
            {
                break;
            }

            if (err < 0.0)
            {
                low = u;
            }
            else
            {
                high = u;
            }

            var dx = (3.0 * inv * inv * x1) + (6.0 * inv * u * (x2 - x1)) + (3.0 * u * u * (1.0 - x2));
            if (Math.Abs(dx) > 1e-6)
            {
                var next = u - (err / dx);
                u = next > low && next < high ? next : 0.5 * (low + high);
            }
            else
            {
                u = 0.5 * (low + high);
            }
        }

        var oneMinusU = 1.0 - u;
        return (3.0 * oneMinusU * oneMinusU * u * y1) + (3.0 * oneMinusU * u * u * y2) + (u * u * u);
    }

    /// <summary>
    /// Animates a single content host entering after a project/bot/tab switch (fade + optional subtle directional glide).
    /// The owning component lends one motion slot, so progress is stepped by the frame pipeline and written to the
    /// compositor. It must not run on <see cref="UIClock"/> timers: those fire on the thread pool, and a busy pool would
    /// leave the content at opacity 0 while the rest of the window keeps working.
    /// </summary>
    public sealed class ContentEntranceTransition : IDisposable
    {
        // The engine only paces the frames. It advances at most 50 ms per frame, so progress comes from elapsed time
        // instead: slow frames on a busy machine must not stretch the time the content stays faded out.
        private const float MaxSeconds = 2f;
        private static readonly SpringSpec Spring = ArcMotionPresets.Get(SwitchSpring);

        private readonly Func<Element?> _targetProvider;
        private readonly Func<UIRoot?> _rootProvider;
        private readonly Func<MotionHandle> _motionProvider;
        private readonly Func<ArcMotionLevel>? _motionLevelProvider;
        private TimeSpan _startTime;
        private double _startOffset;
        private bool _animateOffset;
        private bool _reduced;
        private bool _horizontal;
        private bool _disposed;

        public ContentEntranceTransition(
            Func<Element?> targetProvider,
            Func<UIRoot?> rootProvider,
            Func<MotionHandle> motionProvider,
            Func<ArcMotionLevel>? motionLevelProvider = null)
        {
            _targetProvider = targetProvider ?? throw new ArgumentNullException(nameof(targetProvider));
            _rootProvider = rootProvider ?? throw new ArgumentNullException(nameof(rootProvider));
            _motionProvider = motionProvider ?? throw new ArgumentNullException(nameof(motionProvider));
            _motionLevelProvider = motionLevelProvider;
        }

        /// <summary>Raw value of the owner's motion slot; the owner's slot accessors must read and write it.</summary>
        internal float MotionValue { get; private set; } = 1f;

        /// <summary>True while an entrance spring or reduced-motion fade is in flight.</summary>
        public bool IsAnimating { get; private set; }

        /// <summary>Current normalized progress in <c>[0, 1]</c>.</summary>
        public double Progress { get; private set; } = 1.0;

        /// <summary>Current animated opacity in <c>[0, 1]</c> (1 at rest).</summary>
        public double CurrentOpacity => IsAnimating ? Progress : 1.0;

        /// <summary>Current animated translate offset in pixels along the active axis (0 at rest).</summary>
        public double CurrentOffset => IsAnimating && _animateOffset ? _startOffset * (1.0 - Progress) : 0.0;

        /// <summary>True when the active entrance glide runs horizontally instead of vertically.</summary>
        public bool IsHorizontal => _horizontal;

        /// <summary>Raised once when the entrance transition settles (or snaps under Off/headless).</summary>
        public event Action? Settled;

        /// <summary>
        /// Starts a fresh entrance transition on the target element.
        /// Under <see cref="ArcMotionLevel.Full"/>, animates opacity (<c>0 -&gt; 1</c>) and directional translate
        /// (<c>±offset -&gt; 0</c>) on <see cref="SwitchSpring"/>.
        /// Under <see cref="ArcMotionLevel.Reduced"/>, runs a <c>150ms</c> opacity-only enter fade.
        /// Under <see cref="ArcMotionLevel.Off"/> or headless without a manual clock, snaps immediately to rest.
        /// </summary>
        public void Play(int direction, double offset = SidePanelEnterOffset, bool horizontal = false)
        {
            if (_disposed)
            {
                return;
            }

            var root = _rootProvider();
            var level = ResolveEffectiveMotionLevel(root, _motionLevelProvider);
            if (level == ArcMotionLevel.Off || root?.Clock is not { } clock)
            {
                CancelAndReset();
                Settled?.Invoke();
                return;
            }

            var motion = _motionProvider();
            motion.Stop();

            var full = level == ArcMotionLevel.Full;
            var signedDirection = direction == 0 ? 1 : Math.Sign(direction);
            _reduced = !full;
            _horizontal = horizontal;
            _animateOffset = full && offset > 0.0;
            _startOffset = _animateOffset ? signedDirection * offset : 0.0;

            _startTime = clock.Now;
            IsAnimating = true;
            MotionValue = 0f;
            Apply(0.0);
            motion.TweenTo(1f, MaxSeconds);
        }

        /// <summary>Called by the owner's motion slot once per frame while the transition runs.</summary>
        internal void OnMotionValue(float value)
        {
            MotionValue = value;
            if (_disposed || !IsAnimating)
            {
                return;
            }

            var elapsed = _rootProvider()?.Clock is { } clock ? (clock.Now - _startTime).TotalSeconds : MaxSeconds;
            double progress;
            bool settled;
            if (_reduced)
            {
                var time = elapsed / ReducedDuration.TotalSeconds;
                progress = EvaluateEnterEasing(time);
                settled = time >= 1.0;
            }
            else
            {
                var (distance, velocity) = SpringSolver.Evaluate(Spring, -1.0, 0.0, elapsed);
                progress = Math.Clamp(1.0 + distance, 0.0, 1.0);
                settled = Math.Abs(distance) < 0.002 && Math.Abs(velocity) < 0.01;
            }

            if (!settled && value < 1f)
            {
                Apply(progress);
                return;
            }

            _motionProvider().Stop();
            Rest();
            Settled?.Invoke();
        }

        private void Apply(double progress)
        {
            Progress = progress;
            if (_targetProvider() is not { } target)
            {
                return;
            }

            var offset = (float)CurrentOffset;
            var visual = VisualProps.Identity;
            visual.Opacity = (float)CurrentOpacity;
            if (_horizontal)
            {
                visual.TranslateX = offset;
            }
            else
            {
                visual.TranslateY = offset;
            }

            target.SetVisualOverride(in visual);
        }

        /// <summary>Stops any running transition and immediately restores the target element to rest.</summary>
        public void CancelAndReset()
        {
            if (_disposed)
            {
                return;
            }

            _motionProvider().Stop();
            Rest();
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _motionProvider().Stop();
            Rest();
            _disposed = true;
        }

        private void Rest()
        {
            IsAnimating = false;
            _animateOffset = false;
            _startOffset = 0.0;
            MotionValue = 1f;
            Progress = 1.0;
            _targetProvider()?.ClearVisualOverride();
        }
    }
}
