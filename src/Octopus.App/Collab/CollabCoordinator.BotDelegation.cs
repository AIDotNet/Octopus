using System.Collections.Concurrent;
using Octopus.App.Bots;
using Octopus.App.Collab.Tools;
using Octopus.Core.Agents;
using Octopus.Core.Bots;

namespace Octopus.App.Collab;

public sealed partial class CollabCoordinator
{
    private const string BotTargetPrefix = "bot:";
    private readonly Func<IBotService?>? _botsFactory;
    private readonly ConcurrentDictionary<string, string> _botDelegationCallers = new(StringComparer.Ordinal);
    private IBotService? _subscribedDelegationBots;

    public async Task<IReadOnlyList<(string Id, string Name)>> ListDelegatableBotsAsync(string callerItemId, CancellationToken ct)
    {
        if (!_settings.Current.Agents.Collab.Enabled) return [];
        IReadOnlyList<(string Id, string Name)> result = [];
        await InvokeOnUiAsync(() =>
        {
            ct.ThrowIfCancellationRequested();
            var bots = _botsFactory?.Invoke();
            if (bots is null || LocalPrivateCaller(bots, callerItemId) is not { } caller) return;
            result = bots.Bots.Where(b => CanReceiveBotDelegation(caller, b) && !IsAncestorBot(bots, callerItemId, b.Id) && ResolveBotDelegationAgent(b) is not null)
                .Select(b => (b.Id, b.Name)).ToArray();
        }).ConfigureAwait(false);
        return result;
    }

    // A Bot's approval is distinct from channel audience settings and doesn't authorize cross-host routing.
    internal static bool CanReceiveBotDelegation(BotDefinition caller, BotDefinition target) =>
        HasLocalBotHost(caller) && HasLocalBotHost(target) && caller.Id != target.Id
        && !caller.IsPaused && !target.IsPaused && target.AllowLocalBotDelegation;

    private bool IsAncestorBot(IBotService bots, string itemId, string botId)
    {
        for (var depth = 0; depth < 16 && _botDelegationCallers.TryGetValue(itemId, out var parent); depth++)
        {
            if (bots.FindBotByChatId(parent)?.Id == botId) return true;
            itemId = parent;
        }
        return false;
    }

    private static bool HasLocalBotHost(BotDefinition bot) =>
        string.Equals(bot.HostDeviceKey, "local", StringComparison.OrdinalIgnoreCase);

    private static BotDefinition? LocalPrivateCaller(IBotService bots, string itemId)
    {
        var bot = bots.FindBotByChatId(itemId);
        if (bot is null || bot.IsPaused || !HasLocalBotHost(bot)) return null;
        return bot.Chats.Any(chat => chat.Id == itemId && chat.IsOpen
            && chat.Status != BotChatStatus.Closed && chat.Kind is BotChatKind.Home or BotChatKind.Chat)
            && bots.FindItem(itemId) is { Surface: AgentSurface.Gui } ? bot : null;
    }

    private Octopus.Core.Agents.AgentDefinition? ResolveBotDelegationAgent(BotDefinition bot)
    {
        var definition = _catalog.Find(bot.AgentId);
        return definition is { SupportsAcp: true }
            && AgentSurfaceResolver.Resolve(definition, _settings.Current.Agents, null, acpAvailable: true) == AgentSurface.Gui
            ? definition : null;
    }

    private void OnDelegationBotsChanged(object? sender, BotChangedEventArgs e)
    {
        if (sender is not IBotService bots || e.Kind is not (BotChangeKind.Bots or BotChangeKind.Chats)) return;
        foreach (var (itemId, callerId) in _botDelegationCallers)
        {
            if (LocalPrivateCaller(bots, itemId) is not null && LocalPrivateCaller(bots, callerId) is not null) continue;
            _botDelegationCallers.TryRemove(itemId, out _);
            if (LocalPrivateCaller(bots, itemId) is null) _index.UntrackBotItem(itemId);
            if (LocalPrivateCaller(bots, callerId) is null) _index.UntrackBotItem(callerId);
        }
    }

    private async Task<(string? BotId, string? SessionId, string? Error)> PrepareBotDelegationAsync(
        string callerItemId, CollabDelegateRequest request, CancellationToken ct)
    {
        if (!_settings.Current.Agents.Collab.Enabled)
        {
            return (null, null, "Local Bot delegation requires collaboration to be enabled.");
        }
        if (request.SourceSnapshotSpecified || request.ExpectIndependentJudge || request.StrictIsolation
            || request.Device is not null || request.ProjectId is not null || request.RemoteGuarantees is { Count: > 0 }
            || request.Model is not null || request.Effort is not null || request.Account is not null
            || request.Permission is not null || request.ContextFiles.Count > 0
            || (request.Surface is not null && !string.Equals(request.Surface, "gui", StringComparison.OrdinalIgnoreCase))
            || (request.Isolation is null ? DefaultIsolation != CollabIsolationMode.Shared
                : !string.Equals(request.Isolation, "shared", StringComparison.OrdinalIgnoreCase)))
        {
            return (null, null, "A Bot task uses its own configured GUI agent, workspace and permissions. It does not accept launch overrides, attached caller files, remote targets, snapshots, or non-shared isolation.");
        }

        var botId = request.Target[BotTargetPrefix.Length..];
        (string? BotId, string? SessionId, string? Error) prepared = (null, null,
            "Target Bot is not eligible; choose an opted-in local Bot from list_peers.available_bots.");
        await InvokeOnUiAsync(() =>
        {
            ct.ThrowIfCancellationRequested();
            var bots = _botsFactory?.Invoke();
            if (bots is null || LocalPrivateCaller(bots, callerItemId) is not { } caller) return;
            if (bots.Bots.FirstOrDefault(b => b.Id == botId) is not { } target
                || !CanReceiveBotDelegation(caller, target) || IsAncestorBot(bots, callerItemId, target.Id) || ResolveBotDelegationAgent(target) is not { } definition
                || bots.FindItem(callerItemId) is not { } callerItem)
            {
                return;
            }
            if (_subscribedDelegationBots is null)
            {
                _subscribedDelegationBots = bots;
                bots.Changed += OnDelegationBotsChanged;
            }
            var targetProject = bots.GetBackingProject(target);
            var path = string.IsNullOrWhiteSpace(target.WorkingDirectory) ? targetProject.Path : target.WorkingDirectory;
            if (_budgetGuard is not null
                && !_budgetGuard.CheckLaunch(definition.Id, path, isBackground: true, consumeOneTimeBypass: false).Allowed)
            {
                prepared = (null, null, "The target Bot's usage budget does not allow this launch.");
                return;
            }

            var chat = bots.CreateChat(target.Id, title: request.Title ?? TruncateTitle(request.Goal), activate: false);
            if (chat is null || bots.FindItem(chat.Id) is not { Surface: AgentSurface.Gui } item)
            {
                prepared = (null, null, "Could not create the target Bot's background GUI chat.");
                return;
            }
            item.ParentItemId = callerItem.Id;
            _index.TrackBotItem(bots.GetBackingProject(caller), callerItem);
            _index.TrackBotItem(targetProject, item);
            _botDelegationCallers[item.Id] = callerItemId;
            prepared = (target.Id, item.Id, null);
        }).ConfigureAwait(false);
        return prepared;
    }
}
