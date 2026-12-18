using AwA.Arc;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.AwAUI.Common.Icons;
using Octopus.App.Localization;
using ArcButton = AwA.Arc.Button;

namespace Octopus.App.AwAUI.Shell;

/// <summary>
/// Frameless custom desktop title bar supporting window drag-move, double-click maximize toggle,
/// collapsed sidebar capsule, Quick Jump &amp; Layout Customizer triggers, right-panel toggle, and
/// <see cref="WindowCaptionButtons"/> (macOS / Windows style).
/// </summary>
public sealed class AwCustomTitleBar : Component
{
    public AwWindowChromeController? Chrome { get; set; }

    public string Title { get; set; } = "Octopus";

    public string? Subtitle { get; set; }

    public string? ActiveSessionTitle { get; set; }

    public bool IsSidebarCollapsed { get; set; }

    public bool HasSidebarAttention { get; set; }

    public bool ShowCaptionButtons { get; set; } = true;

    public bool ShowRightPanelToggle { get; set; } = true;

    public Action? OnToggleSidebar { get; set; }

    public Action? OnOpenQuickJump { get; set; }

    public Action? OnOpenLayoutCustomizer { get; set; }

    public Action? OnToggleRightPanel { get; set; }

    public Action? OnMinimize { get; set; }

    public Action? OnMaximizeRestore { get; set; }

    public Action? OnClose { get; set; }

    protected override void OnMount()
    {
        AwShellStyles.EnsureRegistered();
    }

    protected override Node Build()
    {
        var chrome = Chrome;
        var window = chrome?.Window ?? HostWindow;
        var captionStyle = chrome?.CaptionStyle ?? (OperatingSystem.IsMacOS() ? WindowCaptionStyle.MacOS : WindowCaptionStyle.Windows);
        var isMaximized = window?.WindowState == WindowState.Maximized;

        var leftChildren = new NodeList();
        if (ShowCaptionButtons && captionStyle == WindowCaptionStyle.MacOS)
        {
            leftChildren.Add(BuildCaptionButtons(captionStyle, isMaximized, window));
        }

        if (IsSidebarCollapsed)
        {
            var capsuleChildren = new NodeList
            {
                new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    Class = "octopus-icon-inline",
                    OnClick = _ => OnToggleSidebar?.Invoke(),
                    Children = [new Svg(ArcIcons.PanelLeft) { Style = "width:14px;height:14px;" }],
                },
                new Text(string.IsNullOrWhiteSpace(ActiveSessionTitle) ? Title : ActiveSessionTitle)
                {
                    Style = "font-size:12px;font-weight:600;color:var(--arc-foreground);",
                },
            };

            if (HasSidebarAttention)
            {
                capsuleChildren.Add(new Div { Class = "octopus-status-dot waiting" });
            }

            var capsule = new Div
            {
                Class = "octopus-collapsed-capsule",
                Children = capsuleChildren,
            };
            capsule.Attributes["data-slot"] = "octopus-collapsed-lead";
            leftChildren.Add(capsule);
        }
        else
        {
            var brand = new Div
            {
                Class = "octopus-icon-inline",
                Style = "gap:6px;",
                Children =
                [
                    new AgentIcon { AgentId = "claude", AgentName = Title, Size = 18 },
                    new Text(Title) { Style = "font-weight:600;font-size:var(--arc-type-base);" },
                ],
            };
            leftChildren.Add(brand);

            leftChildren.Add(new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => OnToggleSidebar?.Invoke(),
                Children = [new Svg(ArcIcons.PanelLeft) { Style = "width:14px;height:14px;" }],
            });
        }

        if (!string.IsNullOrWhiteSpace(Subtitle))
        {
            leftChildren.Add(new Text(Subtitle)
            {
                Style = "color:var(--arc-text-secondary);font-size:var(--arc-type-sm);margin-left:6px;",
            });
        }

        var dragStrip = new Div
        {
            Class = "octopus-titlebar-drag",
            OnPointerDown = e =>
            {
                if (e.Button == PointerButtons.Left)
                {
                    if (chrome is not null)
                    {
                        chrome.BeginDragMove();
                    }
                    else
                    {
                        window?.BeginDragMove();
                    }
                }
            },
            OnDoubleTap = _ =>
            {
                if (OnMaximizeRestore is not null)
                {
                    OnMaximizeRestore();
                }
                else if (chrome is not null)
                {
                    chrome.ToggleMaximize();
                }
                else
                {
                    window?.ToggleMaximize();
                }
            },
            Children = leftChildren,
        };
        dragStrip.Attributes["data-slot"] = "octopus-titlebar-drag";

        var rightActions = new NodeList();
        if (OnOpenQuickJump is not null)
        {
            var quickJumpBtn = new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => OnOpenQuickJump(),
                Rest = new AttributeDictionary { ["data-action"] = "open-quick-jump" },
                Children =
                [
                    new Svg(ArcIcons.Search) { Style = "width:13px;height:13px;" },
                    new Text(AppLangResources.Get(AppLangResourceKind.SearchInProject)) { Style = "font-size:11.5px;margin-left:4px;" },
                ],
            };
            rightActions.Add(quickJumpBtn);
        }

        if (OnOpenLayoutCustomizer is not null)
        {
            var customizerBtn = new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => OnOpenLayoutCustomizer(),
                Rest = new AttributeDictionary { ["data-action"] = "open-layout-customizer" },
                Children = [new Svg(ArcIcons.SlidersHorizontal) { Style = "width:13px;height:13px;" }],
            };
            rightActions.Add(customizerBtn);
        }

        if (ShowRightPanelToggle && OnToggleRightPanel is not null)
        {
            var rightBtn = new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => OnToggleRightPanel(),
                Rest = new AttributeDictionary { ["data-action"] = "toggle-right-panel" },
                Children = [new Svg(ArcIcons.PanelRight) { Style = "width:14px;height:14px;" }],
            };
            rightActions.Add(rightBtn);
        }

        if (ShowCaptionButtons && captionStyle == WindowCaptionStyle.Windows)
        {
            rightActions.Add(BuildCaptionButtons(captionStyle, isMaximized, window));
        }

        var topbar = new Div
        {
            Class = "octopus-titlebar",
            Children =
            [
                dragStrip,
                new Div
                {
                    Class = "octopus-titlebar-actions",
                    Children = rightActions,
                },
            ],
        };
        topbar.Attributes["data-slot"] = "octopus-topbar";
        return topbar;
    }

    private WindowCaptionButtons BuildCaptionButtons(WindowCaptionStyle style, bool isMaximized, Window? window) =>
        new()
        {
            StyleMode = style,
            IsMaximized = isMaximized,
            CanMinimize = true,
            CanMaximize = window?.Resizable ?? true,
            CanClose = true,
            OnMinimize = () =>
            {
                if (OnMinimize is not null)
                {
                    OnMinimize();
                }
                else if (Chrome is not null)
                {
                    Chrome.Minimize();
                }
                else
                {
                    window?.Minimize();
                }
            },
            OnMaximizeRestore = () =>
            {
                if (OnMaximizeRestore is not null)
                {
                    OnMaximizeRestore();
                }
                else if (Chrome is not null)
                {
                    Chrome.ToggleMaximize();
                }
                else
                {
                    window?.ToggleMaximize();
                }
            },
            OnClose = () =>
            {
                if (OnClose is not null)
                {
                    OnClose();
                }
                else if (Chrome is not null)
                {
                    Chrome.Close();
                }
                else
                {
                    window?.Close();
                }
            },
        };

    public static Node BuildFramelessResizeGrips(AwWindowChromeController chrome)
    {
        ArgumentNullException.ThrowIfNull(chrome);
        var edges = new (string CssClass, WindowResizeEdge Edge)[]
        {
            ("octopus-resize-grip-n", WindowResizeEdge.North),
            ("octopus-resize-grip-s", WindowResizeEdge.South),
            ("octopus-resize-grip-w", WindowResizeEdge.West),
            ("octopus-resize-grip-e", WindowResizeEdge.East),
            ("octopus-resize-grip-nw", WindowResizeEdge.NorthWest),
            ("octopus-resize-grip-ne", WindowResizeEdge.NorthEast),
            ("octopus-resize-grip-sw", WindowResizeEdge.SouthWest),
            ("octopus-resize-grip-se", WindowResizeEdge.SouthEast),
        };

        var list = new NodeList();
        foreach (var (cssClass, edge) in edges)
        {
            var grip = new Div
            {
                Class = cssClass,
                OnPointerDown = e =>
                {
                    if (e.Button == PointerButtons.Left)
                    {
                        chrome.BeginDragResize(edge);
                    }
                },
            };
            grip.Attributes["data-resize-edge"] = edge.ToString();
            list.Add(grip);
        }

        return new Fragment(list);
    }

    protected override bool PropsEqual(Component other) =>
        other is AwCustomTitleBar o
        && ReferenceEquals(o.Chrome, Chrome)
        && string.Equals(o.Title, Title, StringComparison.Ordinal)
        && string.Equals(o.Subtitle, Subtitle, StringComparison.Ordinal)
        && string.Equals(o.ActiveSessionTitle, ActiveSessionTitle, StringComparison.Ordinal)
        && o.IsSidebarCollapsed == IsSidebarCollapsed
        && o.HasSidebarAttention == HasSidebarAttention
        && o.ShowCaptionButtons == ShowCaptionButtons
        && o.ShowRightPanelToggle == ShowRightPanelToggle;

    protected override void AdoptProps(Component other)
    {
        var o = (AwCustomTitleBar)other;
        Chrome = o.Chrome;
        Title = o.Title;
        Subtitle = o.Subtitle;
        ActiveSessionTitle = o.ActiveSessionTitle;
        IsSidebarCollapsed = o.IsSidebarCollapsed;
        HasSidebarAttention = o.HasSidebarAttention;
        ShowCaptionButtons = o.ShowCaptionButtons;
        ShowRightPanelToggle = o.ShowRightPanelToggle;
        OnToggleSidebar = o.OnToggleSidebar;
        OnOpenQuickJump = o.OnOpenQuickJump;
        OnOpenLayoutCustomizer = o.OnOpenLayoutCustomizer;
        OnToggleRightPanel = o.OnToggleRightPanel;
        OnMinimize = o.OnMinimize;
        OnMaximizeRestore = o.OnMaximizeRestore;
        OnClose = o.OnClose;
    }
}
