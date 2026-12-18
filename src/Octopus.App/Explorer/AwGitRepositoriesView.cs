using System.ComponentModel;
using System.Globalization;
using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Common.Icons;
using Octopus.App.Localization;
using Octopus.Git;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Explorer;

/// <summary>
/// 1:1 Avalonia <c>GitTabView</c> multi-Git repository view rendering all discovered repositories
/// simultaneously (#362) with branch header + Pull/Push/Refresh/More actions, clean dark commit textarea
/// and full-width primary commit button, collapsible Staged / Changes / Untracked sections with hover-reveal
/// stage / unstage / discard / diff actions, and collapsible Recent Commits.
/// </summary>
public sealed class AwGitRepositoriesView : Component
{
    private readonly HashSet<string> _collapsedSections = new(StringComparer.Ordinal);
    private readonly List<AwGitRepositoryGroup> _subscribedRepos = [];

    public IReadOnlyList<AwGitRepositoryGroup> Repositories { get; set; } = [];

    public bool IsLoading { get; set; }

    public Action<AwGitRepositoryGroup, GitChange>? OnOpenDiff { get; set; }

    public Action<AwGitRepositoryGroup, GitChange>? OnStageChange { get; set; }

    public Action<AwGitRepositoryGroup, GitChange>? OnUnstageChange { get; set; }

    public Action<AwGitRepositoryGroup>? OnStageAll { get; set; }

    public Action<AwGitRepositoryGroup>? OnUnstageAll { get; set; }

    public Action<AwGitRepositoryGroup, GitChange>? OnDiscardChange { get; set; }

    public Action<AwGitRepositoryGroup, string>? OnCommitRequested { get; set; }

    public Action<AwGitRepositoryGroup>? OnRefreshRepository { get; set; }

    public Action<AwGitRepositoryGroup>? OnPullRepository { get; set; }

    public Action<AwGitRepositoryGroup>? OnPushRepository { get; set; }

    public Action<AwGitRepositoryGroup>? OnSwitchBranch { get; set; }

    public Action<AwGitRepositoryGroup, GitCommit>? OnCommitted { get; set; }

    protected override void OnMount()
    {
        AwExplorerStyles.EnsureRegistered();
        SyncRepoSubscriptions();
    }

    protected override void OnUnmount()
    {
        UnsubscribeRepos();
    }

    protected override Node Build()
    {
        AwExplorerStyles.EnsureRegistered();
        SyncRepoSubscriptions();
        if (Repositories.Count == 0)
        {
            if (IsLoading)
            {
                return new Div
                {
                    Attributes =
                    {
                        ["data-slot"] = "git-repositories-view",
                        ["data-repo-count"] = "0",
                        ["data-loading"] = "true",
                    },
                    Style = "display: flex; align-items: flex-start; justify-content: center; flex: 1;",
                    Children =
                    {
                        new Div
                        {
                            Class = "octopus-ex-loading-wrap",
                            Attributes = { ["data-slot"] = "explorer-git-loading" },
                            Children =
                            {
                                new ProgressRing { Indeterminate = true, Size = 18f },
                                new Span
                                {
                                    Class = "octopus-explorer-hint",
                                    Children = { new Text(AppLangResources.Get(AppLangResourceKind.ExplorerBusy)) },
                                },
                            },
                        },
                    },
                };
            }

            return new Div
            {
                Attributes = { ["data-slot"] = "git-repositories-view", ["data-repo-count"] = "0" },
                Style = "display: flex; align-items: flex-start; justify-content: center; flex: 1;",
                Children =
                {
                    new Div
                    {
                        Class = "octopus-ex-empty-wrap",
                        Children =
                        {
                            new Div
                            {
                                Class = "octopus-ex-empty-icon",
                                Children = { new Icon { Document = ArcIcons.GitBranch, Size = "18px" } },
                            },
                            new Span
                            {
                                Class = "octopus-ex-empty-title",
                                Children = { new Text(AppLangResources.Get(AppLangResourceKind.ExplorerTabGit)) },
                            },
                            new Span
                            {
                                Class = "octopus-ex-empty-desc",
                                Children = { new Text(AppLangResources.Get(AppLangResourceKind.ExplorerClean)) },
                            },
                        },
                    },
                },
            };
        }

        var isMulti = Repositories.Count > 1;
        var groups = new NodeList();
        foreach (var repo in Repositories)
        {
            groups.Add(BuildRepositoryGroup(repo, isMulti));
        }

        return new Div
        {
            Attributes =
            {
                ["data-slot"] = "git-repositories-view",
                ["data-repo-count"] = Repositories.Count.ToString(CultureInfo.InvariantCulture),
            },
            Style = "display: flex; flex-direction: column; flex: 1; min-height: 0; width: 100%;",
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
                            Style = "display: flex; flex-direction: column; padding-bottom: 10px;",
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
        IsLoading = o.IsLoading;
        OnOpenDiff = o.OnOpenDiff;
        OnStageChange = o.OnStageChange;
        OnUnstageChange = o.OnUnstageChange;
        OnStageAll = o.OnStageAll;
        OnUnstageAll = o.OnUnstageAll;
        OnDiscardChange = o.OnDiscardChange;
        OnCommitRequested = o.OnCommitRequested;
        OnRefreshRepository = o.OnRefreshRepository;
        OnPullRepository = o.OnPullRepository;
        OnPushRepository = o.OnPushRepository;
        OnSwitchBranch = o.OnSwitchBranch;
        OnCommitted = o.OnCommitted;
        SyncRepoSubscriptions();
    }

    private void HandleRepoPropertyChanged(object? sender, PropertyChangedEventArgs e) => Invalidate();

    private void SyncRepoSubscriptions()
    {
        if (_subscribedRepos.Count == Repositories.Count)
        {
            var same = true;
            for (var i = 0; i < Repositories.Count; i++)
            {
                if (!ReferenceEquals(_subscribedRepos[i], Repositories[i]))
                {
                    same = false;
                    break;
                }
            }

            if (same)
            {
                return;
            }
        }

        UnsubscribeRepos();
        foreach (var repo in Repositories)
        {
            repo.PropertyChanged += HandleRepoPropertyChanged;
            _subscribedRepos.Add(repo);
        }
    }

    private void UnsubscribeRepos()
    {
        foreach (var repo in _subscribedRepos)
        {
            repo.PropertyChanged -= HandleRepoPropertyChanged;
        }

        _subscribedRepos.Clear();
    }

    private Node BuildRepositoryGroup(AwGitRepositoryGroup repo, bool isMulti)
    {
        var leftChildren = new NodeList();
        if (isMulti)
        {
            leftChildren.Add(new Div
            {
                Style = "display: inline-flex; flex-direction: row; align-items: center; gap: 4px; cursor: pointer; max-width: 110px; min-width: 0;",
                OnClick = _ =>
                {
                    repo.IsExpanded = !repo.IsExpanded;
                    Invalidate();
                },
                Children =
                {
                    new Div
                    {
                        Class = repo.IsExpanded ? "octopus-disclosure-chevron expanded" : "octopus-disclosure-chevron",
                        Children = { new Icon { Document = ArcIcons.ChevronDown, Size = "12px" } },
                    },
                    new Span
                    {
                        Style = "font-size: 12px; font-weight: 600; color: var(--arc-foreground); white-space: nowrap; overflow: hidden; text-overflow: ellipsis;",
                        Attributes = { ["title"] = repo.RootPath },
                        Children = { new Text(repo.DisplayName) },
                    },
                },
            });
        }

        var branchTip = AppLangResources.Get(AppLangResourceKind.ExplorerSwitchBranch);
        leftChildren.Add(new Div
        {
            Class = "octopus-git-branch-btn",
            Attributes =
            {
                ["data-slot"] = "git-repo-branch",
                ["title"] = branchTip,
            },
            OnClick = _ =>
            {
                if (OnSwitchBranch is not null)
                {
                    OnSwitchBranch(repo);
                }
                else if (isMulti)
                {
                    repo.IsExpanded = !repo.IsExpanded;
                    Invalidate();
                }
            },
            Children =
            {
                new Span { Style = "display: inline-flex; flex-shrink: 0;", Children = { new Icon { Document = ArcIcons.GitBranch, Size = "13px" } } },
                new Span
                {
                    Style = "flex: 1; min-width: 0; white-space: nowrap; overflow: hidden; text-overflow: ellipsis;",
                    Children = { new Text(repo.Branch) },
                },
                new Span { Style = "display: inline-flex; flex-shrink: 0;", Children = { new Icon { Document = ArcIcons.ChevronDown, Size = "11px" } } },
            },
        });

        var rightChildren = new NodeList();
        if (repo.Ahead > 0 || repo.Behind > 0)
        {
            rightChildren.Add(new Span
            {
                Class = "octopus-explorer-hint",
                Style = "margin: 0 3px; font-family: var(--arc-font-mono); font-size: 10.5px;",
                Attributes = { ["data-slot"] = "git-repo-ahead-behind" },
                Children = { new Text(string.Create(CultureInfo.InvariantCulture, $"↑{repo.Ahead} ↓{repo.Behind}")) },
            });
        }

        var pullTip = AppLangResources.Get(AppLangResourceKind.ExplorerPull);
        var pushTip = AppLangResources.Get(AppLangResourceKind.ExplorerPush);
        var refreshTip = AppLangResources.Get(AppLangResourceKind.ExplorerRefresh);
        var moreTip = AppLangResources.Get(AppLangResourceKind.ExplorerMoreGit);

        var isBusy = repo.IsBusy;
        var isPulling = isBusy && string.Equals(repo.BusyAction, "pull", StringComparison.Ordinal);
        var isPushing = isBusy && string.Equals(repo.BusyAction, "push", StringComparison.Ordinal);
        var isRefreshing = isBusy && string.Equals(repo.BusyAction, "refresh", StringComparison.Ordinal);

        var pullDiv = new Div
        {
            Class = isPulling
                ? "octopus-explorer-icon-btn busy"
                : isBusy ? "octopus-explorer-icon-btn disabled" : "octopus-explorer-icon-btn",
            Attributes =
            {
                ["data-slot"] = "git-pull-btn",
                ["title"] = isPulling ? AppLangResources.Get(AppLangResourceKind.ExplorerBusyPull) : pullTip,
                ["aria-label"] = isPulling ? AppLangResources.Get(AppLangResourceKind.ExplorerBusyPull) : pullTip,
            },
            OnClick = _ =>
            {
                if (!repo.IsBusy)
                {
                    OnPullRepository?.Invoke(repo);
                }
            },
            Children = isPulling
                ? [new ProgressRing { Indeterminate = true, Size = 12f }]
                : [new Icon { Document = AwExplorerIcons.ArrowDownToLine, Size = "13px" }],
        };
        if (isPulling)
        {
            pullDiv.Attributes["data-busy-action"] = "pull";
        }

        rightChildren.Add(pullDiv);

        var pushDiv = new Div
        {
            Class = isPushing
                ? "octopus-explorer-icon-btn busy"
                : isBusy ? "octopus-explorer-icon-btn disabled" : "octopus-explorer-icon-btn",
            Attributes =
            {
                ["data-slot"] = "git-push-btn",
                ["title"] = isPushing ? AppLangResources.Get(AppLangResourceKind.ExplorerBusyPush) : pushTip,
                ["aria-label"] = isPushing ? AppLangResources.Get(AppLangResourceKind.ExplorerBusyPush) : pushTip,
            },
            OnClick = _ =>
            {
                if (!repo.IsBusy)
                {
                    OnPushRepository?.Invoke(repo);
                }
            },
            Children = isPushing
                ? [new ProgressRing { Indeterminate = true, Size = 12f }]
                : [new Icon { Document = ArcIcons.ArrowUpFromLine, Size = "13px" }],
        };
        if (isPushing)
        {
            pushDiv.Attributes["data-busy-action"] = "push";
        }

        rightChildren.Add(pushDiv);

        var refreshDiv = new Div
        {
            Class = isRefreshing
                ? "octopus-explorer-icon-btn busy"
                : isBusy ? "octopus-explorer-icon-btn disabled" : "octopus-explorer-icon-btn",
            Attributes =
            {
                ["data-slot"] = "git-refresh-btn",
                ["title"] = refreshTip,
                ["aria-label"] = refreshTip,
            },
            OnClick = _ =>
            {
                if (!repo.IsBusy)
                {
                    OnRefreshRepository?.Invoke(repo);
                }
            },
            Children = isRefreshing
                ? [new ProgressRing { Indeterminate = true, Size = 12f }]
                : [new Icon { Document = ArcIcons.RefreshCw, Size = "13px" }],
        };
        if (isRefreshing)
        {
            refreshDiv.Attributes["data-busy-action"] = "refresh";
        }

        rightChildren.Add(refreshDiv);

        var moreItems = new List<ArcMenuItem>
        {
            new(
                Id: "stage-all",
                Label: AppLangResources.Get(AppLangResourceKind.ExplorerStageAll),
                Icon: ArcIcons.Plus,
                OnClick: () =>
                {
                    if (repo.IsBusy)
                    {
                        return;
                    }

                    if (OnStageAll is not null)
                    {
                        OnStageAll(repo);
                    }
                    else
                    {
                        repo.StageAll();
                    }

                    Invalidate();
                }),
            new(
                Id: "unstage-all",
                Label: AppLangResources.Get(AppLangResourceKind.ExplorerUnstageAll),
                Icon: ArcIcons.Minus,
                OnClick: () =>
                {
                    if (repo.IsBusy)
                    {
                        return;
                    }

                    if (OnUnstageAll is not null)
                    {
                        OnUnstageAll(repo);
                    }
                    else
                    {
                        repo.UnstageAll();
                    }

                    Invalidate();
                }),
            new(
                Id: "refresh",
                Label: refreshTip,
                Icon: ArcIcons.RefreshCw,
                OnClick: () =>
                {
                    if (!repo.IsBusy)
                    {
                        OnRefreshRepository?.Invoke(repo);
                    }
                }),
        };

        rightChildren.Add(new DropdownMenu
        {
            Trigger = new Div
            {
                Class = "octopus-explorer-icon-btn",
                Attributes = { ["title"] = moreTip, ["aria-label"] = moreTip },
                Children = [new Icon { Document = ArcIcons.Ellipsis, Size = "13px" }],
            },
            Items = moreItems,
        });

        var header = new Div
        {
            Class = "octopus-explorer-header",
            Children =
            {
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 4px; flex: 1; min-width: 0; overflow: hidden;",
                    Children = leftChildren,
                },
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 0; flex-shrink: 0;",
                    Children = rightChildren,
                },
            },
        };

        var body = new Div
        {
            Class = isMulti ? "octopus-git-repo-block multi" : "octopus-git-repo-block",
            Children = { header },
        };

        if (repo.IsExpanded)
        {
            var unstagedTracked = repo.UnstagedChanges.Where(static c => c.Kind != GitChangeKind.Untracked).ToList();
            var untracked = repo.UnstagedChanges.Where(static c => c.Kind == GitChangeKind.Untracked).ToList();

            body.Children.Add(BuildCommitBox(repo));

            var sectionsWrap = new Div
            {
                Style = "display: flex; flex-direction: column; padding: 0 4px; gap: 2px;",
                Children =
                {
                    BuildChangesSection(
                        repo,
                        repo.StagedChanges,
                        AppLangResources.Get(AppLangResourceKind.ExplorerStagedChanges),
                        slot: "git-staged-section",
                        sectionKey: $"{repo.RepoId}:staged",
                        isStaged: true),
                    BuildChangesSection(
                        repo,
                        unstagedTracked,
                        AppLangResources.Get(AppLangResourceKind.ExplorerChanges),
                        slot: "git-unstaged-section",
                        sectionKey: $"{repo.RepoId}:unstaged",
                        isStaged: false),
                },
            };

            if (untracked.Count > 0)
            {
                sectionsWrap.Children.Add(BuildChangesSection(
                    repo,
                    untracked,
                    AppLangResources.Get(AppLangResourceKind.ExplorerUntracked),
                    slot: "git-untracked-section",
                    sectionKey: $"{repo.RepoId}:untracked",
                    isStaged: false));
            }

            if (repo.TotalChangeCount == 0)
            {
                sectionsWrap.Children.Add(new Span
                {
                    Class = "octopus-explorer-hint",
                    Style = "padding: 4px 8px;",
                    Children = { new Text(AppLangResources.Get(AppLangResourceKind.ExplorerClean)) },
                });
            }

            if (repo.RecentCommits.Count > 0)
            {
                sectionsWrap.Children.Add(BuildCommitsSection(repo));
            }

            body.Children.Add(sectionsWrap);
        }

        return new Div
        {
            Key = repo.RepoId,
            Attributes =
            {
                ["data-slot"] = "git-repo-group",
                ["data-repo-id"] = repo.RepoId,
                ["data-busy"] = repo.IsBusy ? "true" : "false",
            },
            Children = { body },
        };
    }

    private Node BuildCommitBox(AwGitRepositoryGroup repo)
    {
        var isCommitting = repo.IsBusy && string.Equals(repo.BusyAction, "commit", StringComparison.Ordinal);
        var canCommit = !repo.IsBusy && repo.StagedChanges.Count > 0 && !string.IsNullOrWhiteSpace(repo.CommitMessage);

        var commitBtnChildren = isCommitting
            ? new NodeList
            {
                new Div
                {
                    Style = "display: inline-flex; flex-direction: row; align-items: center; justify-content: center; gap: 6px;",
                    Children =
                    {
                        new ProgressRing { Indeterminate = true, Size = 12f },
                        new Text(AppLangResources.Get(AppLangResourceKind.ExplorerBusyCommit)),
                    },
                },
            }
            : new NodeList { new Text(AppLangResources.Get(AppLangResourceKind.ExplorerCommit)) };

        var commitBtn = new Div
        {
            Style = "display: flex; flex-direction: row; align-items: center; justify-content: center; width: 100%; box-sizing: border-box; cursor: pointer; user-select: none;",
            Attributes =
            {
                ["role"] = "button",
                ["data-slot"] = "git-commit-btn",
                ["data-repo-id"] = repo.RepoId,
                ["data-disabled"] = !canCommit ? "true" : "false",
            },
            OnClick = _ =>
            {
                if (!canCommit)
                {
                    return;
                }

                var message = repo.CommitMessage.Trim();
                if (message.Length == 0 || repo.StagedChanges.Count == 0)
                {
                    return;
                }

                if (OnCommitRequested is not null)
                {
                    repo.CommitMessage = string.Empty;
                    OnCommitRequested(repo, message);
                    Invalidate();
                }
                else if (repo.CommitStaged() is { } commit)
                {
                    OnCommitted?.Invoke(repo, commit);
                    Invalidate();
                }
            },
            Children = commitBtnChildren,
        };
        if (isCommitting)
        {
            commitBtn.Attributes["data-busy-action"] = "commit";
        }

        var commitChildren = new NodeList
        {
            new Textarea
            {
                Value = repo.CommitMessage,
                Placeholder = AppLangResources.Get(AppLangResourceKind.ExplorerCommitMessage),
                Rows = 2,
                ValueChanged = v =>
                {
                    repo.CommitMessage = v;
                    Invalidate();
                },
                Rest = new AttributeDictionary { ["data-slot"] = "git-commit-input" },
            },
            commitBtn,
        };

        if (!string.IsNullOrWhiteSpace(repo.StatusMessage))
        {
            var closeLabel = AppLangResources.Get(AppLangResourceKind.CloseItem);
            commitChildren.Add(new Div
            {
                Class = repo.StatusIsError ? "octopus-git-status-strip error" : "octopus-git-status-strip success",
                Attributes =
                {
                    ["data-slot"] = "git-repo-status",
                    ["data-status-tone"] = repo.StatusIsError ? "error" : "success",
                    ["data-repo-id"] = repo.RepoId,
                },
                Children =
                {
                    new Span
                    {
                        Class = "octopus-git-status-icon",
                        Children =
                        {
                            new Icon
                            {
                                Document = repo.StatusIsError ? ArcIcons.CircleAlert : ArcIcons.Check,
                                Size = "12px",
                            },
                        },
                    },
                    new Span
                    {
                        Class = "octopus-git-status-text",
                        Children = { new Text(repo.StatusMessage!) },
                    },
                    new Div
                    {
                        Class = "octopus-git-status-dismiss",
                        Attributes =
                        {
                            ["data-slot"] = "git-repo-status-dismiss",
                            ["title"] = closeLabel,
                            ["aria-label"] = closeLabel,
                        },
                        OnClick = e =>
                        {
                            e.StopPropagation();
                            repo.StatusMessage = null;
                            repo.StatusIsError = false;
                            Invalidate();
                        },
                        Children = [new Icon { Document = ArcIcons.X, Size = "11px" }],
                    },
                },
            });
        }

        return new Div
        {
            Style = "display: flex; flex-direction: column; gap: var(--octopus-git-commit-spacing, 4px); margin: 2px 8px 4px 8px;",
            Children = commitChildren,
        };
    }

    private Node BuildChangesSection(
        AwGitRepositoryGroup repo,
        IReadOnlyList<GitChange> items,
        string sectionTitle,
        string slot,
        string sectionKey,
        bool isStaged)
    {
        var isExpanded = !_collapsedSections.Contains(sectionKey);
        var bulkActionLabel = AppLangResources.Get(isStaged ? AppLangResourceKind.ExplorerUnstageAll : AppLangResourceKind.ExplorerStageAll);

        var headerActions = new NodeList();
        if (items.Count > 0)
        {
            headerActions.Add(new Div
            {
                Class = "octopus-git-inline-btn",
                Attributes = { ["title"] = bulkActionLabel, ["aria-label"] = bulkActionLabel },
                OnClick = e =>
                {
                    e.StopPropagation();
                    if (repo.IsBusy)
                    {
                        return;
                    }

                    if (isStaged)
                    {
                        if (OnUnstageAll is not null)
                        {
                            OnUnstageAll(repo);
                        }
                        else
                        {
                            repo.UnstageAll();
                        }
                    }
                    else if (OnStageAll is not null)
                    {
                        OnStageAll(repo);
                    }
                    else if (OnStageChange is not null)
                    {
                        foreach (var item in items.ToList())
                        {
                            OnStageChange(repo, item);
                        }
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
                Children = [new Icon { Document = isStaged ? ArcIcons.Minus : ArcIcons.Plus, Size = "12px" }],
            });
        }

        var section = new Div
        {
            Attributes = { ["data-slot"] = slot },
            Class = "octopus-git-section-divider",
            Style = "display: flex; flex-direction: column; gap: 1px;",
            Children =
            {
                new Div
                {
                    Class = "octopus-git-section-header",
                    OnClick = _ =>
                    {
                        if (!_collapsedSections.Remove(sectionKey))
                        {
                            _collapsedSections.Add(sectionKey);
                        }

                        Invalidate();
                    },
                    Children =
                    {
                        new Span
                        {
                            Class = "octopus-explorer-caption",
                            Style = "flex: 1;",
                            Children = { new Text(sectionTitle) },
                        },
                        new Div
                        {
                            Class = "octopus-git-row-actions",
                            Children = headerActions,
                        },
                        new Span
                        {
                            Class = "octopus-git-count-pill",
                            Children = { new Text(items.Count.ToString(CultureInfo.InvariantCulture)) },
                        },
                        new Div
                        {
                            Class = isExpanded ? "octopus-disclosure-chevron expanded" : "octopus-disclosure-chevron",
                            Children = { new Icon { Document = ArcIcons.ChevronDown, Size = "12px" } },
                        },
                    },
                },
            },
        };

        if (!isExpanded)
        {
            return section;
        }

        var diffTip = AppLangResources.Get(AppLangResourceKind.ExplorerShowDiff);
        var discardTip = AppLangResources.Get(AppLangResourceKind.ExplorerDiscard);
        var stageTip = AppLangResources.Get(isStaged ? AppLangResourceKind.ExplorerUnstage : AppLangResourceKind.ExplorerStage);

        foreach (var change in items)
        {
            var changePath = change.Path;
            var captured = change;
            var (fileName, dirPath) = SplitPath(changePath);
            var tone = change.Kind switch
            {
                GitChangeKind.Added or GitChangeKind.Untracked => "add",
                GitChangeKind.Deleted or GitChangeKind.Conflicted => "del",
                GitChangeKind.Renamed => "ren",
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
                    Children = [new Icon { Document = ArcIcons.Eye, Size = "12px" }],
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
                        if (repo.IsBusy)
                        {
                            return;
                        }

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
                    Children = [new Icon { Document = ArcIcons.Undo2, Size = "12px" }],
                });
            }

            rowActions.Add(new Div
            {
                Class = "octopus-git-inline-btn",
                Attributes = { ["data-slot"] = isStaged ? "git-row-unstage" : "git-row-stage", ["title"] = stageTip },
                OnClick = e =>
                {
                    e.StopPropagation();
                    if (repo.IsBusy)
                    {
                        return;
                    }

                    if (isStaged)
                    {
                        if (OnUnstageChange is not null)
                        {
                            OnUnstageChange(repo, captured);
                        }
                        else
                        {
                            repo.UnstageChange(changePath);
                        }
                    }
                    else if (OnStageChange is not null)
                    {
                        OnStageChange(repo, captured);
                    }
                    else
                    {
                        repo.StageChange(changePath);
                    }

                    Invalidate();
                },
                Children = [new Icon { Document = isStaged ? ArcIcons.Minus : ArcIcons.Plus, Size = "12px" }],
            });

            var rowChildren = new NodeList
            {
                new FileIconView { IconKey = FileIcons.KeyFor(fileName, isDirectory: false), Size = 14 },
                new Span
                {
                    Class = "octopus-tree-name",
                    Attributes = { ["title"] = changePath },
                    Children = { new Text(fileName) },
                },
            };

            if (!string.IsNullOrWhiteSpace(dirPath))
            {
                rowChildren.Add(new Span
                {
                    Class = "octopus-tree-subpath",
                    Style = "max-width: 96px;",
                    Attributes = { ["title"] = dirPath },
                    Children = { new Text(dirPath) },
                });
            }

            rowChildren.Add(new Div
            {
                Class = "octopus-git-row-actions",
                Children = rowActions,
            });

            rowChildren.Add(new Div
            {
                Class = $"octopus-git-status-pill {tone}",
                Children = [new Text(letter)],
            });

            section.Children.Add(new Div
            {
                Key = $"{(isStaged ? "s" : "u")}-{changePath}",
                Class = "octopus-git-change-row",
                Attributes = { ["data-slot"] = "git-change-row", ["data-path"] = changePath },
                OnClick = _ => OnOpenDiff?.Invoke(repo, captured),
                Children = rowChildren,
            });
        }

        return section;
    }

    private Node BuildCommitsSection(AwGitRepositoryGroup repo)
    {
        var sectionKey = $"{repo.RepoId}:commits";
        var isExpanded = !_collapsedSections.Contains(sectionKey);

        var list = new Div
        {
            Attributes = { ["data-slot"] = "git-commits-section" },
            Class = "octopus-git-section-divider",
            Style = "display: flex; flex-direction: column; gap: 2px;",
            Children =
            {
                new Div
                {
                    Class = "octopus-git-section-header",
                    OnClick = _ =>
                    {
                        if (!_collapsedSections.Remove(sectionKey))
                        {
                            _collapsedSections.Add(sectionKey);
                        }

                        Invalidate();
                    },
                    Children =
                    {
                        new Span
                        {
                            Class = "octopus-explorer-caption",
                            Style = "flex: 1;",
                            Children = { new Text(AppLangResources.Get(AppLangResourceKind.ExplorerRecentCommits)) },
                        },
                        new Span
                        {
                            Class = "octopus-git-count-pill",
                            Children = { new Text(repo.RecentCommits.Count.ToString(CultureInfo.InvariantCulture)) },
                        },
                        new Div
                        {
                            Class = isExpanded ? "octopus-disclosure-chevron expanded" : "octopus-disclosure-chevron",
                            Children = { new Icon { Document = ArcIcons.ChevronDown, Size = "12px" } },
                        },
                    },
                },
            },
        };

        if (isExpanded)
        {
            var limit = Math.Min(repo.RecentCommits.Count, 8);
            for (var i = 0; i < limit; i++)
            {
                var commit = repo.RecentCommits[i];
                list.Children.Add(new Div
                {
                    Key = commit.Hash,
                    Class = "octopus-git-change-row",
                    Style = "height: auto; min-height: 24px; padding: 3px 6px; gap: 6px; align-items: flex-start;",
                    Children =
                    {
                        new Span
                        {
                            Class = "octopus-explorer-hint",
                            Style = "font-family: var(--arc-font-mono); font-size: 10.5px; margin-top: 1px; flex-shrink: 0;",
                            Children = { new Text(commit.ShortHash) },
                        },
                        new Span
                        {
                            Class = "octopus-tree-name",
                            Style = "flex: 1; min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap;",
                            Attributes = { ["title"] = commit.Subject },
                            Children = { new Text(commit.Subject) },
                        },
                    },
                });
            }
        }

        return list;
    }

    private static (string Name, string Directory) SplitPath(string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/');
        var slash = normalized.LastIndexOf('/');
        if (slash < 0)
        {
            return (normalized, string.Empty);
        }

        return (normalized[(slash + 1)..], normalized[..slash]);
    }
}
