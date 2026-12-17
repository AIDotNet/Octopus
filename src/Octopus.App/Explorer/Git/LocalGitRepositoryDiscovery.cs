using Octopus.App.Common;

namespace Octopus.App.Explorer.Git;

public static class LocalGitRepositoryDiscovery
{
    private const int MaxDirectories = 20000;
    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", ".next", ".venv", "venv", "bin", "obj", "dist", "build",
        "target", "Pods", ".gradle", "__pycache__", ".cache", ".worktrees", ".claude"
    };

    /// <param name="pathComparer">
    /// The platform's <see cref="PathComparer"/>. Git reports the enclosing root in its on-disk case while the walk starts
    /// from the folder as the user opened it, so on a case-insensitive file system the same repository can arrive spelled
    /// twice ("~/Code/Proj" and "~/code/Proj"); only a comparer that ignores case there keeps it one entry.
    /// </param>
    public static IReadOnlyList<GitRepositoryChoice> Find(
        string folder,
        string? enclosingRoot,
        Func<bool>? isCancelled = null,
        IEqualityComparer<string>? pathComparer = null)
    {
        // Descendants of the resolved folder are already canonical: the walk skips links.
        folder = RealPath.Resolve(folder);
        enclosingRoot = enclosingRoot is null ? null : RealPath.Resolve(enclosingRoot);
        var comparer = pathComparer ?? StringComparer.Ordinal;
        // Added first, so git's on-disk spelling is the one kept when the walk finds the same root again.
        var roots = new HashSet<string>(comparer);
        if (enclosingRoot is not null) roots.Add(enclosingRoot);

        var pending = new Stack<string>();
        pending.Push(folder);
        var visited = 0;
        while (pending.Count > 0 && visited++ < MaxDirectories && isCancelled?.Invoke() != true)
        {
            var current = pending.Pop();
            try
            {
                if (Directory.Exists(Path.Combine(current, ".git")) || File.Exists(Path.Combine(current, ".git")))
                {
                    roots.Add(current);
                }
                foreach (var child in Directory.EnumerateDirectories(current))
                {
                    if (SkippedDirectories.Contains(Path.GetFileName(child))) continue;
                    if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                    pending.Push(child);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // An inaccessible subtree must not hide the other repositories.
            }
        }

        return roots.OrderBy(root => enclosingRoot is not null && comparer.Equals(root, enclosingRoot) ? 0 : 1)
            .ThenBy(root => root, StringComparer.OrdinalIgnoreCase)
            .Select(root => new GitRepositoryChoice(
                Path.GetRelativePath(folder, root).Replace('\\', '/'), root))
            .ToArray();
    }
}
