using AwA.Arc;
using AwAUI.UI;
using Octopus.App.AwAUI.Shell;
using Octopus.App.Localization;
using Octopus.Core.Settings;
using ArcButton = AwA.Arc.Button;
using UiInput = AwAUI.UI.Input;

namespace Octopus.App.AwAUI.Sidebar;

/// <summary>
/// Classic primary project sidebar panel: device echo pill, project name &amp; path, search filter,
/// 3-segment status filter pill bar (<c>All</c> / <c>Working</c> / <c>Completed</c>),
/// flat session list or branch worktree <see cref="AwWorkspaceGroupView"/> tree.
/// 1:1 AwAUI counterpart of <c>ProjectPanelView</c>.
/// </summary>
public sealed class AwProjectPanelView : Component
{
    public AwSidebarState? State { get; set; }

    protected override void OnMount()
    {
        AwShellStyles.EnsureRegistered();
        State?.Changed += OnStateChanged;
    }

    protected override void OnUnmount()
    {
        State?.Changed -= OnStateChanged;
    }

    private void OnStateChanged(object? sender, EventArgs e) => Invalidate();

    protected override Node Build()
    {
        var state = State;
        var children = new NodeList();

        // 1. Device echo header pill
        if (state?.CurrentDevice is { } device)
        {
            var dotClass = device.Status switch
            {
                AwDeviceConnectionStatus.Online => "octopus-status-dot online",
                AwDeviceConnectionStatus.Connecting => "octopus-status-dot waiting",
                AwDeviceConnectionStatus.SshReady => "octopus-status-dot working",
                _ => "octopus-status-dot offline",
            };
            var devicePill = new Div
            {
                Class = "octopus-row",
                Style = "padding:4px 6px;gap:6px;",
                OnClick = _ => state.ToggleDeviceSwitcher(),
                Children =
                [
                    new Div { Class = dotClass },
                    new Text(device.Name) { Style = "font-size:12px;font-weight:600;color:var(--arc-foreground);" },
                    new Text(device.StatusText) { Style = "font-size:11px;color:var(--arc-text-muted);flex:1;" },
                    new Svg(ArcIcons.ChevronDown) { Style = "width:11px;height:11px;color:var(--arc-text-muted);" },
                ],
            };
            devicePill.Attributes["data-slot"] = "panel-device-echo";
            children.Add(devicePill);
        }

        // 2. Project header / empty project state
        var project = state?.CurrentProject;
        if (project is null)
        {
            children.Add(new Div
            {
                Style = "display:flex;flex-direction:column;gap:8px;padding:16px 8px;",
                Children =
                [
                    new Text(AppLangResources.Get(AppLangResourceKind.WelcomeTitle)) { Style = "font-weight:600;font-size:13px;" },
                    new Text(AppLangResources.Get(AppLangResourceKind.WelcomeBody)) { Style = "font-size:12px;color:var(--arc-text-muted);" },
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
            children.Add(new Text(project.Name)
            {
                Style = "font-size:14px;font-weight:600;color:var(--arc-foreground);padding:0 4px;",
            });
            children.Add(new Text(project.Path)
            {
                Style = "font-size:11px;font-family:var(--arc-font-mono);color:var(--arc-text-muted);padding:0 4px;",
            });

            // Search input
            var searchBox = new UiInput
            {
                Value = state!.FilterQuery,
                Placeholder = AppLangResources.Get(AppLangResourceKind.SearchInProject),
                Style = "padding:5px 8px;font-size:12px;border-radius:6px;border:1px solid var(--arc-border-subtle);background-color:var(--arc-surface);color:var(--arc-foreground);",
                OnInput = e => state.SetFilterQuery(e.Value),
            };
            searchBox.Attributes["data-slot"] = "panel-search-input";
            children.Add(searchBox);

            // 3-segment status filter pill bar
            var allSessions = state.GetAllSessions(project.Id);
            if (allSessions.Count > 0)
            {
                var workingCount = allSessions.Count(static s => s.Activity is AwSessionActivity.Working or AwSessionActivity.Waiting);
                var completedCount = allSessions.Count(static s => s.Activity is AwSessionActivity.Done or AwSessionActivity.Error);
                children.Add(new Div
                {
                    Class = "octopus-status-filter-bar",
                    Children =
                    [
                        BuildFilterPill(state, SessionStatusFilter.All, AppLangResources.Get(AppLangResourceKind.SidebarFilterAll), allSessions.Count),
                        BuildFilterPill(state, SessionStatusFilter.Working, AppLangResources.Get(AppLangResourceKind.SidebarFilterWorking), workingCount),
                        BuildFilterPill(state, SessionStatusFilter.Completed, AppLangResources.Get(AppLangResourceKind.SidebarFilterCompleted), completedCount),
                    ],
                });
            }

            // Section header + New branch / Add session actions
            var workspaces = state.GetWorkspaces(project.Id);
            children.Add(new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;padding:2px 4px;",
                Children =
                [
                    new Text(workspaces.Count > 0
                        ? AppLangResources.Get(AppLangResourceKind.WorkspaceBranchSection)
                        : AppLangResources.Get(AppLangResourceKind.NewTab))
                    {
                        Style = "font-size:11px;font-weight:600;color:var(--arc-text-muted);",
                    },
                    new Div
                    {
                        Style = "display:flex;flex-direction:row;align-items:center;gap:2px;",
                        Children =
                        [
                            new ArcButton
                            {
                                Variant = ButtonVariant.Ghost,
                                Size = ControlSize.Small,
                                OnClick = _ => state.RequestNewWorkspace(),
                                Children =
                                [
                                    new Svg(ArcIcons.GitBranch) { Style = "width:12px;height:12px;color:var(--arc-accent-strong);" },
                                    new Text(AppLangResources.Get(AppLangResourceKind.WorkspaceNewBranch)) { Style = "font-size:11px;margin-left:3px;" },
                                ],
                            },
                            new ArcButton
                            {
                                Variant = ButtonVariant.Ghost,
                                Size = ControlSize.Small,
                                OnClick = _ => state.RequestNewSession(null),
                                Children = [new Svg(ArcIcons.Plus) { Style = "width:13px;height:13px;" }],
                            },
                        ],
                    },
                ],
            });

            // Session list / worktree tree
            var filtered = state.GetFilteredSessions(project.Id);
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
                    Style = "display:flex;flex-direction:column;align-items:center;gap:6px;padding:16px 8px;",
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
                listNodes.Add(new Text(AppLangResources.Get(AppLangResourceKind.GroupEmpty))
                {
                    Style = "font-size:11.5px;color:var(--arc-text-muted);padding:8px 6px;",
                });
            }

            children.Add(new ScrollArea
            {
                Class = "flex-1",
                Children =
                [
                    new Div
                    {
                        Style = "display:flex;flex-direction:column;gap:2px;",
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

    private static Div BuildFilterPill(AwSidebarState state, SessionStatusFilter filter, string label, int count)
    {
        var active = state.StatusFilter == filter;
        var pill = new Div
        {
            Class = active ? "octopus-status-filter-pill active" : "octopus-status-filter-pill",
            OnClick = _ => state.SetStatusFilter(filter),
            Children =
            [
                new Text(label),
                new Text(count.ToString(System.Globalization.CultureInfo.InvariantCulture))
                {
                    Style = "opacity:0.75;font-size:10px;",
                },
            ],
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
