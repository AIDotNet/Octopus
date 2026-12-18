using System.Globalization;
using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Localization;
using Octopus.App.Shell;
using Octopus.Core.Settings;
using ArcButton = AwA.Arc.Button;
using UiInput = AwAUI.UI.Input;

namespace Octopus.App.Sidebar;

/// <summary>
/// Classic primary project sidebar panel:
/// Row 0: Device Echo Pill (always shown when a device is active, localized status text),
/// Row 1: Group Name (when project belongs to a group),
/// Row 2: Project Name (hover pencil + inline rename),
/// Row 3: Project Path + Run/Test pill,
/// Row 4: Arc <see cref="SearchField"/>,
/// Row 5: Neutral 3-segment status filter pill bar,
/// Row 6: Section header ("终端和智能体" / workspaces) with "+ New branch", Fan-out dispatch, and "+" New Item,
/// Row 7: Compact session rows / collapsible Git worktree groups and localized empty states.
/// 1:1 AwAUI counterpart of <c>ProjectPanelView</c>.
/// </summary>
public sealed class AwProjectPanelView : Component
{
    private bool _isRenamingProject;
    private string? _renamingProjectId;
    private string _renameDraft = string.Empty;

    public AwSidebarState? State { get; set; }

    protected override void OnMount()
    {
        AwShellStyles.EnsureRegistered();
        AwSidebarStyles.EnsureRegistered();
        State?.Changed += OnStateChanged;

        AppLangResources.LanguageChanged += OnLanguageChanged;
    }

    protected override void OnUnmount()
    {
        State?.Changed -= OnStateChanged;

        AppLangResources.LanguageChanged -= OnLanguageChanged;
    }

    private void OnStateChanged(object? sender, EventArgs e) => Invalidate();

    private void OnLanguageChanged(object? sender, string e) => Invalidate();

    protected override Node Build()
    {
        AwSidebarStyles.EnsureRegistered();
        var state = State;
        var children = new NodeList();
        var currentProject = state?.CurrentProject;

        // Cancel inline rename if the active project changed
        if (_isRenamingProject
            && (currentProject is null || !string.Equals(currentProject.Id, _renamingProjectId, StringComparison.Ordinal)))
        {
            _isRenamingProject = false;
            _renamingProjectId = null;
        }

        // Row 0: Device Echo Pill — ALWAYS shown when CurrentDevice is present (no duplicate "+" button)
        if (state?.CurrentDevice is { } device)
        {
            var dotClass = device.Status switch
            {
                AwDeviceConnectionStatus.Online => "octopus-status-dot online",
                AwDeviceConnectionStatus.Connecting => "octopus-status-dot waiting",
                AwDeviceConnectionStatus.SshReady => "octopus-status-dot",
                _ => "octopus-status-dot offline",
            };
            var dotStyle = device.Status switch
            {
                AwDeviceConnectionStatus.SshReady => "background-color:var(--arc-accent);",
                AwDeviceConnectionStatus.Offline => "opacity:0.55;",
                _ => string.Empty,
            };
            var deviceTip = AppLangResources.Get(AppLangResourceKind.DeviceSwitchHeader);
            var deviceEcho = new Div
            {
                Class = "octopus-panel-device-echo",
                OnClick = _ => state.ToggleDeviceSwitcher(),
                Children =
                [
                    new Div { Class = dotClass, Style = dotStyle },
                    new Text(device.Name)
                    {
                        Style = "font-size:var(--arc-type-xs, 11px);font-weight:600;color:var(--arc-foreground);max-width:130px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;",
                    },
                    new Text(device.StatusText)
                    {
                        Style = "font-size:var(--arc-type-xs, 11px);color:var(--arc-text-muted);flex-shrink:0;",
                    },
                    new Svg(ArcIcons.ChevronDown)
                    {
                        Style = "width:11px;height:11px;color:var(--arc-text-muted);flex-shrink:0;",
                    },
                ],
            };
            deviceEcho.Attributes["data-slot"] = "panel-device-echo";
            deviceEcho.Attributes["title"] = deviceTip;
            deviceEcho.Attributes["aria-label"] = deviceTip;

            children.Add(new Div
            {
                Class = "octopus-panel-device-row",
                Children = [deviceEcho],
            });
        }

        // Empty project state
        if (currentProject is null)
        {
            children.Add(new Div
            {
                Style = "display:flex;flex-direction:column;align-items:center;justify-content:center;flex:1;padding:24px 16px;gap:10px;text-align:center;",
                Children =
                [
                    new Svg(ArcIcons.FolderOpen) { Style = "width:20px;height:20px;color:var(--arc-text-muted);opacity:0.75;" },
                    new Text(AppLangResources.Get(AppLangResourceKind.ExplorerNoProject))
                    {
                        Style = "font-size:12px;color:var(--arc-text-muted);",
                    },
                    new ArcButton
                    {
                        Variant = ButtonVariant.Secondary,
                        Size = ControlSize.Small,
                        OnClick = _ => state?.RequestNewProject(),
                        Children = [new Text(AppLangResources.Get(AppLangResourceKind.NewProject))],
                    },
                ],
            });
        }
        else
        {
            // Row 1: Group Name (only when project belongs to a group)
            if (state!.GetProjectGroup(currentProject.GroupId) is { } group)
            {
                var groupNodes = new NodeList
                {
                    new Text(group.Name) { Class = "octopus-panel-group-name" },
                };
                if (group.IsMergedWorkspaces)
                {
                    var mergedIcon = new Svg(ArcIcons.Link)
                    {
                        Style = "width:11px;height:11px;color:var(--arc-text-muted);flex-shrink:0;",
                    };
                    mergedIcon.Attributes["title"] = AppLangResources.Get(AppLangResourceKind.GroupMergedWorkspacesTag);
                    groupNodes.Add(mergedIcon);
                }

                children.Add(new Div
                {
                    Class = "octopus-panel-group-row",
                    Attributes = { ["data-slot"] = "panel-group-name" },
                    Children = groupNodes,
                });
            }

            // Row 2: Project Name (hover pencil + inline rename)
            children.Add(BuildProjectNameRow(state, currentProject));

            // Row 3: Project Path + Run/Test Pill
            children.Add(BuildProjectPathAndPills(state, currentProject));

            // Row 4: Arc SearchField
            var searchWrap = new Div
            {
                Class = "octopus-panel-search-wrap",
                Children =
                [
                    new SearchField
                    {
                        Value = state.FilterQuery,
                        ValueChanged = q => state.SetFilterQuery(q),
                        Placeholder = AppLangResources.Get(AppLangResourceKind.SearchInProject),
                        Size = ControlSize.Small,
                        Class = "octopus-panel-search-field",
                    },
                ],
            };
            searchWrap.Attributes["data-slot"] = "panel-search-input";
            children.Add(searchWrap);

            // Row 5: 3-Segment Status Filter Pill Bar (visible when project has >= 1 session)
            var allSessions = state.GetAllSessions(currentProject.Id);
            if (allSessions.Count > 0)
            {
                var workingCount = allSessions.Count(static s => s.Activity is AwSessionActivity.Working or AwSessionActivity.Waiting);
                var hasWaiting = allSessions.Any(static s => s.Activity == AwSessionActivity.Waiting);
                var completedCount = allSessions.Count(static s => s.Activity is AwSessionActivity.Done or AwSessionActivity.Error);
                children.Add(new Div
                {
                    Class = "octopus-status-filter-bar octopus-panel-status-filter",
                    Attributes = { ["data-slot"] = "panel-status-filter" },
                    Children =
                    [
                        BuildFilterPill(state, SessionStatusFilter.All, AppLangResources.Get(AppLangResourceKind.SidebarFilterAll), allSessions.Count, showWarningDot: false),
                        BuildFilterPill(state, SessionStatusFilter.Working, AppLangResources.Get(AppLangResourceKind.SidebarFilterWorking), workingCount, showWarningDot: hasWaiting),
                        BuildFilterPill(state, SessionStatusFilter.Completed, AppLangResources.Get(AppLangResourceKind.SidebarFilterCompleted), completedCount, showWarningDot: false),
                    ],
                });
            }

            // Row 6 & Row 7 inside ScrollArea: Section Header + Session Rows / Worktree Tree
            var workspaces = state.GetWorkspaces(currentProject.Id);
            var listNodes = new NodeList
            {
                BuildSectionHeader(state, workspaces.Count > 0),
            };

            var filtered = state.GetFilteredSessions(currentProject.Id);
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
                        Class = "octopus-panel-list-inner",
                        Children = listNodes,
                    },
                ],
            });
        }

        var panel = new Div
        {
            Class = "octopus-sidebar-panel octopus-project-panel",
            Children = children,
        };
        panel.Attributes["data-slot"] = "octopus-project-panel";
        return panel;
    }

    private Div BuildProjectNameRow(AwSidebarState state, AwProjectChipItem project)
    {
        if (_isRenamingProject && string.Equals(_renamingProjectId, project.Id, StringComparison.Ordinal))
        {
            var saveLabel = AppLangResources.Get(AppLangResourceKind.Save);
            var cancelLabel = AppLangResources.Get(AppLangResourceKind.Cancel);
            var input = new UiInput
            {
                Value = _renameDraft,
                Placeholder = AppLangResources.Get(AppLangResourceKind.ProjectName),
                Class = "octopus-project-name-input",
                OnInput = e =>
                {
                    _renameDraft = e.Value ?? string.Empty;
                    Invalidate();
                },
                OnSubmit = _ => CommitProjectRename(state, project.Id),
                OnKeyDown = e =>
                {
                    if (string.Equals(e.Key, "Escape", StringComparison.Ordinal))
                    {
                        CancelProjectRename();
                    }
                    else if (string.Equals(e.Key, "Enter", StringComparison.Ordinal))
                    {
                        CommitProjectRename(state, project.Id);
                    }
                },
            };
            input.Attributes["data-slot"] = "panel-project-name-input";

            var saveBtn = new Div
            {
                Class = "octopus-inline-action-btn primary",
                OnClick = _ => CommitProjectRename(state, project.Id),
                Children = [new Svg(ArcIcons.Check) { Style = "width:12px;height:12px;" }],
            };
            saveBtn.Attributes["title"] = saveLabel;
            saveBtn.Attributes["aria-label"] = saveLabel;

            var cancelBtn = new Div
            {
                Class = "octopus-inline-action-btn",
                OnClick = _ => CancelProjectRename(),
                Children = [new Svg(ArcIcons.X) { Style = "width:12px;height:12px;" }],
            };
            cancelBtn.Attributes["title"] = cancelLabel;
            cancelBtn.Attributes["aria-label"] = cancelLabel;

            return new Div
            {
                Class = "octopus-panel-name-host",
                Children =
                [
                    new Div
                    {
                        Class = "octopus-project-name-editor",
                        Children =
                        [
                            input,
                            new Div
                            {
                                Style = "display:flex;flex-direction:row;align-items:center;gap:2px;flex-shrink:0;",
                                Children = [saveBtn, cancelBtn],
                            },
                        ],
                    },
                ],
            };
        }

        var renameLabel = AppLangResources.Get(AppLangResourceKind.ProjectName);
        var nameBtn = new Div
        {
            Class = "octopus-project-name-btn",
            OnClick = _ => BeginProjectRename(project),
            Children =
            [
                new Text(project.Name) { Class = "octopus-panel-project-name" },
                new Svg(ArcIcons.Pencil) { Class = "octopus-project-name-pencil" },
            ],
        };
        nameBtn.Attributes["data-slot"] = "panel-project-name";
        nameBtn.Attributes["title"] = renameLabel;
        nameBtn.Attributes["aria-label"] = project.Name;

        return new Div
        {
            Class = "octopus-panel-name-host",
            Children = [nameBtn],
        };
    }

    private static Div BuildProjectPathAndPills(AwSidebarState state, AwProjectChipItem project)
    {
        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var runLabel = project.RunConfigCount > 0
            ? (isZh
                ? string.Create(CultureInfo.InvariantCulture, $"运行 · {project.RunConfigCount}")
                : string.Create(CultureInfo.InvariantCulture, $"Run · {project.RunConfigCount}"))
            : (isZh ? "运行 / 测试" : "Run / Test");
        var runTip = isZh
            ? "查看、编辑或按当前 worktree 启动命令"
            : "Configure and launch Run/Test commands in the active worktree";

        var runBtn = new Div
        {
            Class = "octopus-panel-run-btn",
            OnClick = _ => state.RequestRunConfigs(),
            Children =
            [
                new Svg(ArcIcons.Play)
                {
                    Style = "width:11px;height:11px;color:var(--arc-accent-strong);flex-shrink:0;",
                },
                new Text(runLabel)
                {
                    Style = "font-size:var(--arc-type-xs, 11px);font-weight:500;color:var(--arc-foreground);white-space:nowrap;",
                },
            ],
        };
        runBtn.Attributes["data-slot"] = "panel-run-configs-btn";
        runBtn.Attributes["title"] = runTip;
        runBtn.Attributes["aria-label"] = runLabel;

        var pills = new NodeList { runBtn };
        if (!string.IsNullOrWhiteSpace(project.SandboxBadge))
        {
            pills.Add(new Div
            {
                Class = "octopus-panel-run-btn",
                Children =
                [
                    new Svg(ArcIcons.Box)
                    {
                        Style = "width:11px;height:11px;color:var(--arc-accent-strong);flex-shrink:0;",
                    },
                    new Text(project.SandboxBadge)
                    {
                        Style = "font-size:var(--arc-type-xs, 11px);font-weight:500;color:var(--arc-accent-strong);white-space:nowrap;",
                    },
                ],
            });
        }

        return new Div
        {
            Class = "octopus-panel-path-block",
            Children =
            [
                new Text(project.Path)
                {
                    Class = "octopus-panel-project-path",
                    Attributes = { ["title"] = project.Path },
                },
                new Div
                {
                    Class = "octopus-panel-pills-row",
                    Children = pills,
                },
            ],
        };
    }

    private static Div BuildSectionHeader(AwSidebarState state, bool hasWorkspaces)
    {
        var sectionTitle = AppLangResources.Get(
            hasWorkspaces ? AppLangResourceKind.WorkspaceSectionHeader : AppLangResourceKind.ItemList);

        var newBranchLabel = AppLangResources.Get(AppLangResourceKind.WorkspaceNewBranch);
        var newBranchTip = AppLangResources.Get(AppLangResourceKind.WorkspaceNewBranchTip);
        var newBranchBtn = new Div
        {
            Class = "octopus-panel-branch-btn",
            OnClick = _ => state.RequestNewWorkspace(),
            Children =
            [
                new Svg(ArcIcons.GitBranch) { Style = "width:12px;height:12px;color:var(--arc-accent-strong);" },
                new Text(newBranchLabel),
            ],
        };
        newBranchBtn.Attributes["data-slot"] = "panel-new-branch-btn";
        newBranchBtn.Attributes["title"] = newBranchTip;
        newBranchBtn.Attributes["aria-label"] = newBranchLabel;

        var fanOutTip = AppLangResources.Get(AppLangResourceKind.CollabFanOutTip);
        var fanOutBtn = new Div
        {
            Class = "octopus-panel-icon-btn",
            OnClick = _ => state.RequestFanOutDispatch(),
            Children = [new Svg(AwSidebarStyles.GitForkIcon) { Style = "width:13px;height:13px;" }],
        };
        fanOutBtn.Attributes["data-slot"] = "panel-fanout-btn";
        fanOutBtn.Attributes["title"] = fanOutTip;
        fanOutBtn.Attributes["aria-label"] = fanOutTip;

        var actions = new NodeList { newBranchBtn, fanOutBtn };

        if (hasWorkspaces)
        {
            var mergeBtn = new Div
            {
                Class = "octopus-panel-icon-btn",
                OnClick = _ => state.RequestWorktreeConvergence(),
                Children = [new Svg(AwSidebarStyles.GitMergeIcon) { Style = "width:13px;height:13px;" }],
            };
            mergeBtn.Attributes["data-slot"] = "panel-convergence-btn";
            actions.Add(mergeBtn);
        }

        actions.Add(BuildNewSessionHeaderButton(state));

        return new Div
        {
            Class = "octopus-panel-section-header",
            Children =
            [
                new Text(sectionTitle) { Class = "octopus-panel-section-title" },
                new Div
                {
                    Style = "display:flex;flex-direction:row;align-items:center;gap:2px;flex-shrink:0;",
                    Children = actions,
                },
            ],
        };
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
            Class = "octopus-status-filter-count",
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

    private void BeginProjectRename(AwProjectChipItem project)
    {
        _isRenamingProject = true;
        _renamingProjectId = project.Id;
        _renameDraft = project.Name;
        Invalidate();
    }

    private void CommitProjectRename(AwSidebarState state, string projectId)
    {
        var trimmed = _renameDraft.Trim();
        _isRenamingProject = false;
        _renamingProjectId = null;
        if (!string.IsNullOrEmpty(trimmed))
        {
            state.RenameProject(projectId, trimmed);
        }

        Invalidate();
    }

    private void CancelProjectRename()
    {
        _isRenamingProject = false;
        _renamingProjectId = null;
        Invalidate();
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
