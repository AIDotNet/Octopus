using System.Text.RegularExpressions;
using Octopus.Git;
using Octopus.Plugins;

namespace Octopus.App.Collab;

/// <summary>
/// Deterministic scope guardrail that compares a lane's changed files against <see cref="LaneBrief.AllowedPaths"/>
/// and <see cref="LaneBrief.ForbiddenPaths"/> using <see cref="Glob.IsMatch"/>. Forbidden patterns take precedence.
/// </summary>
public static class LaneScopeChecker
{
    /// <summary>Evaluates an already-collected list of changed repository-relative paths against <paramref name="brief"/>.</summary>
    public static LaneScopeAudit EvaluatePaths(
        LaneBrief brief,
        IReadOnlyList<string> changedPaths,
        IEqualityComparer<string>? pathComparer = null)
    {
        ArgumentNullException.ThrowIfNull(brief);
        ArgumentNullException.ThrowIfNull(changedPaths);

        var comparer = pathComparer ?? StringComparer.Ordinal;
        var normalized = new List<string>(changedPaths.Count);
        var escapedPaths = new List<string>();
        var seen = new HashSet<string>(comparer);

        foreach (var raw in changedPaths)
        {
            if (!TryNormalizeRelativePath(raw, isPattern: false, out var path, out var escapedRoot))
            {
                if (escapedRoot)
                {
                    var rawNormalized = raw.Trim().Replace('\\', '/');
                    if (seen.Add(rawNormalized))
                    {
                        normalized.Add(rawNormalized);
                    }

                    escapedPaths.Add(rawNormalized);
                }

                continue;
            }

            if (path.Length > 0 && seen.Add(path))
            {
                normalized.Add(path);
            }
        }

        var allowed = new List<string>(brief.AllowedPaths.Count);
        foreach (var rawPattern in brief.AllowedPaths)
        {
            if (!TryNormalizeRelativePath(rawPattern, isPattern: true, out var pattern, out var escapedRoot))
            {
                if (escapedRoot)
                {
                    return new LaneScopeAudit(
                        ChangedFiles: normalized,
                        OutOfScopeFiles: escapedPaths,
                        ForbiddenHits: [],
                        Passed: false,
                        Error: $"Allowed scope pattern escapes repository root: '{rawPattern.Trim()}'.");
                }

                continue;
            }

            if (pattern.Length > 0)
            {
                allowed.Add(pattern);
            }
        }

        var forbidden = new List<string>(brief.ForbiddenPaths.Count);
        foreach (var rawPattern in brief.ForbiddenPaths)
        {
            if (!TryNormalizeRelativePath(rawPattern, isPattern: true, out var pattern, out var escapedRoot))
            {
                if (escapedRoot)
                {
                    return new LaneScopeAudit(
                        ChangedFiles: normalized,
                        OutOfScopeFiles: escapedPaths,
                        ForbiddenHits: [],
                        Passed: false,
                        Error: $"Forbidden scope pattern escapes repository root: '{rawPattern.Trim()}'.");
                }

                continue;
            }

            if (pattern.Length > 0)
            {
                forbidden.Add(pattern);
            }
        }

        var forbiddenHits = new List<string>();
        var outOfScope = new List<string>(escapedPaths);
        var escapedSet = new HashSet<string>(escapedPaths, comparer);

        foreach (var path in normalized)
        {
            if (escapedSet.Contains(path))
            {
                continue;
            }

            if (!TryMatchesAny(forbidden, path, out var isForbidden, out var matchError))
            {
                return new LaneScopeAudit(
                    ChangedFiles: normalized,
                    OutOfScopeFiles: outOfScope,
                    ForbiddenHits: forbiddenHits,
                    Passed: false,
                    Error: matchError);
            }

            if (isForbidden)
            {
                forbiddenHits.Add(path);
                continue;
            }

            if (allowed.Count > 0)
            {
                if (!TryMatchesAny(allowed, path, out var isAllowed, out matchError))
                {
                    return new LaneScopeAudit(
                        ChangedFiles: normalized,
                        OutOfScopeFiles: outOfScope,
                        ForbiddenHits: forbiddenHits,
                        Passed: false,
                        Error: matchError);
                }

                if (!isAllowed)
                {
                    outOfScope.Add(path);
                }
            }
        }

        var error = escapedPaths.Count > 0
            ? "One or more changed paths escape the repository root."
            : null;

        return new LaneScopeAudit(
            ChangedFiles: normalized,
            OutOfScopeFiles: outOfScope,
            ForbiddenHits: forbiddenHits,
            Passed: forbiddenHits.Count == 0 && outOfScope.Count == 0 && error is null,
            Error: error);
    }

    /// <summary>
    /// Inspects committed changes between <see cref="LaneBrief.BaseCommit"/> and <paramref name="headRef"/>
    /// (plus uncommitted changes in <paramref name="worktreePath"/> when present) and validates scope.
    /// Fails closed if <c>BaseCommit</c> is missing, <paramref name="worktreePath"/> does not exist,
    /// or git cannot produce the diff summary or status.
    /// </summary>
    public static async Task<LaneScopeAudit> CheckWorktreeAsync(
        IGitService git,
        string repositoryRoot,
        string? worktreePath,
        string headRef,
        LaneBrief brief,
        CancellationToken cancellationToken = default,
        IEqualityComparer<string>? pathComparer = null)
    {
        ArgumentNullException.ThrowIfNull(git);
        ArgumentNullException.ThrowIfNull(brief);

        if (string.IsNullOrWhiteSpace(brief.BaseCommit))
        {
            return new LaneScopeAudit([], [], [], Passed: false, Error: "Lane brief is missing baseCommit.");
        }

        var trimmedWorktreePath = string.IsNullOrWhiteSpace(worktreePath) ? null : worktreePath;
        if (trimmedWorktreePath is not null && !Directory.Exists(trimmedWorktreePath))
        {
            return new LaneScopeAudit(
                [],
                [],
                [],
                Passed: false,
                Error: $"Worktree directory does not exist: '{trimmedWorktreePath}'.");
        }

        var diffRoot = trimmedWorktreePath ?? repositoryRoot;
        if (string.IsNullOrWhiteSpace(diffRoot) || !Directory.Exists(diffRoot))
        {
            return new LaneScopeAudit(
                [],
                [],
                [],
                Passed: false,
                Error: "Repository directory does not exist.");
        }

        var diffTarget = string.IsNullOrWhiteSpace(headRef) ? "HEAD" : headRef.Trim();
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

        if (trimmedWorktreePath is not null)
        {
            var status = await git.GetStatusAsync(trimmedWorktreePath, cancellationToken).ConfigureAwait(false);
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
                    var evaluated = EvaluatePaths(brief, paths, pathComparer);
                    return evaluated with
                    {
                        Passed = false,
                        Error = $"Worktree has {status.Changes.Count} uncommitted change(s).",
                    };
                }
            }
        }

        return EvaluatePaths(brief, paths, pathComparer);
    }

    private static bool TryMatchesAny(
        IReadOnlyList<string> patterns,
        string path,
        out bool matched,
        out string? error)
    {
        matched = false;
        error = null;
        foreach (var pattern in patterns)
        {
            try
            {
                if (Glob.IsMatch(pattern, path))
                {
                    matched = true;
                    return true;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                error = $"Scope glob evaluation timed out for pattern '{pattern}' on '{path}'.";
                return false;
            }
        }

        return true;
    }

    private static bool TryNormalizeRelativePath(
        string? raw,
        bool isPattern,
        out string normalized,
        out bool escapedRoot)
    {
        normalized = string.Empty;
        escapedRoot = false;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var path = raw.Trim().Replace('\\', '/');

        // Reject Windows drive-prefixed paths (e.g. "C:/...") or UNC paths ("//host/...").
        if ((path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':')
            || path.StartsWith("//", StringComparison.Ordinal))
        {
            escapedRoot = true;
            return false;
        }

        var trailingSlash = isPattern && path.EndsWith('/');
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var segments = new List<string>(parts.Length);

        foreach (var segment in parts)
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (segments.Count == 0)
                {
                    escapedRoot = true;
                    return false;
                }

                segments.RemoveAt(segments.Count - 1);
                continue;
            }

            segments.Add(segment);
        }

        if (segments.Count == 0)
        {
            return false;
        }

        var joined = string.Join('/', segments);
        normalized = trailingSlash ? $"{joined}/**" : joined;
        return true;
    }
}
