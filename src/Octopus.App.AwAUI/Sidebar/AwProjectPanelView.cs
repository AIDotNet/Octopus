using System.Globalization;
using AwA.Arc;
using AwAUI.UI;
using Octopus.App.AwAUI.Shell;
using Octopus.App.Localization;
using Octopus.Core.Settings;
using ArcButton = AwA.Arc.Button;
using UiInput = AwAUI.UI.Input;

namespace Octopus.App.AwAUI.Sidebar;

/// <summary>
/// Classic primary project sidebar panel: device selector pill (when remote devices exist),
/// project header with `+` New Session button, search filter, 3-segment status filter pill bar,
/// collapsible Git worktree sections, compact 28px session rows, and clean localized empty states.
/// 1:1 AwAUI counterpart of <c>ProjectPanelView</c>.
/// </summary>
public sealed class AwProjectPanelView : Component
{
    public AwSidebarState? State { get; set; }

    protected override void OnMount()
    {
        AwShellStyles.EnsureRegistered();
        AwSidebarStyles.EnsureRegistered();
        State?.Changed += OnStateChanged;
    }

    protected override void OnUnmount()
    {
        State?.Changed -= OnStateChanged;
    }

    private void OnStateChanged(object? sender, EventArgs e) => Invalidate();

    protected override Node Build()
    {
        AwSidebarStyles.EnsureRegistered();
        var state = State;
        var children = new NodeList();

        // 1. Clean header: device selector button (when remote devices exist or non-local active) + "+" New Session button
        var hasRemoteDevices = state is not null
            && (state.Devices.Count > 1 || (state.CurrentDevice is { Kind: not AwDeviceKind.Local }));
        var currentProject = state?.CurrentProject;

        if (hasRemoteDevices && state?.CurrentDevice is { } device)
        {
            var dotClass = device.Status switch
            {
                AwDeviceConnectionStatus.Online => "octopus-status-dot online",
                AwDeviceConnectionStatus.Connecting => "octopus-status-dot waiting",
                AwDeviceConnectionStatus.SshReady => "octopus-status-dot working",
                _ => "octopus-status-dot offline",
            };
            var deviceTip = AppLangResources.Get(AppLangResourceKind.DeviceSwitchHeader);
            var devicePill = new Div
            {
                Class = "octopus-row",
                Style = "padding:4px 7px;gap:6px;flex:1;min-width:0;",
                OnClick = _ => state.ToggleDeviceSwitcher(),
                Children =
                [
                    new Div { Class = dotClass },
                    new Text(device.Name)
                    {
                        Style = "font-size:12px;font-weight:600;color:var(--arc-foreground);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;",
                    },
                    new Text(device.StatusText)
                    {
                        Style = "font-size:10.5px;color:var(--arc-text-muted);flex-shrink:0;",
                    },
                    new Svg(ArcIcons.ChevronDown)
                    {
                        Style = "width:11px;height:11px;color:var(--arc-text-muted);margin-left:auto;flex-shrink:0;",
                    },
                ],
            };
            devicePill.Attributes["data-slot"] = "panel-device-echo";
            devicePill.Attributes["title"] = deviceTip;

            var headerNodes = new NodeList { devicePill };
            if (currentProject is not null)
            {
                headerNodes.Add(BuildNewSessionHeaderButton(state));
            }

            children.Add(new Div
            {
                Class = "octopus-panel-header",
                Children = headerNodes,
            });
        }

        // 2. Project header / empty project state
        if (currentProject is null)
        {
            children.Add(new Div
            {
                Class = "octopus-panel-empty",
                Style = "margin-top:12px;",
                Children =
                [
                    new Svg(ArcIcons.FolderOpen) { Style = "width:22px;height:22px;color:var(--arc-text-muted);" },
                    new Text(AppLangResources.Get(AppLangResourceKind.WelcomeTitle))
                    {
                        Style = "font-weight:600;font-size:13px;color:var(--arc-foreground);",
                    },
                    new Text(AppLangResources.Get(AppLangResourceKind.WelcomeBody))
                    {
                        Style = "font-size:11.5px;color:var(--arc-text-muted);",
                    },
                    new ArcButton
                    {
                        Variant = ButtonVariant.Primary,
                        Size = ControlSize.Small,
                        OnClick = _ => state?.RequestNewProject(),
                        Children = [new Text(AppLangResources.Get(AppLangResourceKind.NewProject))],
                    },
                ],
            });
        }
        else
        {
            var projectNameRow = new NodeList
            {
                new Text(currentProject.Name) { Class = "octopus-panel-project-name", Style = "flex:1;min-width:0;" },
            };
            if (!hasRemoteDevices)
            {
                projectNameRow.Add(BuildNewSessionHeaderButton(state!));
            }

            children.Add(new Div
            {
                Class = "octopus-panel-project-meta",
                Children =
                [
                    new Div
                    {
                        Style = "display:flex;flex-direction:row;align-items:center;gap:6px;min-width:0;",
                        Children = projectNameRow,
                    },
                    new Text(currentProject.Path)
                    {
                        Class = "octopus-panel-project-path",
                        Attributes = { ["title"] = currentProject.Path },
                    },
                ],
            });

            // Search input
            var searchBox = new UiInput
            {
                Value = state!.FilterQuery,
                Placeholder = AppLangResources.Get(AppLangResourceKind.SearchInProject),
                Style = "height:28px;padding:0 8px;font-size:12px;border-radius:6px;border:1px solid var(--arc-border-subtle);background-color:var(--arc-surface);color:var(--arc-foreground);flex-shrink:0;",
                OnInput = e => state.SetFilterQuery(e.Value),
            };
            searchBox.Attributes["data-slot"] = "panel-search-input";
            children.Add(searchBox);

            // 3-segment status filter pill bar (visible when project has >= 1 session)
            var allSessions = state.GetAllSessions(currentProject.Id);
            if (allSessions.Count > 0)
            {
                var workingCount = allSessions.Count(static s => s.Activity is AwSessionActivity.Working or AwSessionActivity.Waiting);
                var hasWaiting = allSessions.Any(static s => s.Activity == AwSessionActivity.Waiting);
                var completedCount = allSessions.Count(static s => s.Activity is AwSessionActivity.Done or AwSessionActivity.Error);
                children.Add(new Div
                {
                    Class = "octopus-status-filter-bar",
                    Style = "flex-shrink:0;",
                    Children =
                    [
                        BuildFilterPill(state, SessionStatusFilter.All, AppLangResources.Get(AppLangResourceKind.SidebarFilterAll), allSessions.Count, showWarningDot: false),
                        BuildFilterPill(state, SessionStatusFilter.Working, AppLangResources.Get(AppLangResourceKind.SidebarFilterWorking), workingCount, showWarningDot: hasWaiting),
                        BuildFilterPill(state, SessionStatusFilter.Completed, AppLangResources.Get(AppLangResourceKind.SidebarFilterCompleted), completedCount, showWarningDot: false),
                    ],
                });
            }

            // Section header + "+ New branch" + "+" Add session actions
            var workspaces = state.GetWorkspaces(currentProject.Id);
            var newBranchLabel = AppLangResources.Get(AppLangResourceKind.WorkspaceNewBranch);
            var newBranchBtn = new Div
            {
                Class = "octopus-panel-branch-btn",
                OnClick = _ => state.RequestNewWorkspace(),
                Children =
                [
                    new Svg(ArcIcons.GitBranch) { Style = "width:12px;height:12px;" },
                    new Text(newBranchLabel),
                ],
            };
            newBranchBtn.Attributes["title"] = newBranchLabel;

            var sectionActions = new NodeList { newBranchBtn };
            if (workspaces.Count == 0)
            {
                sectionActions.Add(BuildNewSessionHeaderButton(state));
            }

            children.Add(new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;padding:2px 2px 2px 4px;flex-shrink:0;",
                Children =
                [
                    new Text(workspaces.Count > 0
                        ? AppLangResources.Get(AppLangResourceKind.WorkspaceBranchSection)
                        : AppLangResources.Get(AppLangResourceKind.NewTab))
                    {
                        Style = "font-size:11px;font-weight:600;color:var(--arc-text-muted);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;",
                    },
                    new Div
                    {
                        Style = "display:flex;flex-direction:row;align-items:center;gap:2px;flex-shrink:0;",
                        Children = sectionActions,
                    },
                ],
            });

            // Session list / worktree tree
            var filtered = state.GetFilteredSessions(currentProject.Id);
            var listNodes = new NodeList();
            if (workspaces.Count > 0)
            {
                foreach (var ws in workspaces)
                {
                    var wsSessions = filtered.Where(s =>
                        ws.IsDefault
                            ? string.IsNullOrEmpty(s.WorkspaceId) || string.Equals(s.WorkspaceId, ws.Id, StringComparison.Ordinal)
                            : string.Equals(s.WorkspaceId, ws.Id, StringComparison.Ordinal)).ToList();
                    listNodes.Add(new AwWorkspaceGroupView
                    {
                        Workspace = ws,
                        Sessions = wsSessions,
                        State = state,
                        IsExpanded = state.IsWorkspaceExpanded(ws.Id),
                    });
                }
            }
            else if (filtered.Count > 0)
            {
                foreach (var session in filtered)
                {
                    listNodes.Add(new AwItemRowView
                    {
                        Item = session,
                        State = state,
                        IsActive = string.Equals(state.ActiveSessionId, session.Id, StringComparison.Ordinal),
                        IsSubagentsExpanded = state.AreSubagentsExpanded(session.Id),
                        IsFinishedSubagentsExpanded = state.AreFinishedSubagentsExpanded(session.Id),
                    });
                }
            }
            else if (allSessions.Count > 0 && state.StatusFilter != SessionStatusFilter.All)
            {
                listNodes.Add(new Div
                {
                    Class = "octopus-panel-empty",
                    Children =
                    [
                        new Text(state.StatusFilter == SessionStatusFilter.Working
                            ? AppLangResources.Get(AppLangResourceKind.SidebarFilterEmptyWorking)
                            : AppLangResources.Get(AppLangResourceKind.SidebarFilterEmptyCompleted))
                        {
                            Style = "font-size:11.5px;color:var(--arc-text-muted);",
                        },
                        new ArcButton
                        {
                            Variant = ButtonVariant.Secondary,
                            Size = ControlSize.Small,
                            OnClick = _ => state.SetStatusFilter(SessionStatusFilter.All),
                            Children = [new Text(AppLangResources.Get(AppLangResourceKind.SidebarFilterShowAll))],
                        },
                    ],
                });
            }
            else
            {
                listNodes.Add(new Div
                {
                    Class = "octopus-panel-empty",
                    Attributes = { ["data-slot"] = "panel-empty-sessions" },
                    Children =
                    [
                        new Text(AppLangResources.Get(AppLangResourceKind.GroupEmpty))
                        {
                            Style = "font-size:11.5px;color:var(--arc-text-muted);",
                        },
                        new ArcButton
                        {
                            Variant = ButtonVariant.Secondary,
                            Size = ControlSize.Small,
                            OnClick = _ => state.RequestNewSession(null),
                            Children =
                            [
                                new Svg(ArcIcons.Plus) { Style = "width:12px;height:12px;margin-right:4px;" },
                                new Text(AppLangResources.Get(AppLangResourceKind.NewItem)),
                            ],
                        },
                    ],
                });
            }

            children.Add(new ScrollArea
            {
                Class = "flex-1 min-h-0",
                ShowFadeMask = false,
                Children =
                [
                    new Div
                    {
                        Style = "display:flex;flex-direction:column;gap:2px;padding-bottom:6px;",
                        Children = listNodes,
                    },
                ],
            });
        }

        var panel = new Div
        {
            Class = "octopus-sidebar-panel",
            Children = children,
        };
        panel.Attributes["data-slot"] = "octopus-project-panel";
        return panel;
    }

    private static Div BuildNewSessionHeaderButton(AwSidebarState state)
    {
        var label = AppLangResources.Get(AppLangResourceKind.NewItem);
        var btn = new Div
        {
            Class = "octopus-panel-icon-btn",
            OnClick = _ => state.RequestNewSession(null),
            Children = [new Svg(ArcIcons.Plus) { Style = "width:14px;height:14px;" }],
        };
        btn.Attributes["data-slot"] = "panel-new-session-btn";
        btn.Attributes["title"] = label;
        btn.Attributes["aria-label"] = label;
        return btn;
    }

    private static Div BuildFilterPill(
        AwSidebarState state,
        SessionStatusFilter filter,
        string label,
        int count,
        bool showWarningDot)
    {
        var active = state.StatusFilter == filter;
        var pillChildren = new NodeList();
        if (showWarningDot)
        {
            pillChildren.Add(new Div
            {
                Style = "width:5px;height:5px;border-radius:999px;background-color:var(--arc-warning);flex-shrink:0;",
            });
        }

        pillChildren.Add(new Text(label));
        pillChildren.Add(new Text(count.ToString(CultureInfo.InvariantCulture))
        {
            Style = "opacity:0.72;font-size:10px;",
        });

        var pill = new Div
        {
            Class = active ? "octopus-status-filter-pill active" : "octopus-status-filter-pill",
            OnClick = _ => state.SetStatusFilter(filter),
            Children = pillChildren,
        };
        pill.Attributes["data-status-filter"] = filter.ToString();
        return pill;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwProjectPanelView o && ReferenceEquals(o.State, State);

    protected override void AdoptProps(Component other)
    {
        var o = (AwProjectPanelView)other;
        if (!ReferenceEquals(State, o.State))
        {
            if (IsMounted && State is not null)
            {
                State.Changed -= OnStateChanged;
            }

            State = o.State;
            if (IsMounted && State is not null)
            {
                State.Changed += OnStateChanged;
            }
        }
    }
}
