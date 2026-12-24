using System.Text.RegularExpressions;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Files;

/// <summary>Verification signal surfaced at the top of <see cref="ChangesPage"/> (Phase 5 Step 5C: Proof-First Review).</summary>
public enum ChangeVerificationStatus
{
    NotRun,
    Running,
    Passed,
    Failed,
}

/// <summary>An added or modified visual file (screenshot, diagram, asset) in the current git change set.</summary>
public sealed record ChangeVisualArtifact(
    string Name,
    string RelativePath,
    string FullPath,
    bool IsAdded,
    RemoteChange Change);

/// <summary>Proof-First verification evidence assembled from the project's recent Agent session and changed files.</summary>
public sealed record ChangeProofEvidence(
    ChangeVerificationStatus Status,
    string? CommandLabel,
    string? SummaryDetail,
    string? AgentIntentSummary,
    IReadOnlyList<ChangeVisualArtifact> VisualArtifacts)
{
    public static ChangeProofEvidence Empty { get; } = new(ChangeVerificationStatus.NotRun, null, null, null, []);
}

/// <summary>
/// Pure analyzer that extracts Proof-First review evidence for <see cref="ChangesViewModel"/> without requiring
/// breaking Host protocol changes: parses test/build verification runs and concise intent summaries from the
/// project's latest ACP conversation, and collects added/modified image artifacts from git status.
/// </summary>
public static partial class ChangeProofAnalyzer
{
    private const int MaxVisualArtifacts = 8;
    private const int MaxIntentChars = 140;

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp",
    };

    /// <summary>Collects non-deleted visual image artifacts from <paramref name="changes"/>, prioritizing newly added screenshots.</summary>
    public static IReadOnlyList<ChangeVisualArtifact> ExtractVisualArtifacts(IReadOnlyList<RemoteChange> changes)
    {
        if (changes.Count == 0) return [];
        List<ChangeVisualArtifact> artifacts = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        foreach (var change in changes)
        {
            if (change.IsDirectory || change.Kind == RemoteChangeKind.Deleted) continue;
            var ext = Path.GetExtension(change.Path);
            if (string.IsNullOrEmpty(ext) || !ImageExtensions.Contains(ext)) continue;
            if (!seen.Add(change.FullPath)) continue;

            var name = Path.GetFileName(change.Path);
            if (string.IsNullOrWhiteSpace(name)) name = change.Path;
            var isAdded = change.Kind is RemoteChangeKind.Added or RemoteChangeKind.Untracked;
            artifacts.Add(new ChangeVisualArtifact(name, change.Path, change.FullPath, isAdded, change));
        }

        return artifacts
            .OrderByDescending(static a => a.IsAdded)
            .ThenBy(static a => a.Name, StringComparer.OrdinalIgnoreCase)
            .Take(MaxVisualArtifacts)
            .ToArray();
    }

    /// <summary>Analyzes recent conversation entries and git changes to produce Proof-First verification evidence.</summary>
    public static ChangeProofEvidence AnalyzeConversation(
        IReadOnlyList<ConversationEntry> entries,
        IReadOnlyList<RemoteChange> changes)
    {
        var visuals = ExtractVisualArtifacts(changes);
        if (entries.Count == 0)
        {
            return new ChangeProofEvidence(ChangeVerificationStatus.NotRun, null, null, null, visuals);
        }

        string? intentSummary = null;
        ConversationTool? latestVerificationTool = null;

        for (var i = entries.Count - 1; i >= 0; i--)
        {
            if (entries[i] is not ConversationAssistantEntry assistant) continue;

            if (intentSummary is null)
            {
                intentSummary = ExtractIntentSummary(assistant);
            }

            if (latestVerificationTool is null)
            {
                latestVerificationTool = FindLatestVerificationTool(assistant);
            }

            if (intentSummary is not null && latestVerificationTool is not null) break;
        }

        if (latestVerificationTool is null)
        {
            return new ChangeProofEvidence(ChangeVerificationStatus.NotRun, null, null, intentSummary, visuals);
        }

        var (status, commandLabel, detail) = ClassifyVerificationTool(latestVerificationTool);
        return new ChangeProofEvidence(status, commandLabel, detail, intentSummary, visuals);
    }

    internal static (ChangeVerificationStatus Status, string CommandLabel, string? Detail) ClassifyVerificationTool(ConversationTool tool)
    {
        var commandText = !string.IsNullOrWhiteSpace(tool.Command) ? tool.Command! : tool.Title;
        var label = ShortenCommandLabel(commandText);
        var output = tool.Output ?? "";

        if (tool.IsRunning)
        {
            return (ChangeVerificationStatus.Running, label, null);
        }

        var parsedDetail = ParseVerificationOutputSummary(output);
        var failedByOutput = ContainsHardFailureSignal(output);
        var failed = tool.IsFailed || tool.HasExitCode || failedByOutput;

        if (failed)
        {
            if (parsedDetail is null && tool.ExitCode is { } code and not 0)
            {
                parsedDetail = $"exit {code}";
            }
            return (ChangeVerificationStatus.Failed, label, parsedDetail);
        }

        return (ChangeVerificationStatus.Passed, label, parsedDetail);
    }

    internal static bool IsVerificationCommand(string? commandOrTitle)
    {
        if (string.IsNullOrWhiteSpace(commandOrTitle)) return false;
        return VerificationCommandRegex().IsMatch(commandOrTitle);
    }

    internal static string? ParseVerificationOutputSummary(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;

        // 1. dotnet test / VSTest summary: "Passed! - Failed: 0, Passed: 441, Skipped: 0, Total: 441"
        var dotnetMatch = DotnetTestSummaryRegex().Match(output);
        if (dotnetMatch.Success)
        {
            var failed = dotnetMatch.Groups["failed"].Value;
            var passed = dotnetMatch.Groups["passed"].Value;
            return $"{passed} passed · {failed} failed";
        }

        // 2. pytest / jest / vitest / playwright summary: "42 passed", "3 failed, 19 passed"
        var passedMatch = GenericPassedRegex().Match(output);
        var failedMatch = GenericFailedRegex().Match(output);
        if (passedMatch.Success || failedMatch.Success)
        {
            if (passedMatch.Success && failedMatch.Success)
            {
                return $"{passedMatch.Groups["n"].Value} passed · {failedMatch.Groups["n"].Value} failed";
            }
            if (failedMatch.Success)
            {
                return $"{failedMatch.Groups["n"].Value} failed";
            }
            return $"{passedMatch.Groups["n"].Value} passed";
        }

        // 3. dotnet build / MSBuild summary: "0 Error(s)" or "0 个错误"
        var buildErrorMatch = BuildErrorsRegex().Match(output);
        if (buildErrorMatch.Success)
        {
            var errCount = buildErrorMatch.Groups["n"].Value;
            return errCount == "0" ? "0 errors" : $"{errCount} errors";
        }

        return null;
    }

    private static bool ContainsHardFailureSignal(string output)
    {
        if (string.IsNullOrWhiteSpace(output)) return false;
        var dotnetMatch = DotnetTestSummaryRegex().Match(output);
        if (dotnetMatch.Success && int.TryParse(dotnetMatch.Groups["failed"].Value, out var f) && f > 0)
        {
            return true;
        }
        var failedMatch = GenericFailedRegex().Match(output);
        if (failedMatch.Success && int.TryParse(failedMatch.Groups["n"].Value, out var gf) && gf > 0)
        {
            return true;
        }
        return false;
    }

    private static ConversationTool? FindLatestVerificationTool(ConversationAssistantEntry assistant)
    {
        // Check Tools collection first (populated for both ACP 1.x and 2.x).
        for (var i = assistant.Tools.Count - 1; i >= 0; i--)
        {
            var tool = assistant.Tools[i];
            if (IsVerificationTool(tool)) return tool;
        }

        // Fallback: scan WorkSteps in reverse order.
        for (var i = assistant.WorkSteps.Count - 1; i >= 0; i--)
        {
            var step = assistant.WorkSteps[i];
            if (step.Tool is { } tool && IsVerificationTool(tool)) return tool;
        }

        return null;
    }

    private static bool IsVerificationTool(ConversationTool tool)
    {
        var text = !string.IsNullOrWhiteSpace(tool.Command) ? tool.Command : tool.Title;
        return (tool.IsExecute || !string.IsNullOrWhiteSpace(tool.Command)) && IsVerificationCommand(text);
    }

    private static string? ExtractIntentSummary(ConversationAssistantEntry assistant)
    {
        string? raw = null;
        if (assistant.Segments.Count > 0)
        {
            for (var i = assistant.Segments.Count - 1; i >= 0; i--)
            {
                if (assistant.Segments[i] is ConversationMarkdownSegment md && !string.IsNullOrWhiteSpace(md.Text))
                {
                    raw = md.Text;
                    break;
                }
            }
        }
        if (string.IsNullOrWhiteSpace(raw))
        {
            raw = assistant.Text;
        }
        if (string.IsNullOrWhiteSpace(raw)) return null;

        // Strip fenced code blocks and markdown decorations into a clean 1-2 line summary.
        var withoutFences = CodeFenceRegex().Replace(raw, " ");
        var lines = withoutFences
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static l => MarkdownPrefixRegex().Replace(l, "").Trim())
            .Where(static l => l.Length > 0 && !l.StartsWith('|'))
            .Take(2);

        var joined = WhitespaceRegex().Replace(string.Join(" ", lines), " ").Trim();
        if (joined.Length == 0) return null;
        return joined.Length <= MaxIntentChars ? joined : joined[..(MaxIntentChars - 1)].TrimEnd() + "…";
    }

    private static string ShortenCommandLabel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "check";
        var single = WhitespaceRegex().Replace(raw.Trim(), " ");
        // If chained with "cd ... && dotnet test ...", focus on the verification command segment.
        var parts = single.Split("&&", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var part in parts.Reverse())
        {
            if (IsVerificationCommand(part))
            {
                single = part;
                break;
            }
        }
        return single.Length <= 42 ? single : single[..41].TrimEnd() + "…";
    }

    [GeneratedRegex(@"\b(dotnet\s+(test|build)|pytest|vitest|jest|playwright|cargo\s+(test|check|build)|go\s+test|xcodebuild\s+test|swift\s+test|(npm|pnpm|yarn|bun)\s+(run\s+)?(test|build|check|lint|typecheck)|(\./)?gradlew?\s+\S*test|mvn\s+test|unittest|make\s+test)\b", RegexOptions.IgnoreCase)]
    private static partial Regex VerificationCommandRegex();

    [GeneratedRegex(@"Failed:\s*(?<failed>\d+)\s*,\s*Passed:\s*(?<passed>\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex DotnetTestSummaryRegex();

    [GeneratedRegex(@"\b(?<n>\d+)\s+passed\b", RegexOptions.IgnoreCase)]
    private static partial Regex GenericPassedRegex();

    [GeneratedRegex(@"\b(?<n>\d+)\s+failed\b", RegexOptions.IgnoreCase)]
    private static partial Regex GenericFailedRegex();

    [GeneratedRegex(@"\b(?<n>\d+)\s*(?:Error\(s\)|个错误|errors?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex BuildErrorsRegex();

    [GeneratedRegex(@"```[\s\S]*?```", RegexOptions.Multiline)]
    private static partial Regex CodeFenceRegex();

    [GeneratedRegex(@"^([#>*\-•]+|\d+\.)\s*")]
    private static partial Regex MarkdownPrefixRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}
