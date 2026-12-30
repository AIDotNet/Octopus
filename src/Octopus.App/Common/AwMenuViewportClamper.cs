using System.Globalization;
using System.Runtime.CompilerServices;
using AwAUI.UI;

namespace Octopus.App.Common;

/// <summary>
/// Keeps floating Arc menus (<c>[data-slot="arc-menu-content"]</c> inside <c>[data-aw-popper-content-wrapper]</c>)
/// clamped inside the visible viewport with collision padding when tall menus overflow both above and below the anchor.
/// </summary>
/// <remarks>
/// <c>PopperLayout</c> configures <c>ShiftMiddleware</c> with <c>CrossAxis = false</c>, so vertically-placed menus
/// (<c>Side.Bottom</c> / <c>Side.Top</c>) never shift vertically when both sides overflow. Clamping the wrapper's
/// <c>left</c>/<c>top</c> coordinates here (paired with viewport-bounded <c>max-height</c> and <c>overflow-y: auto</c>
/// in <see cref="Appearance.OctopusThemeStyles"/>) keeps every menu inside the window and scrollable.
/// </remarks>
internal sealed class AwMenuViewportClamper : ElementTreeObserver
{
    internal const float ViewportPadding = 8f;
    private const float ClampEpsilon = 0.25f;

    private static readonly ConditionalWeakTable<UIRoot, AwMenuViewportClamper> AttachedRoots = new();

    private readonly UIRoot _root;
    private readonly HashSet<Element> _trackedWrappers = [];
    private bool _clamping;

    private AwMenuViewportClamper(UIRoot root)
    {
        _root = root;
        TrackMenusInSubtree(root.RootElement);
        root.AddObserver(this);
        root.LayoutCompleted += OnLayoutCompleted;
    }

    /// <summary>Attaches the viewport clamper to <paramref name="root"/> once (idempotent).</summary>
    public static bool Attach(UIRoot? root)
    {
        if (root is null)
        {
            return false;
        }

        if (AttachedRoots.TryGetValue(root, out _))
        {
            return false;
        }

        var clamper = new AwMenuViewportClamper(root);
        if (!AttachedRoots.TryAdd(root, clamper))
        {
            root.RemoveObserver(clamper);
            root.LayoutCompleted -= clamper.OnLayoutCompleted;
            return false;
        }

        return true;
    }

    public override void OnChildInserted(Element parent, Element child)
    {
        TrackMenusInSubtree(child);
    }

    public override void OnChildRemoved(Element parent, Element child)
    {
        if (_trackedWrappers.Count == 0)
        {
            return;
        }

        UntrackMenusInSubtree(child);
    }

    public override void OnInlineStyleChanged(Element element)
    {
        if (_clamping || !_trackedWrappers.Contains(element))
        {
            return;
        }

        ClampWrapper(element);
    }

    private void OnLayoutCompleted(UIRoot root)
    {
        if (_clamping || _trackedWrappers.Count == 0)
        {
            return;
        }

        List<Element>? detached = null;
        foreach (var wrapper in _trackedWrappers)
        {
            if (!wrapper.IsAttached || !IsArcMenuWrapper(wrapper))
            {
                detached ??= [];
                detached.Add(wrapper);
                continue;
            }

            ClampWrapper(wrapper);
        }

        if (detached is not null)
        {
            for (var i = 0; i < detached.Count; i++)
            {
                _trackedWrappers.Remove(detached[i]);
            }
        }
    }

    private void ClampWrapper(Element wrapper)
    {
        if (!wrapper.IsAttached || !wrapper.IsRendered || !IsArcMenuWrapper(wrapper))
        {
            return;
        }

        var viewport = _root.ViewportSize;
        var bounds = wrapper.BoundingRect;
        if (!float.IsFinite(viewport.Width) || !float.IsFinite(viewport.Height)
            || viewport.Width <= 0f || viewport.Height <= 0f
            || !bounds.IsFinite || bounds.Width <= 0f || bounds.Height <= 0f)
        {
            return;
        }

        var style = wrapper.InlineStyle;
        var rawLeft = TryParseLastPxDeclaration(style, "left", out var parsedLeft) ? parsedLeft : bounds.Left;
        var rawTop = TryParseLastPxDeclaration(style, "top", out var parsedTop) ? parsedTop : bounds.Top;

        var clampedLeft = ClampAxis(rawLeft, bounds.Width, viewport.Width, ViewportPadding);
        var clampedTop = ClampAxis(rawTop, bounds.Height, viewport.Height, ViewportPadding);

        var needsLeft = MathF.Abs(clampedLeft - rawLeft) > ClampEpsilon;
        var needsTop = MathF.Abs(clampedTop - rawTop) > ClampEpsilon;
        if (!needsLeft && !needsTop)
        {
            return;
        }

        _clamping = true;
        try
        {
            if (needsLeft)
            {
                wrapper.SetStyleOverride("left", FormatPx(clampedLeft));
            }

            if (needsTop)
            {
                wrapper.SetStyleOverride("top", FormatPx(clampedTop));
            }
        }
        finally
        {
            _clamping = false;
        }
    }

    private void TrackMenusInSubtree(Element root)
    {
        if (IsArcMenuWrapper(root))
        {
            _trackedWrappers.Add(root);
        }

        var children = root.ElementChildren;
        for (var i = 0; i < children.Count; i++)
        {
            TrackMenusInSubtree(children[i]);
        }
    }

    private void UntrackMenusInSubtree(Element root)
    {
        _trackedWrappers.Remove(root);

        var children = root.ElementChildren;
        for (var i = 0; i < children.Count; i++)
        {
            UntrackMenusInSubtree(children[i]);
        }
    }

    private static bool IsArcMenuWrapper(Element element)
    {
        if (element.GetAttribute("data-aw-popper-content-wrapper") is null)
        {
            return false;
        }

        var children = element.ElementChildren;
        if (children.Count == 0)
        {
            return false;
        }

        return string.Equals(children[0].GetAttribute("data-slot"), "arc-menu-content", StringComparison.Ordinal);
    }

    internal static float ClampAxis(float coordinate, float extent, float viewportExtent, float padding)
    {
        if (!float.IsFinite(coordinate) || !float.IsFinite(extent) || !float.IsFinite(viewportExtent) || viewportExtent <= 0f)
        {
            return coordinate;
        }

        var effectivePadding = MathF.Min(padding, viewportExtent * 0.5f);
        var max = MathF.Max(effectivePadding, viewportExtent - effectivePadding - extent);
        return Math.Clamp(coordinate, effectivePadding, max);
    }

    internal static bool TryParseLastPxDeclaration(string? inlineStyle, string property, out float value)
    {
        value = 0f;
        if (string.IsNullOrWhiteSpace(inlineStyle))
        {
            return false;
        }

        var found = false;
        var span = inlineStyle.AsSpan();
        while (!span.IsEmpty)
        {
            var sep = span.IndexOf(';');
            ReadOnlySpan<char> decl;
            if (sep >= 0)
            {
                decl = span[..sep];
                span = span[(sep + 1)..];
            }
            else
            {
                decl = span;
                span = [];
            }

            var colon = decl.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            var name = decl[..colon].Trim();
            if (!name.Equals(property.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var rawVal = decl[(colon + 1)..].Trim();
            if (rawVal.EndsWith("px".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                rawVal = rawVal[..^2].Trim();
            }

            if (float.TryParse(rawVal, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                && float.IsFinite(parsed))
            {
                value = parsed;
                found = true;
            }
        }

        return found;
    }

    private static string FormatPx(float value) =>
        string.Create(CultureInfo.InvariantCulture, $"{MathF.Round(value, 2):0.##}px");
}
