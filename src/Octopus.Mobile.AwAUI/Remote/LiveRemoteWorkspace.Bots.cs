using Octopus.Mobile.Workspace;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;

namespace Octopus.Mobile.Remote;

// Bots, Bot Groups, Channels, and Schedules synchronization for LiveRemoteWorkspace.
public sealed partial class LiveRemoteWorkspace
{
    public async Task<RemoteBot> CreateBotAsync(
        RemoteHost host,
        string name,
        string agentId,
        string soul,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        try
        {
            var client = await EnsureClientAsync(host.Id, cancellationToken).ConfigureAwait(false);
            if (!client.SupportsBots)
            {
                throw new IOException("This host does not support Bots.");
            }

            var created = await client.CreateBotAsync(new CreateBotMessage
            {
                Name = name.Trim(),
                AgentId = string.IsNullOrWhiteSpace(agentId) ? "claude" : agentId.Trim(),
                Surface = ItemSurfaces.Gui,
                Soul = soul,
            }, cancellationToken).ConfigureAwait(false);

            var mapped = await UiAsync(() => UpsertBotLocked(host, created)).ConfigureAwait(false);
            RaiseChanged();
            return mapped;
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task ToggleScheduleAsync(BotCalendarEntry schedule, bool enabled, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(schedule);

        RemoteHost? ownerHost = null;
        RemoteBot? ownerBot = null;
        lock (_stateGate)
        {
            foreach (var host in Hosts)
            {
                foreach (var bot in host.Bots)
                {
                    if (string.Equals(bot.Id, schedule.BotId, StringComparison.Ordinal))
                    {
                        ownerHost = host;
                        ownerBot = bot;
                        break;
                    }
                }
                if (ownerBot is not null) break;
            }
        }

        if (ownerHost is not null)
        {
            try
            {
                var client = await EnsureClientAsync(ownerHost.Id, cancellationToken).ConfigureAwait(false);
                if (client.SupportsBotWorkItems)
                {
                    await client.UpdateBotItemAsync(new UpdateBotItemMessage
                    {
                        BotId = schedule.BotId,
                        ItemId = schedule.Id,
                        Status = enabled ? "planned" : "canceled",
                    }, cancellationToken).ConfigureAwait(false);
                }
                else if (client.SupportsBots)
                {
                    await client.UpdateBotAsync(new UpdateBotMessage
                    {
                        BotId = schedule.BotId,
                        IsPaused = !enabled,
                    }, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (RemoteException e)
            {
                throw new IOException(e.Message, e);
            }
        }

        await UiAsync(() =>
        {
            if (ownerBot is null) return;
            for (var i = 0; i < ownerBot.Schedules.Count; i++)
            {
                if (string.Equals(ownerBot.Schedules[i].Id, schedule.Id, StringComparison.Ordinal))
                {
                    ownerBot.Schedules[i] = ownerBot.Schedules[i] with { IsEnabled = enabled };
                    break;
                }
            }
        }).ConfigureAwait(false);

        RaiseChanged();
    }

    private async Task RefreshBotsForClientAsync(RemoteHost host, RemoteHostClient client, CancellationToken cancellationToken)
    {
        try
        {
            var bots = await client.ListBotsAsync(cancellationToken).ConfigureAwait(false);
            IReadOnlyList<BotGroupMessageDto> groups = [];
            if (client.SupportsBotGroups)
            {
                try
                {
                    groups = await client.ListBotGroupsAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException)
                {
                }
            }

            await UiAsync(() =>
            {
                ApplyBotsLocked(host, bots);
                ApplyBotGroupsLocked(host, groups);
            }).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    private static void ApplyBotsLocked(RemoteHost host, IReadOnlyList<BotMessage> bots)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var msg in bots)
        {
            seen.Add(msg.Id);
            UpsertBotLocked(host, msg);
        }

        for (var i = host.Bots.Count - 1; i >= 0; i--)
        {
            if (!seen.Contains(host.Bots[i].Id))
            {
                host.Bots.RemoveAt(i);
            }
        }
    }

    private static RemoteBot UpsertBotLocked(RemoteHost host, BotMessage msg)
    {
        var existing = host.Bots.FirstOrDefault(b => string.Equals(b.Id, msg.Id, StringComparison.Ordinal));
        var bot = existing ?? new RemoteBot(
            host,
            msg.Id,
            msg.Name,
            msg.AgentId,
            msg.SoulSummary ?? msg.Slug,
            string.IsNullOrWhiteSpace(msg.Color) ? "#5B5BD6" : msg.Color);

        bot.Name = msg.Name;
        bot.RoleSummary = msg.SoulSummary ?? msg.Slug;
        bot.SoulMarkdown = msg.SoulSummary ?? string.Empty;
        bot.IsOnline = !msg.IsPaused;

        var channels = msg.Channels
            .Select(static c => new BotChannelBinding(
                c.Id,
                c.ProviderId,
                string.IsNullOrWhiteSpace(c.DisplayName) ? c.PluginName : c.DisplayName,
                c.State,
                c.Enabled && string.Equals(c.State, "connected", StringComparison.OrdinalIgnoreCase)))
            .ToList();
        ReplaceCollection(bot.Channels, channels);

        var schedules = msg.Items
            .Select(item => new BotCalendarEntry(
                item.Id,
                msg.Id,
                msg.Name,
                item.Title,
                item.Meta ?? item.Status,
                item.StartAt ?? item.DueAt ?? DateTimeOffset.UtcNow,
                IsEnabled: !string.Equals(item.Status, "canceled", StringComparison.OrdinalIgnoreCase)))
            .ToList();
        ReplaceCollection(bot.Schedules, schedules);

        var virtualProject = host.Projects.FirstOrDefault()
            ?? new RemoteProject(host, $"bot-home:{msg.Id}", msg.Name, msg.HomePath, bot.Color);
        var sessions = msg.Chats
            .Select(chat => new RemoteSession(
                virtualProject,
                chat.Id,
                string.IsNullOrWhiteSpace(chat.Title) ? msg.Name : chat.Title,
                SessionKind.Agent,
                chat.AgentId ?? msg.AgentId,
                chat.Subtitle ?? chat.Kind,
                MapActivity(chat.Activity),
                isGuiConversation: string.Equals(chat.Surface, ItemSurfaces.Gui, StringComparison.OrdinalIgnoreCase))
            {
                LastActivityAt = chat.LastActivityAt,
            })
            .ToList();
        ReplaceCollection(bot.Sessions, sessions);

        if (existing is null)
        {
            host.Bots.Add(bot);
        }

        return bot;
    }

    private static void ApplyBotGroupsLocked(RemoteHost host, IReadOnlyList<BotGroupMessageDto> groups)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var msg in groups)
        {
            seen.Add(msg.Id);
            var existing = host.BotGroups.FirstOrDefault(g => string.Equals(g.Id, msg.Id, StringComparison.Ordinal));
            var memberNames = msg.Members.Select(static m => m.BotName).ToList();
            if (existing is null)
            {
                existing = new RemoteBotGroup(host, msg.Id, msg.Name, memberNames);
                host.BotGroups.Add(existing);
            }
            else
            {
                existing.Name = msg.Name;
            }

            existing.LastMessagePreview = msg.LatestText ?? string.Empty;
        }

        for (var i = host.BotGroups.Count - 1; i >= 0; i--)
        {
            if (!seen.Contains(host.BotGroups[i].Id))
            {
                host.BotGroups.RemoveAt(i);
            }
        }
    }
}
