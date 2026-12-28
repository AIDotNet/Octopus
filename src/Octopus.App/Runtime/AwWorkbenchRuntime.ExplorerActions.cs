using AwA.Arc.Dock;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Explorer;
using Octopus.App.Localization;

namespace Octopus.App.Runtime;

public sealed partial class AwWorkbenchRuntime
{
    private const int BranchGraphCommitCount = 40;

    private const int BranchGraphPage = 100;

    private const int BranchGraphMaxCount = 400;

    /// <summary>A remote host answers a request for more commits than this with its default of 20.</summary>
    private const int BranchGraphRemoteMaxCount = 100;

    private static PathComparer Paths => AwAppHost.TryGetExisting<PathComparer>() ?? new PathComparer(ignoreCase: false);

    /// <summary>Opens the working-tree diff of a changed file from the file tree; null when Git reports no change for it.</summary>
    public async Task<DockPane?> OpenFileNodeDiffAsync(AwFileTreeNode node, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(node);

        var paths = Paths;
        var isRemote = !string.IsNullOrWhiteSpace(_projects.Current?.RemoteHost);
        // The innermost repository owns the file when one repository sits inside another.
        var owner = ExplorerState.GitRepositories
            .Where(repo => isRemote
                ? IsUnderOrEqualRemotePath(repo.RootPath, node.FullPath)
                : paths.IsUnderOrEqual(repo.RootPath, node.FullPath))
            .OrderByDescending(static repo => repo.RootPath.Length)
            .FirstOrDefault();
        if (owner is null)
        {
            return null;
        }

        var git = ResolveGitService();
        var status = await git.GetStatusAsync(owner.RootPath, cancellationToken).ConfigureAwait(false);
        var change = status?.Changes
            .Where(c => isRemote
                ? string.Equals(NormalizeRemotePathForGit(c.FullPath), NormalizeRemotePathForGit(node.FullPath), StringComparison.Ordinal)
                : paths.Equals(c.FullPath, node.FullPath))
            // A file can be staged and edited again: the newer edit is what the tree's badge is about.
            .OrderBy(static c => c.IsStaged)
            .FirstOrDefault();
        return change is null ? null : await OpenGitDiffTabAsync(owner.RootPath, change, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Opens a pull request's page; ignores anything that is not a web address.</summary>
    public void OpenPullRequestInBrowser(AwGitPullRequestSummary pullRequest)
    {
        ArgumentNullException.ThrowIfNull(pullRequest);
        if (!_disposed
            && Uri.TryCreate(pullRequest.Url, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
        {
            _ = _platformServices.Launcher.LaunchUriAsync(uri);
        }
    }

    /// <summary>Loads the branch graph when the user expands it.</summary>
    public Task ToggleGitBranchGraphAsync(AwGitRepositoryGroup repo, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);
        if (!repo.IsBranchGraphVisible)
        {
            NotifyStateChanged();
            return Task.CompletedTask;
        }

        return LoadGitBranchGraphAsync(repo, cancellationToken);
    }

    /// <summary>Extends the branch graph further back in history.</summary>
    public Task LoadMoreGitBranchGraphAsync(AwGitRepositoryGroup repo, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);
        if (repo.IsLoadingBranchGraph)
        {
            return Task.CompletedTask;
        }

        repo.WantedBranchGraphCommits = ((repo.BranchGraphCommits.Count / BranchGraphPage) + 1) * BranchGraphPage;
        return LoadGitBranchGraphAsync(repo, cancellationToken);
    }

    /// <summary>Repositories are read again when files change; the graphs the user has open follow.</summary>
    private void ReloadVisibleBranchGraphs()
    {
        foreach (var repo in ExplorerState.GitRepositories)
        {
            if (repo.IsBranchGraphVisible)
            {
                _ = LoadGitBranchGraphAsync(repo, CancellationToken.None);
            }
        }
    }

    private async Task LoadGitBranchGraphAsync(AwGitRepositoryGroup repo, CancellationToken cancellationToken)
    {
        if (_disposed || string.IsNullOrWhiteSpace(repo.RootPath))
        {
            return;
        }

        var limit = string.IsNullOrWhiteSpace(_projects.Current?.RemoteHost) ? BranchGraphMaxCount : BranchGraphRemoteMaxCount;
        var count = Math.Clamp(repo.WantedBranchGraphCommits, BranchGraphCommitCount, limit);
        var (load, loadToken) = repo.BeginBranchGraphLoad(cancellationToken);
        // A refresh of commits already on screen stays quiet: it follows every saved file.
        var isVisibleLoad = repo.BranchGraphCommits.Count == 0
            || (repo.CanLoadMoreBranchGraph && repo.WantedBranchGraphCommits > repo.BranchGraphCommits.Count);
        RunOnUi(() =>
        {
            if (!_disposed && repo.IsCurrentBranchGraphLoad(load) && repo.IsLoadingBranchGraph != isVisibleLoad)
            {
                using (ExplorerState.BeginBatchUpdate())
                {
                    repo.IsLoadingBranchGraph = isVisibleLoad;
                }

                NotifyStateChanged();
            }
        });

        try
        {
            var commits = await ResolveGitService().GetBranchGraphAsync(repo.RootPath, count, loadToken).ConfigureAwait(false);
            var branches = commits
                .SelectMany(static c => c.Branches)
                .Where(static b => !string.IsNullOrWhiteSpace(b))
                .Distinct(StringComparer.Ordinal)
                .Count();
            Finish(() =>
            {
                repo.BranchGraphCommits = commits;
                repo.CanLoadMoreBranchGraph = commits.Count >= count && count < limit;
                repo.BranchGraphSummary = commits.Count > 0
                    ? AppLangResources.Format(AppLangResourceKind.ExplorerBranchGraphSummary, commits.Count, Math.Max(1, branches))
                    : null;
            });
        }
        catch (OperationCanceledException)
        {
            Finish(static () => { });
        }
        catch (Exception e)
        {
            // The graph on screen stays: old commits are still true, and an empty graph would claim there are none.
            Finish(() =>
            {
                repo.StatusIsError = true;
                repo.StatusMessage = FormatGitFailure(e.Message, AppLangResourceKind.ExplorerBranchGraph);
            });
        }

        void Finish(Action apply) => RunOnUi(() =>
        {
            if (!_disposed && repo.IsCurrentBranchGraphLoad(load))
            {
                using (ExplorerState.BeginBatchUpdate())
                {
                    apply();
                    repo.IsLoadingBranchGraph = false;
                }

                NotifyStateChanged();
            }
        });
    }

    /// <summary>Prefills the commit message from HEAD when enabling amend with an empty message box.</summary>
    public async Task ToggleGitAmendAsync(AwGitRepositoryGroup repo, bool isAmend, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);
        if (!isAmend || !string.IsNullOrWhiteSpace(repo.CommitMessage) || string.IsNullOrWhiteSpace(repo.RootPath))
        {
            return;
        }

        try
        {
            var message = await ResolveGitService().GetLastCommitMessageAsync(repo.RootPath, cancellationToken).ConfigureAwait(false);
            if (_disposed || string.IsNullOrWhiteSpace(message))
            {
                return;
            }

            RunOnUi(() =>
            {
                if (!_disposed && repo.IsAmendCommit && string.IsNullOrWhiteSpace(repo.CommitMessage))
                {
                    repo.CommitMessage = message;
                    NotifyStateChanged();
                }
            });
        }
        catch (Exception)
        {
            // Leave the commit message untouched when HEAD cannot be read (e.g. unborn branch).
        }
    }
}
