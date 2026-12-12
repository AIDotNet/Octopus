using System.Globalization;
using System.Text;
using Octopus.Agents.Sessions;

namespace Octopus.App.AgentGui;

/// <summary>
/// Staged context handoff prepared when switching agents mid-session.
/// Inspired by T3 Code's portable handoffs: prepared deterministically from the live timeline (no extra LLM round-trip),
/// filtered to exclude private model thoughts, and injected cleanly ahead of the user's next prompt.
/// </summary>
public sealed class PendingSessionHandoff
{
    public required string FromAgentId { get; init; }
    public required string FromAgentName { get; init; }
    public required string ToAgentId { get; init; }
    public required string ToAgentName { get; init; }
    public required string PromptPrelude { get; set; }
    public string? NotePath { get; init; }
    public int TurnCount { get; init; }
    public int ChangedFileCount { get; init; }
    public bool IsDelta { get; init; }
    public bool IsFork { get; init; }
    public bool IncludeContext { get; set; } = true;
    public AgentSwitchDividerItem? DividerItem { get; set; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record TimelineHandoffRequest(
    string FromAgentId,
    string FromAgentName,
    string ToAgentId,
    string ToAgentName,
    string SessionTitle,
    string? OriginalSessionId,
    string WorkingDirectory,
    string? GitBranch = null,
    string? GitStatusSummary = null,
    string? CollabSummary = null,
    string? HandoffDirectory = null,
    string? Language = null,
    int MaxPromptChars = TimelineHandoffBuilder.DefaultMaxPromptChars,
    int RecentToolOutputs = 8,
    bool IsDelta = false,
    bool IsFork = false);

/// <summary>
/// Builds a budgeted, sanitized context handoff directly from a live <see cref="AgentTimelineItem"/> list
/// so switching works uniformly across every ACP agent (even after errors/rate-limits or without disk readers).
/// </summary>
public static class TimelineHandoffBuilder
{
    public const int DefaultMaxPromptChars = 12_000;
    private const int MaxGoalChars = 2_000;
    private const int MaxTurnChars = 1_500;
    private const int MaxToolLineChars = 180;
    private const int MaxToolOutputChars = 500;
    private const int MaxNoteToolOutputChars = 4_096;
    private const int MaxFilesChars = 1_500;
    private const int MaxGitStatusChars = 1_200;

    /// <summary>Builds a portable handoff prelude and optional full Markdown note from the live conversation timeline.</summary>
    public static async Task<PendingSessionHandoff?> BuildAsync(
        IEnumerable<AgentTimelineItem> timeline,
        TimelineHandoffRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var records = ExtractRecords(timeline, request.WorkingDirectory, out var changedFiles, out var messageTurns);
        if (records.Count == 0)
        {
            return null;
        }

        var isZh = request.Language?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) == true;
        var s = request.IsFork
            ? (isZh ? ChineseFork : EnglishFork)
            : request.IsDelta
                ? (isZh ? ChineseDelta : EnglishDelta)
                : (isZh ? Chinese : English);

        string? notePath = null;
        if (!string.IsNullOrWhiteSpace(request.HandoffDirectory))
        {
            try
            {
                var fullNote = BuildFullNote(records, changedFiles, request, s);
                Directory.CreateDirectory(request.HandoffDirectory);
                var stamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                var name = $"{stamp}-{SanitizeFilePart(request.FromAgentId)}-to-{SanitizeFilePart(request.ToAgentId)}.md";
                notePath = Path.Combine(request.HandoffDirectory, name);
                await WriteAtomicAsync(notePath, fullNote, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException)
            {
                notePath = null;
            }
            catch (UnauthorizedAccessException)
            {
                notePath = null;
            }
        }

        var prelude = BuildPromptPrelude(records, changedFiles, request, notePath, s);
        return new PendingSessionHandoff
        {
            FromAgentId = request.FromAgentId,
            FromAgentName = request.FromAgentName,
            ToAgentId = request.ToAgentId,
            ToAgentName = request.ToAgentName,
            PromptPrelude = prelude,
            NotePath = notePath,
            TurnCount = messageTurns,
            ChangedFileCount = changedFiles.Count,
            IsDelta = request.IsDelta,
            IsFork = request.IsFork,
            IncludeContext = true,
        };
    }

    /// <summary>Synchronous wrapper for UI-thread or unit-test callers when no disk write is required.</summary>
    public static PendingSessionHandoff? BuildInMemory(
        IEnumerable<AgentTimelineItem> timeline,
        TimelineHandoffRequest request)
    {
        var records = ExtractRecords(timeline, request.WorkingDirectory, out var changedFiles, out var messageTurns);
        if (records.Count == 0)
        {
            return null;
        }
        var isZh = request.Language?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) == true;
        var s = request.IsFork
            ? (isZh ? ChineseFork : EnglishFork)
            : request.IsDelta
                ? (isZh ? ChineseDelta : EnglishDelta)
                : (isZh ? Chinese : English);
        var prelude = BuildPromptPrelude(records, changedFiles, request, notePath: null, s);
        return new PendingSessionHandoff
        {
            FromAgentId = request.FromAgentId,
            FromAgentName = request.FromAgentName,
            ToAgentId = request.ToAgentId,
            ToAgentName = request.ToAgentName,
            PromptPrelude = prelude,
            NotePath = null,
            TurnCount = messageTurns,
            ChangedFileCount = changedFiles.Count,
            IsDelta = request.IsDelta,
            IsFork = request.IsFork,
            IncludeContext = true,
        };
    }

    private sealed record ExtractedRecord(
        SessionTurnRole Role,
        string Text,
        string? AgentLabel = null,
        string? ToolName = null,
        string? Output = null,
        int? ExitCode = null);

    private static List<ExtractedRecord> ExtractRecords(
        IEnumerable<AgentTimelineItem> timeline,
        string workingDirectory,
        out List<string> changedFiles,
        out int messageTurns)
    {
        var records = new List<ExtractedRecord>();
        var files = new SortedSet<string>(StringComparer.Ordinal);
        messageTurns = 0;

        foreach (var item in timeline)
        {
            switch (item)
            {
                case UserTurnItem user:
                {
                    var text = user.PromptText?.Trim() ?? "";
                    if (user.Attachments.Count > 0)
                    {
                        var names = string.Join(", ", user.Attachments
                            .Select(a => a.Label)
                            .Where(l => !string.IsNullOrWhiteSpace(l)));
                        if (!string.IsNullOrWhiteSpace(names))
                        {
                            text = string.IsNullOrWhiteSpace(text)
                                ? $"[Attachments: {names}]"
                                : $"{text}\n\n[Attachments: {names}]";
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        records.Add(new ExtractedRecord(SessionTurnRole.User, text));
                        messageTurns++;
                    }
                    break;
                }

                case AssistantTurnItem assistant:
                {
                    // Deliberately omit private Thought blocks so model-specific scratchpads never pollute the next harness.
                    foreach (var tool in assistant.ToolCalls)
                    {
                        if (!string.IsNullOrWhiteSpace(tool.PrimaryPath)
                            && (tool.AddedLines > 0 || tool.RemovedLines > 0
                                || string.Equals(tool.Kind, "edit", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(tool.Kind, "write", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(tool.Kind, "move", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(tool.Kind, "delete", StringComparison.OrdinalIgnoreCase)))
                        {
                            files.Add(ToRelativePath(tool.PrimaryPath.Trim(), workingDirectory));
                        }

                        var summary = !string.IsNullOrWhiteSpace(tool.CommandText)
                            ? tool.CommandText!
                            : !string.IsNullOrWhiteSpace(tool.PrimaryPath)
                                ? ToRelativePath(tool.PrimaryPath!, workingDirectory)
                                : tool.InputSummary ?? tool.DisplayTitle;
                        var toolOutput = tool.ReadFullOutput();
                        records.Add(new ExtractedRecord(
                            SessionTurnRole.Tool,
                            summary ?? "",
                            AgentLabel: assistant.AgentName,
                            ToolName: string.IsNullOrWhiteSpace(tool.DisplayTitle) ? tool.Kind : tool.DisplayTitle,
                            Output: toolOutput,
                            ExitCode: tool.ExitCode));
                    }

                    var response = assistant.CopyReplyValue?.Trim();
                    if (string.IsNullOrWhiteSpace(response))
                    {
                        response = assistant.MarkdownText?.Trim();
                    }
                    if (!string.IsNullOrWhiteSpace(response))
                    {
                        records.Add(new ExtractedRecord(
                            SessionTurnRole.Assistant,
                            response,
                            AgentLabel: assistant.AgentName));
                        messageTurns++;
                    }
                    else if (assistant.HasError && !string.IsNullOrWhiteSpace(assistant.ErrorText))
                    {
                        records.Add(new ExtractedRecord(
                            SessionTurnRole.Assistant,
                            $"[Error from {assistant.AgentName}: {Cut(OneLine(assistant.ErrorText!), 300)}]",
                            AgentLabel: assistant.AgentName));
                    }
                    break;
                }
            }
        }

        changedFiles = [.. files];
        return records;
    }

    private static string BuildFullNote(
        IReadOnlyList<ExtractedRecord> records,
        IReadOnlyList<string> changedFiles,
        TimelineHandoffRequest request,
        Strings s)
    {
        var sb = new StringBuilder();
        sb.Append("# ").AppendLine(s.Title).AppendLine();
        sb.AppendLine(string.Format(
            CultureInfo.InvariantCulture,
            s.HeaderSummary,
            request.FromAgentName,
            request.ToAgentName,
            OneLine(request.SessionTitle),
            request.WorkingDirectory));

        if (!string.IsNullOrWhiteSpace(request.GitBranch))
        {
            sb.AppendLine($"- Branch: `{request.GitBranch}`");
        }
        if (!string.IsNullOrWhiteSpace(request.OriginalSessionId))
        {
            sb.AppendLine($"- Previous session id: `{request.OriginalSessionId}`");
        }

        var goal = records.FirstOrDefault(r => r.Role == SessionTurnRole.User)?.Text;
        if (!string.IsNullOrWhiteSpace(goal))
        {
            sb.AppendLine().Append("## ").AppendLine(s.Goal).AppendLine().AppendLine(goal);
        }

        if (changedFiles.Count > 0)
        {
            sb.AppendLine().Append("## ").AppendLine(s.Files).AppendLine();
            foreach (var file in changedFiles)
            {
                sb.Append("- `").Append(file).AppendLine("`");
            }
        }

        if (!string.IsNullOrWhiteSpace(request.GitStatusSummary))
        {
            sb.AppendLine().Append("## ").AppendLine(s.WorkspaceState).AppendLine()
              .AppendLine(Fence(request.GitStatusSummary.Trim()));
        }

        if (!string.IsNullOrWhiteSpace(request.CollabSummary))
        {
            sb.AppendLine().Append("## ").AppendLine(s.CollabState).AppendLine()
              .AppendLine(request.CollabSummary.Trim());
        }

        sb.AppendLine().Append("## ").AppendLine(s.Conversation).AppendLine();
        var blocks = RenderBlocks(records, request.RecentToolOutputs, MaxNoteToolOutputChars, int.MaxValue, s);
        sb.AppendLine(JoinBlocks(blocks));
        return sb.ToString();
    }

    private static string BuildPromptPrelude(
        IReadOnlyList<ExtractedRecord> records,
        IReadOnlyList<string> changedFiles,
        TimelineHandoffRequest request,
        string? notePath,
        Strings s)
    {
        var budget = Math.Max(2_000, request.MaxPromptChars);
        var head = new StringBuilder();
        head.AppendLine("<session_handoff>");
        head.AppendLine(string.Format(
            CultureInfo.InvariantCulture,
            s.Instruction,
            request.FromAgentName,
            request.ToAgentName,
            OneLine(request.SessionTitle),
            request.WorkingDirectory));

        if (!string.IsNullOrWhiteSpace(request.GitBranch))
        {
            head.Append("- Git branch: `").Append(request.GitBranch).AppendLine("`");
        }

        var goal = request.IsDelta ? null : records.FirstOrDefault(r => r.Role == SessionTurnRole.User)?.Text;
        if (!string.IsNullOrWhiteSpace(goal))
        {
            head.AppendLine().Append("### ").AppendLine(s.Goal).AppendLine(Cut(goal, MaxGoalChars));
        }

        if (changedFiles.Count > 0)
        {
            head.AppendLine().Append("### ").AppendLine(s.Files).AppendLine(FormatFiles(changedFiles, MaxFilesChars));
        }

        if (!string.IsNullOrWhiteSpace(request.GitStatusSummary))
        {
            head.AppendLine().Append("### ").AppendLine(s.WorkspaceState).AppendLine()
                .AppendLine(Fence(Cut(request.GitStatusSummary.Trim(), MaxGitStatusChars)));
        }

        if (!string.IsNullOrWhiteSpace(request.CollabSummary))
        {
            head.AppendLine().Append("### ").AppendLine(s.CollabState).AppendLine()
                .AppendLine(Cut(request.CollabSummary.Trim(), 1_000));
        }

        var tail = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(notePath))
        {
            tail.AppendLine().AppendLine(string.Format(CultureInfo.InvariantCulture, s.FullNote, notePath));
        }
        tail.AppendLine("</session_handoff>");

        var headText = head.ToString().TrimEnd();
        var tailText = tail.ToString().TrimEnd();
        var convHeader = $"\n\n### {s.Conversation}\n";
        var remaining = budget - headText.Length - tailText.Length - convHeader.Length - 64;

        if (remaining <= 200)
        {
            return $"{headText}\n\n{tailText}";
        }

        var blocks = RenderBlocks(records, request.RecentToolOutputs, MaxToolOutputChars, MaxTurnChars, s);
        var kept = new List<string>();
        var used = 0;
        for (var i = blocks.Count - 1; i >= 0; i--)
        {
            var block = blocks[i];
            var cost = block.Length + 2;
            if (used + cost > remaining && kept.Count > 0)
            {
                break;
            }
            if (cost > remaining)
            {
                kept.Add(Cut(block, Math.Max(120, remaining - 4)));
                used = remaining;
                break;
            }
            kept.Add(block);
            used += cost;
        }
        kept.Reverse();
        var omitted = blocks.Count - kept.Count;

        var result = new StringBuilder();
        result.Append(headText).Append(convHeader);
        if (omitted > 0)
        {
            result.AppendLine(string.Format(CultureInfo.InvariantCulture, s.Omitted, omitted)).AppendLine();
        }
        result.Append(JoinBlocks(kept));
        result.Append("\n\n").Append(tailText);
        return result.ToString();
    }

    private static List<string> RenderBlocks(
        IReadOnlyList<ExtractedRecord> records,
        int recentToolOutputs,
        int outputMaxChars,
        int turnMaxChars,
        Strings s)
    {
        var toolIndices = new List<int>();
        for (var i = 0; i < records.Count; i++)
        {
            if (records[i].Role == SessionTurnRole.Tool) toolIndices.Add(i);
        }
        var keepOutput = toolIndices.Skip(Math.Max(0, toolIndices.Count - recentToolOutputs)).ToHashSet();

        List<string> blocks = [with(capacity: records.Count)];
        for (var i = 0; i < records.Count; i++)
        {
            var r = records[i];
            switch (r.Role)
            {
                case SessionTurnRole.User:
                    blocks.Add($"**{s.User}:**\n{Quote(Cut(r.Text, turnMaxChars))}");
                    break;
                case SessionTurnRole.Assistant:
                    var speaker = string.IsNullOrWhiteSpace(r.AgentLabel) ? s.Assistant : $"{s.Assistant} ({r.AgentLabel})";
                    blocks.Add($"**{speaker}:**\n{Quote(Cut(r.Text, turnMaxChars))}");
                    break;
                default:
                    var exitSuffix = r.ExitCode is { } code && code != 0 ? $" [exit {code}]" : "";
                    var line = $"- {r.ToolName ?? "tool"}: {Cut(OneLine(r.Text), MaxToolLineChars)}{exitSuffix}";
                    if (keepOutput.Contains(i) && !string.IsNullOrWhiteSpace(r.Output))
                    {
                        line += "\n" + Fence(Cut(r.Output.Trim(), outputMaxChars));
                    }
                    blocks.Add(line);
                    break;
            }
        }
        return blocks;
    }

    private static string JoinBlocks(IReadOnlyList<string> blocks)
    {
        var sb = new StringBuilder();
        string? prev = null;
        foreach (var block in blocks)
        {
            if (prev is not null)
            {
                var bothCompactTools = prev.StartsWith("- ", StringComparison.Ordinal)
                    && !prev.Contains('\n')
                    && block.StartsWith("- ", StringComparison.Ordinal)
                    && !block.Contains('\n');
                sb.Append(bothCompactTools ? "\n" : "\n\n");
            }
            sb.Append(block);
            prev = block;
        }
        return sb.ToString();
    }

    private static string FormatFiles(IReadOnlyList<string> files, int maxChars)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < files.Count; i++)
        {
            var line = "- `" + files[i] + "`\n";
            if (sb.Length + line.Length > maxChars)
            {
                sb.Append(CultureInfo.InvariantCulture, $"- … (+{files.Count - i})\n");
                break;
            }
            sb.Append(line);
        }
        return sb.ToString().TrimEnd();
    }

    private static string ToRelativePath(string path, string workingDirectory)
    {
        if (Path.IsPathRooted(path) && !string.IsNullOrWhiteSpace(workingDirectory))
        {
            try
            {
                var rel = Path.GetRelativePath(workingDirectory, path);
                if (!Path.IsPathRooted(rel) && rel != ".."
                    && !rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                    && !rel.StartsWith("../", StringComparison.Ordinal))
                {
                    return rel.Replace('\\', '/');
                }
            }
            catch (ArgumentException)
            {
            }
        }
        return path.Replace('\\', '/');
    }

    private static string SanitizeFilePart(string value)
    {
        var sb = new StringBuilder();
        foreach (var c in value)
        {
            if (sb.Length >= 32) break;
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_');
        }
        return sb.Length == 0 ? "agent" : sb.ToString();
    }

    private static async Task WriteAtomicAsync(string path, string content, CancellationToken ct)
    {
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(temp, content, new UTF8Encoding(false), ct).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static string Cut(string text, int max)
    {
        if (text.Length <= max) return text;
        var n = max;
        if (n > 0 && char.IsHighSurrogate(text[n - 1])) n--;
        return text[..n] + "…";
    }

    private static string OneLine(string text) =>
        string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private static string Quote(string text)
    {
        var lines = text.ReplaceLineEndings("\n").TrimEnd().Split('\n');
        return string.Join('\n', lines.Select(l => l.Length == 0 ? ">" : "> " + l));
    }

    private static string Fence(string body)
    {
        var longest = 0;
        var run = 0;
        foreach (var c in body)
        {
            run = c == '`' ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }
        var fence = new string('`', Math.Max(3, longest + 1));
        return $"{fence}\n{body.TrimEnd()}\n{fence}";
    }

    private sealed record Strings(
        string Title,
        string HeaderSummary,
        string Instruction,
        string Goal,
        string Files,
        string WorkspaceState,
        string CollabState,
        string Conversation,
        string User,
        string Assistant,
        string Omitted,
        string FullNote);

    private static readonly Strings English = new(
        "In-Session Agent Handoff",
        "Switched from **{0}** to **{1}** in session \"{2}\" (`{3}`).",
        "You (`{1}`) are taking over an active conversation previously handled by `{0}` in the same Octopus session (\"{2}\", workspace `{3}`). " +
        "Use the handoff context below to maintain continuity, do NOT redo completed work, verify files on disk before relying on claims, " +
        "and directly fulfill the user's message that immediately follows this block.",
        "Original Goal",
        "Files Modified So Far",
        "Current Workspace State",
        "Active Collaboration Context",
        "Recent Conversation",
        "User",
        "Assistant",
        "({0} earlier entries omitted.)",
        "Full handoff transcript saved at: `{0}`");

    private static readonly Strings EnglishDelta = new(
        "Return-to-Agent Delta Sync",
        "Resumed **{1}** in session \"{2}\" (`{3}`) after **{0}** handled interim work.",
        "You (`{1}`) are resuming your own earlier session in Octopus (\"{2}\", workspace `{3}`). " +
        "While you were away, `{0}` handled the interim turns and file changes summarized below. " +
        "Absorb this delta without redoing completed work, verify files on disk before relying on claims, " +
        "and directly fulfill the user's message that immediately follows this block.",
        "Original Goal",
        "Files Modified While You Were Away",
        "Current Workspace State",
        "Active Collaboration Context",
        "Interim Conversation Since Your Last Turn",
        "User",
        "Assistant",
        "({0} earlier interim entries omitted.)",
        "Full interim transcript saved at: `{0}`");

    private static readonly Strings Chinese = new(
        "会话内智能体交接",
        "在会话“{2}”（`{3}`）中，已从 **{0}** 切换至 **{1}**。",
        "你（`{1}`）正在同一 Octopus 会话（“{2}”，工作区 `{3}`）中接管此前由 `{0}` 处理的对话。" +
        "请阅读下面的交接上下文以保持连续性：不要重做已完成的工作，依赖文件内容前请先核对磁盘现状，并直接回应紧随此块之后的用户最新消息。",
        "初始目标",
        "已改动的文件",
        "当前工作区状态",
        "当前协作上下文",
        "近期对话记录",
        "用户",
        "助手",
        "（已省略更早的 {0} 条记录。）",
        "完整交接记录已保存至：`{0}`");

    private static readonly Strings ChineseDelta = new(
        "返回原智能体 · 增量上下文同步",
        "在会话“{2}”（`{3}`）中已恢复 **{1}**，同步此前 **{0}** 接手期间的增量进展。",
        "你（`{1}`）正在恢复本 Octopus 会话（“{2}”，工作区 `{3}`）中此前由你主导的原会话。" +
        "在你离开期间，`{0}` 接手完成了下面记录的增量工作。请吸收这些增量变更（不要重做已完成工作），依赖文件内容前请先核对磁盘现状，并直接回应紧随此块之后的用户最新消息。",
        "初始目标",
        "离开期间改动的文件",
        "当前工作区状态",
        "当前协作上下文",
        "离开期间的增量对话记录",
        "用户",
        "助手",
        "（已省略更早的 {0} 条增量记录。）",
        "完整增量记录已保存至：`{0}`");

    private static readonly Strings EnglishFork = new(
        "Forked Conversation Context",
        "Forked from an earlier turn of session \"{2}\" (`{3}`) handled by **{0}**.",
        "This Octopus session (\"{2}\", workspace `{3}`) was forked from an earlier turn of an existing conversation. " +
        "The turns below are the exact history kept up to the fork point; anything that happened later in the original conversation is intentionally excluded. " +
        "Continue from this branch point, verify files on disk before relying on earlier claims, and directly fulfill the user's message that immediately follows this block.",
        "Original Goal",
        "Files Modified Before Fork",
        "Current Workspace State",
        "Active Collaboration Context",
        "Conversation Up to Fork Point",
        "User",
        "Assistant",
        "({0} earlier entries omitted.)",
        "Full forked transcript saved at: `{0}`");

    private static readonly Strings ChineseFork = new(
        "分叉会话上下文",
        "从原会话“{2}”（`{3}`，由 **{0}** 处理）的指定对话节点分叉出新会话。",
        "当前 Octopus 会话（“{2}”，工作区 `{3}`）是从原对话的某个历史节点分叉出来的新分支。" +
        "下面仅保留了分叉点之前的对话上下文（原会话中该节点之后的内容已被刻意排除）。" +
        "请从该分叉点继续推进，依赖文件内容前先核对磁盘现状，并直接回应紧随此块之后的用户最新消息。",
        "初始目标",
        "分叉前已改动的文件",
        "当前工作区状态",
        "当前协作上下文",
        "分叉点之前的对话记录",
        "用户",
        "助手",
        "（已省略更早的 {0} 条记录。）",
        "完整分叉记录已保存至：`{0}`");
}
