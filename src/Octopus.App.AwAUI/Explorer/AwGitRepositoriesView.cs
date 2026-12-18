using AwA.Arc;
using AwAUI.UI;
using Octopus.Git;
using ArcButton = AwA.Arc.Button;
using Component = AwAUI.UI.Component;

namespace Octopus.App.AwAUI.Explorer;

/// <summary>
/// Multi-Git repository view rendering all discovered repositories simultaneously on screen (#362) with
/// per-repository branch badges, staging/unstaging, commit message box, diff open, and recent commits.
/// </summary>
public sealed class AwGitRepositoriesView : Component
{
    public IReadOnlyList<AwGitRepositoryGroup> Repositories { get; set; } = [];

    public Action<AwGitRepositoryGroup, GitChange>? OnOpenDiff { get; set; }

    public Action<AwGitRepositoryGroup>? OnRefreshRepository { get; set; }

    public Action<AwGitRepositoryGroup, GitCommit>? OnCommitted { get; set; }

    protected override Node Build()
    {
        if (Repositories.Count == 0)
        {
            return new Div
            {
                Attributes = { ["data-slot"] = "git-repositories-view", ["data-repo-count"] = "0" },
                Style = "display: flex; align-items: center; justify-content: center; flex: 1; padding: 16px;",
                Children =
                {
                    new EmptyState
                    {
                        Icon = ArcIcons.GitBranch,
                        Title = "No Git repositories",
                        Description = "Initialize or open a Git repository to track changes.",
                    },
                },
            };
        }

        var groups = new NodeList();
        foreach (var repo in Repositories)
        {
            groups.Add(BuildRepositoryGroup(repo));
        }

        return new Div
        {
            Attributes =
            {
                ["data-slot"] = "git-repositories-view",
                ["data-repo-count"] = Repositories.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            },
            Style = "display: flex; flex: 1; min-height: 0; width: 100%;",
            Children =
            {
                new ScrollArea
                {
                    Orientation = ScrollOrientation.Vertical,
                    ShowFadeMask = false,
                    Class = "flex-1 w-full",
                    Children = new NodeList
                    {
                        new Div
                        {
                            Style = "display: flex; flex-direction: column; gap: 8px; padding: 8px;",
                            Children = groups,
                        },
                    },
                },
            },
        };
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwGitRepositoriesView)other;
        Repositories = o.Repositories;
        OnOpenDiff = o.OnOpenDiff;
        OnRefreshRepository = o.OnRefreshRepository;
        OnCommitted = o.OnCommitted;
    }

    private Node BuildRepositoryGroup(AwGitRepositoryGroup repo)
    {
        var headerLeft = new Div
        {
            Style = "display: flex; flex-direction: row; align-items: center; gap: 6px; min-width: 0; cursor: pointer;",
            OnClick = _ =>
            {
                repo.IsExpanded = !repo.IsExpanded;
                Invalidate();
            },
            Children =
            {
                new Icon
                {
                    Document = repo.IsExpanded ? ArcIcons.ChevronDown : ArcIcons.ChevronRight,
                    Size = "13px",
                },
                new Span
                {
                    Style = "font-weight: 600; font-size: var(--arc-type-sm);",
                    Children = { new Text(repo.DisplayName) },
                },
                new Badge
                {
                    Variant = BadgeVariant.Accent,
                    Rest = new AttributeDictionary { ["data-slot"] = "git-repo-branch" },
                    Children = new NodeList { new Text(repo.Branch) },
                },
            },
        };

        if (repo.Ahead > 0 || repo.Behind > 0)
        {
            headerLeft.Children.Add(new Badge
            {
                Variant = BadgeVariant.Outline,
                Children = new NodeList { new Text($"↑{repo.Ahead} ↓{repo.Behind}") },
            });
        }

        var header = new Div
        {
            Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between; gap: 6px;",
            Children =
            {
                headerLeft,
                new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => OnRefreshRepository?.Invoke(repo),
                    Children = new NodeList { new Icon { Document = ArcIcons.RefreshCw, Size = "12px" } },
                },
            },
        };

        var body = new Div
        {
            Style = "display: flex; flex-direction: column; gap: 8px; padding: 8px 10px;",
            Children = { header },
        };

        if (repo.IsExpanded)
        {
            body.Children.Add(BuildCommitBox(repo));
            body.Children.Add(BuildChangesSection(repo, isStaged: true));
            body.Children.Add(BuildChangesSection(repo, isStaged: false));
            if (repo.RecentCommits.Count > 0)
            {
                body.Children.Add(BuildCommitsSection(repo));
            }
        }

        return new Div
        {
            Key = repo.RepoId,
            Attributes =
            {
                ["data-slot"] = "git-repo-group",
                ["data-repo-id"] = repo.RepoId,
            },
            Children =
            {
                new Card
                {
                    Children = new NodeList { body },
                },
            },
        };
    }

    private Node BuildCommitBox(AwGitRepositoryGroup repo)
    {
        return new Div
        {
            Style = "display: flex; flex-direction: column; gap: 6px;",
            Children =
            {
                new Textarea
                {
                    Value = repo.CommitMessage,
                    Placeholder = $"Commit message ({repo.Branch})...",
                    Rows = 2,
                    ValueChanged = v => repo.CommitMessage = v,
                    Rest = new AttributeDictionary { ["data-slot"] = "git-commit-input" },
                },
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between; gap: 6px;",
                    Children =
                    {
                        new Span
                        {
                            Style = "font-size: var(--arc-type-xs); color: var(--arc-text-muted);",
                            Children = { new Text(repo.LastStatusMessage ?? $"{repo.StagedChanges.Count} staged · {repo.UnstagedChanges.Count} unstaged") },
                        },
                        new ArcButton
                        {
                            Variant = ButtonVariant.Primary,
                            Size = ControlSize.Small,
                            Disabled = repo.StagedChanges.Count == 0 || string.IsNullOrWhiteSpace(repo.CommitMessage),
                            OnClick = _ =>
                            {
                                if (repo.CommitStaged() is { } commit)
                                {
                                    OnCommitted?.Invoke(repo, commit);
                                    Invalidate();
                                }
                            },
                            Rest = new AttributeDictionary { ["data-slot"] = "git-commit-btn", ["data-repo-id"] = repo.RepoId },
                            Children = new NodeList { new Text("Commit") },
                        },
                    },
                },
            },
        };
    }

    private Node BuildChangesSection(AwGitRepositoryGroup repo, bool isStaged)
    {
        var items = isStaged ? repo.StagedChanges : repo.UnstagedChanges;
        var title = isStaged ? $"Staged Changes ({items.Count})" : $"Changes ({items.Count})";

        var section = new Div
        {
            Attributes =
            {
                ["data-slot"] = isStaged ? "git-staged-section" : "git-unstaged-section",
            },
            Style = "display: flex; flex-direction: column; gap: 4px;",
            Children =
            {
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between;",
                    Children =
                    {
                        new Span
                        {
                            Style = "font-size: var(--arc-type-xs); font-weight: 600; color: var(--arc-text-secondary);",
                            Children = { new Text(title) },
                        },
                        new ArcButton
                        {
                            Variant = ButtonVariant.Ghost,
                            Size = ControlSize.Small,
                            Disabled = items.Count == 0,
                            OnClick = _ =>
                            {
                                if (isStaged)
                                {
                                    repo.UnstageAll();
                                }
                                else
                                {
                                    repo.StageAll();
                                }

                                Invalidate();
                            },
                            Children = new NodeList { new Text(isStaged ? "Unstage All" : "Stage All") },
                        },
                    },
                },
            },
        };

        foreach (var change in items)
        {
            var changePath = change.Path;
            var badgeVariant = change.Kind switch
            {
                GitChangeKind.Added or GitChangeKind.Untracked => BadgeVariant.Success,
                GitChangeKind.Deleted or GitChangeKind.Conflicted => BadgeVariant.Danger,
                _ => BadgeVariant.Warning,
            };
            var letter = change.Kind switch
            {
                GitChangeKind.Added => "A",
                GitChangeKind.Untracked => "U",
                GitChangeKind.Deleted => "D",
                GitChangeKind.Renamed => "R",
                GitChangeKind.Conflicted => "!",
                _ => "M",
            };

            section.Children.Add(new Div
            {
                Key = $"{(isStaged ? "s" : "u")}-{changePath}",
                Class = "octopus-row",
                Attributes = { ["data-slot"] = "git-change-row", ["data-path"] = changePath },
                Style = "padding: 3px 6px; justify-content: space-between; gap: 6px;",
                OnClick = _ => OnOpenDiff?.Invoke(repo, change),
                Children =
                {
                    new Span
                    {
                        Style = "font-size: var(--arc-type-xs); flex: 1; min-width: 0;",
                        Children = { new Text(changePath) },
                    },
                    new Div
                    {
                        Style = "display: flex; flex-direction: row; align-items: center; gap: 4px;",
                        Children =
                        {
                            new Badge { Variant = badgeVariant, Children = new NodeList { new Text(letter) } },
                            new ArcButton
                            {
                                Variant = ButtonVariant.Ghost,
                                Size = ControlSize.Small,
                                OnClick = _ =>
                                {
                                    if (isStaged)
                                    {
                                        repo.UnstageChange(changePath);
                                    }
                                    else
                                    {
                                        repo.StageChange(changePath);
                                    }

                                    Invalidate();
                                },
                                Children = new NodeList { new Icon { Document = isStaged ? ArcIcons.Minus : ArcIcons.Plus, Size = "12px" } },
                            },
                        },
                    },
                },
            });
        }

        return section;
    }

    private static Node BuildCommitsSection(AwGitRepositoryGroup repo)
    {
        var list = new Div
        {
            Attributes = { ["data-slot"] = "git-commits-section" },
            Style = "display: flex; flex-direction: column; gap: 3px; padding-top: 4px; "
                + "border-top: 1px solid var(--arc-border-subtle);",
            Children =
            {
                new Span
                {
                    Style = "font-size: var(--arc-type-xs); font-weight: 600; color: var(--arc-text-secondary);",
                    Children = { new Text($"Recent Commits ({repo.RecentCommits.Count})") },
                },
            },
        };

        var limit = Math.Min(repo.RecentCommits.Count, 5);
        for (var i = 0; i < limit; i++)
        {
            var commit = repo.RecentCommits[i];
            list.Children.Add(new Div
            {
                Key = commit.Hash,
                Style = "display: flex; flex-direction: row; align-items: center; gap: 6px; padding: 2px 4px;",
                Children =
                {
                    new Badge { Variant = BadgeVariant.Outline, Children = new NodeList { new Text(commit.ShortHash) } },
                    new Span
                    {
                        Style = "font-size: var(--arc-type-xs); flex: 1; min-width: 0;",
                        Children = { new Text(commit.Subject) },
                    },
                },
            });
        }

        return list;
    }
}
