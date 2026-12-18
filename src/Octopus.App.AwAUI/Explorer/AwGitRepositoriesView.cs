using System.Globalization;
using AwA.Arc;
using AwAUI.UI;
using Octopus.App.AwAUI.Common.Icons;
using Octopus.App.Localization;
using Octopus.Git;
using ArcButton = AwA.Arc.Button;
using Component = AwAUI.UI.Component;

namespace Octopus.App.AwAUI.Explorer;

/// <summary>
/// Multi-Git repository view rendering all discovered repositories simultaneously (#362) as collapsible
/// Arc cards with branch pill + ahead/behind badges, commit box, Staged / Unstaged / Untracked sections
/// with inline stage / unstage / discard / diff actions, and localized labels.
/// </summary>
public sealed class AwGitRepositoriesView : Component
{
    public IReadOnlyList<AwGitRepositoryGroup> Repositories { get; set; } = [];

    public Action<AwGitRepositoryGroup, GitChange>? OnOpenDiff { get; set; }

    public Action<AwGitRepositoryGroup, GitChange>? OnDiscardChange { get; set; }

    public Action<AwGitRepositoryGroup>? OnRefreshRepository { get; set; }

    public Action<AwGitRepositoryGroup, GitCommit>? OnCommitted { get; set; }

    protected override void OnMount()
    {
        AwExplorerStyles.EnsureRegistered();
    }

    protected override Node Build()
    {
        AwExplorerStyles.EnsureRegistered();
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
                        Title = AppLangResources.Get(AppLangResourceKind.ExplorerTabGit),
                        Description = AppLangResources.Get(AppLangResourceKind.ExplorerClean),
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
                ["data-repo-count"] = Repositories.Count.ToString(CultureInfo.InvariantCulture),
            },
            Style = "display: flex; flex: 1; min-height: 0; width: 100%;",
            Children =
            {
                new ScrollArea
                {
                    Orientation = ScrollOrientation.Vertical,
                    ShowFadeMask = false,
                    Class = "flex-1 w-full min-h-0",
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
        OnDiscardChange = o.OnDiscardChange;
        OnRefreshRepository = o.OnRefreshRepository;
        OnCommitted = o.OnCommitted;
    }

    private Node BuildRepositoryGroup(AwGitRepositoryGroup repo)
    {
        var headerLeft = new Div
        {
            Style = "display: flex; flex-direction: row; align-items: center; gap: 6px; min-width: 0; flex: 1; cursor: pointer; overflow: hidden;",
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
                    Style = "font-weight: 600; font-size: var(--arc-type-sm); white-space: nowrap; overflow: hidden; text-overflow: ellipsis;",
                    Children = { new Text(repo.DisplayName) },
                },
                new Badge
                {
                    Variant = BadgeVariant.Accent,
                    Rest = new AttributeDictionary { ["data-slot"] = "git-repo-branch" },
                    Children = new NodeList
                    {
                        new Icon { Document = ArcIcons.GitBranch, Size = "10px" },
                        new Text(" " + repo.Branch),
                    },
                },
            },
        };

        if (repo.Ahead > 0 || repo.Behind > 0)
        {
            headerLeft.Children.Add(new Badge
            {
                Variant = BadgeVariant.Outline,
                Rest = new AttributeDictionary { ["data-slot"] = "git-repo-ahead-behind" },
                Children = new NodeList { new Text(string.Create(CultureInfo.InvariantCulture, $"↑{repo.Ahead} ↓{repo.Behind}")) },
            });
        }

        var refreshTip = AppLangResources.Get(AppLangResourceKind.ExplorerRefresh);
        var header = new Div
        {
            Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between; gap: 6px;",
            Children =
            {
                headerLeft,
                new Div
                {
                    Class = "octopus-explorer-icon-btn",
                    Attributes = { ["title"] = refreshTip, ["aria-label"] = refreshTip },
                    OnClick = _ => OnRefreshRepository?.Invoke(repo),
                    Children = [new Icon { Document = ArcIcons.RefreshCw, Size = "12px" }],
                },
            },
        };

        var body = new Div
        {
            Class = "octopus-git-card",
            Children = { header },
        };

        if (repo.IsExpanded)
        {
            var unstagedTracked = repo.UnstagedChanges.Where(static c => c.Kind != GitChangeKind.Untracked).ToList();
            var untracked = repo.UnstagedChanges.Where(static c => c.Kind == GitChangeKind.Untracked).ToList();

            body.Children.Add(BuildCommitBox(repo));
            body.Children.Add(BuildChangesSection(
                repo,
                repo.StagedChanges,
                AppLangResources.Get(AppLangResourceKind.ExplorerStagedChanges),
                slot: "git-staged-section",
                isStaged: true));
            body.Children.Add(BuildChangesSection(
                repo,
                unstagedTracked,
                AppLangResources.Get(AppLangResourceKind.ExplorerChanges),
                slot: "git-unstaged-section",
                isStaged: false));

            if (untracked.Count > 0)
            {
                body.Children.Add(BuildChangesSection(
                    repo,
                    untracked,
                    AppLangResources.Get(AppLangResourceKind.ExplorerUntracked),
                    slot: "git-untracked-section",
                    isStaged: false));
            }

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
            Children = { body },
        };
    }

    private Node BuildCommitBox(AwGitRepositoryGroup repo)
    {
        var summary = repo.LastStatusMessage
            ?? (repo.TotalChangeCount == 0
                ? AppLangResources.Get(AppLangResourceKind.ExplorerClean)
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"{AppLangResources.Get(AppLangResourceKind.ExplorerStagedChanges)} {repo.StagedChanges.Count} · {AppLangResources.Get(AppLangResourceKind.ExplorerChanges)} {repo.UnstagedChanges.Count}"));

        return new Div
        {
            Style = "display: flex; flex-direction: column; gap: 6px;",
            Children =
            {
                new Textarea
                {
                    Value = repo.CommitMessage,
                    Placeholder = AppLangResources.Get(AppLangResourceKind.ExplorerCommitMessage),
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
                            Style = "font-size: 11px; color: var(--arc-text-muted); white-space: nowrap; overflow: hidden; text-overflow: ellipsis; flex: 1; min-width: 0;",
                            Children = { new Text(summary) },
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
                            Children = new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.ExplorerCommit)) },
                        },
                    },
                },
            },
        };
    }

    private Node BuildChangesSection(
        AwGitRepositoryGroup repo,
        IReadOnlyList<GitChange> items,
        string sectionTitle,
        string slot,
        bool isStaged)
    {
        var bulkActionLabel = AppLangResources.Get(isStaged ? AppLangResourceKind.ExplorerUnstageAll : AppLangResourceKind.ExplorerStageAll);
        var section = new Div
        {
            Attributes = { ["data-slot"] = slot },
            Style = "display: flex; flex-direction: column; gap: 2px;",
            Children =
            {
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between; padding: 2px 2px;",
                    Children =
                    {
                        new Span
                        {
                            Style = "font-size: 11px; font-weight: 600; color: var(--arc-text-secondary);",
                            Children = { new Text(string.Create(CultureInfo.InvariantCulture, $"{sectionTitle} ({items.Count})")) },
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
                                    foreach (var item in items.ToList())
                                    {
                                        repo.StageChange(item.Path);
                                    }
                                }

                                Invalidate();
                            },
                            Children = new NodeList { new Text(bulkActionLabel) },
                        },
                    },
                },
            },
        };

        var diffTip = AppLangResources.Get(AppLangResourceKind.ExplorerShowDiff);
        var discardTip = AppLangResources.Get(AppLangResourceKind.ExplorerDiscard);
        var stageTip = AppLangResources.Get(isStaged ? AppLangResourceKind.ExplorerUnstage : AppLangResourceKind.ExplorerStage);

        foreach (var change in items)
        {
            var changePath = change.Path;
            var captured = change;
            var tone = change.Kind switch
            {
                GitChangeKind.Added or GitChangeKind.Untracked => "add",
                GitChangeKind.Deleted or GitChangeKind.Conflicted => "del",
                _ => "mod",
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

            var rowActions = new NodeList
            {
                new Div
                {
                    Class = "octopus-git-inline-btn",
                    Attributes = { ["data-slot"] = "git-row-diff", ["title"] = diffTip },
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        OnOpenDiff?.Invoke(repo, captured);
                    },
                    Children = [new Icon { Document = ArcIcons.Eye, Size = "11px" }],
                },
            };

            if (!isStaged)
            {
                rowActions.Add(new Div
                {
                    Class = "octopus-git-inline-btn danger",
                    Attributes = { ["data-slot"] = "git-row-discard", ["title"] = discardTip },
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        if (OnDiscardChange is not null)
                        {
                            OnDiscardChange(repo, captured);
                        }
                        else
                        {
                            repo.DiscardChange(changePath);
                        }

                        Invalidate();
                    },
                    Children = [new Icon { Document = ArcIcons.Undo2, Size = "11px" }],
                });
            }

            rowActions.Add(new Div
            {
                Class = "octopus-git-inline-btn",
                Attributes = { ["data-slot"] = isStaged ? "git-row-unstage" : "git-row-stage", ["title"] = stageTip },
                OnClick = e =>
                {
                    e.StopPropagation();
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
                Children = [new Icon { Document = isStaged ? ArcIcons.Minus : ArcIcons.Plus, Size = "11px" }],
            });

            section.Children.Add(new Div
            {
                Key = $"{(isStaged ? "s" : "u")}-{changePath}",
                Class = "octopus-git-change-row",
                Attributes = { ["data-slot"] = "git-change-row", ["data-path"] = changePath },
                OnClick = _ => OnOpenDiff?.Invoke(repo, captured),
                Children =
                {
                    new FileIconView { IconKey = FileIcons.KeyFor(changePath, isDirectory: false), Size = 14 },
                    new Span
                    {
                        Class = "octopus-tree-name",
                        Attributes = { ["title"] = changePath },
                        Children = { new Text(changePath) },
                    },
                    new Div
                    {
                        Class = "octopus-git-row-actions",
                        Children = rowActions,
                    },
                    new Div
                    {
                        Class = $"octopus-git-status-pill {tone}",
                        Children = [new Text(letter)],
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
            Style = "display: flex; flex-direction: column; gap: 3px; padding-top: 6px; "
                + "border-top: 1px solid var(--arc-border-subtle);",
            Children =
            {
                new Span
                {
                    Style = "font-size: 11px; font-weight: 600; color: var(--arc-text-secondary);",
                    Children = { new Text(string.Create(CultureInfo.InvariantCulture, $"{AppLangResources.Get(AppLangResourceKind.ExplorerRecentCommits)} ({repo.RecentCommits.Count})")) },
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
                Style = "display: flex; flex-direction: row; align-items: center; gap: 6px; padding: 2px 4px; min-width: 0;",
                Children =
                {
                    new Badge { Variant = BadgeVariant.Outline, Children = new NodeList { new Text(commit.ShortHash) } },
                    new Span
                    {
                        Class = "octopus-tree-name",
                        Attributes = { ["title"] = commit.Subject },
                        Children = { new Text(commit.Subject) },
                    },
                },
            });
        }

        return list;
    }
}
