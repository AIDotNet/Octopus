using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.Git;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Explorer;

/// <summary>
/// The commits of all local branches with the lines that connect them. The subject gets the width of the panel; hash, author,
/// message and files are one click away in a card below the commit. Pointing at a commit brings out its branch line.
/// </summary>
public sealed class AwGitBranchGraphView : Component
{
    private const int MaxFiles = 60;
    private const int MaxBodyLength = 1200;
    private const int MaxRefs = 3;

    private readonly AwGitGraphHighlight _highlight = new();
    private GitGraphLayout _layout = GitGraphLayout.Empty;
    private IReadOnlyList<GitGraphCommit>? _layoutCommits;
    private string? _layoutHead;
    private AwGitCommitEntry? _selected;

    public IReadOnlyList<GitGraphCommit> Commits { get; set; } = [];

    /// <summary>Full hash of the checked-out commit, if known.</summary>
    public string? HeadHash { get; set; }

    public string? CurrentBranch { get; set; }

    public bool IsLoading { get; set; }

    public bool CanLoadMore { get; set; }

    public Action? OnLoadMore { get; set; }

    /// <summary>Asks for the changed files of a commit, to be put into <see cref="AwGitCommitEntry.ChangedFiles"/>.</summary>
    public Action<AwGitCommitEntry>? OnLoadFiles { get; set; }

    public Action<AwGitCommitEntry, AwGitChangeEntry>? OnOpenFile { get; set; }

    public Action<AwGitCommitEntry, AwGitChangeEntry>? OnRevealFile { get; set; }

    protected override bool PropsEqual(Component other) =>
        other is AwGitBranchGraphView o
        && ReferenceEquals(Commits, o.Commits)
        && string.Equals(HeadHash, o.HeadHash, StringComparison.Ordinal)
        && string.Equals(CurrentBranch, o.CurrentBranch, StringComparison.Ordinal)
        && IsLoading == o.IsLoading
        && CanLoadMore == o.CanLoadMore;

    protected override void AdoptProps(Component other)
    {
        var o = (AwGitBranchGraphView)other;
        Commits = o.Commits;
        HeadHash = o.HeadHash;
        CurrentBranch = o.CurrentBranch;
        IsLoading = o.IsLoading;
        CanLoadMore = o.CanLoadMore;
        OnLoadMore = o.OnLoadMore;
        OnLoadFiles = o.OnLoadFiles;
        OnOpenFile = o.OnOpenFile;
        OnRevealFile = o.OnRevealFile;
    }

    protected override void OnUnmount() => Watch(null);

    protected override Node Build()
    {
        var children = new NodeList();
        if (Commits.Count == 0)
        {
            children.Add(new Span
            {
                Class = "octopus-explorer-hint",
                Style = "padding: 4px 8px;",
                Children =
                {
                    new Text(AppLangResources.Get(IsLoading
                        ? AppLangResourceKind.ExplorerLoadingBranchGraph
                        : AppLangResourceKind.ExplorerNoCommits)),
                },
            });
        }
        else
        {
            var layout = ResolveLayout();
            var isDark = ArcThemeManager.Current.Appearance == ArcAppearance.Dark;
            var now = DateTimeOffset.UtcNow;
            foreach (var row in layout.Rows)
            {
                children.Add(BuildRow(row, layout.LaneCount, isDark, now));
                if (string.Equals(_selected?.Hash, row.Commit.Hash, StringComparison.Ordinal))
                {
                    children.Add(BuildDetail(row, layout.LaneCount, _selected!));
                }
            }

            if (layout.Rows[^1].Below.Count > 0)
            {
                children.Add(BuildEnd(layout));
            }
        }

        return new Div
        {
            Class = "octopus-git-graph",
            Attributes = { ["data-slot"] = "git-branch-graph-body" },
            OnPointerLeave = _ => _highlight.Set(null),
            Children = children,
        };
    }

    private GitGraphLayout ResolveLayout()
    {
        var head = HeadHash;
        if (head is null || !Commits.Any(c => string.Equals(c.Hash, head, StringComparison.Ordinal)))
        {
            head = Commits.FirstOrDefault(c => CurrentBranch is not null && c.Branches.Contains(CurrentBranch, StringComparer.Ordinal))?.Hash;
        }

        if (!ReferenceEquals(_layoutCommits, Commits) || !string.Equals(_layoutHead, head, StringComparison.Ordinal))
        {
            _layoutCommits = Commits;
            _layoutHead = head;
            _layout = GitGraphLayout.Build(Commits, head);
        }

        return _layout;
    }

    private Node BuildRow(GitGraphRow row, int laneCount, bool isDark, DateTimeOffset now)
    {
        var commit = row.Commit;
        var isSelected = string.Equals(_selected?.Hash, commit.Hash, StringComparison.Ordinal);
        var refs = BuildRefs(row, isDark);
        var time = AwRelativeTime.Format(commit.Date, now);
        var main = new Div
        {
            Class = "octopus-git-graph-main",
            Children =
            {
                new Div
                {
                    Class = "octopus-git-graph-line",
                    Children =
                    {
                        new Span
                        {
                            Class = "octopus-git-graph-subject",
                            Attributes = { ["title"] = $"{commit.Subject}\n{commit.ShortHash} · {commit.Author} · {time}" },
                            Children = { new Text(commit.Subject) },
                        },
                        new Span { Class = "octopus-git-graph-time", Children = { new Text(time) } },
                    },
                },
            },
        };
        if (refs is not null)
        {
            main.Children.Add(refs);
        }

        return new Div
        {
            Key = commit.Hash,
            Class = "octopus-git-graph-row"
                + (row.IsMerge ? " merge" : string.Empty)
                + (row.IsHead ? " head" : string.Empty)
                + (isSelected ? " selected" : string.Empty),
            Attributes =
            {
                ["data-slot"] = "git-graph-row",
                ["data-hash"] = commit.Hash,
                ["data-lane"] = row.Lane.ToString(CultureInfo.InvariantCulture),
                ["data-expanded"] = isSelected ? "true" : "false",
            },
            OnPointerEnter = _ => _highlight.Set(laneCount > 1 ? row.Line : null),
            OnClick = _ => Select(isSelected ? null : commit),
            Children =
            {
                new AwGitGraphGutter { Row = row, Highlight = _highlight, LaneCount = laneCount, HasRefLine = refs is not null },
                main,
            },
        };
    }

    /// <summary>Branch names and the tag on a line of their own, so they never take the subject's place.</summary>
    private Div? BuildRefs(GitGraphRow row, bool isDark)
    {
        var names = row.Commit.Branches
            .Where(static b => !string.IsNullOrWhiteSpace(b))
            .OrderByDescending(IsCurrent)
            .Select(b => (Name: b, IsTag: false))
            .ToList();
        if (!string.IsNullOrWhiteSpace(row.Commit.Tag))
        {
            names.Add((row.Commit.Tag, true));
        }

        if (names.Count == 0)
        {
            return null;
        }

        var color = AwGitGraphGutter.LineColor(row.Color, isDark).ToString();
        var refs = new Div { Class = "octopus-git-graph-refs" };
        foreach (var (name, isTag) in names.Take(MaxRefs))
        {
            refs.Children.Add(new Div
            {
                Class = !isTag && IsCurrent(name) ? "octopus-git-graph-ref current" : "octopus-git-graph-ref",
                Style = !isTag && IsCurrent(name) ? $"border-color: {color};" : string.Empty,
                Attributes = { ["data-slot"] = isTag ? "git-graph-tag" : "git-graph-branch", ["title"] = name },
                Children =
                {
                    isTag
                        ? new Icon { Document = AwExplorerIcons.Tag, Size = "9px" }
                        : new Div { Class = "octopus-git-graph-ref-dot", Style = $"background-color: {color};" },
                    new Span { Class = "octopus-git-graph-ref-name", Children = { new Text(name) } },
                },
            });
        }

        if (names.Count > MaxRefs)
        {
            refs.Children.Add(new Div
            {
                Class = "octopus-git-graph-ref more",
                Attributes = { ["title"] = string.Join('\n', names.Skip(MaxRefs).Select(static n => n.Name)) },
                Children = { new Text(string.Create(CultureInfo.InvariantCulture, $"+{names.Count - MaxRefs}")) },
            });
        }

        return refs;

        bool IsCurrent(string branch) => row.IsHead && string.Equals(branch, CurrentBranch, StringComparison.Ordinal);
    }

    private Node BuildDetail(GitGraphRow row, int laneCount, AwGitCommitEntry entry)
    {
        var commit = row.Commit;
        var detail = new Div
        {
            Class = "octopus-git-graph-detail",
            Attributes = { ["data-slot"] = "git-graph-detail" },
            Children =
            {
                new Div { Class = "octopus-git-graph-detail-title", Children = { new Text(commit.Subject) } },
            },
        };

        if (!string.IsNullOrWhiteSpace(commit.Body))
        {
            var body = commit.Body.Length > MaxBodyLength ? string.Concat(commit.Body.AsSpan(0, MaxBodyLength), "…") : commit.Body;
            detail.Children.Add(new Div { Class = "octopus-git-graph-detail-body", Children = { new Text(body) } });
        }

        detail.Children.Add(new Div
        {
            Class = "octopus-git-graph-detail-meta",
            Children =
            {
                new Text(commit.Author),
                new Text(commit.Date.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)),
            },
        });

        var facts = new Div
        {
            Class = "octopus-git-graph-detail-meta",
            Children =
            {
                new Span { Class = "octopus-git-graph-hash", Children = { new Text(commit.ShortHash) } },
                new CopyButton
                {
                    Text = commit.Hash,
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    Class = "octopus-git-graph-copy",
                    Rest = new AttributeDictionary
                    {
                        ["title"] = AppLangResources.Get(AppLangResourceKind.ExplorerCopyCommitHash),
                        ["aria-label"] = AppLangResources.Get(AppLangResourceKind.ExplorerCopyCommitHash),
                    },
                },
            },
        };
        if (commit.Files is { } files)
        {
            facts.Children.Add(new Span { Class = "octopus-git-graph-added", Children = { new Text(Signed('+', commit.Additions)) } });
            facts.Children.Add(new Span { Class = "octopus-git-graph-removed", Children = { new Text(Signed('−', commit.Deletions)) } });
            facts.Children.Add(new Text(AppLangResources.Format(AppLangResourceKind.ExplorerCommitFiles, files)));
        }
        else if (!entry.IsLoadingFiles && entry.ChangedFiles.Count > 0)
        {
            facts.Children.Add(new Text(AppLangResources.Format(AppLangResourceKind.ExplorerCommitFiles, entry.ChangedFiles.Count)));
        }

        detail.Children.Add(facts);
        if (commit.ParentHashes.Count > 0)
        {
            detail.Children.Add(BuildParents(commit));
        }

        detail.Children.Add(BuildFiles(entry));
        return new Div
        {
            Key = commit.Hash + ":detail",
            Class = "octopus-git-graph-detail-row",
            Children =
            {
                new AwGitGraphGutter { Row = row, Highlight = _highlight, LaneCount = laneCount, PassThrough = true },
                detail,
            },
        };
    }

    private Div BuildParents(GitGraphCommit commit)
    {
        var parents = new Div
        {
            Class = "octopus-git-graph-detail-meta",
            Children = { new Text(AppLangResources.Get(AppLangResourceKind.ExplorerCommitParents)) },
        };
        foreach (var hash in commit.ParentHashes)
        {
            var parent = Commits.FirstOrDefault(c => string.Equals(c.Hash, hash, StringComparison.Ordinal));
            var chip = new Span
            {
                Class = parent is null ? "octopus-git-graph-hash" : "octopus-git-graph-hash link",
                Children = { new Text(parent?.ShortHash ?? hash[..Math.Min(8, hash.Length)]) },
            };
            if (parent is not null)
            {
                chip.Attributes["data-slot"] = "git-graph-parent";
                chip.Attributes["title"] = parent.Subject;
                chip.OnClick = _ => Select(parent);
            }

            parents.Children.Add(chip);
        }

        return parents;
    }

    private Node BuildFiles(AwGitCommitEntry entry)
    {
        if (entry.IsLoadingFiles)
        {
            return new ProgressRing { Indeterminate = true, Size = 12f };
        }

        if (entry.ChangedFiles.Count == 0)
        {
            return new Span
            {
                Class = "octopus-explorer-hint",
                Children = { new Text(AppLangResources.Get(AppLangResourceKind.ExplorerNoChangedFiles)) },
            };
        }

        var list = new Div { Class = "octopus-git-graph-files" };
        foreach (var file in entry.ChangedFiles.Take(MaxFiles))
        {
            var capturedFile = file;
            Action? reveal = OnRevealFile is not null && !string.IsNullOrWhiteSpace(capturedFile.FullPath)
                ? () => OnRevealFile?.Invoke(entry, capturedFile)
                : null;
            list.Children.Add(AwGitRepositoriesView.BuildCommitFileRow(
                entry.Hash,
                capturedFile,
                () => OnOpenFile?.Invoke(entry, capturedFile),
                reveal));
        }

        if (entry.ChangedFiles.Count > MaxFiles)
        {
            list.Children.Add(new Span
            {
                Class = "octopus-explorer-hint",
                Style = "padding: 3px 4px;",
                Children = { new Text(AppLangResources.Format(AppLangResourceKind.ExplorerMoreCommitFiles, entry.ChangedFiles.Count - MaxFiles)) },
            });
        }

        return list;
    }

    private Node BuildEnd(GitGraphLayout layout)
    {
        var end = new Div
        {
            Key = "end",
            Class = "octopus-git-graph-detail-row",
            Style = "min-height: 26px;",
            Children =
            {
                new AwGitGraphGutter { Row = layout.Rows[^1], Highlight = _highlight, LaneCount = layout.LaneCount, FadeOut = true },
            },
        };
        if (CanLoadMore)
        {
            end.Children.Add(new Div
            {
                Class = "octopus-git-load-more-btn",
                Attributes = { ["data-slot"] = "git-graph-load-more" },
                OnClick = _ => OnLoadMore?.Invoke(),
                Children =
                {
                    new Text(AppLangResources.Get(IsLoading
                        ? AppLangResourceKind.ExplorerLoadingMoreCommits
                        : AppLangResourceKind.ExplorerLoadMoreCommits)),
                },
            });
        }

        return end;
    }

    private void Select(GitGraphCommit? commit)
    {
        if (commit is null)
        {
            Watch(null);
        }
        else
        {
            var entry = new AwGitCommitEntry(new GitCommit(commit.Hash, commit.ShortHash, commit.Subject, commit.Author, commit.Date));
            Watch(entry);
            OnLoadFiles?.Invoke(entry);
        }

        Invalidate();
    }

    private void Watch(AwGitCommitEntry? entry)
    {
        if (_selected is { } old)
        {
            old.PropertyChanged -= HandleSelectedChanged;
            old.ChangedFiles.CollectionChanged -= HandleSelectedFilesChanged;
        }

        _selected = entry;
        if (entry is not null)
        {
            entry.PropertyChanged += HandleSelectedChanged;
            entry.ChangedFiles.CollectionChanged += HandleSelectedFilesChanged;
        }
    }

    private void HandleSelectedChanged(object? sender, PropertyChangedEventArgs e) => Invalidate();

    private void HandleSelectedFilesChanged(object? sender, NotifyCollectionChangedEventArgs e) => Invalidate();

    private static string Signed(char sign, int? value) => string.Create(CultureInfo.InvariantCulture, $"{sign}{value ?? 0}");
}
