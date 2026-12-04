using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Acp.Protocol;
using Octopus.Agents.Sessions;
using Octopus.App.Common;
using Octopus.App.Explorer.Sessions;
using Octopus.App.Localization;

namespace Octopus.App.AgentGui;

/// <summary>Scope filter for the ACP session history panel.</summary>
public enum SessionHistoryScope
{
    /// <summary>Only sessions belonging to the current working directory / worktree.</summary>
    Workspace,
    /// <summary>Sessions belonging to any workspace of the current project (root, worktrees, relocated paths, merged peers).</summary>
    Project,
    /// <summary>All sessions returned by the agent or local history index across every workspace.</summary>
    All,
}

/// <summary>Sort order for sessions in the ACP session history panel.</summary>
public enum SessionHistorySortMode
{
    /// <summary>Most recently updated first (default).</summary>
    UpdatedDesc,
    /// <summary>Alphabetical by resolved title (real titles before untitled fallbacks).</summary>
    TitleAsc,
    /// <summary>Highest message count first, then most recently updated.</summary>
    MessagesDesc,
}

/// <summary>Pure helper functions for session title normalization, opaque ID detection, filtering, sorting, and grouping.</summary>
public static class SessionHistoryMetadataHelper
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsMacOS() || OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsMacOS() || OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    private static readonly string[] OpaqueIdPrefixes =
    [
        "sess_", "sess-", "ses_", "ses-", "session_", "session-",
        "conv_", "conv-", "thread_", "thread-", "chat_", "chat-",
        "rollout-",
    ];

    /// <summary>
    /// Returns true when <paramref name="title"/> is empty, equals <paramref name="sessionId"/>, or looks like a raw
    /// UUID, timestamp-UUID filename stem, or opaque machine identifier rather than a human-readable title.
    /// </summary>
    public static bool LooksLikeOpaqueSessionId(string? title, string? sessionId = null)
    {
        if (string.IsNullOrWhiteSpace(title)) return true;
        var trimmed = title.Trim();
        if (!string.IsNullOrWhiteSpace(sessionId)
            && string.Equals(trimmed, sessionId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (Guid.TryParse(trimmed, out _)) return true;

        // If it contains whitespace, treat it as human-authored text.
        for (var i = 0; i < trimmed.Length; i++)
        {
            if (char.IsWhiteSpace(trimmed[i])) return false;
        }

        // Timestamp + UUID stem (e.g. 2026-12-03T18-58-00-000Z_01a23b7e-a676-7090-bf07-024c8ad7f855).
        var underscore = trimmed.LastIndexOf('_');
        if (underscore >= 8 && underscore < trimmed.Length - 1)
        {
            var suffix = trimmed[(underscore + 1)..];
            if (Guid.TryParse(suffix, out _)) return true;
        }

        // Known machine prefixes followed by a GUID, pure digits, pure hex, or single-segment ULID/random token.
        // Multi-word kebab/snake-case human titles like "chat-issue-123" or "session-history-fix" are preserved.
        foreach (var prefix in OpaqueIdPrefixes)
        {
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && trimmed.Length >= prefix.Length + 6)
            {
                var rest = trimmed[prefix.Length..];
                if (IsOpaqueIdSuffix(rest)) return true;
            }
        }

        // Pure hex (with optional dashes, >= 16 hex chars and at least one digit), e.g. SHA/MD5/dashless UUID.
        if (IsPureHexIdentifier(trimmed, minHexChars: 16)) return true;

        // Single continuous alphanumeric ULID/NanoID/base62 identifier (>= 20 chars, NO '-' or '_', mixed digits + letters).
        if (trimmed.Length >= 20 && IsContinuousOpaqueToken(trimmed)) return true;

        return false;
    }

    private static bool IsOpaqueIdSuffix(string value)
    {
        if (value.Length == 0) return false;
        if (Guid.TryParse(value, out _)) return true;
        if (IsPureDigits(value, minLength: 6)) return true;
        if (IsPureHexIdentifier(value, minHexChars: 8)) return true;
        // Single-segment random ID (no '-' or '_', >= 10 chars, mixed digits and letters).
        if (value.Length >= 10 && IsContinuousOpaqueToken(value)) return true;
        return false;
    }

    private static bool IsPureDigits(string value, int minLength)
    {
        if (value.Length < minLength) return false;
        for (var i = 0; i < value.Length; i++)
        {
            if (!char.IsAsciiDigit(value[i])) return false;
        }
        return true;
    }

    private static bool IsPureHexIdentifier(string value, int minHexChars)
    {
        var hexCount = 0;
        var hasDigit = false;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '-') continue;
            if (!char.IsAsciiHexDigit(c)) return false;
            hexCount++;
            if (char.IsAsciiDigit(c)) hasDigit = true;
        }
        return hexCount >= minHexChars && hasDigit;
    }

    private static bool IsContinuousOpaqueToken(string value)
    {
        var hasDigit = false;
        var hasLetter = false;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (char.IsAsciiDigit(c)) hasDigit = true;
            else if (char.IsAsciiLetter(c)) hasLetter = true;
            else return false;
        }
        return hasDigit && hasLetter;
    }

    /// <summary>Formats a compact scannable short identifier from a full session ID (e.g. first 8 chars of a UUID).</summary>
    public static string ShortenSessionId(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return "";
        var trimmed = sessionId.Trim();
        var underscore = trimmed.LastIndexOf('_');
        if (underscore >= 8 && underscore < trimmed.Length - 1)
        {
            var suffix = trimmed[(underscore + 1)..];
            if (Guid.TryParse(suffix, out _))
            {
                trimmed = suffix;
            }
        }
        return trimmed.Length <= 10 ? trimmed : trimmed[..8];
    }

    /// <summary>Collapses multiline text into a single displayable line capped at <paramref name="maxLength"/> chars.</summary>
    public static string? CleanSingleLine(string? text, int maxLength = 160)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var sb = new StringBuilder(Math.Min(text.Length, maxLength + 2));
        var pendingSpace = false;
        var truncated = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                pendingSpace = sb.Length > 0;
                continue;
            }
            if (sb.Length >= maxLength)
            {
                truncated = true;
                break;
            }
            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
                if (sb.Length >= maxLength)
                {
                    truncated = true;
                    break;
                }
            }
            sb.Append(ch);
        }
        if (sb.Length == 0) return null;
        if (!truncated) return sb.ToString();

        var cut = Math.Min(sb.Length, maxLength);
        if (cut > 0 && char.IsHighSurrogate(sb[cut - 1])) cut--;
        return sb.ToString(0, cut).TrimEnd() + "…";
    }

    /// <summary>Formats a summary line with optional localized speaker prefix (<c>Agent: ...</c> / <c>代理: ...</c>).</summary>
    public static string FormatSummaryPreview(string? summary, string? role)
    {
        var cleaned = CleanSingleLine(summary, 160);
        if (cleaned is null) return "";
        if (string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase))
        {
            if (cleaned.StartsWith("Agent:", StringComparison.OrdinalIgnoreCase)
                || cleaned.StartsWith("代理:", StringComparison.Ordinal)
                || cleaned.StartsWith("代理：", StringComparison.Ordinal))
            {
                return cleaned;
            }
            return AppLangResources.Format(AppLangResourceKind.AgentGuiSessionHistoryAssistantPrefix, cleaned);
        }
        if (string.Equals(role, "user", StringComparison.OrdinalIgnoreCase))
        {
            if (cleaned.StartsWith("You:", StringComparison.OrdinalIgnoreCase)
                || cleaned.StartsWith("用户:", StringComparison.Ordinal)
                || cleaned.StartsWith("用户：", StringComparison.Ordinal))
            {
                return cleaned;
            }
            return AppLangResources.Format(AppLangResourceKind.AgentGuiSessionHistoryUserPrefix, cleaned);
        }
        return cleaned;
    }

    /// <summary>Formats a timestamp as a localized relative time string, clamping future clock skew to "just now".</summary>
    public static string FormatRelativeTime(DateTimeOffset? timestamp, DateTimeOffset now)
    {
        if (timestamp is not { } dt) return "";
        var effectiveNow = now < dt ? dt : now;
        return RelativeTime.Format(dt, effectiveNow);
    }

    /// <summary>Normalizes a directory path for cross-platform equality and grouping.</summary>
    public static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var trimmed = path.Trim();
        if (OperatingSystem.IsWindows())
        {
            trimmed = trimmed.Replace('/', '\\');
        }
        if (trimmed.Length <= 1) return trimmed;
        var withoutTrailing = trimmed.TrimEnd('/', '\\');
        if (withoutTrailing.Length == 0) return trimmed[..1];
        // Preserve Windows drive root like "C:\".
        if (OperatingSystem.IsWindows() && withoutTrailing.Length == 2 && withoutTrailing[1] == ':')
        {
            return withoutTrailing + "\\";
        }
        return withoutTrailing;
    }

    /// <summary>Extracts a human-readable leaf folder name from a workspace path.</summary>
    public static string WorkspaceDisplayName(string? cwd)
    {
        var normalized = NormalizePath(cwd);
        if (normalized.Length == 0)
        {
            return AppLangResources.Get(AppLangResourceKind.AgentGuiSessionHistoryOtherWorkspace);
        }
        var name = Path.GetFileName(normalized.TrimEnd('/', '\\'));
        return string.IsNullOrWhiteSpace(name) ? normalized : name;
    }

    /// <summary>Returns true when <paramref name="a"/> and <paramref name="b"/> refer to the same directory.</summary>
    public static bool PathsEqual(string? a, string? b)
    {
        var na = NormalizePath(a);
        var nb = NormalizePath(b);
        return na.Length > 0 && string.Equals(na, nb, PathComparison);
    }

    /// <summary>Returns true when <paramref name="candidateCwd"/> matches or is nested inside any of <paramref name="projectRoots"/>.</summary>
    public static bool IsPathInProject(string? candidateCwd, IReadOnlyCollection<string> projectRoots)
    {
        var candidate = NormalizePath(candidateCwd);
        if (candidate.Length == 0 || projectRoots.Count == 0) return false;
        foreach (var rawRoot in projectRoots)
        {
            var root = NormalizePath(rawRoot);
            if (root.Length == 0) continue;
            if (string.Equals(candidate, root, PathComparison)) return true;
            if (candidate.StartsWith(root, PathComparison)
                && candidate.Length > root.Length
                && (candidate[root.Length] == '/' || candidate[root.Length] == '\\' || root[^1] is '/' or '\\'))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Case-insensitive multi-token search across title, summary, model, workspace, branch, agent, and session ID.</summary>
    public static bool MatchesSearch(AcpSessionListEntryViewModel entry, string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        var tokens = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0) return true;

        foreach (var token in tokens)
        {
            var matched =
                Contains(entry.Title, token)
                || Contains(entry.Summary, token)
                || Contains(entry.Model, token)
                || Contains(entry.ModelDisplay, token)
                || Contains(entry.WorkspaceName, token)
                || Contains(entry.Cwd, token)
                || Contains(entry.GitBranch, token)
                || Contains(entry.AgentName, token)
                || Contains(entry.AgentId, token)
                || Contains(entry.SessionId, token);
            if (!matched) return false;
        }
        return true;
    }

    /// <summary>Sorts session entries according to <paramref name="sortMode"/>.</summary>
    public static List<AcpSessionListEntryViewModel> SortEntries(
        IEnumerable<AcpSessionListEntryViewModel> entries,
        SessionHistorySortMode sortMode)
    {
        var list = entries.ToList();
        list.Sort((a, b) => sortMode switch
        {
            SessionHistorySortMode.TitleAsc => CompareTitleAsc(a, b),
            SessionHistorySortMode.MessagesDesc => CompareMessagesDesc(a, b),
            _ => CompareUpdatedDesc(a, b),
        });
        return list;
    }

    /// <summary>Groups sorted entries by normalized workspace directory, placing the current workspace first.</summary>
    public static List<AcpSessionWorkspaceGroupViewModel> GroupByWorkspace(
        IReadOnlyList<AcpSessionListEntryViewModel> sortedEntries,
        string? currentWorkingDirectory,
        IReadOnlyDictionary<string, bool>? expandedStates = null,
        Action<string, bool>? onExpandedChanged = null)
    {
        var currentKey = NormalizePath(currentWorkingDirectory);
        var buckets = new Dictionary<string, List<AcpSessionListEntryViewModel>>(PathComparer);
        var displayPaths = new Dictionary<string, string?>(PathComparer);

        foreach (var entry in sortedEntries)
        {
            var key = NormalizePath(entry.Cwd);
            if (!buckets.TryGetValue(key, out var list))
            {
                list = [];
                buckets[key] = list;
                displayPaths[key] = string.IsNullOrWhiteSpace(entry.Cwd) ? null : entry.Cwd;
            }
            list.Add(entry);
        }

        var orderedKeys = buckets.Keys.ToList();
        orderedKeys.Sort((a, b) =>
        {
            var aCurrent = currentKey.Length > 0 && string.Equals(a, currentKey, PathComparison);
            var bCurrent = currentKey.Length > 0 && string.Equals(b, currentKey, PathComparison);
            if (aCurrent != bCurrent) return aCurrent ? -1 : 1;

            // Keep unnamed/other workspace last.
            var aEmpty = a.Length == 0;
            var bEmpty = b.Length == 0;
            if (aEmpty != bEmpty) return aEmpty ? 1 : -1;

            var aLatest = LatestTimestamp(buckets[a]);
            var bLatest = LatestTimestamp(buckets[b]);
            var byTime = Nullable.Compare(bLatest, aLatest);
            if (byTime != 0) return byTime;

            var byName = StringComparer.CurrentCultureIgnoreCase.Compare(
                WorkspaceDisplayName(displayPaths[a]),
                WorkspaceDisplayName(displayPaths[b]));
            if (byName != 0) return byName;

            return PathComparer.Compare(a, b);
        });

        var groups = new List<AcpSessionWorkspaceGroupViewModel>(orderedKeys.Count);
        foreach (var key in orderedKeys)
        {
            var rawPath = displayPaths[key];
            var isCurrentWs = currentKey.Length > 0 && string.Equals(key, currentKey, PathComparison);
            var isExpanded = expandedStates is null || !expandedStates.TryGetValue(key, out var saved) || saved;
            groups.Add(new AcpSessionWorkspaceGroupViewModel(
                workspaceKey: key,
                workspaceName: WorkspaceDisplayName(rawPath),
                workspacePath: rawPath,
                isCurrentWorkspace: isCurrentWs,
                sessions: buckets[key],
                isExpanded: isExpanded,
                onExpandedChanged: onExpandedChanged));
        }
        return groups;
    }

    private static DateTimeOffset? LatestTimestamp(List<AcpSessionListEntryViewModel> entries)
    {
        DateTimeOffset? best = null;
        foreach (var e in entries)
        {
            if (e.UpdatedAt is { } dt && (best is null || dt > best.Value))
            {
                best = dt;
            }
        }
        return best;
    }

    private static int CompareUpdatedDesc(AcpSessionListEntryViewModel a, AcpSessionListEntryViewModel b)
    {
        var byTime = Nullable.Compare(b.UpdatedAt, a.UpdatedAt);
        if (byTime != 0) return byTime;
        if (a.IsCurrent != b.IsCurrent) return a.IsCurrent ? -1 : 1;
        var byTitle = StringComparer.CurrentCultureIgnoreCase.Compare(a.Title, b.Title);
        if (byTitle != 0) return byTitle;
        return StringComparer.Ordinal.Compare(a.SessionId, b.SessionId);
    }

    private static int CompareTitleAsc(AcpSessionListEntryViewModel a, AcpSessionListEntryViewModel b)
    {
        if (a.HasFallbackTitle != b.HasFallbackTitle) return a.HasFallbackTitle ? 1 : -1;
        var byTitle = StringComparer.CurrentCultureIgnoreCase.Compare(a.Title, b.Title);
        if (byTitle != 0) return byTitle;
        return CompareUpdatedDesc(a, b);
    }

    private static int CompareMessagesDesc(AcpSessionListEntryViewModel a, AcpSessionListEntryViewModel b)
    {
        var byCount = (b.MessageCount ?? -1).CompareTo(a.MessageCount ?? -1);
        if (byCount != 0) return byCount;
        return CompareUpdatedDesc(a, b);
    }

    private static bool Contains(string? haystack, string needle) =>
        !string.IsNullOrEmpty(haystack) && haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);
}

/// <summary>One ACP saved session card shown in the upgraded session history panel.</summary>
public sealed partial class AcpSessionListEntryViewModel : ObservableObject
{
    private readonly Func<string, Task> _onLoad;
    private readonly Func<string, Task> _onDelete;
    private readonly Action<string>? _onCopyText;

    private string? _rawTitle;
    private string? _summary;
    private string? _summaryRole;
    private string? _model;
    private int? _messageCount;
    private string? _gitBranch;
    private string? _cwd;
    private DateTimeOffset? _updatedAt;
    private DateTimeOffset _referenceNow;
    private int _copyFeedbackVersion;

    public AcpSessionListEntryViewModel(
        AcpSessionInfo info,
        bool isCurrent,
        bool canDelete,
        Func<string, Task> onLoad,
        Func<string, Task> onDelete,
        string agentId = "",
        string agentName = "",
        string? fallbackCwd = null,
        DateTimeOffset? now = null,
        Action<string>? onCopyText = null)
    {
        _onLoad = onLoad;
        _onDelete = onDelete;
        _onCopyText = onCopyText;

        SessionId = info.SessionId;
        ShortSessionId = SessionHistoryMetadataHelper.ShortenSessionId(info.SessionId);
        AgentId = agentId;
        AgentName = string.IsNullOrWhiteSpace(agentName) ? agentId : agentName;
        IsCurrent = isCurrent;
        CanDelete = canDelete && !isCurrent;

        _rawTitle = SessionHistoryMetadataHelper.LooksLikeOpaqueSessionId(info.Title, info.SessionId)
            ? null
            : SessionHistoryMetadataHelper.CleanSingleLine(info.Title, 140);
        _summary = SessionHistoryMetadataHelper.CleanSingleLine(info.Summary, 180);
        _summaryRole = info.SummaryRole;
        _model = string.IsNullOrWhiteSpace(info.Model) ? null : info.Model.Trim();
        _messageCount = info.MessageCount is > 0 ? info.MessageCount : null;
        _gitBranch = string.IsNullOrWhiteSpace(info.GitBranch) || info.GitBranch == "HEAD" ? null : info.GitBranch.Trim();
        _cwd = !string.IsNullOrWhiteSpace(info.Cwd) ? info.Cwd : fallbackCwd;
        _updatedAt = info.UpdatedAt ?? info.CreatedAt;
        _referenceNow = now ?? DateTimeOffset.UtcNow;

        LoadCommand = new AsyncRelayCommand(() => _onLoad(SessionId));
        DeleteCommand = new AsyncRelayCommand(() => _onDelete(SessionId));
        CopySessionIdCommand = new RelayCommand(ExecuteCopySessionId);
        CopyWorkspacePathCommand = new RelayCommand(() =>
        {
            if (!string.IsNullOrWhiteSpace(_cwd)) _onCopyText?.Invoke(_cwd!);
        });

        RecomputeDerivedProperties();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CopySessionIdTooltip))]
    public partial bool JustCopiedSessionId { get; private set; }

    public string CopySessionIdTooltip => AppLangResources.Get(
        JustCopiedSessionId
            ? AppLangResourceKind.AgentGuiSessionHistoryCopiedId
            : AppLangResourceKind.AgentGuiSessionHistoryCopyId);

    private void ExecuteCopySessionId()
    {
        _onCopyText?.Invoke(SessionId);
        var version = ++_copyFeedbackVersion;
        JustCopiedSessionId = true;
        _ = ResetCopiedFeedbackAsync(version);
    }

    private async Task ResetCopiedFeedbackAsync(int version)
    {
        try
        {
            await Task.Delay(1500).ConfigureAwait(false);
            UiContext.PostToUi(() =>
            {
                if (_copyFeedbackVersion == version)
                {
                    JustCopiedSessionId = false;
                }
            });
        }
        catch (Exception)
        {
        }
    }

    public string SessionId { get; }
    public string ShortSessionId { get; }
    public string ShortSessionIdTag => ShortSessionId.Length > 0 ? $"#{ShortSessionId}" : "";
    public string AgentId { get; }
    public string AgentName { get; }
    public bool HasAgentName => !string.IsNullOrWhiteSpace(AgentName);
    public bool IsCurrent { get; }
    public bool CanDelete { get; }

    public string Title { get; private set; } = "";
    public bool HasFallbackTitle { get; private set; }
    public bool ShowShortSessionId => HasFallbackTitle || (!HasModel && !HasMessageCount);

    public string? Summary => _summary;
    public string? SummaryRole => _summaryRole;
    public string SummaryText { get; private set; } = "";
    public bool HasSummary => !string.IsNullOrEmpty(SummaryText);

    public string? Model => _model;
    public string ModelDisplay { get; private set; } = "";
    public bool HasModel => !string.IsNullOrEmpty(ModelDisplay);

    public int? MessageCount => _messageCount;
    public string MessageCountText { get; private set; } = "";
    public bool HasMessageCount => !string.IsNullOrEmpty(MessageCountText);

    public string? GitBranch => _gitBranch;
    public bool HasGitBranch => !string.IsNullOrWhiteSpace(_gitBranch);

    public string? Cwd => _cwd;
    public bool HasCwd => !string.IsNullOrWhiteSpace(_cwd);
    public string WorkspaceName { get; private set; } = "";

    public DateTimeOffset? UpdatedAt => _updatedAt;
    public string UpdatedAtText { get; private set; } = "";
    public string ExactUpdatedAtText { get; private set; } = "";
    public bool HasUpdatedAt => !string.IsNullOrEmpty(UpdatedAtText);

    public string TooltipText { get; private set; } = "";

    public IAsyncRelayCommand LoadCommand { get; }
    public IAsyncRelayCommand DeleteCommand { get; }
    public IRelayCommand CopySessionIdCommand { get; }
    public IRelayCommand CopyWorkspacePathCommand { get; }

    /// <summary>True when this row would benefit from local session file metadata enrichment.</summary>
    public bool NeedsMetadataEnrichment =>
        HasFallbackTitle || !HasSummary || !HasMessageCount || !HasModel || !HasCwd;

    /// <summary>Applies richer metadata discovered from local session storage or Octopus records without clobbering existing human titles.</summary>
    public bool ApplyEnrichment(AgentSessionInfo local, DateTimeOffset now, bool allowOverwriteMutable = true) =>
        ApplyEnrichment(
            title: local.Title,
            summary: local.Summary,
            summaryRole: local.SummaryRole,
            messageCount: local.MessageCount > 0 ? local.MessageCount : null,
            model: local.Model,
            cwd: local.WorkingDirectory,
            gitBranch: local.GitBranch,
            updatedAt: local.UpdatedAt,
            now: now,
            allowOverwriteMutable: allowOverwriteMutable);

    /// <summary>Applies partial metadata patches and notifies bound UI controls if anything changed.</summary>
    public bool ApplyEnrichment(
        string? title = null,
        string? summary = null,
        string? summaryRole = null,
        int? messageCount = null,
        string? model = null,
        string? cwd = null,
        string? gitBranch = null,
        DateTimeOffset? updatedAt = null,
        DateTimeOffset? now = null,
        bool allowOverwriteMutable = true)
    {
        var changed = false;

        if (_rawTitle is null && !SessionHistoryMetadataHelper.LooksLikeOpaqueSessionId(title, SessionId))
        {
            var cleaned = SessionHistoryMetadataHelper.CleanSingleLine(title, 140);
            if (cleaned is not null)
            {
                _rawTitle = cleaned;
                changed = true;
            }
        }

        var canUpdateMutable = allowOverwriteMutable
            || (updatedAt is { } incomingTime && (_updatedAt is null || incomingTime >= _updatedAt.Value));

        if (!string.IsNullOrWhiteSpace(summary))
        {
            var cleaned = SessionHistoryMetadataHelper.CleanSingleLine(summary, 180);
            if (cleaned is not null
                && !string.Equals(cleaned, _rawTitle, StringComparison.Ordinal)
                && (_summary is null || (canUpdateMutable && (!string.Equals(_summary, cleaned, StringComparison.Ordinal) || !string.Equals(_summaryRole, summaryRole, StringComparison.Ordinal)))))
            {
                _summary = cleaned;
                _summaryRole = summaryRole;
                changed = true;
            }
        }

        if (messageCount is > 0 && (_messageCount is null || (canUpdateMutable && _messageCount != messageCount)))
        {
            _messageCount = messageCount;
            changed = true;
        }

        if (!string.IsNullOrWhiteSpace(model))
        {
            var trimmedModel = model.Trim();
            if (_model is null || (canUpdateMutable && !string.Equals(_model, trimmedModel, StringComparison.Ordinal)))
            {
                _model = trimmedModel;
                changed = true;
            }
        }

        if (string.IsNullOrWhiteSpace(_cwd) && !string.IsNullOrWhiteSpace(cwd))
        {
            _cwd = cwd.Trim();
            changed = true;
        }

        if (!string.IsNullOrWhiteSpace(gitBranch) && gitBranch != "HEAD")
        {
            var trimmedBranch = gitBranch.Trim();
            if (_gitBranch is null || (canUpdateMutable && !string.Equals(_gitBranch, trimmedBranch, StringComparison.Ordinal)))
            {
                _gitBranch = trimmedBranch;
                changed = true;
            }
        }

        if (updatedAt is { } dt && (_updatedAt is null || dt > _updatedAt.Value))
        {
            _updatedAt = dt;
            changed = true;
        }

        if (now is { } currentNow)
        {
            _referenceNow = currentNow;
        }

        if (changed)
        {
            RecomputeDerivedProperties();
            NotifyAllDerivedProperties();
        }
        return changed;
    }

    public void RefreshRelativeTime(DateTimeOffset now)
    {
        _referenceNow = now;
        var next = SessionHistoryMetadataHelper.FormatRelativeTime(_updatedAt, now);
        if (!string.Equals(next, UpdatedAtText, StringComparison.Ordinal))
        {
            UpdatedAtText = next;
            OnPropertyChanged(nameof(UpdatedAtText));
        }
    }

    private void RecomputeDerivedProperties()
    {
        HasFallbackTitle = _rawTitle is null;
        Title = _rawTitle ?? AppLangResources.Get(AppLangResourceKind.AgentGuiSessionHistoryUntitled);
        SummaryText = SessionHistoryMetadataHelper.FormatSummaryPreview(_summary, _summaryRole);
        ModelDisplay = SessionRowViewModel.ModelText(_model) ?? "";
        MessageCountText = _messageCount is > 0
            ? AppLangResources.Format(AppLangResourceKind.AgentGuiSessionHistoryMessageCount, _messageCount.Value)
            : "";
        WorkspaceName = SessionHistoryMetadataHelper.WorkspaceDisplayName(_cwd);
        UpdatedAtText = SessionHistoryMetadataHelper.FormatRelativeTime(_updatedAt, _referenceNow);
        ExactUpdatedAtText = _updatedAt?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) ?? "";

        var tipLines = new List<string>(5) { Title };
        if (HasSummary) tipLines.Add(SummaryText);
        if (HasCwd) tipLines.Add(_cwd!);
        if (HasModel) tipLines.Add(_model!);
        if (!string.IsNullOrEmpty(ExactUpdatedAtText)) tipLines.Add(ExactUpdatedAtText);
        tipLines.Add(SessionId);
        TooltipText = string.Join("\n", tipLines);
    }

    private void NotifyAllDerivedProperties()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(HasFallbackTitle));
        OnPropertyChanged(nameof(ShowShortSessionId));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(SummaryRole));
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(HasSummary));
        OnPropertyChanged(nameof(Model));
        OnPropertyChanged(nameof(ModelDisplay));
        OnPropertyChanged(nameof(HasModel));
        OnPropertyChanged(nameof(MessageCount));
        OnPropertyChanged(nameof(MessageCountText));
        OnPropertyChanged(nameof(HasMessageCount));
        OnPropertyChanged(nameof(GitBranch));
        OnPropertyChanged(nameof(HasGitBranch));
        OnPropertyChanged(nameof(Cwd));
        OnPropertyChanged(nameof(HasCwd));
        OnPropertyChanged(nameof(WorkspaceName));
        OnPropertyChanged(nameof(UpdatedAt));
        OnPropertyChanged(nameof(UpdatedAtText));
        OnPropertyChanged(nameof(ExactUpdatedAtText));
        OnPropertyChanged(nameof(HasUpdatedAt));
        OnPropertyChanged(nameof(TooltipText));
    }
}

/// <summary>Collapsible workspace group shown in the ACP session history list (e.g. <c>cit.api (71)</c>).</summary>
public sealed partial class AcpSessionWorkspaceGroupViewModel : ObservableObject
{
    private readonly Action<string, bool>? _onExpandedChanged;

    public AcpSessionWorkspaceGroupViewModel(
        string workspaceKey,
        string workspaceName,
        string? workspacePath,
        bool isCurrentWorkspace,
        IReadOnlyList<AcpSessionListEntryViewModel> sessions,
        bool isExpanded = true,
        Action<string, bool>? onExpandedChanged = null)
    {
        WorkspaceKey = workspaceKey;
        WorkspaceName = workspaceName;
        WorkspacePath = workspacePath;
        IsCurrentWorkspace = isCurrentWorkspace;
        _onExpandedChanged = onExpandedChanged;
        Sessions = new ObservableCollection<AcpSessionListEntryViewModel>(sessions);
        IsExpanded = isExpanded;
    }

    public string WorkspaceKey { get; }
    public string WorkspaceName { get; }
    public string? WorkspacePath { get; }
    public bool HasWorkspacePath => !string.IsNullOrWhiteSpace(WorkspacePath);
    public bool IsCurrentWorkspace { get; }
    public int Count => Sessions.Count;
    public string CountText => $"({Count})";
    public string TooltipText => HasWorkspacePath ? WorkspacePath! : WorkspaceName;
    public ObservableCollection<AcpSessionListEntryViewModel> Sessions { get; }

    [ObservableProperty] public partial bool IsExpanded { get; set; }

    partial void OnIsExpandedChanged(bool value) => _onExpandedChanged?.Invoke(WorkspaceKey, value);

    [RelayCommand]
    private void ToggleExpanded() => IsExpanded = !IsExpanded;
}
