using AwA.Arc;
using AwAUI;
using AwAUI.UI;
using Octopus.App.Common;
using K = Octopus.App.Localization.AppLangResourceKind;
using UiInput = AwAUI.UI.Input;

namespace Octopus.App.Sidebar;

public sealed partial class AwNavigationRailView
{
    private readonly Ref<Element> _search = new();
    private readonly ScrollController _pickerScroll = new();
    private int _pickerRows;
    private Size _pickerViewport;
    private double _pickerAnchorTop;
    private bool _open;
    private bool _confirmReset;
    private string _query = "";

    private double RailRight => _rail.Current?.GetBoundingClientRect().Right ?? Width;

    private void TogglePicker()
    {
        if (_open)
        {
            ClosePicker();
            return;
        }

        _open = true;
        _query = "";
        _confirmReset = false;
        _pickerScroll.JumpTo(0, 0);
        _pickerViewport = Root?.ViewportSize ?? new Size(1280, 820);
        CapturePickerPosition();
        Invalidate();
        Root?.RequestAfterLayout(() => _search.Current?.Focus());
    }

    private void CapturePickerPosition()
    {
        // Pinning moves the trigger. Keep both the popup and the other pin targets under the pointer until the next open.
        _pickerAnchorTop = (_more.Current?.GetBoundingClientRect().Top ?? 10) - 8;
        _pickerRows = (PickerPages().Count() + 2) / 3;
    }

    // Keep optional pages in catalog order while pinning. Fixed pages appear only on overflow or explicit search.
    private IEnumerable<Item> PickerPages() =>
        _pinned.Skip(_capacity).Where(static item => item.Required)
            .Concat(_catalog.Where(static item => !item.Required));

    private void ClosePicker(bool restoreFocus = false)
    {
        if (!_open) return;
        _open = false;
        if (restoreFocus) _more.Current?.Focus();
        Invalidate();
    }

    private Node BuildPicker(NavigationOrder order)
    {
        var children = new NodeList();
        if (_open)
        {
            children.Add(new Portal
            {
                ZOrder = 47,
                Children =
                [
                    new Div
                    {
                        // Let users move a newly pinned shortcut or open another feature without dismissing the picker first.
                        Style = FormattableString.Invariant($"position:absolute;top:0;bottom:0;right:0;left:{RailRight:0.#}px;"),
                        Attributes = { ["data-slot"] = "navigation-scrim" },
                        OnPointerDown = e =>
                        {
                            e.StopPropagation();
                            ClosePicker();
                        },
                    },
                ],
            });
        }

        children.Add(new AwArcPopupSurface
        {
            Key = "navigation-popup",
            Slot = "navigation-picker",
            Class = "octopus-nav-picker",
            UsePortal = true,
            PortalZOrder = 48,
            Present = _open,
            Side = "right",
            Origin = "top left",
            StopPointerDown = true,
            StopClick = true,
            OnKeyDown = HandleKey,
            Style = _open ? PickerStyle() : "",
            Children = _open ? [BuildPickerContent(order)] : [],
        });
        return new Fragment(children);
    }

    private string PickerStyle()
    {
        var left = RailRight + 4;
        var width = Math.Clamp(_pickerViewport.Width - left - 10, 0, 344);
        // Header, search, footer and padding occupy 142px. A grid row includes its 2px gap.
        var height = Math.Min(142 + (64 * Math.Max(1, _pickerRows)), _pickerViewport.Height * 0.75);
        var top = Math.Clamp(_pickerAnchorTop, 10, Math.Max(10, _pickerViewport.Height - height - 10));
        return FormattableString.Invariant($"position:absolute;left:{left:0.#}px;top:{top:0.#}px;width:{width:0.#}px;height:{height:0.#}px;");
    }

    private Div BuildPickerContent(NavigationOrder order)
    {
        var rows = new NodeList();
        var query = _query.Trim();
        var pages = query.Length == 0 ? PickerPages() : _catalog.Where(item =>
            item.Label.Contains(query, StringComparison.CurrentCultureIgnoreCase)
            || item.Id.Contains(query, StringComparison.OrdinalIgnoreCase));
        var items = pages.ToList();
        var columns = Math.Clamp(items.Count, 1, 3);
        for (var i = 0; i < items.Count; i += columns)
        {
            var tiles = new NodeList();
            for (var j = i; j < i + columns; j++)
            {
                tiles.Add(j < items.Count ? BuildTile(items[j], order) : new Div { Class = "octopus-nav-spacer" });
            }
            rows.Add(new Div { Class = "octopus-nav-grid-row", Children = tiles });
        }

        if (rows.Count == 0)
        {
            rows.Add(new Text(T(K.NavigationNoMatches)) { Class = "octopus-nav-empty" });
        }

        var search = new UiInput
        {
            Ref = _search,
            Class = "octopus-nav-input",
            Value = _query,
            Placeholder = T(K.NavigationSearch),
            Attributes = { ["data-slot"] = "navigation-search", ["aria-label"] = T(K.NavigationSearch) },
            OnInput = e =>
            {
                _query = e.Value;
                _confirmReset = false;
                _pickerScroll.JumpTo(0, 0);
                Invalidate();
            },
            OnSubmit = _ =>
            {
                if (items.Count > 0 && query.Length > 0) Open(items[0]);
            },
        };
        return new Div
        {
            Class = "octopus-nav-picker-content",
            OnPointerMove = MoveDrag,
            OnPointerUp = ReleaseDrag,
            OnPointerCancel = _ => CancelDrag(),
            Children =
            [
                new Div
                {
                    Class = "octopus-nav-picker-header",
                    Children =
                    [
                        new Text(T(K.NavigationMore)) { Class = "octopus-nav-heading" },
                        new Div { Class = "octopus-nav-spacer" },
                        TextButton(T(K.NavigationSingle), "navigation-single", () =>
                        {
                            ClosePicker();
                            OnNavigate?.Invoke(NavigationOrder.SwitchToSingle);
                        }),
                    ],
                },
                new Div
                {
                    Class = "octopus-nav-search",
                    Children = [new Svg(ArcIcons.Search) { Style = "width:15px;height:15px;" }, search],
                },
                new ScrollArea
                {
                    Class = "flex-1 min-h-0",
                    ScrollController = _pickerScroll,
                    ShowFadeMask = false,
                    Children = [new Div { Class = "octopus-nav-groups", Children = rows }],
                },
                BuildPickerFooter(order),
            ],
        };
    }

    private Div BuildTile(Item item, NavigationOrder order)
    {
        var tile = Button(item.Label, () => Open(item));
        var active = State is { } state && item.Id == (ActivePageId ?? NavigationOrder.CurrentPage(state));
        tile.Class = "octopus-nav-tile" + (active ? " active" : "");
        tile.Attributes["data-nav-feature"] = item.Id;
        tile.Attributes["aria-current"] = active ? "page" : "false";
        tile.OnPointerDown = e => BeginDrag(item, e, fromPicker: true);
        tile.Children = [Glyph(item.Icon), new Text(item.Label) { Class = "octopus-nav-feature-name" }];
        var children = new NodeList { tile };
        if (!item.Required)
        {
            var pinned = order.IsPinned(item.Id);
            var label = T(pinned ? K.NavigationUnpin : K.NavigationPin);
            var pin = Button(label + " · " + item.Label, () =>
            {
                if (pinned) order.Unpin(item.Id);
                else order.PlaceBefore(item.Id, null);
                _confirmReset = false;
            });
            pin.Class = "octopus-nav-pin" + (pinned ? " pinned" : "");
            pin.Attributes["data-nav-pin"] = item.Id;
            pin.Attributes["aria-pressed"] = pinned ? "true" : "false";
            pin.Children = [new Svg(ArcIcons.Pin) { Style = "width:13px;height:13px;" }];
            children.Add(pin);
        }

        return new Div
        {
            Key = "tile:" + item.Id,
            Class = "octopus-nav-cell",
            Children = children,
        };
    }

    private Div BuildPickerFooter(NavigationOrder order)
    {
        var footer = new Div { Class = "octopus-nav-picker-footer", Children = [] };
        if (_confirmReset)
        {
            footer.Children.Add(new Text(T(K.NavigationResetConfirm)) { Class = "octopus-nav-confirm" });
            footer.Children.Add(TextButton(T(K.Cancel), "navigation-reset-cancel", () =>
            {
                _confirmReset = false;
                Invalidate();
            }));
            footer.Children.Add(TextButton(T(K.LaunchMcpResetDefault), "navigation-reset-confirm", () =>
            {
                _confirmReset = false;
                order.Reset();
            }));
        }
        else
        {
            footer.Children.Add(new Text(T(K.NavigationPickerHint)) { Class = "octopus-nav-confirm" });
            if (!order.IsDefault)
            {
                footer.Children.Add(TextButton(T(K.NavigationReset), "navigation-reset", () =>
                {
                    _confirmReset = true;
                    Invalidate();
                }));
            }
        }

        return footer;
    }

    private static Div TextButton(string title, string slot, Action action)
    {
        var button = Button(title, action);
        button.Class = "octopus-nav-text-button";
        button.Attributes["data-slot"] = slot;
        button.Children = [new Text(title)];
        return button;
    }
}
