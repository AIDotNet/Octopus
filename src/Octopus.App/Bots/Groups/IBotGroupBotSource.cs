using Octopus.Core.Bots;
using Octopus.App.Bots.Remote;
using Avalonia.Media.Imaging;
using Octopus.App.Services;

namespace Octopus.App.Bots.Groups;

/// <summary>The Bot data and navigation used by the shared native group views.</summary>
internal interface IBotGroupBotSource
{
    IReadOnlyList<BotDefinition> Bots { get; }
    event EventHandler<BotChangedEventArgs>? Changed;
    void SelectBot(string botId);
    void ResolveWorkItem(string botId, string itemId, string? chosenOption);
    Task<IReadOnlyList<BotGroupBotOption>> GetMemberOptionsAsync(BotGroupDefinition? group = null, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<BotGroupBotOption>>(new BotGroupSelectionOptions(
            Bots.Select(b => new BotGroupBotOption(b, b.HostDeviceKey == "local" ? "本机" : b.HostDeviceKey)).ToArray(), group).Members);
}

internal sealed class LocalBotGroupBotSource(IBotService bots, IBotGroupService? groups = null, SharedBotsViewModel? shared = null,
    IProjectIconStore? icons = null) : IBotGroupBotSource, IProjectIconStore
{
    public IReadOnlyList<BotDefinition> Bots => CurrentOptions.Select(o =>
    {
        if (!BotGroupMemberIdentity.TryParse(o.Bot.Id, out var hostId, out var rawId)) return o.Bot;
        var bot = BotGroupSelectionOptions.FromReference(new BotGroupMemberReference
        {
            HostId = hostId,
            BotId = rawId,
            BotName = o.Bot.Name,
            BotColor = o.Bot.Color,
            BotIcon = o.Bot.Icon,
            BotImage = o.Bot.Id,
            AgentId = o.Bot.AgentId,
        });
        bot.Items = o.Bot.Items;
        bot.IsPaused = o.Bot.IsPaused;
        return bot;
    }).ToArray();
    private IReadOnlyList<BotGroupBotOption> CurrentOptions => shared?.GetLocalGroupMemberOptions(groups?.CurrentGroup)
        ?? new BotGroupSelectionOptions(bots.Bots.Select(b => new BotGroupBotOption(b, "本机")).ToArray(), groups?.CurrentGroup).Members;
    public event EventHandler<BotChangedEventArgs>? Changed { add => bots.Changed += value; remove => bots.Changed -= value; }
    public void SelectBot(string botId)
    {
        if (BotGroupMemberIdentity.TryParse(botId, out var hostId, out var rawId))
        {
            if (shared?.Hosts.FirstOrDefault(h => h.HostId == hostId)?.Bots.FirstOrDefault(b => b.Id == rawId) is { } row)
            {
                shared.SelectedBot = row;
            }
            return;
        }
        shared?.ClearRemoteSelection();
        bots.SelectBot(botId);
    }
    public void ResolveWorkItem(string botId, string itemId, string? chosenOption)
    {
        if (BotGroupMemberIdentity.TryParse(botId, out var hostId, out var rawId))
        {
            if (shared is not null) _ = shared.ResolveGroupMemberItemAsync(hostId, rawId, itemId, chosenOption);
        }
        else
        {
            bots.ResolveWorkItem(botId, itemId, chosenOption);
        }
    }
    public Bitmap? Load(string? fileName) => fileName is not null && BotGroupMemberIdentity.TryParse(fileName, out _, out _)
        ? CurrentOptions.FirstOrDefault(o => o.Bot.Id == fileName)?.AvatarImage : icons?.Load(fileName);
    public Task<string?> ImportAsync(string projectId, string sourcePath) => throw new NotSupportedException();
    public void Delete(string? fileName) => throw new NotSupportedException();
    public Task<IReadOnlyList<BotGroupBotOption>> GetMemberOptionsAsync(BotGroupDefinition? group = null, CancellationToken ct = default)
    {
        return Task.FromResult<IReadOnlyList<BotGroupBotOption>>(shared?.GetLocalGroupMemberOptions(group)
            ?? new BotGroupSelectionOptions(bots.Bots.Select(b => new BotGroupBotOption(b, "本机")).ToArray(), group).Members);
    }
}

internal interface IBotGroupConnectionState
{
    bool CanOperate { get; }
    string? OperationError { get; }
}
