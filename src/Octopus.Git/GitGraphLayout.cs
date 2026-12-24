namespace Octopus.Git;

/// <summary>One stroke inside half a graph row: it starts at lane <paramref name="From"/> and ends at lane <paramref name="To"/>.</summary>
/// <param name="Line">Identity of the branch line the stroke belongs to, stable over all rows of one layout.</param>
/// <param name="Color">Palette slot of the line, <c>0</c> to <see cref="GitGraphLayout.PaletteSize"/> - 1.</param>
public readonly record struct GitGraphLink(int From, int To, int Line, int Color);

/// <summary>One commit placed on the graph.</summary>
/// <param name="Lane">Column of the commit's node, 0 = leftmost.</param>
/// <param name="Above">Strokes between the row's top edge and the node; those ending at <paramref name="Lane"/> enter the node.</param>
/// <param name="Below">Strokes between the node and the row's bottom edge; those starting at <paramref name="Lane"/> leave the node.</param>
/// <param name="IsHead">The commit that is checked out.</param>
public sealed record GitGraphRow(
    GitGraphCommit Commit,
    int Lane,
    int Line,
    int Color,
    IReadOnlyList<GitGraphLink> Above,
    IReadOnlyList<GitGraphLink> Below,
    bool IsHead)
{
    public bool IsMerge => Commit.ParentHashes.Count > 1;
}

/// <summary>
/// Places commits (newest first, children before parents) on the lanes of a branch graph. A line keeps its lane and color from
/// its tip down to the commit it forked from, so nothing shifts sideways without a reason. The checked-out branch always owns
/// lane 0 and color 0: finding "where am I" must not depend on which branch was committed to last.
/// </summary>
public sealed class GitGraphLayout
{
    /// <summary>Number of distinct line colors. A color is reused only after the lines around it have ended.</summary>
    public const int PaletteSize = 8;

    private GitGraphLayout(IReadOnlyList<GitGraphRow> rows, int laneCount)
    {
        Rows = rows;
        LaneCount = laneCount;
    }

    public static GitGraphLayout Empty { get; } = new([], 0);

    public IReadOnlyList<GitGraphRow> Rows { get; }

    /// <summary>Number of lanes the widest row needs.</summary>
    public int LaneCount { get; }

    /// <param name="commits">Newest first, every child before its parents (<c>git log --topo-order</c>).</param>
    /// <param name="headHash">Full hash of the checked-out commit; ignored when it is not among <paramref name="commits"/>.</param>
    public static GitGraphLayout Build(IReadOnlyList<GitGraphCommit> commits, string? headHash = null)
    {
        ArgumentNullException.ThrowIfNull(commits);
        if (commits.Count == 0)
        {
            return Empty;
        }

        var lanes = new List<Lane?>();
        var nextLine = 0;
        var lastColor = 0;
        if (headHash is not null && commits.Any(c => string.Equals(c.Hash, headHash, StringComparison.Ordinal)))
        {
            // Held for the checked-out branch, and not drawn until something reaches it.
            lanes.Add(new Lane(headHash, nextLine++, Color: 0, IsReserved: true));
        }

        var rows = new List<GitGraphRow>(commits.Count);
        var laneCount = 1;
        foreach (var commit in commits)
        {
            var lane = lanes.FindIndex(l => l is not null && string.Equals(l.Expects, commit.Hash, StringComparison.Ordinal));
            var isTip = lane < 0;
            if (isTip)
            {
                lane = Open(commit.Hash);
            }

            var own = lanes[lane]!;
            var above = new List<GitGraphLink>(lanes.Count);
            for (var i = 0; i < lanes.Count; i++)
            {
                if (lanes[i] is not { IsReserved: false } current || (isTip && i == lane))
                {
                    continue;
                }

                var joins = string.Equals(current.Expects, commit.Hash, StringComparison.Ordinal);
                above.Add(new GitGraphLink(i, joins ? lane : i, current.Line, current.Color));
                if (joins && i != lane)
                {
                    lanes[i] = null;
                }
            }

            // Lines passing by are taken before the parents are placed, so a line opened by this commit is not drawn twice.
            var below = new List<GitGraphLink>(lanes.Count + 1);
            for (var i = 0; i < lanes.Count; i++)
            {
                if (i != lane && lanes[i] is { IsReserved: false } passing)
                {
                    below.Add(new GitGraphLink(i, i, passing.Line, passing.Color));
                }
            }

            lanes[lane] = commit.ParentHashes.Count > 0 ? own with { Expects = commit.ParentHashes[0], IsReserved = false } : null;
            if (commit.ParentHashes.Count > 0)
            {
                below.Add(new GitGraphLink(lane, lane, own.Line, own.Color));
            }

            for (var p = 1; p < commit.ParentHashes.Count; p++)
            {
                var parent = commit.ParentHashes[p];
                var target = lanes.FindIndex(l => l is not null && string.Equals(l.Expects, parent, StringComparison.Ordinal));
                if (target == lane)
                {
                    continue;
                }

                if (target < 0)
                {
                    target = Open(parent);
                }

                var merged = lanes[target]!;
                lanes[target] = merged with { IsReserved = false };
                below.Add(new GitGraphLink(lane, target, merged.Line, merged.Color));
            }

            laneCount = Math.Max(laneCount, Widest(above, below, lane) + 1);
            rows.Add(new GitGraphRow(
                commit,
                lane,
                own.Line,
                own.Color,
                above,
                below,
                string.Equals(commit.Hash, headHash, StringComparison.Ordinal)));

            while (lanes.Count > 0 && lanes[^1] is null)
            {
                lanes.RemoveAt(lanes.Count - 1);
            }
        }

        return new GitGraphLayout(rows, laneCount);

        int Open(string expects)
        {
            var line = nextLine++;
            var color = line == 0 ? 0 : NextColor();
            var opened = new Lane(expects, line, color, IsReserved: false);
            var free = lanes.IndexOf(null);
            if (free >= 0)
            {
                lanes[free] = opened;
                return free;
            }

            lanes.Add(opened);
            return lanes.Count - 1;
        }

        int NextColor()
        {
            for (var step = 1; step <= PaletteSize; step++)
            {
                var candidate = (lastColor + step) % PaletteSize;
                if (candidate != 0 && !lanes.Exists(l => l?.Color == candidate))
                {
                    return lastColor = candidate;
                }
            }

            // More lines side by side than colors: position still tells them apart. Color 0 stays with the checked-out branch.
            return lastColor = (lastColor % (PaletteSize - 1)) + 1;
        }
    }

    private static int Widest(List<GitGraphLink> above, List<GitGraphLink> below, int lane)
    {
        foreach (var link in above)
        {
            lane = Math.Max(lane, Math.Max(link.From, link.To));
        }

        foreach (var link in below)
        {
            lane = Math.Max(lane, Math.Max(link.From, link.To));
        }

        return lane;
    }

    private sealed record Lane(string Expects, int Line, int Color, bool IsReserved);
}
