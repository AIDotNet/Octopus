using AwA.Arc.Motion;
using AwAUI.Platform;
using AwAUI.UI;

namespace Octopus.App.Settings.Providers;

/// <summary>
/// Manages vertical drag-to-reorder for the gateway provider route list with live pointer following,
/// <see cref="ArcSpring.Snappy"/> lift scaling, smooth neighbor slot displacement, and spring settle on drop or cancel.
/// </summary>
internal sealed class GatewayRouteDragController : IDisposable
{
    private const double LiftScale = 1.015;
    private const double EdgeOvershoot = 6.0;
    private const double DefaultGap = 4.0;

    private readonly Ref<Element> _listRef;
    private readonly Func<(bool UseSpring, UIClock? Clock)> _resolveMotion;
    private readonly Func<bool> _isMounted;
    private readonly Action _invalidate;
    private readonly Action<string, int, int> _onCommit;

    private DragSession? _session;
    private int _generation;
    private bool _disposed;

    public GatewayRouteDragController(
        Ref<Element> listRef,
        Func<(bool UseSpring, UIClock? Clock)> resolveMotion,
        Func<bool> isMounted,
        Action invalidate,
        Action<string, int, int> onCommit)
    {
        _listRef = listRef;
        _resolveMotion = resolveMotion;
        _isMounted = isMounted;
        _invalidate = invalidate;
        _onCommit = onCommit;
    }

    public bool IsDragging { get; private set; }

    public string? DraggingId { get; private set; }

    public bool IsSettling => _session?.IsSettling == true;

    public double GetOffsetY(string providerId)
    {
        if (_session is not { } session) return 0.0;
        for (var i = 0; i < session.Entries.Count; i++)
        {
            if (string.Equals(session.Entries[i].ProviderId, providerId, StringComparison.Ordinal))
            {
                return session.Entries[i].CurrentOffsetY;
            }
        }

        return 0.0;
    }

    public double GetScale(string providerId)
    {
        if (_session is not { } session) return 1.0;
        for (var i = 0; i < session.Entries.Count; i++)
        {
            if (string.Equals(session.Entries[i].ProviderId, providerId, StringComparison.Ordinal))
            {
                return session.Entries[i].CurrentScale;
            }
        }

        return 1.0;
    }

    public void Begin(string agentId, string providerId, PointerEvent e)
    {
        if (_disposed) return;
        if (e.PointerType == PointerType.Mouse
            && e.Button != PointerButtons.Left
            && !e.Buttons.HasFlag(PointerButtons.Left))
        {
            return;
        }

        if (_session is { IsSettling: true })
        {
            CompletePendingSettleImmediate();
            return;
        }

        if (_session is not null)
        {
            AbortImmediate(invalidate: false);
        }

        var listEl = _listRef.Current;
        if (listEl is null || string.IsNullOrEmpty(providerId)) return;

        var listTop = listEl.BoundingRect.Y;
        var entries = CollectEntries(listEl, listTop);
        var originIndex = entries.FindIndex(entry => string.Equals(entry.ProviderId, providerId, StringComparison.Ordinal));
        if (originIndex < 0 || entries.Count < 2) return;

        var gap = DefaultGap;
        var measuredGap = entries[1].RestTop - (entries[0].RestTop + entries[0].Height);
        if (measuredGap >= 0.0 && measuredGap <= 24.0)
        {
            gap = measuredGap;
        }

        var tierTop = entries[0].RestTop;
        var tierBottom = entries[^1].RestTop + entries[^1].Height;
        var pointerListY = e.Position.Y - listTop;

        var session = new DragSession
        {
            Generation = ++_generation,
            AgentId = agentId,
            Entries = entries,
            OriginIndex = originIndex,
            TargetIndex = originIndex,
            PointerStartListY = pointerListY,
            Gap = gap,
            TierTop = tierTop,
            TierBottom = tierBottom,
            PointerId = e.PointerId,
        };

        _session = session;
        IsDragging = true;
        DraggingId = providerId;

        listEl.SetPointerCapture(e.PointerId);
        listEl.Focus();

        var (useSpring, clock) = _resolveMotion();
        var dragged = entries[originIndex];
        dragged.SetElevated(true);
        dragged.AnimateScale(LiftScale, clock, useSpring);

        _invalidate();
        e.StopPropagation();
    }

    public void Move(PointerEvent e)
    {
        if (_session is not { IsSettling: false } session) return;
        if (e.PointerType == PointerType.Mouse && !e.Buttons.HasFlag(PointerButtons.Left))
        {
            Finish(session, commit: true);
            e.StopPropagation();
            return;
        }

        var listEl = _listRef.Current;
        if (listEl is null) return;

        var pointerListY = e.Position.Y - listEl.BoundingRect.Y;
        UpdatePosition(session, pointerListY);
        e.StopPropagation();
    }

    public void Up(PointerEvent e)
    {
        if (_session is not { IsSettling: false } session) return;
        if (_listRef.Current is { } listEl)
        {
            var pointerListY = e.Position.Y - listEl.BoundingRect.Y;
            UpdatePosition(session, pointerListY);
        }

        e.StopPropagation();
        Finish(session, commit: true);
    }

    public void Cancel(PointerEvent e)
    {
        if (_session is not { IsSettling: false } session) return;
        e.StopPropagation();
        Finish(session, commit: false);
    }

    public void KeyDown(KeyEvent e)
    {
        if (_session is { IsSettling: false } session
            && (e.PhysicalKey == PhysicalKey.Escape || string.Equals(e.Key, "Escape", StringComparison.Ordinal)))
        {
            e.StopPropagation();
            Finish(session, commit: false);
        }
    }

    /// <summary>
    /// Ensures any active or settling drag stays consistent with the current agent and provider list.
    /// </summary>
    public void SyncWithOrder(string agentId, IReadOnlyList<string> providerIds)
    {
        var session = _session;
        if (session is null) return;

        var matches = string.Equals(session.AgentId, agentId, StringComparison.Ordinal)
            && session.Entries.Count == providerIds.Count;
        if (matches)
        {
            for (var i = 0; i < providerIds.Count; i++)
            {
                if (!string.Equals(session.Entries[i].ProviderId, providerIds[i], StringComparison.Ordinal))
                {
                    matches = false;
                    break;
                }
            }
        }

        if (!matches)
        {
            AbortImmediate(invalidate: false);
        }
    }

    public void AbortImmediate(bool invalidate = true)
    {
        IsDragging = false;
        DraggingId = null;

        if (_session is { } session)
        {
            session.IsSettling = true;
            _listRef.Current?.ReleasePointerCapture(session.PointerId);
            CleanupVisuals(session);
            _session = null;
        }

        if (invalidate && _isMounted())
        {
            _invalidate();
        }
    }

    public void CompletePendingSettleImmediate()
    {
        if (_session is not { } session) return;

        var pending = session.PendingCommit;
        AbortImmediate(invalidate: false);
        if (pending is { } move)
        {
            _onCommit(move.AgentId, move.FromIndex, move.ToIndex);
        }

        if (_isMounted())
        {
            _invalidate();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        AbortImmediate(invalidate: false);
    }

    private void UpdatePosition(DragSession session, double pointerListY)
    {
        var dragged = session.Entries[session.OriginIndex];
        var rawOffset = pointerListY - session.PointerStartListY;
        var minOffset = (session.TierTop - EdgeOvershoot) - dragged.RestTop;
        var maxOffset = (session.TierBottom + EdgeOvershoot - dragged.Height) - dragged.RestTop;
        var clampedOffset = Math.Clamp(rawOffset, minOffset, maxOffset);

        dragged.SetOffsetImmediate(clampedOffset);

        var draggedTop = dragged.RestTop + clampedOffset;
        var draggedBottom = draggedTop + dragged.Height;
        var changed = false;

        // Swap upward once the dragged row's top edge crosses the neighbor above's vertical center.
        while (session.TargetIndex > 0)
        {
            var prevOrigIdx = GetOriginalIndexAtSlot(session, session.TargetIndex - 1);
            var prevSlotTop = ComputeSlotTop(session, session.TargetIndex - 1);
            var prevCenter = prevSlotTop + (session.Entries[prevOrigIdx].Height * 0.5);
            if (draggedTop < prevCenter)
            {
                session.TargetIndex--;
                changed = true;
            }
            else
            {
                break;
            }
        }

        // Swap downward once the dragged row's bottom edge crosses the neighbor below's vertical center.
        while (session.TargetIndex < session.Entries.Count - 1)
        {
            var nextOrigIdx = GetOriginalIndexAtSlot(session, session.TargetIndex + 1);
            var nextSlotTop = ComputeSlotTop(session, session.TargetIndex + 1);
            var nextCenter = nextSlotTop + (session.Entries[nextOrigIdx].Height * 0.5);
            if (draggedBottom > nextCenter)
            {
                session.TargetIndex++;
                changed = true;
            }
            else
            {
                break;
            }
        }

        if (changed)
        {
            ApplyNeighborDisplacements(session);
        }
    }

    private void ApplyNeighborDisplacements(DragSession session)
    {
        var (useSpring, clock) = _resolveMotion();
        var top = session.TierTop;
        for (var slot = 0; slot < session.Entries.Count; slot++)
        {
            var origIdx = GetOriginalIndexAtSlot(session, slot);
            var entry = session.Entries[origIdx];
            if (origIdx != session.OriginIndex)
            {
                var targetOffset = top - entry.RestTop;
                if (Math.Abs(entry.TargetOffsetY - targetOffset) > 0.1)
                {
                    entry.AnimateOffset(targetOffset, clock, useSpring, onSettled: null);
                }
            }

            top += entry.Height + session.Gap;
        }
    }

    private void Finish(DragSession session, bool commit)
    {
        if (!ReferenceEquals(_session, session) || session.IsSettling) return;

        session.IsSettling = true;
        _listRef.Current?.ReleasePointerCapture(session.PointerId);

        IsDragging = false;
        DraggingId = null;

        var (useSpring, clock) = _resolveMotion();
        var dragged = session.Entries[session.OriginIndex];

        double landingOffset;
        if (commit && session.TargetIndex != session.OriginIndex)
        {
            session.PendingCommit = new PendingMove(session.AgentId, session.OriginIndex, session.TargetIndex);
            landingOffset = ComputeSlotTop(session, session.TargetIndex) - dragged.RestTop;
        }
        else
        {
            landingOffset = 0.0;
            for (var i = 0; i < session.Entries.Count; i++)
            {
                if (i == session.OriginIndex) continue;

                var entry = session.Entries[i];
                if (Math.Abs(entry.TargetOffsetY) > 0.1 || Math.Abs(entry.CurrentOffsetY) > 0.1)
                {
                    entry.AnimateOffset(0.0, clock, useSpring, onSettled: null);
                }
            }
        }

        dragged.AnimateScale(1.0, clock, useSpring);

        // Clear the dragging class right away so lift shadow fades out while the row springs to rest.
        if (_isMounted())
        {
            _invalidate();
        }

        var expectedGen = session.Generation;
        dragged.AnimateOffset(
            landingOffset,
            clock,
            useSpring,
            onSettled: () =>
            {
                if (_disposed || !_isMounted() || !ReferenceEquals(_session, session) || session.Generation != expectedGen)
                {
                    return;
                }

                CompleteSettle(session);
            });
    }

    private void CompleteSettle(DragSession session)
    {
        var pending = session.PendingCommit;
        CleanupVisuals(session);
        _session = null;

        if (pending is { } move)
        {
            _onCommit(move.AgentId, move.FromIndex, move.ToIndex);
        }

        if (_isMounted())
        {
            _invalidate();
        }
    }

    private static List<DragEntry> CollectEntries(Element listEl, double listTop)
    {
        var results = new List<DragEntry>();
        var children = listEl.ElementChildren;
        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (!string.Equals(child.GetAttribute("data-slot"), "gateway-route", StringComparison.Ordinal))
            {
                continue;
            }

            var providerId = child.GetAttribute("data-provider-id");
            var bounds = child.BoundingRect;
            if (!string.IsNullOrEmpty(providerId) && bounds.Height > 0.0)
            {
                results.Add(new DragEntry(providerId, child, bounds.Top - listTop, bounds.Height));
            }
        }

        results.Sort(static (a, b) => a.RestTop.CompareTo(b.RestTop));
        return results;
    }

    private static void CleanupVisuals(DragSession session)
    {
        for (var i = 0; i < session.Entries.Count; i++)
        {
            session.Entries[i].ResetAndDispose();
        }
    }

    private static int GetOriginalIndexAtSlot(DragSession session, int slot)
    {
        var origin = session.OriginIndex;
        var target = session.TargetIndex;
        if (slot == target) return origin;
        if (target > origin) return slot >= origin && slot < target ? slot + 1 : slot;
        if (target < origin) return slot > target && slot <= origin ? slot - 1 : slot;
        return slot;
    }

    private static double ComputeSlotTop(DragSession session, int slot)
    {
        var top = session.TierTop;
        for (var k = 0; k < slot; k++)
        {
            var origIdx = GetOriginalIndexAtSlot(session, k);
            top += session.Entries[origIdx].Height + session.Gap;
        }

        return top;
    }

    private sealed record PendingMove(string AgentId, int FromIndex, int ToIndex);

    private sealed class DragEntry(string providerId, Element element, double restTop, double height)
    {
        private MotionValue? _offsetMotion;
        private MotionValue? _scaleMotion;
        private int _offsetGeneration;
        private int _scaleGeneration;
        private bool _disposed;

        public string ProviderId { get; } = providerId;

        public Element Element { get; } = element;

        public double RestTop { get; } = restTop;

        public double Height { get; } = height;

        public double CurrentOffsetY { get; private set; }

        public double TargetOffsetY { get; private set; }

        public double CurrentScale { get; private set; } = 1.0;

        public void SetElevated(bool elevated)
        {
            Element.SetStyleOverride("z-index", elevated ? "100" : null);
            Element.SetStyleOverride("will-change", elevated ? "transform" : null);
        }

        public void SetOffsetImmediate(double y)
        {
            _offsetGeneration++;
            _offsetMotion?.Stop();
            _offsetMotion?.Jump(y);
            CurrentOffsetY = y;
            TargetOffsetY = y;
            ApplyTransform();
        }

        public void AnimateOffset(double targetY, UIClock? clock, bool useSpring, Action? onSettled)
        {
            var generation = ++_offsetGeneration;
            TargetOffsetY = targetY;

            if (!useSpring || clock is null || Math.Abs(CurrentOffsetY - targetY) < 0.25)
            {
                _offsetMotion?.Stop();
                _offsetMotion?.Jump(targetY);
                CurrentOffsetY = targetY;
                ApplyTransform();
                onSettled?.Invoke();
                return;
            }

            Element.SetStyleOverride("will-change", "transform");
            _offsetMotion ??= new MotionValue(CurrentOffsetY)
            {
                OnUpdate = value =>
                {
                    if (_disposed) return;
                    CurrentOffsetY = value;
                    ApplyTransform();
                },
            };

            _offsetMotion.AnimateTo(
                clock,
                targetY,
                ArcSpring.Snappy,
                initialVelocity: null,
                onSettled: () =>
                {
                    if (_disposed || generation != _offsetGeneration) return;
                    CurrentOffsetY = targetY;
                    ApplyTransform();
                    onSettled?.Invoke();
                });
        }

        public void AnimateScale(double targetScale, UIClock? clock, bool useSpring)
        {
            var generation = ++_scaleGeneration;

            if (!useSpring || clock is null || Math.Abs(CurrentScale - targetScale) < 0.0005)
            {
                _scaleMotion?.Stop();
                _scaleMotion?.Jump(targetScale);
                CurrentScale = targetScale;
                ApplyTransform();
                return;
            }

            _scaleMotion ??= new MotionValue(CurrentScale)
            {
                OnUpdate = value =>
                {
                    if (_disposed) return;
                    CurrentScale = value;
                    ApplyTransform();
                },
            };

            _scaleMotion.AnimateTo(
                clock,
                targetScale,
                ArcSpring.Snappy,
                initialVelocity: null,
                onSettled: () =>
                {
                    if (_disposed || generation != _scaleGeneration) return;
                    CurrentScale = targetScale;
                    ApplyTransform();
                });
        }

        public void ResetAndDispose()
        {
            _disposed = true;
            _offsetGeneration++;
            _scaleGeneration++;
            _offsetMotion?.Dispose();
            _offsetMotion = null;
            _scaleMotion?.Dispose();
            _scaleMotion = null;
            CurrentOffsetY = 0.0;
            TargetOffsetY = 0.0;
            CurrentScale = 1.0;
            Element.SetStyleOverride("transform", null);
            Element.SetStyleOverride("z-index", null);
            Element.SetStyleOverride("will-change", null);
        }

        private void ApplyTransform()
        {
            var hasOffset = Math.Abs(CurrentOffsetY) > 0.01;
            var hasScale = Math.Abs(CurrentScale - 1.0) > 0.0005;
            if (!hasOffset && !hasScale)
            {
                Element.SetStyleOverride("transform", null);
                return;
            }

            var value = hasScale
                ? FormattableString.Invariant($"translateY({CurrentOffsetY:0.##}px) scale({CurrentScale:0.####})")
                : FormattableString.Invariant($"translateY({CurrentOffsetY:0.##}px)");
            Element.SetStyleOverride("transform", value);
        }
    }

    private sealed class DragSession
    {
        public required int Generation { get; init; }

        public required string AgentId { get; init; }

        public required List<DragEntry> Entries { get; init; }

        public required int OriginIndex { get; init; }

        public int TargetIndex { get; set; }

        public required double PointerStartListY { get; init; }

        public required double Gap { get; init; }

        public required double TierTop { get; init; }

        public required double TierBottom { get; init; }

        public required long PointerId { get; init; }

        public bool IsSettling { get; set; }

        public PendingMove? PendingCommit { get; set; }
    }
}
