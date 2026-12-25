using System.ComponentModel;
using AwA.Arc;
using AwAUI.Controls.Primitives;
using AwAUI.Svg;
using AwAUI.UI;
using Octopus.App.Common.Icons;
using Octopus.App.Localization;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using ArcTooltip = AwA.Arc.Tooltip;

namespace Octopus.App.AgentGui;

/// <summary>
/// The header of the inset layout: the session's title over a line with agent, project and status, the frequent actions as
/// icons and the rest in one menu. The popovers and the telemetry chips are shared with the classic toolbar.
/// </summary>
public partial class AwAgentConversationHeaderView
{
    private readonly Ref<Element> _moreRef = new();
    private LayoutCustomizerState? _subscribedLayout;
    private bool _builtInset;

    private bool IsInset => State.Header.Layout?.IsInset == true;

    /// <summary>Read once per build, which is where it is remembered which of the two headers is on screen.</summary>
    private string HeaderClass
    {
        get
        {
            _builtInset = IsInset;
            return _builtInset ? "aw-agent-header inset" : "aw-agent-header";
        }
    }

    private void SyncLayoutSubscription()
    {
        var layout = _subscribedState?.Header.Layout;
        if (ReferenceEquals(_subscribedLayout, layout))
        {
            return;
        }

        _subscribedLayout?.Changed -= HandleLayoutChanged;
        _subscribedLayout = layout;
        _subscribedLayout?.Changed += HandleLayoutChanged;
    }

    private void HandleLayoutChanged(object? sender, EventArgs e)
    {
        // The layout state also reports every step of a sidebar resize.
        if (_builtInset != IsInset)
        {
            InvalidateIfVisible();
        }
    }

    private void HandleHeaderContextChanged(object? sender, PropertyChangedEventArgs e)
    {
        SyncLayoutSubscription();
        InvalidateIfVisible();
    }

    private Div BuildInsetTitle()
    {
        var hasTitle = !string.IsNullOrWhiteSpace(State.Header.SessionTitle);
        var title = hasTitle ? State.Header.SessionTitle : State.AgentName;
        var project = !string.IsNullOrWhiteSpace(State.Header.ProjectName) ? State.Header.ProjectName : State.WorkingDirectoryName;

        var details = new NodeList();
        if (State.HasCollabParent && !string.IsNullOrWhiteSpace(State.CollabParentLabel))
        {
            details.Add(new Div
            {
                Key = "parent",
                Class = "aw-parent-crumb",
                OnClick = HandleActivateParent,
                Children = [new Svg(ArcIcons.ArrowUp) { Style = "width:11px;height:11px;" }, new Text(State.CollabParentLabel)],
                Attributes = { ["data-slot"] = "agent-header-parent-crumb" },
            });
        }

        details.Add(new AgentIcon { Key = "logo", AgentId = State.AgentId, AgentName = State.AgentName, Size = 14 });

        // A new session is named after its agent; saying the name twice adds nothing.
        if (hasTitle && !string.Equals(title, State.AgentName, StringComparison.OrdinalIgnoreCase))
        {
            details.Add(BuildDetail("agent-header-name", State.AgentName));
        }

        if (Extras is { HostLabel: { } host } && !string.IsNullOrWhiteSpace(host))
        {
            AddDetail(details, "agent-header-host", host);
        }

        if (!string.IsNullOrWhiteSpace(project))
        {
            AddDetail(details, "agent-header-workdir", project, State.WorkingDirectory);
        }

        if (State.IsBusy || State.IsConnecting || !string.IsNullOrWhiteSpace(State.StatusText))
        {
            if (details.Count > 1)
            {
                details.Add(BuildDot("status"));
            }

            if (State.IsHostVisible && (State.IsBusy || State.IsConnecting))
            {
                details.Add(new ProgressRing { Key = "busy", Indeterminate = true, Size = 10f });
            }

            if (!string.IsNullOrWhiteSpace(State.StatusText))
            {
                details.Add(BuildDetail("agent-header-status", State.StatusText));
            }
        }

        return new Div
        {
            Class = "aw-inset-header-title",
            Children =
            [
                new Text(title)
                {
                    Class = "aw-inset-header-name",
                    Attributes = { ["data-slot"] = "agent-header-session-title", ["title"] = title },
                },
                new Div { Class = "aw-inset-header-details", Children = details },
            ],
        };
    }

    private static void AddDetail(NodeList details, string slot, string text, string? tip = null)
    {
        if (details.Count > 1)
        {
            details.Add(BuildDot(slot));
        }

        details.Add(BuildDetail(slot, text, tip));
    }

    private static Text BuildDot(string key) => new("·") { Key = key + "-dot", Class = "aw-agent-header-dot" };

    private static Text BuildDetail(string slot, string text, string? tip = null)
    {
        var node = new Text(text) { Key = slot, Class = "aw-inset-header-detail" };
        node.Attributes["data-slot"] = slot;
        node.Attributes["title"] = string.IsNullOrWhiteSpace(tip) ? text : tip;
        return node;
    }

    private Div BuildInsetActions()
    {
        var children = new NodeList();
        if (OnOpenHistory is not null || OnRefreshHistorySessions is not null || OnSelectHistorySession is not null)
        {
            children.Add(BuildInsetButton(
                "agent-header-history",
                ArcIcons.Clock,
                AppLangResources.Get(AppLangResourceKind.AgentGuiSessionHistory),
                _openPopover == "history",
                HandleHistoryClick));
        }

        children.Add(BuildInsetButton(
            "agent-header-search",
            ArcIcons.Search,
            SearchTooltip,
            State.IsSearchBarOpen,
            HandleToggleSearchClick));

        if (OnForkSession is not null)
        {
            children.Add(BuildInsetButton(
                "agent-header-fork",
                AwSidebarStyles.GitForkIcon,
                AppLangResources.Get(AppLangResourceKind.AgentGuiForkSession),
                isOpen: false,
                _ =>
                {
                    ClosePopover();
                    OnForkSession?.Invoke();
                }));
        }

        var items = BuildMoreItems();
        if (items.Count > 0)
        {
            var label = AppLangResources.Get(AppLangResourceKind.AgentHeaderMore);
            var trigger = new Div
            {
                Class = _openPopover is "mcp" or "export" ? "aw-inset-header-btn open" : "aw-inset-header-btn",
                Children = [new Svg(ArcIcons.Ellipsis) { Class = "aw-inset-header-icon" }],
            };
            if (State.HasMcpIssues)
            {
                // The warning would otherwise be out of sight inside the menu.
                trigger.Children.Add(new Div { Class = "aw-inset-header-warning" });
            }

            trigger.Attributes["data-slot"] = "agent-header-more";
            trigger.Attributes["title"] = label;
            trigger.Attributes["aria-label"] = label;
            children.Add(new Div
            {
                Key = "agent-header-more",
                Ref = _moreRef,
                Class = "aw-inset-header-more",
                Children =
                [
                    new DropdownMenu
                    {
                        Trigger = trigger,
                        Items = items,
                        Align = PopperAlign.End,
                        OpenChanged = open =>
                        {
                            if (open)
                            {
                                ClosePopover();
                            }
                        },
                    },
                ],
            });
        }

        if (OnContinueInTerminal is not null)
        {
            var label = AppLangResources.Get(AppLangResourceKind.AgentGuiContinueInTerminal);
            children.Add(new Div
            {
                Key = "agent-header-terminal",
                Class = "aw-inset-header-terminal",
                OnClick = _ =>
                {
                    ClosePopover();
                    OnContinueInTerminal?.Invoke();
                },
                Children = [new Svg(ArcIcons.Terminal) { Class = "aw-inset-header-icon" }, new Text(label)],
                Attributes = { ["data-slot"] = "agent-header-terminal", ["title"] = label },
            });
        }

        return new Div
        {
            Class = "aw-inset-header-actions",
            Children = children,
            Attributes = { ["data-slot"] = "agent-header-capsule" },
        };
    }

    private static ArcTooltip BuildInsetButton(string slot, SvgDocument icon, string label, bool isOpen, Action<PointerEvent> onClick)
    {
        var button = new Div
        {
            Class = isOpen ? "aw-inset-header-btn open" : "aw-inset-header-btn",
            OnClick = onClick,
            Children = [new Svg(icon) { Class = "aw-inset-header-icon" }],
        };
        button.Attributes["data-slot"] = slot;
        button.Attributes["title"] = label;
        button.Attributes["aria-label"] = label;
        return new ArcTooltip
        {
            Key = slot,
            Content = isOpen ? null : label,
            Side = Side.Bottom,
            SideOffset = 6f,
            Children = [button],
        };
    }

    /// <summary>Every action of the classic toolbar that has no icon of its own here.</summary>
    private List<ArcMenuItem> BuildMoreItems()
    {
        var items = new List<ArcMenuItem>(12);
        if (OnNewSession is not null)
        {
            items.Add(Item("new-session", AppLangResources.Get(AppLangResourceKind.AgentGuiNewSession), ArcIcons.SquarePen, () => OnNewSession?.Invoke()));
        }

        if (OnDetachSession is not null && !State.IsDetached)
        {
            items.Add(Item("detach", DetachTooltip, ArcIcons.ExternalLink, () => OnDetachSession?.Invoke()));
        }

        AddSeparator(items, "view");
        if (OnOpenPlan is not null)
        {
            items.Add(Item("plan", PlanTooltip, ArcIcons.ListChecks, () => OnOpenPlan?.Invoke()));
        }

        if (OnOpenCollab is not null)
        {
            items.Add(Item("collab", CollabTooltip, ArcIcons.GitBranch, () => OnOpenCollab?.Invoke()));
        }

        if (State.ShowMcpCountBadge || State.SessionMcpServers.Count > 0 || OnOpenMcp is not null || OnOpenMcpSettings is not null)
        {
            items.Add(Item("mcp", AppLangResources.Get(AppLangResourceKind.AgentHeaderMcp), ArcIcons.Cpu, OpenMcpFromMenu) with
            {
                Shortcut = State.ShowMcpCountBadge ? State.McpServerCount.ToString(System.Globalization.CultureInfo.InvariantCulture) : null,
            });
        }

        if (State.HasDiagnostics)
        {
            items.Add(Item(
                "diagnostics",
                AppLangResources.Get(AppLangResourceKind.AgentGuiStderrToggle),
                State.ShowDiagnostics ? ArcIcons.Check : ArcIcons.Terminal,
                () =>
                {
                    State.ShowDiagnostics = !State.ShowDiagnostics;
                    Invalidate();
                }));
        }

        AddSeparator(items, "content");
        if (OnCopyConversation is not null)
        {
            items.Add(Item("copy", AppLangResources.Get(AppLangResourceKind.AgentHeaderCopyConversation), ArcIcons.Copy, () => OnCopyConversation?.Invoke()));
        }

        if (OnExportConversation is not null)
        {
            items.Add(Item("export", ExportTooltip, ArcIcons.Download, () => OpenPopoverFromMenu("export")));
        }

        AddSeparator(items, "session");
        if (OnClearTimeline is not null)
        {
            items.Add(Item("clear", ClearTimelineTooltip, ArcIcons.Eraser, () => OnClearTimeline?.Invoke()) with { Danger = true });
        }

        if (State.CanLogout && OnLogout is not null)
        {
            items.Add(Item("logout", LogoutTooltip, ArcIcons.LogOut, () => OnLogout?.Invoke()) with { Danger = true });
        }

        if (items.Count > 0 && items[^1].IsSeparator)
        {
            items.RemoveAt(items.Count - 1);
        }

        return items;
    }

    private static ArcMenuItem Item(string id, string label, SvgDocument icon, Action run) =>
        new(Id: "agent-header-menu-" + id, Label: label, Icon: icon, OnClick: run);

    private static void AddSeparator(List<ArcMenuItem> items, string id)
    {
        if (items.Count > 0 && !items[^1].IsSeparator)
        {
            items.Add(ArcMenuItem.Separator("agent-header-menu-sep-" + id));
        }
    }

    private void OpenMcpFromMenu()
    {
        if (State.SessionMcpServers.Count > 0 || OnOpenMcpSettings is not null)
        {
            OpenPopoverFromMenu("mcp");
        }

        OnOpenMcp?.Invoke();
    }

    /// <summary>Opens a popover whose own button is in the menu; it hangs from the menu's button.</summary>
    private void OpenPopoverFromMenu(string popover)
    {
        _openPopover = popover;
        _popoverAnchorStyle = ComputePopoverAnchorStyle(_moreRef.Current, popover);
        Invalidate();
    }
}
