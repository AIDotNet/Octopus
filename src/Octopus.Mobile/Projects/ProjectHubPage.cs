using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Projects;

/// <summary>
/// Unified project hub: Sessions, Files, Git Changes, and Branch Workspaces switched via <see cref="Segmented"/>.
/// </summary>
public sealed class ProjectHubPage : Component
{
    private string _activeTab = "sessions";

    public required RemoteProject Project { get; set; }
    public int InitialTab { get; set; }
    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    protected override void OnMount()
    {
        _activeTab = InitialTab switch
        {
            1 => "files",
            2 => "changes",
            3 => "workspaces",
            _ => "sessions",
        };
        Workspace?.Changed += OnChanged;
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
    }

    protected override void OnUnmount()
    {
        Workspace?.Changed -= OnChanged;
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
    }

    private void OnChanged() { if (IsMounted) Invalidate(); }
    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }

    protected override Node Build()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        var content = _activeTab switch
        {
            "files" => BuildFilesOverview(),
            "changes" => BuildChangesOverview(workspace),
            "workspaces" => BuildWorkspacesOverview(),
            _ => BuildSessionsOverview(),
        };

        return new Page
        {
            Title = Project.Name,
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = Project.Name,
                Subtitle = Project.Path,
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
            },
            Children =
            [
                new Div
                {
                    Class = "mob-body",
                    Children =
                    [
                        new Segmented
                        {
                            Value = _activeTab,
                            ValueChanged = v =>
                            {
                                _activeTab = v;
                                if (IsMounted) Invalidate();
                            },
                            FullWidth = true,
                            Items =
                            [
                                new SegmentedItem("sessions", MobileLangResources.Get(MobileLangResourceKind.GlobalSearchSessionsHeader)),
                                new SegmentedItem("files", MobileLangResources.Get(MobileLangResourceKind.FilesBrowse)),
                                new SegmentedItem("changes", MobileLangResources.Get(MobileLangResourceKind.ChangesTitle)),
                                new SegmentedItem("workspaces", "Worktrees"),
                            ],
                        },
                        content,
                    ],
                },
            ],
        };
    }

    private Node BuildSessionsOverview()
    {
        var rows = new List<Node>();
        foreach (var session in Project.Sessions)
        {
            var captured = session;
            rows.Add(new ListItem
            {
                Title = captured.Title,
                Description = captured.Summary ?? captured.Subtitle,
                Leading = MobileAssets.BuildAgentBadge(captured.AgentId, captured.Title, Project.Color, 28),
                Trailing = ActivityTabView.BuildActivityPill(captured.Activity),
                ShowChevron = true,
                OnClick = _ => Navigator?.ShowSession(captured),
            });
        }
        return new ListGroup { Inset = true, Children = [.. rows] };
    }

    private Node BuildFilesOverview() =>
        new Div
        {
            Class = "mob-card",
            Children =
            [
                new Text(Project.Path) { Class = "mob-card-muted" },
                new MobileButton
                {
                    Label = MobileLangResources.Get(MobileLangResourceKind.FilesBrowse),
                    Icon = ArcIcons.FolderOpen,
                    Variant = MobileButtonVariant.Filled,
                    FullWidth = true,
                    Class = "mob-btn-stretch",
                    OnClick = _ => Navigator?.ShowFiles(Project),
                },
            ],
        };

    private Node BuildChangesOverview(IRemoteWorkspace workspace)
    {
        var changes = workspace.GetChangesAsync(Project).GetAwaiter().GetResult();
        if (changes.Count == 0)
        {
            return new Div
            {
                Class = "mob-card",
                Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.ChangesEmpty)) { Class = "mob-card-muted" }],
            };
        }

        var rows = new List<Node>();
        foreach (var change in changes)
        {
            rows.Add(new ListItem
            {
                Title = change.Path,
                Description = $"{change.Status} · +{change.AddedLines} -{change.RemovedLines}",
                Icon = ArcIcons.GitCompareArrows,
                ShowChevron = true,
                OnClick = _ => Navigator?.ShowChanges(Project),
            });
        }
        return new ListGroup { Inset = true, Children = [.. rows] };
    }

    private Node BuildWorkspacesOverview()
    {
        if (Project.Workspaces.Count == 0)
        {
            return new Div
            {
                Class = "mob-card",
                Children = [new Text("main") { Class = "mob-card-title" }, new Text(Project.Path) { Class = "mob-card-muted" }],
            };
        }

        var rows = new List<Node>();
        foreach (var wt in Project.Workspaces)
        {
            rows.Add(new ListCell
            {
                Title = wt.Name,
                Subtitle = $"{wt.Branch} · {wt.Path}",
                Value = wt.IsDirty ? $"{wt.ChangedFiles} modified" : "clean",
                Icon = ArcIcons.GitBranch,
            });
        }
        return new ListGroup { Inset = true, Children = [.. rows] };
    }
}
