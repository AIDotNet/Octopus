using AwA.Arc;
using AwA.Arc.Dock;
using AwAUI.UI;
using Octopus.App.AwAUI.Shell;
using Octopus.App.Localization;
using ArcButton = AwA.Arc.Button;

namespace Octopus.App.AwAUI.Workspace;

/// <summary>
/// Multi-tab split workspace host (<c>data-slot="octopus-workspace"</c>) built on <see cref="DockLayout"/>.
/// Hosts either an active <see cref="AwProjectDockController"/> or <see cref="AwBotDockController"/>,
/// with a top tab-strip toolbar (<see cref="AwStripAddButton"/>, Split Right, Close Active) and empty states
/// (<see cref="AwNoProjectView"/> / <see cref="AwEmptyProjectView"/>).
/// 1:1 AwAUI counterpart of <c>WorkspaceView</c>.
/// </summary>
public sealed class AwWorkspaceView : Component
{
    public AwProjectDockController? ProjectDock { get; set; }

    public AwBotDockController? BotDock { get; set; }

    public bool IsBotMode { get; set; }

    public bool HasProject { get; set; } = true;

    public bool ShowTopStrip { get; set; } = true;

    public Action? OnNewProject { get; set; }

    public Action? OnNewTerminal { get; set; }

    public Action? OnNewAgent { get; set; }

    public Action? OnOpenFile { get; set; }

    public Action<DockPane?>? OnActivePaneChanged { get; set; }

    private DockWorkspace? ActiveWorkspace => IsBotMode ? BotDock?.Workspace : ProjectDock?.Workspace;

    private int ActivePaneCount => IsBotMode ? BotDock?.PaneCount ?? 0 : ProjectDock?.PaneCount ?? 0;

    protected override void OnMount()
    {
        AwShellStyles.EnsureRegistered();
        ProjectDock?.Changed += OnDockChanged;
        BotDock?.Changed += OnDockChanged;
    }

    protected override void OnUnmount()
    {
        ProjectDock?.Changed -= OnDockChanged;
        BotDock?.Changed -= OnDockChanged;
    }

    private void OnDockChanged(object? sender, EventArgs e) => Invalidate();

    protected override Node Build()
    {
        var activeWorkspace = ActiveWorkspace;

        if (!IsBotMode && !HasProject)
        {
            var noProjHost = new Div
            {
                Class = "octopus-workspace-host",
                Children = [new AwNoProjectView { OnNewProject = OnNewProject }],
            };
            noProjHost.Attributes["data-slot"] = "octopus-workspace";
            return noProjHost;
        }

        var stripLeft = new NodeList
        {
            new AwStripAddButton { OnAddTab = () => (OnNewAgent ?? OnNewTerminal)?.Invoke() },
        };

        var activePane = activeWorkspace?.ActivePane;
        if (activePane is not null)
        {
            stripLeft.Add(new Text(activePane.Title)
            {
                Style = "font-size:12px;font-weight:600;color:var(--arc-foreground);",
            });
        }

        var stripRight = new NodeList
        {
            new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                Disabled = ActivePaneCount == 0,
                OnClick = _ =>
                {
                    if (IsBotMode)
                    {
                        BotDock?.SplitRight();
                    }
                    else
                    {
                        ProjectDock?.SplitRight();
                    }
                },
                Rest = new AttributeDictionary { ["data-action"] = "workspace-split-right" },
                Children = [new Svg(ArcIcons.Columns2) { Style = "width:13px;height:13px;" }],
            },
            new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                Disabled = activePane is null,
                OnClick = evt =>
                {
                    _ = evt;
                    if (IsBotMode && activePane is not null)
                    {
                        _ = BotDock?.CloseTabAsync(activePane.Id);
                    }
                    else if (ProjectDock is not null)
                    {
                        _ = ProjectDock.CloseActiveAsync();
                    }
                },
                Rest = new AttributeDictionary
                {
                    ["data-action"] = "workspace-close-active",
                    ["aria-label"] = AppLangResources.Get(AppLangResourceKind.CloseItem),
                },
                Children = [new Svg(ArcIcons.X) { Style = "width:13px;height:13px;" }],
            },
        };

        var topStrip = new Div
        {
            Class = "octopus-workspace-strip",
            Children =
            [
                new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:6px;", Children = stripLeft },
                new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:4px;", Children = stripRight },
            ],
        };
        topStrip.Attributes["data-slot"] = "octopus-workspace-strip";

        Node bodyNode;
        if (activeWorkspace is not null && ActivePaneCount > 0)
        {
            bodyNode = new Div
            {
                Class = "octopus-workspace-dock",
                Children =
                [
                    new DockLayout
                    {
                        Workspace = activeWorkspace,
                        FloatingMode = DockFloatingMode.Disabled,
                        ShowDockIndicators = true,
                        EmptyDocumentContent = new AwEmptyProjectView
                        {
                            OnNewTerminal = OnNewTerminal,
                            OnNewAgent = OnNewAgent,
                            OnOpenFile = OnOpenFile,
                        },
                        OnActivePaneChanged = pane => OnActivePaneChanged?.Invoke(pane),
                        Class = "w-full h-full",
                    },
                ],
            };
        }
        else if (IsBotMode)
        {
            bodyNode = new Div
            {
                Style = "display:flex;flex-direction:column;align-items:center;justify-content:center;flex:1;gap:10px;padding:24px;",
                Children =
                [
                    new Svg(ArcIcons.Sparkles) { Style = "width:28px;height:28px;color:var(--arc-accent-strong);" },
                    new Text(AppLangResources.Get(AppLangResourceKind.BotEmptyTitle))
                    {
                        Style = "font-size:var(--arc-type-lg);font-weight:600;",
                    },
                    new Text(AppLangResources.Get(AppLangResourceKind.BotEmptyDescription))
                    {
                        Style = "font-size:var(--arc-type-sm);color:var(--arc-text-secondary);",
                    },
                    new ArcButton
                    {
                        Variant = ButtonVariant.Primary,
                        Size = ControlSize.Medium,
                        OnClick = _ => OnNewAgent?.Invoke(),
                        Children = [new Text(AppLangResources.Get(AppLangResourceKind.BotNewButton))],
                    },
                ],
            };
        }
        else
        {
            bodyNode = new AwEmptyProjectView
            {
                OnNewTerminal = OnNewTerminal,
                OnNewAgent = OnNewAgent,
                OnOpenFile = OnOpenFile,
            };
        }

        var workspaceChildren = new NodeList();
        if (ShowTopStrip)
        {
            workspaceChildren.Add(topStrip);
        }

        workspaceChildren.Add(bodyNode);

        var workspaceRoot = new Div
        {
            Class = "octopus-workspace-host",
            Children = workspaceChildren,
        };
        workspaceRoot.Attributes["data-slot"] = "octopus-workspace";
        return workspaceRoot;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwWorkspaceView o
        && ReferenceEquals(o.ProjectDock, ProjectDock)
        && ReferenceEquals(o.BotDock, BotDock)
        && o.IsBotMode == IsBotMode
        && o.HasProject == HasProject
        && o.ShowTopStrip == ShowTopStrip;

    protected override void AdoptProps(Component other)
    {
        var o = (AwWorkspaceView)other;
        if (!ReferenceEquals(ProjectDock, o.ProjectDock))
        {
            if (IsMounted)
            {
                ProjectDock?.Changed -= OnDockChanged;
            }

            ProjectDock = o.ProjectDock;
            if (IsMounted)
            {
                ProjectDock?.Changed += OnDockChanged;
            }
        }

        if (!ReferenceEquals(BotDock, o.BotDock))
        {
            if (IsMounted)
            {
                BotDock?.Changed -= OnDockChanged;
            }

            BotDock = o.BotDock;
            if (IsMounted)
            {
                BotDock?.Changed += OnDockChanged;
            }
        }

        IsBotMode = o.IsBotMode;
        HasProject = o.HasProject;
        ShowTopStrip = o.ShowTopStrip;
        OnNewProject = o.OnNewProject;
        OnNewTerminal = o.OnNewTerminal;
        OnNewAgent = o.OnNewAgent;
        OnOpenFile = o.OnOpenFile;
        OnActivePaneChanged = o.OnActivePaneChanged;
    }
}
