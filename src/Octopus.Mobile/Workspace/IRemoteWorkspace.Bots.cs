namespace Octopus.Mobile.Workspace;

public partial interface IRemoteWorkspace
{
    /// <summary>True when <paramref name="host"/> supports the <c>bots</c> capability.</summary>
    bool SupportsBots(RemoteHost host) => false;

    /// <summary>
    /// Fetches the authoritative bot list directly from <paramref name="host"/> and updates <see cref="RemoteHost.Bots"/>.
    /// Returns <c>true</c> only when the live fetch succeeded so callers never auto-create default bots against stale/unloaded state.
    /// </summary>
    Task<bool> RefreshBotsAsync(RemoteHost host, CancellationToken cancellationToken = default) =>
        Task.FromResult(true);

    Task<RemoteBot> CreateBotAsync(RemoteHost host, CreateRemoteBotRequest request, CancellationToken cancellationToken = default) =>
        throw new IOException("Bots are not supported on this host.");

    Task<RemoteBot> ImportBotAsync(RemoteHost host, string shareLink, CancellationToken cancellationToken = default) =>
        throw new IOException("Bots are not supported on this host.");

    Task<RemoteBot> UpdateBotAsync(
        RemoteBot bot,
        bool? isPaused = null,
        bool? lookAroundEnabled = null,
        bool? tidyUpMemoryEnabled = null,
        string? agentId = null,
        string? name = null,
        CancellationToken cancellationToken = default,
        string? defaultModelId = null,
        string? permissionMode = null,
        string? backendRef = null) =>
        throw new IOException("Bots are not supported on this host.");

    Task<RemoteBot> UpdateBotAppearanceAsync(
        RemoteBot bot,
        string color,
        string? icon,
        bool clearImage = false,
        CancellationToken cancellationToken = default) =>
        throw new IOException("Bots are not supported on this host.");

    Task<IReadOnlyList<BotModelChoice>> ListBotDefaultModelsAsync(RemoteBot bot, string agentId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<BotModelChoice>>([]);

    Task DeleteBotAsync(RemoteBot bot, CancellationToken cancellationToken = default) =>
        throw new IOException("Bots are not supported on this host.");

    Task<RemoteBotChat> CreateBotChatAsync(RemoteBot bot, CreateRemoteBotChatRequest request, CancellationToken cancellationToken = default) =>
        throw new IOException("Bots are not supported on this host.");

    Task<RemoteBotChat> OpenBotChatAsync(RemoteBotChat chat, CancellationToken cancellationToken = default) =>
        throw new IOException("Bots are not supported on this host.");

    Task CloseBotChatAsync(RemoteBotChat chat, CancellationToken cancellationToken = default) =>
        throw new IOException("Bots are not supported on this host.");

    Task RenameBotChatAsync(RemoteBotChat chat, string? title, CancellationToken cancellationToken = default) =>
        throw new IOException("Bots are not supported on this host.");

    /// <summary>Empties a chat of its messages; the chat itself stays.</summary>
    Task ClearBotChatAsync(RemoteBotChat chat, CancellationToken cancellationToken = default) =>
        throw new IOException("Bots are not supported on this host.");

    Task DeleteBotChatAsync(RemoteBotChat chat, CancellationToken cancellationToken = default) =>
        throw new IOException("Bots are not supported on this host.");

    Task ResolveBotWorkItemAsync(RemoteBot bot, RemoteBotWorkItem item, string? chosenOption = null, CancellationToken cancellationToken = default) =>
        throw new IOException("Bots are not supported on this host.");

    /// <summary>Adds a catalog connector to the Bot, or re-configures it, with the token entered on the phone. The token goes to the host once and is never kept on the phone.</summary>
    Task ConfigureBotConnectorAsync(RemoteBot bot, string appId, string? variableValue, string? bearerToken, CancellationToken cancellationToken = default) =>
        throw new IOException("Bots are not supported on this host.");

    Task ToggleBotConnectorAsync(RemoteBot bot, RemoteBotConnector connector, bool enabled, CancellationToken cancellationToken = default) =>
        throw new IOException("Bots are not supported on this host.");

    /// <summary>Updates extended Bot preferences (channel access scope and notification switches).</summary>
    Task<RemoteBot> UpdateBotPreferencesAsync(
        RemoteBot bot,
        string? whoCanAsk = null,
        bool? notifyNeedsPermission = null,
        bool? notifyTaskCompleted = null,
        bool? notifyUnableToComplete = null,
        CancellationToken cancellationToken = default) =>
        throw new IOException("Bots are not supported on this host.");

    /// <summary>Reads a user-owned Bot Markdown document (<c>SOUL.md</c> or <c>MEMORY.md</c>) from the Bot home directory.</summary>
    async Task<BotDocumentContent> ReadBotDocumentAsync(RemoteBot bot, string fileName, CancellationToken cancellationToken = default)
    {
        var path = CombineBotPath(bot.HomePath, fileName);
        var raw = await ReadFileBytesAsync(bot.BackingProject, path, 128 * 1024, cancellationToken).ConfigureAwait(false);
        if (raw.Kind == RemoteFileBytesKind.TooLarge)
        {
            throw new IOException($"{fileName} is too large to edit on mobile.");
        }
        var text = System.Text.Encoding.UTF8.GetString(raw.Data);
        if (text.StartsWith('\uFEFF')) text = text[1..];
        return new BotDocumentContent(fileName, text, raw.Data, CanSave: true);
    }

    /// <summary>Saves a user-owned Bot Markdown document (<c>SOUL.md</c> or <c>MEMORY.md</c>) safely with conflict protection when supported.</summary>
    Task WriteBotDocumentAsync(RemoteBot bot, string fileName, byte[] expectedBytes, string content, CancellationToken cancellationToken = default) =>
        WriteTextFileAsync(bot.BackingProject, CombineBotPath(bot.HomePath, fileName), content, cancellationToken);

    private static string CombineBotPath(string homePath, string fileName) =>
        string.IsNullOrEmpty(homePath) ? fileName : homePath.TrimEnd('/', '\\') + "/" + fileName;
}
