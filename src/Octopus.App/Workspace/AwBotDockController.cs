using AwA.Arc.Dock;
using AwAUI.UI;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Projects;

namespace Octopus.App.Workspace;

/// <summary>
/// Center dock layout controller for one Bot workspace: hosts live bot chat tabs and editable bot home files
/// (<c>SOUL.md</c>, <c>MEMORY.md</c>) with split-right and warm agent tab preservation.
/// 1:1 AwAUI counterpart of <c>BotDockController</c>.
/// </summary>
public sealed class AwBotDockController : IDisposable
{
    private readonly Project _backingProject;
    private readonly AwProjectDockController _inner;
    private bool _disposed;

    public AwBotDockController(
        string botId,
        string botName,
        string botHomePath,
        IAwTabContentRegistry registry,
        AwCloseConfirmation? confirmation = null,
        Func<ProjectItem?>? newChatFactory = null,
        AwWarmAgentDocking? warmDocking = null,
        string? initialDockLayout = null,
        Action<string?>? onLayoutSaved = null,
        string? remoteHost = null)
    {
        BotId = botId;
        _backingProject = new Project
        {
            Id = "bot:" + botId,
            Name = botName,
            Path = botHomePath,
            DockLayout = initialDockLayout,
            RemoteHost = string.IsNullOrWhiteSpace(remoteHost) ? null : remoteHost.Trim(),
        };
        _inner = new AwProjectDockController(
            _backingProject,
            registry,
            confirmation,
            newChatFactory,
            warmDocking,
            onLayoutSaved: onLayoutSaved,
            hideSessionTabsOnClose: false);
    }

    public string BotId { get; }

    public string BotName => _backingProject.Name;

    public string BotHomePath => _backingProject.Path;

    public Project BackingProject => _backingProject;

    public DockWorkspace Workspace => _inner.Workspace;

    public AwWarmAgentDocking WarmDocking => _inner.WarmDocking;

    public DockPane? ActivePane => _inner.ActivePane;

    public IReadOnlyDictionary<string, DockPane> Panes => _inner.Panes;

    public int PaneCount => _inner.PaneCount;

    public int DeferredPaneCount => _inner.DeferredPaneCount;

    public bool IsProjectVisible => _inner.IsProjectVisible;

    public void SetProjectVisible(bool visible) => _inner.SetProjectVisible(visible);

    public bool IsPaneDeferred(string itemId) => _inner.IsPaneDeferred(itemId);

    public string SaveLayout() => _inner.SaveLayout();

    public void HydrateVisiblePanes() => _inner.HydrateVisiblePanes();

    public bool HydratePane(DockPane pane) => _inner.HydratePane(pane);

    public event EventHandler? Changed
    {
        add => _inner.Changed += value;
        remove => _inner.Changed -= value;
    }

    public event EventHandler<DockPane>? PaneRevealRequested
    {
        add => _inner.PaneRevealRequested += value;
        remove => _inner.PaneRevealRequested -= value;
    }

    internal event EventHandler<bool>? VisibilityChanged
    {
        add => _inner.VisibilityChanged += value;
        remove => _inner.VisibilityChanged -= value;
    }

    public void UpdateMetadata(string? botName, string? botHomePath)
    {
        if (!string.IsNullOrWhiteSpace(botName))
        {
            _backingProject.Name = botName.Trim();
        }

        if (!string.IsNullOrWhiteSpace(botHomePath))
        {
            _backingProject.Path = botHomePath.Trim();
        }
    }

    public DockPane OpenChatTab(
        string chatId,
        string title,
        string? agentId = "claude",
        bool activate = true,
        string? workingDirectory = null,
        string? acpSessionId = null,
        AgentLaunchOptions? launch = null) =>
        _inner.OpenItem(
            new ProjectItem
            {
                Id = chatId,
                Kind = ProjectItemKind.Agent,
                Title = title,
                AgentId = agentId,
                WorkingDirectory = !string.IsNullOrWhiteSpace(workingDirectory) ? workingDirectory : _backingProject.Path,
                AcpSessionId = string.IsNullOrWhiteSpace(acpSessionId) ? null : acpSessionId,
                Launch = CloneLaunchOptions(launch),
            },
            activate);

    /// <summary>
    /// Resolves effective <see cref="AgentLaunchOptions"/> for a Bot chat tab, preferring the backing item's launch
    /// options from <c>BotService</c> when present and inheriting the Bot's saved model, provider (<c>BackendRef</c>),
    /// and permission mode when the chat does not override them (#533).
    /// </summary>
    public static AgentLaunchOptions? ResolveChatLaunchOptions(
        BotDefinition? bot,
        BotChat? chat,
        string? resolvedAgentId,
        AgentLaunchOptions? backingLaunch = null)
    {
        if (backingLaunch is not null)
        {
            return CloneLaunchOptions(backingLaunch);
        }

        if (bot is null && chat is null)
        {
            return null;
        }

        var agentMatchesBot = bot is not null
            && (string.IsNullOrWhiteSpace(chat?.AgentId)
                || string.Equals(resolvedAgentId, bot.AgentId, StringComparison.OrdinalIgnoreCase));

        var effectiveModel = !string.IsNullOrWhiteSpace(chat?.Model)
            ? chat.Model.Trim()
            : (agentMatchesBot && !string.IsNullOrWhiteSpace(bot?.Model) ? bot.Model.Trim() : null);

        var effectiveBackendRef = chat?.BackendRef is not null
            ? chat.BackendRef
            : (agentMatchesBot && !string.IsNullOrWhiteSpace(bot?.BackendRef) ? bot.BackendRef.Trim() : null);

        var effectivePermission = !string.IsNullOrWhiteSpace(chat?.Permission)
            ? chat.Permission.Trim()
            : bot is null
                ? null
                : string.Equals(bot.PermissionMode, PermissionModes.DontAsk, StringComparison.OrdinalIgnoreCase)
                    ? PermissionModes.DontAsk
                    : BotGroupPermissionModes.ToAgentPermissionMode(bot.PermissionMode);

        var effort = string.IsNullOrWhiteSpace(chat?.Effort) ? null : chat.Effort.Trim();
        var accountId = string.IsNullOrWhiteSpace(chat?.AccountId) ? null : chat.AccountId.Trim();
        var sessionId = string.IsNullOrWhiteSpace(chat?.SessionId) ? null : chat.SessionId;
        var env = chat?.Env is { Count: > 0 } ? new Dictionary<string, string>(chat.Env, StringComparer.Ordinal) : null;
        var mcpServers = chat?.McpServers is { } mcps ? new List<string>(mcps) : null;

        if (effectiveModel is null
            && effectiveBackendRef is null
            && effectivePermission is null
            && effort is null
            && chat?.Fast is null
            && accountId is null
            && sessionId is null
            && env is null
            && mcpServers is null)
        {
            return null;
        }

        return new AgentLaunchOptions
        {
            Model = effectiveModel,
            BackendRef = effectiveBackendRef,
            Permission = effectivePermission,
            Effort = effort,
            Fast = chat?.Fast,
            AccountId = accountId,
            SessionId = sessionId,
            Env = env,
            McpServers = mcpServers,
        };
    }

    private static AgentLaunchOptions? CloneLaunchOptions(AgentLaunchOptions? source) =>
        source is null
            ? null
            : new AgentLaunchOptions
            {
                Model = source.Model,
                Effort = source.Effort,
                Fast = source.Fast,
                Permission = source.Permission,
                AccountId = source.AccountId,
                BackendRef = source.BackendRef,
                TunnelProvider = source.TunnelProvider,
                Surface = source.Surface,
                Resume = source.Resume,
                SessionId = source.SessionId,
                Prompt = source.Prompt,
                DraftText = source.DraftText,
                DraftSkill = source.DraftSkill,
                Env = source.Env is { Count: > 0 } ? new Dictionary<string, string>(source.Env, StringComparer.Ordinal) : null,
                McpServers = source.McpServers is { } mcps ? [.. mcps] : null,
            };

    public DockPane OpenHomeFileTab(string fileId, string fileName, bool activate = true, string? filePath = null) =>
        _inner.OpenItem(
            new ProjectItem
            {
                Id = fileId,
                Kind = ProjectItemKind.File,
                Title = fileName,
                FilePath = !string.IsNullOrWhiteSpace(filePath)
                    ? filePath
                    : JoinHomePath(_backingProject.Path, fileName, _backingProject.RemoteHost is not null),
            },
            activate);

    private static string JoinHomePath(string homePath, string fileName, bool isRemote)
    {
        if (!isRemote)
        {
            return Path.Combine(homePath, fileName);
        }

        var normalizedFile = fileName.Replace('\\', '/').TrimStart('/');
        if (string.IsNullOrWhiteSpace(homePath))
        {
            return normalizedFile;
        }

        var normalizedHome = homePath.Replace('\\', '/');
        if (normalizedHome == "/")
        {
            return "/" + normalizedFile;
        }

        return $"{normalizedHome.TrimEnd('/')}/{normalizedFile}";
    }

    public bool ActivateTab(string itemId) => _inner.ActivateTab(itemId);

    public bool CanSplitGroup => _inner.CanSplitGroup;

    public bool SplitRight(string? paneId = null) => _inner.SplitRight(paneId);

    public bool SplitDown(string? paneId = null) => _inner.SplitDown(paneId);

    public Task<bool> CloseTabAsync(string itemId, bool force = false) => _inner.CloseTabAsync(itemId, force);

    public Node? DetachToWindow(string itemId, Node placeholder) => _inner.DetachToWindow(itemId, placeholder);

    public void ReattachFromWindow(string itemId, Node? content) => _inner.ReattachFromWindow(itemId, content);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _inner.Dispose();
    }
}
