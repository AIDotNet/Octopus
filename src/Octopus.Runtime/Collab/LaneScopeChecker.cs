using Octopus.Git;
using Octopus.Plugins;

namespace Octopus.App.Collab;

/// <summary>
/// Deterministic scope guardrail that compares a lane's changed files against <see cref="LaneBrief.AllowedPaths"/>
/// and <see cref="LaneBrief.ForbiddenPaths"/> using <see cref="Glob.IsMatch"/>. Forbidden patterns take precedence.
/// </summary>
public static class LaneScopeChecker
{
    private static StringComparer PathComparer =>
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    /// <summary>Evaluates an already-collected list of changed repository-relative paths against <paramref name="brief"/>.</summary>
    public static LaneScopeAudit EvaluatePaths(LaneBrief brief, IReadOnlyList<string> changedPaths)
    {
        ArgumentNullException.ThrowIfNull(brief);
        ArgumentNullException.ThrowIfNull(changedPaths);

        var normalized = new List<string>(changedPaths.Count);
        var seen = new HashSet<string>(PathComparer);
        foreach (var raw in changedPaths)
        {
            var path = NormalizeRelativePath(raw);
            if (path.Length > 0 && seen.Add(path))
            {
                normalized.Add(path);
            }
        }

        var allowed = brief.AllowedPaths
            .Select(NormalizePattern)
            .Where(static p => p.Length > 0)
            .ToArray();
        var forbidden = brief.ForbiddenPaths
            .Select(NormalizePattern)
            .Where(static p => p.Length > 0)
            .ToArray();

        var forbiddenHits = new List<string>();
        var outOfScope = new List<string>();

        foreach (var path in normalized)
        {
            if (forbidden.Any(pattern => Glob.IsMatch(pattern, path)))
            {
                forbiddenHits.Add(path);
                continue;
            }

            if (allowed.Length > 0 && !allowed.Any(pattern => Glob.IsMatch(pattern, path)))
            {
                outOfScope.Add(path);
            }
        }

        return new LaneScopeAudit(
            ChangedFiles: normalized,
            OutOfScopeFiles: outOfScope,
            ForbiddenHits: forbiddenHits,
            Passed: forbiddenHits.Count == 0 && outOfScope.Count == 0);
    }

    /// <summary>
    /// Inspects committed changes between <see cref="LaneBrief.BaseCommit"/> and <paramref name="headRef"/>
    /// (plus uncommitted changes in <paramref name="worktreePath"/> when present) and validates scope.
    /// Fails closed if <c>BaseCommit</c> is missing or git cannot produce the diff summary.
    /// </summary>
    public static async Task<LaneScopeAudit> CheckWorktreeAsync(
        IGitService git,
        string repositoryRoot,
        string? worktreePath,
        string headRef,
        LaneBrief brief,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(git);
        ArgumentNullException.ThrowIfNull(brief);

        if (string.IsNullOrWhiteSpace(brief.BaseCommit))
        {
            return new LaneScopeAudit([], [], [], Passed: false, Error: "Lane brief is missing baseCommit.");
        }

        var diffTarget = string.IsNullOrWhiteSpace(headRef) ? "HEAD" : headRef.Trim();
        var diffRoot = !string.IsNullOrWhiteSpace(worktreePath) && Directory.Exists(worktreePath)
            ? worktreePath
            : repositoryRoot;

        var summary = await git.GetBranchDiffSummaryAsync(
            diffRoot,
            brief.BaseCommit.Trim(),
            diffTarget,
            useThreeDot: true,
            cancellationToken).ConfigureAwait(false);
        if (summary is null)
        {
            return new LaneScopeAudit(
                [],
                [],
                [],
                Passed: false,
                Error: $"Failed to compute diff between '{brief.BaseCommit}' and '{diffTarget}'.");
        }

        var paths = new List<string>(summary.Files.Count * 2);
        foreach (var file in summary.Files)
        {
            paths.Add(file.Path);
            if (!string.IsNullOrWhiteSpace(file.OriginalPath))
            {
                paths.Add(file.OriginalPath);
            }
        }

        if (!string.IsNullOrWhiteSpace(worktreePath) && Directory.Exists(worktreePath))
        {
            var status = await git.GetStatusAsync(worktreePath, cancellationToken).ConfigureAwait(false);
            if (status is null)
            {
                return new LaneScopeAudit(
                    paths,
                    [],
                    [],
                    Passed: false,
                    Error: "Failed to read worktree status.");
            }

            if (status.Changes.Count > 0)
            {
                foreach (var change in status.Changes)
                {
                    paths.Add(change.Path);
                    if (!string.IsNullOrWhiteSpace(change.OriginalPath))
                    {
                        paths.Add(change.OriginalPath);
                    }
                }

                if (brief.RequireCleanWorkingTree)
                {
                    var evaluated = EvaluatePaths(brief, paths);
                    return evaluated with
                    {
                        Passed = false,
                        Error = $"Worktree has {status.Changes.Count} uncommitted change(s).",
                    };
                }
            }
        }

        return EvaluatePaths(brief, paths);
    }

    private static string NormalizeRelativePath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var path = raw.Trim().Replace('\\', '/');
        while (path.StartsWith("./", StringComparison.Ordinal))
        {
            path = path[2..];
        }

        return path.TrimStart('/');
    }

    private static string NormalizePattern(string? raw) => NormalizeRelativePath(raw);
}
