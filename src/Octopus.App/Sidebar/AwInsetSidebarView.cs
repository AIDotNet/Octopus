using System.Globalization;
using AwA.Arc;
using AwAUI.Svg;
using AwAUI.UI;
using Octopus.App.Common;
using Octopus.App.Fleet;
using Octopus.App.Localization;
using Octopus.App.Shell;
using Octopus.Core.Settings;
using ArcButton = AwA.Arc.Button;

namespace Octopus.App.Sidebar;

/// <summary>
/// Shared project tree for the inset layouts. Single-sidebar mode also includes feature and device controls.
/// </summary>
public sealed class AwInsetSidebarView : Component
{
    private readonly Ref<Element> _rootRef = new();
    private readonly Ref<Element> _entriesRef = new();
    private readonly Ref<Element> _scrollHostRef = new();
    private readonly ScrollController _scroll = new();
    private readonly AwProjectDragController _drag;
    private readonly HashSet<AwSmoothCollapse> _animatingGroupCollapses = [];
    private readonly Action<AwSmoothCollapse, bool> _onGroupCollapseHeightChanged;
    private bool _showHidden;
    private Element? _heldHeader;
    private double _heldHeaderTop;
    private double _heldScrollY;
    private bool _heldScrollInitialized;
    private bool _holdLayoutScheduled;

    public AwInsetSidebarView()
    {
        _drag = new AwProjectDragController(() => State, _rootRef, _entriesRef, Invalidate);
        _onGroupCollapseHeightChanged = OnGroupCollapseHeightChanged;
    }

    public AwSidebarState? State { get; set; }

    /// <summary>Lets the title row move the window. Not set in the card that peeks in from the window edge.</summary>
    public AwWindowChromeController? Chrome { get; set; }

    /// <summary>Width beside the feature rail, or null when the sidebar also hosts the feature buttons.</summary>
    public double? SplitPanelWidth { get; set; }

    private bool HasNavigationRail => SplitPanelWidth.HasValue;

    // The parent sizes the panel. Rebuild the tree only when a resize changes the header layout.
    private bool UseCompactHeader => SplitPanelWidth is < 268;

    public Action? OnUseSplitLayout { get; set; }

    public Action<AwTeamCloudMachine>? OnActivateTeamMachine { get; set; }

    /// <summary>Optional test clock override for deterministic headless animation tests.</summary>
    public UIClock? ClockOverride { get; set; }

    /// <summary>Optional motion level override for deterministic tests.</summary>
    public Func<ArcMotionLevel>? MotionLevelOverride { get; set; }

    public bool IsDraggingProject => _drag.IsDragging;

    protected override void OnMount()
    {
        AwShellStyles.EnsureRegistered();
        AwSidebarStyles.EnsureRegistered();
        State?.Changed += OnStateChanged;
        AppLangResources.LanguageChanged += OnLanguageChanged;
        if (HasNavigationRail && State is { ProjectListPosition: { } position } state
            && position.Device == state.ActiveDeviceId && position.Project == state.CurrentProject?.Id
            && position.Query == state.FilterQuery && position.Offset > 0)
        {
            Root?.RequestAfterLayout(() =>
            {
                if (IsMounted) _scroll.JumpTo(0, position.Offset);
            });
        }
    }

    protected override void OnUnmount()
    {
        if (HasNavigationRail && State is { } state)
        {
            state.ProjectListPosition = (state.ActiveDeviceId, state.CurrentProject?.Id, state.FilterQuery, _scroll.OffsetY);
        }

        State?.Changed -= OnStateChanged;
        AppLangResources.LanguageChanged -= OnLanguageChanged;
        _animatingGroupCollapses.Clear();
        _heldHeader = null;
        _heldScrollInitialized = false;
        _holdLayoutScheduled = false;
        _drag.Reset();
    }

    private void OnStateChanged(object? sender, EventArgs e) => Invalidate();

    private void OnLanguageChanged(object? sender, string e) => Invalidate();

    protected override Node Build()
    {
        AwSidebarStyles.EnsureRegistered();
        if (State is not { } state)
        {
            return new Fragment([]);
        }

        var children = new NodeList { BuildTitleRow(state) };
        if (!HasNavigationRail)
        {
            children.Add(BuildSearch(state));
            children.Add(BuildPages(state));
        }
        children.Add(new AwTeamSpaceBarView { State = state, OnActivateMachine = OnActivateTeamMachine });
        children.Add(BuildProjectsHeader(state));
        children.Add(BuildProjectList(state));
        if (!HasNavigationRail) children.Add(BuildFooter(state));

        var root = new Div
        {
            Ref = _rootRef,
            Class = "octopus-inset-sidebar" + (HasNavigationRail ? " split" : string.Empty)
                + (UseCompactHeader ? " narrow" : string.Empty)
                + (_drag.IsDragging ? " dragging" : string.Empty) + (state.IsFleetActive ? " on-page" : string.Empty),
            TabIndex = -1,
            OnPointerMove = _drag.Move,
            OnPointerUp = _drag.Release,
            OnPointerCancel = _drag.Cancel,
            OnKeyDown = _drag.KeyDown,
            Children = children,
        };
        root.Attributes["data-slot"] = "octopus-inset-sidebar";
        if (_drag.DraggingProjectId is { } dragged)
        {
            root.Attributes["data-dragging-project"] = dragged;
        }

        if (_heldHeader is not null && !_holdLayoutScheduled && Root is { } uiRoot)
        {
            _holdLayoutScheduled = true;
            uiRoot.RequestAfterLayout(HoldClickedHeader);
        }

        return root;
    }

    private void OnGroupCollapseHeightChanged(AwSmoothCollapse collapse, bool isAnimating)
    {
        if (isAnimating)
        {
            _animatingGroupCollapses.Add(collapse);
        }
        else
        {
            _animatingGroupCollapses.Remove(collapse);
        }

        if (_heldHeader is not null && !_holdLayoutScheduled && Root is { } uiRoot)
        {
            _holdLayoutScheduled = true;
            uiRoot.RequestAfterLayout(HoldClickedHeader);
        }
    }

    /// <summary>
    /// Opening a group folds the one that was open. When that one was above, the clicked header would move away from the
    /// pointer, perhaps out of view, so the list scrolls by as much as the header moved (tracking every frame while animated).
    /// </summary>
    private void HoldClickedHeader()
    {
        _holdLayoutScheduled = false;
        if (_heldHeader is not { } header)
        {
            return;
        }

        if (_heldScrollInitialized && Math.Abs(_scroll.OffsetY - _heldScrollY) > 1.5)
        {
            // User scrolled manually while the collapse was in flight; stop holding the header.
            _heldHeader = null;
            _heldScrollInitialized = false;
            return;
        }

        var delta = header.BoundingRect.Top - _heldHeaderTop;
        if (Math.Abs(delta) > 0.25)
        {
            _scroll.JumpTo(_scroll.OffsetX, _scroll.OffsetY + delta);
        }

        _heldScrollY = _scroll.OffsetY;
        _heldScrollInitialized = true;

        if (_animatingGroupCollapses.Count == 0)
        {
            _heldHeader = null;
            _heldScrollInitialized = false;
        }
    }

    private Node BuildTitleRow(AwSidebarState state)
    {
        var actions = new NodeList();
        if (string.Equals(state.ActiveDeviceId, "local", StringComparison.OrdinalIgnoreCase))
        {
            actions.Add(BuildIconButton(
                "inset-import-external", AwSidebarStyles.FolderInputIcon, AppLangResourceKind.ExternalImportTooltip, state.RequestImportExternal));
        }

        var create = BuildIconButton("inset-new-project", ArcIcons.Plus, AppLangResourceKind.NewProject, state.RequestNewProject);
        if (HasNavigationRail) create.Class += " primary";
        actions.Add(create);
        var buttons = new Div
        {
            Class = "octopus-inset-actions",
            Attributes = { ["data-window-region"] = "client" },
            OnPointerDown = static e => e.StopPropagation(),
            Children = actions,
        };

        // Split mode already has a window drag strip above the rail. Keep text selection and double-clicks in the search field.
        if (HasNavigationRail)
        {
            return new Div
            {
                Class = "octopus-inset-title-row",
                Attributes =
                {
                    ["data-slot"] = "inset-title-row",
                    ["data-window-region"] = "client",
                    ["aria-label"] = AppLangResources.Get(AppLangResourceKind.InsetSidebarProjects),
                },
                Children = [BuildSearch(state), buttons],
            };
        }

        return new AwWindowDragStrip
        {
            Chrome = Chrome,
            Class = "octopus-inset-title-row",
            DataSlot = "inset-title-row",
            Children =
            [
                new Text("Octopus")
                {
                    Class = "octopus-inset-title",
                },
                buttons,
            ],
        };
    }

    private Div BuildSearch(AwSidebarState state)
    {
        var label = AppLangResources.Get(AppLangResourceKind.InsetSidebarSearch);
        var wrap = new Div
        {
            Class = "octopus-inset-search",
            Attributes = { ["role"] = "search", ["aria-label"] = label },
            Children =
            [
                new SearchField
                {
                    Value = state.FilterQuery,
                    ValueChanged = state.SetFilterQuery,
                    Placeholder = HasNavigationRail ? AppLangResources.Get(AppLangResourceKind.NavigationCompactSearch) : label,
                    Size = ControlSize.Medium,
                    Class = "octopus-inset-search-field",
                },
            ],
        };
        wrap.Attributes["data-slot"] = "inset-search";
        if (HasNavigationRail) wrap.Attributes["title"] = label;
        return wrap;
    }

    private static Div BuildPages(AwSidebarState state)
    {
        Node? botStatus = state.BotAttentionCount == 0 && state.IsBotWorking ? AwSidebarStyles.BuildCalmRing(11) : null;
        return new Div
        {
            Class = "octopus-inset-pages",
            Children =
            [
                BuildPageRow(
                    "inset-fleet", FleetText.Fleet, AppLangResourceKind.Fleet, state.IsFleetActive, state.RequestFleet, attention: state.FleetNeedsCount),
                BuildPageRow(
                    "inset-bots",
                    AwSidebarStyles.BotIcon,
                    AppLangResourceKind.BotRailTooltip,
                    isActive: false,
                    state.EnterBotMode,
                    attention: state.BotAttentionCount,
                    count: Math.Max(state.BotCount, state.BotAvatars.Count),
                    status: botStatus),
                BuildPageRow(
                    "inset-marketplace",
                    AwSidebarStyles.BlocksIcon,
                    AppLangResourceKind.PluginMarketplace,
                    isActive: false,
                    state.RequestPluginMarketplace,
                    count: state.PluginMarketplaceUpgradeCount),
            ],
        };
    }

    private static Div BuildPageRow(
        string slot,
        SvgDocument icon,
        AppLangResourceKind label,
        bool isActive,
        Action open,
        int attention = 0,
        int count = 0,
        Node? status = null)
    {
        var children = new NodeList
        {
            new Svg(icon) { Class = "octopus-inset-page-icon" },
            new Text(AppLangResources.Get(label)) { Class = "octopus-inset-row-name" },
        };
        if (status is not null)
        {
            children.Add(status);
        }

        if (attention > 0)
        {
            children.Add(new Div { Class = "octopus-inset-pill attention", Children = [new Text(FormatCount(attention))] });
        }
        else if (count > 0)
        {
            children.Add(new Div { Class = "octopus-inset-pill", Children = [new Text(FormatCount(count))] });
        }

        var row = new Div
        {
            Class = isActive ? "octopus-inset-row selected" : "octopus-inset-row",
            OnClick = _ => open(),
            Children = children,
        };
        row.Attributes["data-slot"] = slot;
        return row;
    }

    private Div BuildProjectsHeader(AwSidebarState state)
    {
        var all = 0;
        var working = 0;
        var completed = 0;
        var hasWaiting = false;
        foreach (var project in state.VisibleProjectsForCurrentDevice())
        {
            var counts = state.CountSessions(project.Id);
            all += counts.All;
            working += counts.Working;
            completed += counts.Completed;
            hasWaiting |= counts.HasWaiting;
        }

        var header = new Div
        {
            Class = "octopus-inset-projects-header",
            Children =
            [
                new Text(AppLangResources.Get(AppLangResourceKind.InsetSidebarProjects)) { Class = "octopus-inset-section-label" },
                new AwSessionFilterBar
                {
                    State = state,
                    Counts = new AwSessionCounts(all, working, completed, hasWaiting),
                    Inset = true,
                    ClockOverride = ClockOverride,
                    MotionLevelOverride = MotionLevelOverride,
                },
            ],
        };
        return header;
    }

    private Div BuildProjectList(AwSidebarState state)
    {
        var entries = new NodeList();
        var projects = state.VisibleProjectsForCurrentDevice();
        var ungrouped = projects.Where(p => state.GetProjectGroup(p.GroupId) is null).ToList();
        if (ungrouped.Count < projects.Count)
        {
            foreach (var slot in state.GetOrderedGroupSlots(defaultUngroupedAtEnd: true))
            {
                if (slot is null)
                {
                    AddGroup(entries, state, group: null, ungrouped);
                }
                else
                {
                    AddGroup(entries, state, slot, [.. projects.Where(p => string.Equals(p.GroupId, slot.Id, StringComparison.Ordinal))]);
                }
            }
        }
        else
        {
            // Without groups there is nothing to tell apart.
            foreach (var project in ungrouped)
            {
                AddProject(entries, state, project);
            }
        }

        AddHiddenProjects(entries, state);
        if (entries.Count == 0)
        {
            entries.Add(BuildEmpty(state, projects.Count == 0));
        }

        var host = new Div
        {
            Ref = _entriesRef,
            Class = "octopus-inset-entries",
            Children = entries,
        };
        if (_drag.DraggingProjectId is { } draggedId
            && state.Projects.FirstOrDefault(p => string.Equals(p.Id, draggedId, StringComparison.Ordinal)) is { } dragged)
        {
            host.Children.Add(BuildDragGhost(dragged));
        }
        else if (_drag.DraggingGroupSlotId is { } draggedGroupSlotId)
        {
            var draggedGroup = string.Equals(draggedGroupSlotId, AwSidebarState.UngroupedSlotId, StringComparison.Ordinal)
                ? null
                : state.Groups.FirstOrDefault(g => string.Equals(g.Id, draggedGroupSlotId, StringComparison.Ordinal));
            var ghostName = draggedGroup?.Name ?? AppLangResources.Get(AppLangResourceKind.NoGroup);
            var ghostTint = draggedGroup?.TintHex ?? "var(--arc-text-muted)";
            host.Children.Add(BuildGroupDragGhost(ghostName, ghostTint));
        }

        return new Div
        {
            Ref = _scrollHostRef,
            Class = "octopus-inset-scroll",
            Attributes = { ["data-slot"] = "inset-project-list" },
            Children =
            [
                new ScrollArea
                {
                    Class = "flex-1 min-h-0",
                    ScrollController = _scroll,
                    ShowFadeMask = false,
                    Children = [host],
                },
            ],
        };
    }

    private static bool MatchesFilter(AwSidebarState state, AwProjectChipItem project)
    {
        if (!state.IsFiltering)
        {
            return true;
        }

        if (state.GetFilteredSessions(project.Id).Count > 0)
        {
            return true;
        }

        return state.StatusFilter == SessionStatusFilter.All
            && project.Name.Contains(state.FilterQuery.Trim(), StringComparison.CurrentCultureIgnoreCase);
    }

    /// <summary>
    /// Adds a group as a card. Only one card is open at a time; a folded one shows the icons of its projects and whether one
    /// of them needs attention. <paramref name="group"/> is null for the projects without a group.
    /// </summary>
    private void AddGroup(NodeList entries, AwSidebarState state, AwProjectGroupItem? group, IReadOnlyList<AwProjectChipItem> projects)
    {
        var visibleProjects = state.IsFiltering
            ? projects.Where(p => MatchesFilter(state, p)).ToList()
            : projects;
        if (visibleProjects.Count == 0)
        {
            return;
        }

        var slotId = group?.Id ?? AwSidebarState.UngroupedSlotId;
        var isOpen = state.IsFiltering || (group?.IsExpanded ?? state.IsUngroupedOpen);
        var isDraggingThis = _drag.IsDraggingGroup && string.Equals(_drag.DraggingGroupSlotId, slotId, StringComparison.Ordinal);
        var groupDropClass = _drag.DropPlan is { } plan && string.Equals(plan.TargetGroupId, slotId, StringComparison.Ordinal)
            ? plan.Kind switch
            {
                AwRailDropKind.InsertGroupBefore => " drop-before",
                AwRailDropKind.InsertGroupAfter => " drop-after",
                _ => string.Empty,
            }
            : string.Empty;
        var isDropTarget = !_drag.IsDraggingGroup && _drag.DropPlan is { } projectPlan && (group is null
            ? projectPlan.Kind == AwRailDropKind.UngroupToRail
            : projectPlan is { Kind: not AwRailDropKind.None, TargetProjectId: null } && string.Equals(projectPlan.TargetGroupId, group.Id, StringComparison.Ordinal));
        var name = group?.Name ?? AppLangResources.Get(AppLangResourceKind.NoGroup);
        var headerChildren = new NodeList
        {
            new Div
            {
                Class = "octopus-inset-group-icon",
                Children = [new Svg(HasNavigationRail ? ArcIcons.Layers : isOpen ? ArcIcons.FolderOpen : ArcIcons.Folder) { Class = "octopus-inset-group-glyph" }],
            },
            new Text(name) { Class = "octopus-inset-group-name" },
        };
        if (!isOpen)
        {
            AddGroupSummary(headerChildren, projects);
        }
        else if (group is { IsMergedWorkspaces: true })
        {
            var merged = new Svg(ArcIcons.Link) { Class = "octopus-inset-group-link" };
            merged.Attributes["title"] = AppLangResources.Get(AppLangResourceKind.GroupMergedWorkspacesTag);
            headerChildren.Add(merged);
        }

        headerChildren.Add(BuildChevron(isOpen));
        var canDragGroup = !state.IsFiltering && string.IsNullOrWhiteSpace(group?.RemoteHost);
        var header = new Div
        {
            Class = "octopus-inset-group-header",
            OnPointerDown = canDragGroup ? e => _drag.BeginGroup(slotId, e) : null,
            OnClick = e =>
            {
                if (AwSidebarStyles.IsContextMenuGesture(e) || _drag.ConsumeSuppressedGroupClick(slotId))
                {
                    return;
                }

                if (group is null)
                {
                    state.ToggleUngroupedOpen();
                }
                else
                {
                    state.ToggleGroupExpanded(group.Id);
                }

                if (e.CurrentTarget is { } clicked)
                {
                    _heldHeader = clicked;
                    _heldHeaderTop = clicked.BoundingRect.Top;
                    _heldScrollInitialized = false;
                }
            },
            Children = headerChildren,
        };
        var count = projects.Count == 1
            ? AppLangResources.Get(AppLangResourceKind.GroupProjectCountOne)
            : AppLangResources.Format(AppLangResourceKind.GroupProjectCount, projects.Count);
        header.Attributes["data-slot"] = "inset-group-header";
        header.Attributes["title"] = $"{name} · {count}";
        header.Attributes["aria-label"] = name;
        header.Attributes["aria-expanded"] = isOpen ? "true" : "false";

        var section = new Div
        {
            Key = $"inset-group-{group?.Id ?? "ungrouped"}",
            Class = "octopus-inset-group"
                + (isOpen ? " open" : string.Empty)
                + (group is null ? " ungrouped" : string.Empty)
                + (isDropTarget ? " drop-into" : string.Empty)
                + groupDropClass
                + (isDraggingThis ? " dragging" : string.Empty),
            Style = $"--octopus-group-tint:{group?.TintHex ?? "var(--arc-text-muted)"};",
            Children =
            [
                group is null
                    ? new AwLazyMenu
                    {
                        Subject = (state, "ungrouped", projects.Count),
                        BuildItems = () => BuildUngroupedContextMenuItems(state, projects),
                        Child = header,
                    }
                    : new AwLazyMenu
                    {
                        Subject = (state, group),
                        BuildItems = () => AwProjectGroupView.BuildGroupContextMenuItems(state, group),
                        Child = header,
                    },
                new AwSmoothCollapse
                {
                    Key = $"inset-group-collapse-{group?.Id ?? "ungrouped"}",
                    IsExpanded = isOpen,
                    LazyMount = true,
                    SlideOffset = 4.0,
                    DataSlot = "inset-group-collapse",
                    ClockOverride = ClockOverride,
                    MotionLevelOverride = MotionLevelOverride,
                    OnHeightChanged = _onGroupCollapseHeightChanged,
                    LazyContent = () =>
                    {
                        var members = new NodeList();
                        foreach (var project in visibleProjects)
                        {
                            AddProject(members, state, project);
                        }

                        return new Div { Class = "octopus-inset-group-body", Children = members };
                    },
                },
            ],
        };

        section.Attributes["data-rail-slot-kind"] = group is null ? "ungrouped" : "group";
        section.Attributes["data-rail-slot-id"] = group?.Id ?? string.Empty;
        section.Attributes["data-expanded"] = isOpen ? "true" : "false";
        entries.Add(section);
    }

    internal static IReadOnlyList<ArcMenuItem> BuildUngroupedContextMenuItems(
        AwSidebarState state,
        IReadOnlyList<AwProjectChipItem> projects)
    {
        var projectIds = projects.Select(static p => p.Id).ToArray();
        var label = projectIds.Length == 1
            ? AppLangResources.Get(AppLangResourceKind.UngroupedNewGroupOne)
            : AppLangResources.Format(AppLangResourceKind.UngroupedNewGroupMany, projectIds.Length);
        return
        [
            new ArcMenuItem(
                Id: "ungrouped-new-group",
                Label: label,
                Icon: ArcIcons.Plus,
                IsEnabled: projectIds.Length > 0,
                OnClick: () => state.RequestCreateGroup(projectIds)),
        ];
    }

    /// <summary>What a folded group still tells: whether a session waits or works, unread results, and which projects are inside.</summary>
    private static void AddGroupSummary(NodeList header, IReadOnlyList<AwProjectChipItem> projects)
    {
        const int shownIcons = 3;
        if (projects.Any(static p => p.Activity == AwSessionActivity.Waiting))
        {
            header.Add(BuildActivity(AwSessionActivity.Waiting));
        }
        else if (projects.Any(static p => p.Activity == AwSessionActivity.Working))
        {
            header.Add(BuildActivity(AwSessionActivity.Working));
        }

        if (projects.Sum(static p => p.UnreadCount) is > 0 and var unread)
        {
            header.Add(new Div { Class = "octopus-inset-pill attention", Children = [new Text(FormatCount(unread))] });
        }

        var icons = new NodeList();
        foreach (var project in projects.Take(shownIcons))
        {
            icons.Add(BuildTile(project, "octopus-inset-tile mini", pixelSize: 10, glyphSize: "9px", fontSize: "8px"));
        }

        if (projects.Count > shownIcons)
        {
            icons.Add(new Text($"+{projects.Count - shownIcons}") { Class = "octopus-inset-count" });
        }

        var preview = new Div { Class = "octopus-inset-group-icons", Children = icons };
        preview.Attributes["data-slot"] = "inset-group-icons";
        header.Add(preview);
    }

    private static Div BuildTile(AwProjectChipItem project, string cssClass, int pixelSize, string glyphSize, string fontSize,
        bool? folderOpen = null)
    {
        var image = AwSidebarStyles.TryLoadIconImage(project.IconImagePath, project.Id);
        var hasCustomTile = image is not null || project.EffectiveBloubIcon is not null;
        if (folderOpen is bool open && !hasCustomTile && project.Pixel is null && project.EffectiveLucideIconName is null)
        {
            var folder = new Div
            {
                Class = open ? "octopus-tree-folder open" : "octopus-tree-folder",
                Style = $"--folder-color:{project.BackgroundHex};",
                Children =
                [
                    new Div { Class = "octopus-folder-tab" },
                    new Div { Class = "octopus-folder-paper" },
                    new Div { Class = "octopus-folder-face", Children = [new Text(project.Initial)] },
                ],
            };
            folder.Attributes["data-slot"] = "project-folder";
            return folder;
        }

        return new Div
        {
            Class = cssClass,
            Style = $"background-color:{(hasCustomTile ? "transparent" : project.BackgroundHex)};",
            Children = [AwProjectRailView.BuildProjectGlyph(project, image, pixelSize, glyphSize, fontSize)],
        };
    }

    /// <summary>Adds the project's row and, while it is open, its sessions. A filter leaves out projects without a match.</summary>
    private void AddProject(NodeList entries, AwSidebarState state, AwProjectChipItem project)
    {
        var hasSessions = true;
        if (state.IsFiltering)
        {
            hasSessions = state.GetFilteredSessions(project.Id).Count > 0;
            var isNamed = state.StatusFilter == SessionStatusFilter.All
                && project.Name.Contains(state.FilterQuery.Trim(), StringComparison.CurrentCultureIgnoreCase);
            if (!hasSessions && !isNamed)
            {
                return;
            }
        }

        var isOpen = state.IsFiltering ? hasSessions : state.IsProjectOpen(project.Id);
        var children = new NodeList
        {
            new AwLazyMenu
            {
                Subject = (state, project),
                BuildItems = () => BuildProjectMenuItems(state, project),
                Child = BuildProjectRow(state, project, isOpen),
            },
            new AwSmoothCollapse
            {
                Key = $"inset-project-collapse-{project.Id}",
                IsExpanded = isOpen,
                LazyMount = true,
                SlideOffset = 4.0,
                DataSlot = "inset-project-collapse",
                ClockOverride = ClockOverride,
                MotionLevelOverride = MotionLevelOverride,
                LazyContent = () => new Div
                {
                    Class = "octopus-inset-sessions",
                    Children =
                    [
                        new AwProjectPanelView
                        {
                            State = state,
                            EmbeddedProjectId = project.Id,
                            HostScrollController = _scroll,
                            HostScrollRef = _scrollHostRef,
                            ClockOverride = ClockOverride,
                            MotionLevelOverride = MotionLevelOverride,
                        },
                    ],
                },
            },
        };

        entries.Add(new Div
        {
            Key = $"inset-project-{project.Id}",
            Class = "octopus-inset-project",
            Children = children,
        });
    }

    private Div BuildProjectRow(AwSidebarState state, AwProjectChipItem project, bool isOpen)
    {
        var isCurrent = !state.IsFleetActive && string.Equals(state.CurrentProject?.Id, project.Id, StringComparison.Ordinal);
        var tile = BuildTile(project, "octopus-inset-tile", pixelSize: 14, glyphSize: "11px", fontSize: "10px",
            folderOpen: HasNavigationRail ? isOpen : null);
        var children = new NodeList { tile, new Text(project.Name) { Class = "octopus-inset-row-name" } };
        if (!string.IsNullOrWhiteSpace(project.SandboxBadge))
        {
            var sandbox = new Svg(ArcIcons.Box) { Class = "octopus-inset-sandbox" };
            sandbox.Attributes["title"] = project.SandboxBadge;
            children.Add(sandbox);
        }

        // An open project shows this on its sessions.
        if (!isOpen && project.Activity != AwSessionActivity.Idle)
        {
            children.Add(BuildActivity(project.Activity));
        }

        if (project.UnreadCount > 0)
        {
            children.Add(new Div { Class = "octopus-inset-pill attention", Children = [new Text(FormatCount(project.UnreadCount))] });
        }
        else if (state.CountSessions(project.Id).All is > 0 and var count)
        {
            children.Add(new Text(FormatCount(count)) { Class = "octopus-inset-count" });
        }

        children.Add(BuildProjectActions(state, project));
        var chevron = BuildChevron(isOpen, e =>
        {
            e.StopPropagation();
            state.SetProjectOpen(project.Id, !isOpen);
        });
        chevron.Attributes["title"] = AppLangResources.Get(
            isOpen ? AppLangResourceKind.SidebarCollapseProject : AppLangResourceKind.SidebarExpandProject);
        children.Add(chevron);

        var rowClass = isCurrent ? "octopus-inset-row project current" : "octopus-inset-row project";
        if (string.Equals(_drag.DraggingProjectId, project.Id, StringComparison.Ordinal))
        {
            rowClass += " dragged";
        }
        else if (string.Equals(_drag.DropPlan?.TargetProjectId, project.Id, StringComparison.Ordinal))
        {
            rowClass += _drag.DropPlan?.Kind switch
            {
                AwRailDropKind.InsertBefore => " drop-before",
                AwRailDropKind.InsertAfter => " drop-after",
                AwRailDropKind.GroupWith => " drop-into",
                _ => string.Empty,
            };
        }

        var row = new Div
        {
            Class = rowClass,
            OnPointerDown = e => _drag.Begin(project.Id, e),
            OnClick = e =>
            {
                if (!AwSidebarStyles.IsContextMenuGesture(e) && !_drag.ConsumeSuppressedClick(project.Id))
                {
                    OpenProject(state, project, isCurrent, isOpen);
                }
            },
            Children = children,
        };
        row.Attributes["data-rail-slot-kind"] = "project";
        row.Attributes["data-rail-slot-id"] = project.Id;
        row.Attributes["data-rail-group-id"] = project.GroupId ?? string.Empty;
        row.Attributes["data-project-row"] = project.Id;
        row.Attributes["title"] = string.IsNullOrWhiteSpace(project.Path) ? project.Name : $"{project.Name}\n{project.Path}";
        row.Attributes["aria-label"] = project.Name;
        row.Attributes["aria-expanded"] = isOpen ? "true" : "false";
        if (isCurrent)
        {
            row.Attributes["data-active"] = "true";
        }

        return row;
    }

    /// <summary>The first click goes to the project; once there, a click folds and unfolds it.</summary>
    private static void OpenProject(AwSidebarState state, AwProjectChipItem project, bool isCurrent, bool isOpen)
    {
        if (isCurrent)
        {
            state.SetProjectOpen(project.Id, !isOpen);
            return;
        }

        using (state.DeferNotifications())
        {
            if (!isOpen)
            {
                state.SetProjectOpen(project.Id, true);
            }

            state.SelectProject(project.Id);
        }
    }

    private static Div BuildProjectActions(AwSidebarState state, AwProjectChipItem project)
    {
        var menuLabel = AppLangResources.Get(AppLangResourceKind.InsetSidebarProjectMenu);
        var menuButton = new Div
        {
            Class = "octopus-inset-icon-btn",
            Children = [new Svg(ArcIcons.Ellipsis) { Class = "octopus-inset-icon" }],
        };
        menuButton.Attributes["data-slot"] = "inset-project-menu";
        menuButton.Attributes["title"] = menuLabel;
        menuButton.Attributes["aria-label"] = menuLabel;
        return new Div
        {
            Class = "octopus-inset-actions on-hover",
            // Neither starts a drag of the row nor opens the project.
            OnPointerDown = static e => e.StopPropagation(),
            OnClick = static e => e.StopPropagation(),
            Children =
            [
                BuildIconButton("inset-project-new-session", ArcIcons.Plus, AppLangResourceKind.NewItem, () =>
                {
                    SelectIfOther(state, project);
                    state.RequestNewSession(null);
                }),
                new AwLazyMenu
                {
                    Subject = (state, project),
                    BuildItems = () => BuildProjectMenuItems(state, project),
                    IsButton = true,
                    Child = menuButton,
                },
            ],
        };
    }

    /// <summary>What the session panel has as buttons in the classic layout, followed by the project's own menu.</summary>
    internal static IReadOnlyList<ArcMenuItem> BuildProjectMenuItems(AwSidebarState state, AwProjectChipItem project)
    {
        var items = new List<ArcMenuItem>
        {
            Command("project-new-session", AppLangResourceKind.NewItem, ArcIcons.Plus, () => state.RequestNewSession(null)),
        };
        if (string.Equals(project.DeviceId, "local", StringComparison.OrdinalIgnoreCase))
        {
            items.Add(Command("project-new-branch", AppLangResourceKind.WorkspaceNewBranch, ArcIcons.GitBranch, state.RequestNewWorkspace));
            items.Add(Command("project-fan-out", AppLangResourceKind.CollabFanOutTip, AwSidebarStyles.GitForkIcon, state.RequestFanOutDispatch));
            if (state.GetWorkspaces(project.Id).Count > 0)
            {
                items.Add(Command(
                    "project-convergence", AppLangResourceKind.WorktreeConvergenceTip, AwSidebarStyles.GitMergeIcon, state.RequestWorktreeConvergence));
            }

            items.Add(Command("project-run-configs", AppLangResourceKind.InsetSidebarRunConfigs, ArcIcons.Play, state.RequestRunConfigs));
        }

        items.Add(ArcMenuItem.Separator("project-ctx-sep-panel"));
        items.AddRange(AwProjectRailView.BuildProjectContextMenuItems(state, project));
        return items;

        // These work on the current project.
        ArcMenuItem Command(string id, AppLangResourceKind label, SvgDocument icon, Action run) => new(
            Id: id,
            Label: AppLangResources.Get(label),
            Icon: icon,
            OnClick: () =>
            {
                SelectIfOther(state, project);
                run();
            });
    }

    private static void SelectIfOther(AwSidebarState state, AwProjectChipItem project)
    {
        if (state.IsFleetActive || !string.Equals(state.CurrentProject?.Id, project.Id, StringComparison.Ordinal))
        {
            state.SelectProject(project.Id);
        }
    }

    private void AddHiddenProjects(NodeList entries, AwSidebarState state)
    {
        var hidden = state.HiddenProjectsForCurrentDevice();
        if (hidden.Count == 0 || state.IsFiltering)
        {
            return;
        }

        var headerChildren = new NodeList
        {
            new Text(AppLangResources.Format(AppLangResourceKind.InsetSidebarHidden, hidden.Count)) { Class = "octopus-inset-row-name" },
        };
        if (!_showHidden && hidden.Any(static p => p.Activity == AwSessionActivity.Waiting))
        {
            headerChildren.Add(new Div { Class = "octopus-status-dot waiting" });
        }

        headerChildren.Add(BuildChevron(_showHidden));
        var header = new Div
        {
            Key = "inset-hidden-header",
            Class = "octopus-inset-hidden-header",
            OnClick = _ =>
            {
                _showHidden = !_showHidden;
                Invalidate();
            },
            Children = headerChildren,
        };
        header.Attributes["data-slot"] = "inset-hidden-projects";
        entries.Add(new Div
        {
            Key = "inset-hidden-group",
            Class = "octopus-inset-hidden-group",
            Children =
            [
                header,
                new AwSmoothCollapse
                {
                    Key = "inset-hidden-collapse",
                    IsExpanded = _showHidden,
                    LazyMount = true,
                    SlideOffset = 4.0,
                    DataSlot = "inset-hidden-collapse",
                    ClockOverride = ClockOverride,
                    MotionLevelOverride = MotionLevelOverride,
                    LazyContent = () =>
                    {
                        var hiddenProjects = new NodeList();
                        foreach (var project in hidden)
                        {
                            AddProject(hiddenProjects, state, project);
                        }

                        return new Div { Class = "octopus-inset-hidden-body", Children = hiddenProjects };
                    },
                },
            ],
        });
    }

    private static Div BuildEmpty(AwSidebarState state, bool hasNoProjects)
    {
        var children = new NodeList
        {
            new Text(AppLangResources.Get(hasNoProjects ? AppLangResourceKind.ExplorerNoProject : AppLangResourceKind.InsetSidebarNoMatch)),
            new ArcButton
            {
                Variant = ButtonVariant.Secondary,
                Size = ControlSize.Small,
                OnClick = _ =>
                {
                    if (hasNoProjects)
                    {
                        state.RequestNewProject();
                        return;
                    }

                    using (state.DeferNotifications())
                    {
                        state.SetFilterQuery(null);
                        state.SetStatusFilter(SessionStatusFilter.All);
                    }
                },
                Children = [new Text(AppLangResources.Get(hasNoProjects ? AppLangResourceKind.NewProject : AppLangResourceKind.SidebarFilterShowAll))],
            },
        };
        var empty = new Div { Class = "octopus-inset-empty", Children = children };
        empty.Attributes["data-slot"] = "inset-empty";
        return empty;
    }

    private Div BuildFooter(AwSidebarState state)
    {
        var children = new NodeList();
        if (state.CurrentDevice is { } device)
        {
            children.Add(BuildDeviceCard(state, device));
        }
        else
        {
            children.Add(new Div { Style = "flex:1;" });
        }

        var settings = BuildIconButton("inset-settings", ArcIcons.Settings, AppLangResourceKind.Settings, state.RequestSettings);
        children.Add(OnUseSplitLayout is { } useSplit
            ? new AwLazyMenu
            {
                Child = settings,
                BuildItems = () =>
                [
                    new("split", AppLangResources.Get(AppLangResourceKind.NavigationSplit), Icon: ArcIcons.PanelLeft, OnClick: useSplit),
                ],
            }
            : settings);
        return new Div { Class = "octopus-inset-footer", Children = children };
    }

    private static Div BuildDeviceCard(AwSidebarState state, AwDeviceEntry device)
    {
        // This computer is online as such; what can be pending is its own way to the relay.
        var isConnecting = device.Kind == AwDeviceKind.Local && state is { IsAccountSignedIn: true, IsRelayConnecting: true };
        var dotClass = (isConnecting ? AwDeviceConnectionStatus.Connecting : device.Status) switch
        {
            AwDeviceConnectionStatus.Online => "octopus-status-dot online",
            AwDeviceConnectionStatus.Connecting => "octopus-status-dot waiting",
            _ => "octopus-status-dot offline",
        };
        var image = AwSidebarStyles.TryLoadIconImage(device.IconImagePath, device.Id);
        var hasCustomAvatar = image is not null || device.EffectiveBloubIcon is not null;
        var children = new NodeList
        {
            new Div
            {
                Class = "octopus-inset-device-avatar",
                Style = $"background-color:{(hasCustomAvatar ? "transparent" : device.BackgroundHex)};",
                Children = [AwDeviceSwitcherView.BuildDeviceAvatarNode(device, image)],
            },
            new Div
            {
                Class = "octopus-inset-device-text",
                Children =
                [
                    new Text(device.Name) { Class = "octopus-inset-device-name" },
                    new Div
                    {
                        Class = "octopus-inset-device-status",
                        Children = [new Div { Class = dotClass }, new Text(device.StatusText)],
                    },
                ],
            },
        };

        var waiting = state.Devices
            .Where(d => !string.Equals(d.Id, device.Id, StringComparison.Ordinal))
            .Sum(static d => d.WaitingCount);
        if (waiting > 0)
        {
            children.Add(new Div { Class = "octopus-inset-pill attention", Children = [new Text(FormatCount(waiting))] });
        }

        children.Add(new Svg(ArcIcons.ChevronsUpDown) { Class = "octopus-inset-icon" });
        var label = AppLangResources.Get(AppLangResourceKind.InsetSidebarDeviceSwitch);
        var card = new Div
        {
            Class = state.IsDeviceSwitcherOpen ? "octopus-inset-device open" : "octopus-inset-device",
            OnClick = _ => state.ToggleDeviceSwitcher(),
            Children = children,
        };
        card.Attributes["data-slot"] = "inset-device-card";
        card.Attributes["data-action"] = "toggle-device-switcher";
        card.Attributes["title"] = label;
        card.Attributes["aria-label"] = label;
        return card;
    }

    private Div BuildGroupDragGhost(string name, string tintHex)
    {
        var y = _drag.PointerY - (_entriesRef.Current?.BoundingRect.Top ?? 0.0) - 18.0;
        var ghost = new Div
        {
            Class = "octopus-inset-drag-ghost",
            Style = FormattableString.Invariant($"top:{y:0.##}px;"),
            Children =
            [
                new Div
                {
                    Class = "octopus-inset-group-icon",
                    Style = $"--octopus-group-tint:{tintHex};",
                    Children = [new Svg(ArcIcons.Folder) { Class = "octopus-inset-group-glyph" }],
                },
                new Text(name) { Class = "octopus-inset-row-name" },
            ],
        };
        ghost.Attributes["data-slot"] = "inset-group-drag-ghost";
        return ghost;
    }

    private Div BuildDragGhost(AwProjectChipItem project)
    {
        var hostY = _entriesRef.Current?.BoundingRect.Y ?? 0.0;
        var top = Math.Max(0.0, _drag.PointerY - hostY - 15.0);
        var ghost = new Div
        {
            Class = "octopus-inset-ghost",
            Style = FormattableString.Invariant($"top:{top:0.##}px;"),
            Children = [new Text(project.Name) { Class = "octopus-inset-row-name" }],
        };
        ghost.Attributes["data-slot"] = "inset-drag-ghost";
        return ghost;
    }

    private static Node BuildActivity(AwSessionActivity activity) => activity switch
    {
        AwSessionActivity.Working => AwSidebarStyles.BuildCalmRing(12),
        AwSessionActivity.Waiting => new Div { Class = "octopus-status-dot waiting" },
        _ => AwSidebarStyles.BuildResultIcon(activity),
    };

    private static Div BuildChevron(bool isOpen, Action<PointerEvent>? onClick = null) => new()
    {
        Class = isOpen ? "octopus-inset-chevron open" : "octopus-inset-chevron",
        OnPointerDown = onClick is null ? null : static e => e.StopPropagation(),
        OnClick = onClick,
        Children = [new Svg(ArcIcons.ChevronRight) { Class = "octopus-inset-chevron-icon" }],
    };

    private static Div BuildIconButton(string slot, SvgDocument icon, AppLangResourceKind label, Action run)
    {
        var text = AppLangResources.Get(label);
        var button = new Div
        {
            Class = "octopus-inset-icon-btn",
            OnClick = e =>
            {
                e.StopPropagation();
                run();
            },
            Children = [new Svg(icon) { Class = "octopus-inset-icon" }],
        };
        button.Attributes["data-slot"] = slot;
        button.Attributes["title"] = text;
        button.Attributes["aria-label"] = text;
        return button;
    }

    private static string FormatCount(int count) => count > 99 ? "99+" : count.ToString(CultureInfo.InvariantCulture);

    protected override bool PropsEqual(Component other) =>
        other is AwInsetSidebarView o
        && ReferenceEquals(o.State, State)
        && ReferenceEquals(o.Chrome, Chrome)
        && o.HasNavigationRail == HasNavigationRail
        && o.UseCompactHeader == UseCompactHeader
        && Equals(o.OnUseSplitLayout, OnUseSplitLayout)
        && Equals(o.OnActivateTeamMachine, OnActivateTeamMachine)
        && ReferenceEquals(o.ClockOverride, ClockOverride)
        && ReferenceEquals(o.MotionLevelOverride, MotionLevelOverride);

    protected override void AdoptProps(Component other)
    {
        var o = (AwInsetSidebarView)other;
        if (!ReferenceEquals(State, o.State))
        {
            if (IsMounted)
            {
                State?.Changed -= OnStateChanged;
                o.State?.Changed += OnStateChanged;
            }

            State = o.State;
            _drag.Reset();
        }

        Chrome = o.Chrome;
        SplitPanelWidth = o.SplitPanelWidth;
        OnUseSplitLayout = o.OnUseSplitLayout;
        OnActivateTeamMachine = o.OnActivateTeamMachine;
        ClockOverride = o.ClockOverride;
        MotionLevelOverride = o.MotionLevelOverride;
    }
}
