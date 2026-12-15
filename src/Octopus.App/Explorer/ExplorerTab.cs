namespace Octopus.App.Explorer;

public enum ExplorerTab
{
    Files,
    Git,
    /// <summary>The port forwards of a project on an SSH host (design/11-SSH隧道.md).</summary>
    Tunnels,
    /// <summary>The agents' saved sessions of the project's folder (design/ui/会话管理方案.html).</summary>
    Sessions,
    /// <summary>Read-only collaboration runtime diagnostics (batches, tasks, approvals, cancel/resume).</summary>
    Collab,
    /// <summary>Project-level scheduled agent tasks (Issue #285).</summary>
    Schedules,
    /// <summary>Integrated local DAP debugger panel (Issue #72 P0).</summary>
    Debug,
    /// <summary>Dynamic singleton message panel for inspecting an active or finished subagent (Scheme A).</summary>
    Subagent,
    /// <summary>.NET Solution Explorer (.sln / .slnx) for projects containing a solution file (Issue #356).</summary>
    Solution
}
