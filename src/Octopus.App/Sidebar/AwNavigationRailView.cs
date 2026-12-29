using System.Globalization;
using AwA.Arc;
using AwAUI.Svg;
using AwAUI.UI;
using Octopus.App.Fleet;
using Octopus.App.Localization;
using Octopus.App.Plugins;
using Octopus.App.Plugins.Live;
using Octopus.App.Shell;
using K = Octopus.App.Localization.AppLangResourceKind;

namespace Octopus.App.Sidebar;

/// <summary>Top-level pages for the split layout. The project icon rail belongs to the classic layout.</summary>
public sealed partial class AwNavigationRailView : Component
{
    public const int Width = 52;
    private const int SlotHeight = 44;
    private const int FooterHeight = 100;
    private const int TopInset = 6;
    private const int DividerHeight = 14;

    private static readonly SvgDocument OpenProjectsIcon = SvgDocument.Parse(
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="currentColor">
          <path d="M2 6a3 3 0 0 1 3-3h4.2c.8 0 1.5.3 2.1.9L13.4 6H19a3 3 0 0 1 3 3H2z"/>
          <path d="M2 10.5h20V18a3 3 0 0 1-3 3H5a3 3 0 0 1-3-3z"/>
        </svg>
        """);

    private static readonly SvgDocument MoreIcon = SvgDocument.Parse(
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="currentColor">
          <circle cx="5" cy="5" r="1.6"/><circle cx="12" cy="5" r="1.6"/><circle cx="19" cy="5" r="1.6"/>
          <circle cx="5" cy="12" r="1.6"/><circle cx="12" cy="12" r="1.6"/><circle cx="19" cy="12" r="1.6"/>
          <circle cx="5" cy="19" r="1.6"/><circle cx="12" cy="19" r="1.6"/><circle cx="19" cy="19" r="1.6"/>
        </svg>
        """);

    private sealed record Item(string Id, string Label, SvgDocument Icon)
    {
        public bool Required => NavigationOrder.IsRequired(Id);
    }

    private readonly Ref<Element> _rail = new();
    private readonly Ref<Element> _more = new();
    private readonly List<Item> _catalog = [];
    private readonly List<Item> _pinned = [];
    private int _capacity = 4;

    public AwSidebarState? State { get; set; }

    public LayoutCustomizerState? Layout { get; set; }

    public IReadOnlyList<AwPluginViewDescriptor>? Views { get; set; }

    public Action<string>? OnNavigate { get; set; }

    public string? ActivePageId { get; set; }

    public Action<Func<bool>?>? OnRegisterDismiss { get; set; }

    private static string T(K key) => AppLangResources.Get(key);

    protected override void OnMount()
    {
        AwSidebarStyles.EnsureRegistered();
        State?.Changed += OnStateChanged;
        Layout?.Navigation.Changed += OnStateChanged;
        AppLangResources.LanguageChanged += OnLanguageChanged;
        Root?.LayoutCompleted += OnLayoutCompleted;
        OnRegisterDismiss?.Invoke(Dismiss);
    }

    protected override void OnUnmount()
    {
        State?.Changed -= OnStateChanged;
        Layout?.Navigation.Changed -= OnStateChanged;
        AppLangResources.LanguageChanged -= OnLanguageChanged;
        Root?.LayoutCompleted -= OnLayoutCompleted;
        OnRegisterDismiss?.Invoke(null);
        CancelDrag();
    }

    private void OnLayoutCompleted(UIRoot root)
    {
        if (_rail.Current is not { } rail) return;

        // The available height excludes the macOS caption row and any visible status bar.
        var bounds = rail.BoundingRect;
        var available = bounds.Height - FooterHeight - TopInset - DividerHeight;
        var capacity = Math.Max(0, (int)(available / SlotHeight) - 1);
        if (_capacity != capacity || (_open && _pickerViewport != root.ViewportSize))
        {
            _capacity = capacity;
            _pickerViewport = root.ViewportSize;
            if (_open) CapturePickerPosition();
            Invalidate();
        }
    }

    private void OnStateChanged(object? sender, EventArgs e) => Invalidate();

    private void OnLanguageChanged(object? sender, string language)
    {
        _catalog.Clear();
        Invalidate();
    }

    private void BuildCatalog()
    {
        _catalog.AddRange(
        [
            new(NavigationOrder.Projects, T(K.NavigationProjects), ArcIcons.Folder),
            new(NavigationOrder.Fleet, T(K.Fleet), FleetText.Fleet),
            new(NavigationOrder.Bots, T(K.BotRailTooltip), AwSidebarStyles.BotIcon),
            new(NavigationOrder.Marketplace, T(K.PluginMarketplace), AwSidebarStyles.BlocksIcon),
            new(NavigationOrder.Calendar, T(K.BotCalendarTitle), ArcIcons.Calendar),
        ]);

        foreach (var view in Views ?? [])
        {
            if (NavigationOrder.IsPluginPage(view.Contribution))
            {
                var id = NavigationOrder.PluginPageId(view);
                _catalog.Add(new Item(id, view.DisplayTitle, AwPluginIconCatalog.Resolve(view.NormalizedIcon)));
            }
        }
    }

    protected override Node Build()
    {
        if (State is not { } state || Layout?.Navigation is not { } order) return new Fragment();

        if (_catalog.Count == 0) BuildCatalog();
        _pinned.Clear();
        foreach (var id in order.Items)
        {
            if (_catalog.Find(item => item.Id == id) is { } item) _pinned.Add(item);
        }

        var current = ActivePageId ?? NavigationOrder.CurrentPage(state);
        var buttons = new NodeList();
        for (var i = 0; i < Math.Min(_pinned.Count, _capacity); i++)
        {
            var item = _pinned[i];
            buttons.Add(BuildSlot(item, i, current == item.Id, state, order));
        }

        var moreLabel = T(IsRemoving ? K.NavigationDropUnpin : K.NavigationMore);
        var more = Button(moreLabel, TogglePicker);
        more.Ref = _more;
        more.Attributes["data-slot"] = "navigation-more";
        more.Attributes["aria-expanded"] = _open ? "true" : "false";
        var activeInPicker = !_pinned.Take(_capacity).Any(item => item.Id == current);
        if (IsRemoving || activeInPicker) more.Class += " active";
        else if (_open) more.Class += " expanded";
        if (activeInPicker) more.Attributes["aria-current"] = "page";
        more.Children = [Glyph(IsRemoving ? AwSidebarStyles.PinOffIcon : MoreIcon)];
        if (_pinned.Count > _capacity)
        {
            more.Children.Add(Badge(_pinned.Count - _capacity, _pinned.Skip(_capacity).Any(item => item.Id == current)));
        }

        buttons.Add(new Div
        {
            Key = "separator",
            Class = "octopus-nav-divider",
            Style = $"height:{DividerHeight}px;",
            Children = [new Div { Class = "octopus-nav-hairline" }],
        });
        buttons.Add(new Div
        {
            Key = "more",
            Class = SlotClass(Math.Min(_capacity, _pinned.Count)),
            Children = [AwProjectRailView.WrapRailTooltip(more, moreLabel, "navigation-more-tip")],
        });
        buttons.Add(new Div { Class = "octopus-nav-spacer" });

        var settings = Button(T(K.Settings), () =>
        {
            ClosePicker();
            state.RequestSettings();
        });
        settings.Attributes["data-slot"] = "navigation-settings";
        settings.Children = [Glyph(ArcIcons.Settings)];
        buttons.Add(AwProjectRailView.WrapRailTooltip(settings, T(K.Settings), "navigation-settings-tip"));
        buttons.Add(BuildAvatar(state));
        buttons.Add(BuildPicker(order));
        if (_dragging is { } dragging)
        {
            buttons.Add(BuildGhost(dragging));
        }

        return new Div
        {
            Class = "octopus-nav-rail" + (_dragging is null ? "" : " dragging"),
            Ref = _rail,
            TabIndex = -1,
            Style = FormattableString.Invariant($"width:{Width}px;padding-top:{TopInset}px;"),
            Attributes = { ["data-slot"] = "navigation-rail", ["role"] = "navigation", ["aria-label"] = T(K.AppearanceLayoutPresetSplit) },
            OnPointerMove = MoveDrag,
            OnPointerUp = ReleaseDrag,
            OnPointerCancel = _ => CancelDrag(),
            OnKeyDown = HandleKey,
            Children = buttons,
        };
    }

    private Div BuildSlot(Item item, int index, bool active, AwSidebarState state, NavigationOrder order)
    {
        var title = item.Label;
        var button = Button(title, () => Open(item));
        button.Attributes["data-nav-item"] = item.Id;
        button.Attributes["aria-current"] = active ? "page" : "false";
        if (active) button.Class += " active";
        if (_dragging?.Id == item.Id) button.Class += " dragged";
        button.OnPointerDown = e => BeginDrag(item, e);
        button.Children = [Glyph(active && item.Id == NavigationOrder.Projects ? OpenProjectsIcon : item.Icon)];

        var attention = item.Id switch
        {
            NavigationOrder.Fleet => state.FleetNeedsCount,
            NavigationOrder.Bots => state.BotAttentionCount,
            NavigationOrder.Projects => state.CurrentDevice?.WaitingCount ?? 0,
            _ => 0,
        };
        var count = item.Id switch
        {
            NavigationOrder.Bots => Math.Max(state.BotCount, state.BotAvatars.Count),
            NavigationOrder.Marketplace => state.PluginMarketplaceUpgradeCount,
            _ => 0,
        };
        if (attention > 0 || count > 0)
        {
            button.Children.Add(Badge(attention > 0 ? attention : count, attention > 0));
        }
        else if (item.Id == NavigationOrder.Bots && state.IsBotWorking)
        {
            button.Children.Add(new Div { Class = "octopus-nav-badge", Children = [AwSidebarStyles.BuildCalmRing(10)] });
        }

        return new Div
        {
            Key = "nav:" + item.Id,
            Class = SlotClass(index),
            Attributes = { ["data-nav-slot"] = item.Id },
            Children =
            [
                new AwLazyMenu
                {
                    Subject = item,
                    BuildItems = () => ContextItems(item, order),
                    Child = AwProjectRailView.WrapRailTooltip(button, title, "nav-tip-" + item.Id),
                },
            ],
        };
    }

    private Node BuildAvatar(AwSidebarState state)
    {
        var device = state.CurrentDevice;
        var title = T(K.InsetSidebarDeviceSwitch);
        if (device is not null) title = $"{device.Name} · {device.StatusText}\n{title}";
        var button = Button(title, () =>
        {
            ClosePicker();
            state.ToggleDeviceSwitcher();
        });
        button.Class += " device";
        button.Attributes["data-action"] = "toggle-device-switcher";
        button.Attributes["data-slot"] = "navigation-device";
        button.Attributes["aria-expanded"] = state.IsDeviceSwitcherOpen ? "true" : "false";
        if (device is null)
        {
            button.Children = [Glyph(AwSidebarStyles.LaptopIcon)];
        }
        else
        {
            var image = AwSidebarStyles.TryLoadIconImage(device.IconImagePath, device.Id);
            var background = image is not null || device.EffectiveBloubIcon is not null ? "transparent" : device.BackgroundHex;
            var status = device.Kind == AwDeviceKind.Local && state is { IsAccountSignedIn: true, IsRelayConnecting: true }
                ? AwDeviceConnectionStatus.Connecting
                : device.Status;
            var dot = status switch
            {
                AwDeviceConnectionStatus.Online => "online",
                AwDeviceConnectionStatus.SshReady => "ssh",
                AwDeviceConnectionStatus.Connecting => "waiting",
                _ => "offline",
            };
            button.Children =
            [
                new Div
                {
                    Class = "octopus-inset-device-avatar octopus-nav-avatar",
                    Style = $"background-color:{background};",
                    Children = [AwDeviceSwitcherView.BuildDeviceAvatarNode(device, image)],
                },
                new Div { Class = "octopus-status-dot octopus-nav-dot " + dot },
            ];
            var waiting = state.Devices.Where(d => d.Id != device.Id).Sum(static d => d.WaitingCount);
            if (waiting > 0) button.Children.Add(Badge(waiting, true));
        }

        return AwProjectRailView.WrapRailTooltip(button, title, "navigation-device-tip");
    }

    private static Svg Glyph(SvgDocument icon) => new(icon) { Class = "octopus-nav-icon" };

    private static Div Badge(int count, bool attention) => new()
    {
        Class = attention ? "octopus-nav-badge attention" : "octopus-nav-badge",
        Children = [new Text(count > 99 ? "99+" : count.ToString(CultureInfo.InvariantCulture))],
    };

    private static Div Button(string label, Action action) => new()
    {
        Class = "octopus-nav-button",
        TabIndex = 0,
        Attributes = { ["role"] = "button", ["aria-label"] = label, ["title"] = label },
        OnClick = e =>
        {
            if (AwSidebarStyles.IsContextMenuGesture(e)) return;
            e.StopPropagation();
            action();
        },
        OnKeyDown = e =>
        {
            if (e.Key is not ("Enter" or " " or "Space")) return;
            e.PreventDefault();
            e.StopPropagation();
            action();
        },
    };

    private void Open(Item item)
    {
        if (_suppressClick || _dragging is not null) return;

        ClosePicker();
        OnNavigate?.Invoke(item.Id);
    }

    private IReadOnlyList<ArcMenuItem> ContextItems(Item item, NavigationOrder order)
    {
        var index = _pinned.IndexOf(item);
        var items = new List<ArcMenuItem>();
        if (index > 0)
        {
            items.Add(new("up", T(K.FleetZoneMoveUp), Icon: ArcIcons.ArrowUp, OnClick: () => Place(item.Id, index - 1)));
        }
        if (index >= 0 && index < _pinned.Count - 1)
        {
            items.Add(new("down", T(K.FleetZoneMoveDown), Icon: ArcIcons.ArrowDown, OnClick: () => Place(item.Id, index + 2)));
        }
        if (!item.Required)
        {
            items.Add(new("unpin", T(K.NavigationUnpin), Icon: AwSidebarStyles.PinOffIcon, OnClick: () => order.Unpin(item.Id)));
        }
        items.Add(ArcMenuItem.Separator("nav-separator"));
        items.Add(new("more", T(K.NavigationMore), Icon: MoreIcon, OnClick: TogglePicker));
        items.Add(new("single", T(K.NavigationSingle), Icon: ArcIcons.PanelLeft, OnClick: () => OnNavigate?.Invoke(NavigationOrder.SwitchToSingle)));
        return items;
    }

    private void Place(string id, int index)
    {
        if (index < 0) return;
        Layout?.Navigation.PlaceBefore(id, index < _pinned.Count ? _pinned[index].Id : null);
    }

    protected override bool PropsEqual(Component other) =>
        other is AwNavigationRailView o && ReferenceEquals(o.State, State) && ReferenceEquals(o.Layout, Layout)
        && ReferenceEquals(o.Views, Views) && Equals(o.OnNavigate, OnNavigate) && o.ActivePageId == ActivePageId
        && Equals(o.OnRegisterDismiss, OnRegisterDismiss);

    protected override void AdoptProps(Component other)
    {
        var o = (AwNavigationRailView)other;
        if (!ReferenceEquals(State, o.State))
        {
            State?.Changed -= OnStateChanged;
            State = o.State;
            State?.Changed += OnStateChanged;
        }
        if (!ReferenceEquals(Views, o.Views))
        {
            Views = o.Views;
            _catalog.Clear();
        }
        if (!ReferenceEquals(Layout, o.Layout))
        {
            Layout?.Navigation.Changed -= OnStateChanged;
            Layout = o.Layout;
            Layout?.Navigation.Changed += OnStateChanged;
        }
        OnNavigate = o.OnNavigate;
        ActivePageId = o.ActivePageId;
        OnRegisterDismiss = o.OnRegisterDismiss;
    }
}
