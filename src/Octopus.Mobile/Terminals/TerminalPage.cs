using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Core.Terminals;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Octopus.Terminal.AwAUI;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Terminals;

/// <summary>
/// Mobile remote terminal page hosting <see cref="TerminalControl"/> (from <c>Octopus.Terminal.AwAUI</c>),
/// Fit-to-Phone size claim toggle, virtual shortcut toolbar (ESC/TAB/CTRL/ALT/Arrows/Ctrl+C/Ctrl+D),
/// and touch line composer.
/// </summary>
public sealed class TerminalPage : Component, IClosablePage
{
    private readonly TerminalControl _terminal = new();
    private bool _started;
    private bool _fitted;
    private bool _ctrlSticky;
    private bool _composerMode = true;
    private string _composeLine = string.Empty;

    public required RemoteSession Session { get; set; }
    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    public TerminalControl Terminal => _terminal;

    public bool IsFitted => _fitted;

    public bool IsCtrlSticky => _ctrlSticky;

    protected override void OnMount()
    {
        _terminal.FontSize = (float)MobilePreferences.Current.TerminalFontSize;
        if (!_started)
        {
            _started = true;
            var workspace = Workspace ?? MobileHost.Workspace;
            var factory = workspace.OpenTerminal(Session);
            var spec = new LaunchSpec("zsh", [], Session.Project.Path, new Dictionary<string, string>());
            _terminal.Start(spec, factory);
        }
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
    }

    protected override void OnUnmount()
    {
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
    }

    public void OnClosed()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        workspace.CloseTerminal(Session);
    }

    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }

    public void SendShortcut(string keyLabel)
    {
        switch (keyLabel)
        {
            case "ESC":
                _terminal.SendKey(TerminalKey.Escape);
                break;
            case "TAB":
                _terminal.SendKey(TerminalKey.Tab);
                break;
            case "UP":
                _terminal.SendKey(TerminalKey.ArrowUp);
                break;
            case "DOWN":
                _terminal.SendKey(TerminalKey.ArrowDown);
                break;
            case "LEFT":
                _terminal.SendKey(TerminalKey.ArrowLeft);
                break;
            case "RIGHT":
                _terminal.SendKey(TerminalKey.ArrowRight);
                break;
            case "CTRL+C":
                _terminal.SendKey(TerminalKey.C, KeyMods.Ctrl);
                _ctrlSticky = false;
                break;
            case "CTRL+D":
                _terminal.SendKey(TerminalKey.D, KeyMods.Ctrl);
                _ctrlSticky = false;
                break;
            case "CTRL":
                _ctrlSticky = !_ctrlSticky;
                break;
        }
        if (IsMounted) Invalidate();
    }

    public void SendComposeLine()
    {
        if (string.IsNullOrEmpty(_composeLine)) return;
        _terminal.SendText(_composeLine + "\r");
        _composeLine = string.Empty;
        if (IsMounted) Invalidate();
    }

    protected override Node Build()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        var shortcutBar = new Div
        {
            Class = "mob-shortcut-bar",
            Children =
            [
                BuildShortcutChip("ESC", "ESC"),
                BuildShortcutChip("TAB", "TAB"),
                BuildShortcutChip("CTRL", _ctrlSticky ? "CTRL*" : "CTRL"),
                BuildShortcutChip("UP", "↑"),
                BuildShortcutChip("DOWN", "↓"),
                BuildShortcutChip("LEFT", "←"),
                BuildShortcutChip("RIGHT", "→"),
                BuildShortcutChip("CTRL+C", "^C"),
                BuildShortcutChip("CTRL+D", "^D"),
            ],
        };
        shortcutBar.Attributes["data-testid"] = "terminal-shortcut-bar";

        var footerChildren = new List<Node> { shortcutBar };
        if (_composerMode)
        {
            footerChildren.Add(new Div
            {
                Class = "mob-composer",
                Children =
                [
                    new Div
                    {
                        Class = "mob-composer-row",
                        Children =
                        [
                            new IconButton
                            {
                                Icon = ArcIcons.Keyboard,
                                Variant = IconButtonVariant.Plain,
                                AriaLabel = MobileLangResources.Get(MobileLangResourceKind.UseKeyboard),
                                OnClick = ev =>
                                {
                                    _composerMode = false;
                                    if (IsMounted) Invalidate();
                                },
                            },
                            new Div
                            {
                                Class = "mob-col",
                                Children =
                                [
                                    new TextField
                                    {
                                        Placeholder = MobileLangResources.Get(MobileLangResourceKind.ReplyPlaceholder),
                                        Value = _composeLine,
                                        ValueChanged = v =>
                                        {
                                            _composeLine = v;
                                            if (IsMounted) Invalidate();
                                        },
                                        OnSubmit = _ => SendComposeLine(),
                                    },
                                ],
                            },
                            new IconButton
                            {
                                Icon = ArcIcons.ArrowUp,
                                Variant = IconButtonVariant.Filled,
                                AriaLabel = MobileLangResources.Get(MobileLangResourceKind.Send),
                                OnClick = _ => SendComposeLine(),
                            },
                        ],
                    },
                ],
            });
        }
        else
        {
            footerChildren.Add(new Div
            {
                Class = "mob-composer",
                Children =
                [
                    new MobileButton
                    {
                        Label = MobileLangResources.Get(MobileLangResourceKind.UseComposer),
                        Variant = MobileButtonVariant.Tinted,
                        FullWidth = true,
                        Class = "mob-btn-stretch",
                        OnClick = ev =>
                        {
                            _composerMode = true;
                            if (IsMounted) Invalidate();
                        },
                    },
                ],
            });
        }

        var termHost = new Div
        {
            Class = "mob-term-host",
            Children = [_terminal],
        };
        termHost.Attributes["data-testid"] = "mobile-terminal-host";

        return new Page
        {
            Title = Session.Title,
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            KeyboardSource = SafeArea?.KeyboardSource,
            Scrollable = false,
            Header = new Navbar
            {
                Title = Session.Title,
                Subtitle = $"{Session.Project.Host.Name} · {Session.Project.Name}",
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
                Trailing = new MobileButton
                {
                    Label = _fitted
                        ? MobileLangResources.Get(MobileLangResourceKind.ReturnSize)
                        : MobileLangResources.Get(MobileLangResourceKind.FitToPhone),
                    Variant = MobileButtonVariant.Tinted,
                    OnClick = ev =>
                    {
                        _fitted = !_fitted;
                        if (_fitted)
                        {
                            var cols = _terminal.ViewGridSize?.Columns ?? 60;
                            var rows = _terminal.ViewGridSize?.Rows ?? 24;
                            _ = workspace.ClaimSizeAsync(Session, cols, rows);
                        }
                        else
                        {
                            _ = workspace.ReleaseSizeAsync(Session);
                        }
                        if (IsMounted) Invalidate();
                    },
                },
            },
            Footer = new Div { Children = [.. footerChildren] },
            Children = [termHost],
        };
    }

    private Node BuildShortcutChip(string code, string label) =>
        new MobileButton
        {
            Label = label,
            Variant = code == "CTRL" && _ctrlSticky ? MobileButtonVariant.Filled : MobileButtonVariant.Tinted,
            Class = "mob-chip",
            OnClick = _ => SendShortcut(code),
        };
}
