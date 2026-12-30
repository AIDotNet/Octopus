using AwAUI.Controls.Primitives;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.Localization;

namespace Octopus.App.Common;

// A single delayed tooltip per window keeps icon buttons in their original layout and hit-test tree.
internal sealed partial class AwIconTips : Component
{
    private Element? _anchor;
    private string? _content;
    private IDisposable? _delay;
    private UIRoot? _owner;

    protected override void OnMount()
    {
        if (Root is not { } root) return;
        _owner = root;
        root.Input.PreviewPointerDown += Dismiss;
        root.Input.PreviewKeyDown += Dismiss;
        root.LayoutCompleted += CheckAnchor;
    }

    protected override void OnUnmount()
    {
        if (_owner is { } root)
        {
            root.Input.PreviewPointerDown -= Dismiss;
            root.Input.PreviewKeyDown -= Dismiss;
            root.LayoutCompleted -= CheckAnchor;
        }
        _owner = null;
        Dismiss();
    }

    internal void Move(PointerEvent e)
    {
        if (e.PointerType != PointerType.Mouse || e.Buttons != PointerButtons.None)
        {
            Dismiss();
            return;
        }

        Element? candidate = null;
        for (var el = e.Target; el is not null; el = el.Parent)
        {
            // Arc triggers own their hover state, delay and accessible description.
            if (el.GetAttribute("data-slot") == "arc-tooltip-trigger")
            {
                Dismiss();
                return;
            }
            if (candidate is null && Label(el) is not null) candidate = el;
        }
        if (candidate == _anchor) return;
        Dismiss();
        if (candidate is null || Root?.Clock is not { } clock) return;
        _anchor = candidate;
        _delay = clock.Schedule(TimeSpan.FromMilliseconds(250), Show);
    }

    private static string? Label(Element el)
    {
        if (el.GetAttribute("title") is { Length: > 0 } title) return title;
        if (el.GetAttribute("aria-label") is not { Length: > 0 } label) return null;
        return el.GetAttribute("data-slot") switch
        {
            "arc-caption-close" => AppLangResources.Get(AppLangResourceKind.CloseWindow),
            "arc-caption-minimize" => AppLangResources.Get(AppLangResourceKind.MinimizeWindow),
            "arc-caption-maximize" => AppLangResources.Get(label == "Restore window"
                ? AppLangResourceKind.CloudDesktopRestoreWindow : AppLangResourceKind.MaximizeWindow),
            _ when el is ButtonElement || el.Role is Role.Button or Role.Tab or Role.Link or Role.Switch
                || el.GetAttribute("role") == "button" || el.Tag == "button"
                || (el.Children.Count <= 3 && el.Children.Any(static child => child.Tag == "svg")) => label,
            _ => null,
        };
    }

    private void Show()
    {
        _delay = null;
        if (_anchor is not { IsAttached: true } anchor || !anchor.IsInclusiveAncestorOf(_owner?.Input.HoveredElement))
        {
            Dismiss();
            return;
        }
        var text = Label(anchor);
        if (string.IsNullOrWhiteSpace(text) || text == anchor.TextContent.Trim()) return;
        _content = text;
        Invalidate();
    }

    private void CheckAnchor(UIRoot root)
    {
        if (_anchor is { } anchor && (!anchor.IsAttached || !anchor.IsInclusiveAncestorOf(root.Input.HoveredElement)
            || (_content is not null && _content != Label(anchor))))
        {
            Dismiss();
        }
    }

    internal void Leave(Event e) => Dismiss();

    private void Dismiss(Event e) => Dismiss();

    private void Dismiss()
    {
        _delay?.Dispose();
        _delay = null;
        _anchor = null;
        if (_content is null) return;
        _content = null;
        if (_owner is not null) Invalidate();
    }

    protected override Node Build()
    {
        if (_content is not { } text || _anchor is not { } anchor) return new Fragment();
        return new Portal
        {
            ZOrder = 1000,
            Children =
            [
                new Popper
                {
                    Children =
                    [
                        new PopperAnchor { VirtualRect = anchor.GetBoundingClientRect },
                        new PopperContent
                        {
                            Side = Side.Top,
                            SideOffset = 8,
                            CollisionPadding = 8,
                            Role = Role.Tooltip,
                            Class = "z-50 w-fit max-w-[15rem] rounded-control border border-background/15 bg-foreground px-3.5 py-2 " +
                                "text-xs font-medium text-background shadow-raised pointer-events-none select-none",
                            Attributes = new AttributeDictionary { ["data-slot"] = "arc-tooltip-content", ["data-state"] = "open" },
                            Children = [text],
                        },
                    ],
                },
            ],
        };
    }
}
