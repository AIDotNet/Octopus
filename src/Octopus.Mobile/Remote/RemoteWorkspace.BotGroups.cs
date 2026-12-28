using System.Collections.Concurrent;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;

namespace Octopus.Mobile.Remote;

internal sealed partial class RemoteWorkspace
{
    private sealed class BotGroupRoomCacheState
    {
        public Dictionary<string, (BotGroupEntryDto Entry, string Digest)> Entries { get; } = new(StringComparer.Ordinal);
        public List<BotGroupApprovalDto> Approvals { get; set; } = [];
        public string? ApprovalsHash { get; set; }
        public long MaxSequence { get; set; }
        public bool HasEarlier { get; set; }
    }

    private readonly ConcurrentDictionary<(string HostId, string GroupId, string ThreadKey), BotGroupRoomCacheState> _botGroupRoomCache = new();

    private void ClearBotGroupRoomCache(string? hostId = null)
    {
        if (hostId is null)
        {
            _botGroupRoomCache.Clear();
            return;
        }
        foreach (var key in _botGroupRoomCache.Keys)
        {
            if (string.Equals(key.HostId, hostId, StringComparison.Ordinal))
            {
                _botGroupRoomCache.TryRemove(key, out _);
            }
        }
    }

    public bool SupportsBotGroups(RemoteHost host) =>
        _connections.ClientOf(host.Id) is { SupportsBotGroups: true };

    public async Task<RemoteBotGroup> CreateBotGroupAsync(RemoteHost host, CreateRemoteBotGroupRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            var client = _connections.ClientOf(host.Id) ?? await _connections.ConnectAsync(host.Id).ConfigureAwait(false);
            if (!client.SupportsBotGroups)
            {
                throw new IOException("This computer needs an update to support Bot Groups.");
            }
            var created = await client.CreateBotGroupAsync(new CreateBotGroupMessage
            {
                Name = request.Name,
                BotIds = [.. request.BotIds],
                ReplyModeKind = request.ReplyModeKind,
                ReplyModeBotId = request.ReplyModeBotId,
            }, cancellationToken).ConfigureAwait(false);
            return await UiAsync(() => UpsertBotGroup(host, created)).ConfigureAwait(false);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task<RemoteBotGroup> UpdateBotGroupAsync(RemoteBotGroup group, UpdateRemoteBotGroupRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            var client = _connections.ClientOf(group.Host.Id) ?? await _connections.ConnectAsync(group.Host.Id).ConfigureAwait(false);
            var updated = await client.UpdateBotGroupAsync(new UpdateBotGroupMessage
            {
                GroupId = request.GroupId,
                Revision = request.Revision,
                Name = request.Name,
                BotIds = request.BotIds is null ? null : [.. request.BotIds],
                ReplyModeKind = request.ReplyModeKind,
                ReplyModeBotId = request.ReplyModeBotId,
                MaxHops = request.MaxHops,
            }, cancellationToken).ConfigureAwait(false);
            return await UiAsync(() => UpsertBotGroup(group.Host, updated)).ConfigureAwait(false);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task DeleteBotGroupAsync(RemoteBotGroup group, CancellationToken cancellationToken = default)
    {
        try
        {
            var client = _connections.ClientOf(group.Host.Id) ?? await _connections.ConnectAsync(group.Host.Id).ConfigureAwait(false);
            await client.DeleteBotGroupAsync(group.Id, cancellationToken).ConfigureAwait(false);
            await UiAsync(() => group.Host.BotGroups.Remove(group)).ConfigureAwait(false);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task<RemoteBotGroupRoomSnapshot> ReadBotGroupRoomAsync(
        RemoteBotGroup group,
        string? threadId = null,
        long? beforeSequence = null,
        int limit = 60,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var client = _connections.ClientOf(group.Host.Id) ?? await _connections.ConnectAsync(group.Host.Id).ConfigureAwait(false);
            var cacheKey = (group.Host.Id, group.Id, threadId ?? "");
            var request = new BotGroupRoomReadRequestMessage
            {
                GroupId = group.Id,
                ThreadId = threadId,
                BeforeSequence = beforeSequence,
                Limit = limit,
            };

            if (beforeSequence is null && client.SupportsBotGroupDelta && _botGroupRoomCache.TryGetValue(cacheKey, out var cached))
            {
                lock (cached)
                {
                    if (cached.Entries.Count > 0)
                    {
                        request.AfterSequence = cached.MaxSequence;
                        request.KnownGroupRevision = group.Revision;
                        request.KnownEntryDigests = cached.Entries.ToDictionary(kv => kv.Key, kv => kv.Value.Digest, StringComparer.Ordinal);
                        request.KnownApprovalsHash = cached.ApprovalsHash;
                    }
                }
            }

            var snapshot = await client.ReadBotGroupRoomAsync(request, cancellationToken).ConfigureAwait(false);
            var syncedGroup = snapshot.GroupUnchanged
                ? group
                : await UiAsync(() => UpsertBotGroup(group.Host, snapshot.Group)).ConfigureAwait(false);

            List<BotGroupEntryDto> mergedEntries;
            List<BotGroupApprovalDto> mergedApprovals;
            var hasEarlier = snapshot.HasEarlier;

            if (beforeSequence is null)
            {
                var roomCache = _botGroupRoomCache.GetOrAdd(cacheKey, _ => new BotGroupRoomCacheState());
                lock (roomCache)
                {
                    if (!snapshot.IsDelta)
                    {
                        roomCache.Entries.Clear();
                    }
                    foreach (var entry in snapshot.Messages)
                    {
                        roomCache.Entries[entry.Id] = (entry, SyncDigest.ComputeBotGroupEntry(entry));
                    }

                    var ordered = roomCache.Entries.Values
                        .Select(static v => v.Entry)
                        .OrderBy(static e => e.Sequence)
                        .ToList();
                    if (ordered.Count > limit)
                    {
                        var trim = ordered.Count - limit;
                        for (var i = 0; i < trim; i++)
                        {
                            roomCache.Entries.Remove(ordered[i].Id);
                        }
                        ordered.RemoveRange(0, trim);
                        hasEarlier = true;
                    }

                    roomCache.MaxSequence = ordered.Count > 0 ? ordered[^1].Sequence : 0;
                    roomCache.HasEarlier = hasEarlier;

                    if (!snapshot.ApprovalsUnchanged)
                    {
                        roomCache.Approvals = [.. snapshot.Approvals];
                        roomCache.ApprovalsHash = snapshot.ApprovalsHash ?? SyncDigest.ComputeBotGroupApprovals(snapshot.Approvals);
                    }

                    mergedEntries = ordered;
                    mergedApprovals = [.. roomCache.Approvals];
                }
            }
            else
            {
                mergedEntries = snapshot.Messages;
                mergedApprovals = snapshot.Approvals;
            }

            var entries = mergedEntries.Select(MapBotGroupEntry).ToList();
            var approvals = mergedApprovals.Select(MapBotGroupApproval).ToList();
            return new RemoteBotGroupRoomSnapshot(syncedGroup, snapshot.ThreadId, entries, approvals, hasEarlier);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task<RemoteBotGroupEntry> SendBotGroupMessageAsync(
        RemoteBotGroup group,
        string text,
        string? threadId = null,
        string? messageId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var client = _connections.ClientOf(group.Host.Id) ?? await _connections.ConnectAsync(group.Host.Id).ConfigureAwait(false);
            var entry = await client.SendBotGroupMessageAsync(new BotGroupSendMessage
            {
                GroupId = group.Id,
                ThreadId = threadId,
                Revision = group.Revision,
                MessageId = messageId ?? Guid.NewGuid().ToString("N"),
                Text = text,
            }, cancellationToken).ConfigureAwait(false);
            return MapBotGroupEntry(entry);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task StopBotGroupAsync(
        RemoteBotGroup group,
        string? threadId = null,
        string? botId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var client = _connections.ClientOf(group.Host.Id) ?? await _connections.ConnectAsync(group.Host.Id).ConfigureAwait(false);
            await client.StopBotGroupAsync(new BotGroupStopMessage
            {
                GroupId = group.Id,
                ThreadId = threadId,
                BotId = botId,
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task ContinueBotGroupHandoffAsync(
        RemoteBotGroup group,
        string messageId,
        int extraHops = 3,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var client = _connections.ClientOf(group.Host.Id) ?? await _connections.ConnectAsync(group.Host.Id).ConfigureAwait(false);
            await client.ContinueBotGroupHandoffAsync(new BotGroupContinueHandoffMessage
            {
                GroupId = group.Id,
                MessageId = messageId,
                ExtraHops = extraHops,
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task<RemoteBotGroupThread> CreateBotGroupThreadAsync(RemoteBotGroup group, CancellationToken cancellationToken = default)
    {
        try
        {
            var client = _connections.ClientOf(group.Host.Id) ?? await _connections.ConnectAsync(group.Host.Id).ConfigureAwait(false);
            var created = await client.CreateBotGroupThreadAsync(group.Id, cancellationToken).ConfigureAwait(false);
            return await UiAsync(() =>
            {
                var existing = group.Threads.FirstOrDefault(t => string.Equals(t.Id, created.Id, StringComparison.Ordinal));
                var thread = existing ?? new RemoteBotGroupThread(created.Id, created.Title);
                SyncBotGroupThreadFields(thread, created);
                if (existing is null)
                {
                    group.Threads.Add(thread);
                }
                group.Revision++;
                return thread;
            }).ConfigureAwait(false);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task RespondBotGroupApprovalAsync(
        RemoteBotGroup group,
        string approvalId,
        string? optionId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var client = _connections.ClientOf(group.Host.Id) ?? await _connections.ConnectAsync(group.Host.Id).ConfigureAwait(false);
            await client.RespondBotGroupApprovalAsync(new BotGroupApprovalRespondMessage
            {
                ApprovalId = approvalId,
                OptionId = optionId,
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    private void ApplyBotGroups(RemoteHost host, IReadOnlyList<BotGroupMessageDto> groupMessages)
    {
        List<RemoteBotGroup> target = [with(capacity: groupMessages.Count)];
        List<RemoteBotGroup> changedRooms = [];
        foreach (var msg in groupMessages)
        {
            var existing = host.BotGroups.FirstOrDefault(known => string.Equals(known.Id, msg.Id, StringComparison.Ordinal));
            var group = existing ?? new RemoteBotGroup(host, msg.Id, msg.Name);
            var roomChanged = existing is null
                || existing.Revision != msg.Revision
                || existing.LatestAt != msg.LatestAt
                || !string.Equals(existing.LatestText, msg.LatestText, StringComparison.Ordinal)
                || existing.IsWorking != msg.IsWorking
                || existing.PendingApprovalCount != msg.PendingApprovalCount
                || existing.Threads.Count != msg.Threads.Count;
            SyncBotGroupFields(group, msg);
            target.Add(group);
            if (roomChanged) changedRooms.Add(group);
        }
        Replace(host.BotGroups, target);
        foreach (var group in changedRooms) group.InvalidateRoom();
    }

    private static RemoteBotGroup UpsertBotGroup(RemoteHost host, BotGroupMessageDto msg)
    {
        var existing = host.BotGroups.FirstOrDefault(g => string.Equals(g.Id, msg.Id, StringComparison.Ordinal));
        var group = existing ?? new RemoteBotGroup(host, msg.Id, msg.Name);
        SyncBotGroupFields(group, msg);
        if (existing is null)
        {
            host.BotGroups.Insert(0, group);
        }
        return group;
    }

    private static void SyncBotGroupFields(RemoteBotGroup group, BotGroupMessageDto msg)
    {
        group.Name = msg.Name;
        group.Revision = msg.Revision;
        group.ReplyModeKind = string.IsNullOrWhiteSpace(msg.ReplyModeKind) ? "mentions" : msg.ReplyModeKind;
        group.ReplyModeBotId = msg.ReplyModeBotId;
        group.MaxHops = msg.MaxHops;
        group.IsUnread = msg.IsUnread;
        group.LatestAuthorName = msg.LatestAuthorName;
        group.LatestText = msg.LatestText;
        group.LatestAt = msg.LatestAt;
        group.PendingApprovalCount = msg.PendingApprovalCount;
        group.IsWorking = msg.IsWorking;
        group.CreatedAt = msg.CreatedAt;

        var members = msg.Members.Select(m =>
        {
            var member = group.Members.FirstOrDefault(known => string.Equals(known.BotId, m.BotId, StringComparison.Ordinal))
                ?? new RemoteBotGroupMember(m.BotId, m.ChatId, m.BotName);
            member.BotName = m.BotName;
            member.BotColor = string.IsNullOrWhiteSpace(m.BotColor) ? "#5B5BD6" : m.BotColor;
            member.BotIcon = m.BotIcon;
            member.AgentId = string.IsNullOrWhiteSpace(m.AgentId) ? "claude" : m.AgentId;
            member.IsPaused = m.IsPaused;
            return member;
        }).ToList();
        Replace(group.Members, members);

        var threads = msg.Threads.Select(t =>
        {
            var thread = group.Threads.FirstOrDefault(known => string.Equals(known.Id, t.Id, StringComparison.Ordinal))
                ?? new RemoteBotGroupThread(t.Id, t.Title);
            SyncBotGroupThreadFields(thread, t);
            return thread;
        }).ToList();
        Replace(group.Threads, threads);
    }

    private static void SyncBotGroupThreadFields(RemoteBotGroupThread thread, BotGroupThreadDto dto)
    {
        thread.Title = dto.Title;
        thread.CreatedAt = dto.CreatedAt;
        var members = dto.Members.Select(m =>
        {
            var member = thread.Members.FirstOrDefault(known => string.Equals(known.BotId, m.BotId, StringComparison.Ordinal))
                ?? new RemoteBotGroupMember(m.BotId, m.ChatId, m.BotName);
            member.BotName = m.BotName;
            member.BotColor = string.IsNullOrWhiteSpace(m.BotColor) ? "#5B5BD6" : m.BotColor;
            member.BotIcon = m.BotIcon;
            member.AgentId = string.IsNullOrWhiteSpace(m.AgentId) ? "claude" : m.AgentId;
            member.IsPaused = m.IsPaused;
            return member;
        }).ToList();
        Replace(thread.Members, members);
    }

    private static RemoteBotGroupEntry MapBotGroupEntry(BotGroupEntryDto dto) => new()
    {
        Id = dto.Id,
        GroupId = dto.GroupId,
        ThreadId = dto.ThreadId,
        Sequence = dto.Sequence,
        IsOwner = dto.IsOwner,
        AuthorBotId = dto.AuthorBotId,
        AuthorBotName = dto.AuthorBotName,
        Text = dto.Text,
        RequesterBotName = dto.RequesterBotName,
        IsMentionHandoff = dto.IsMentionHandoff,
        PausedByHopLimit = dto.PausedByHopLimit,
        HopDepth = dto.HopDepth,
        Turns = [.. dto.Turns.Select(t => new RemoteBotGroupTurn
        {
            OperationId = t.OperationId,
            BotId = t.BotId,
            BotName = t.BotName,
            BotColor = string.IsNullOrWhiteSpace(t.BotColor) ? "#5B5BD6" : t.BotColor,
            BotIcon = t.BotIcon,
            AgentId = string.IsNullOrWhiteSpace(t.AgentId) ? "claude" : t.AgentId,
            ChatId = t.ChatId,
            Status = string.IsNullOrWhiteSpace(t.Status) ? "queued" : t.Status,
            Reply = t.Reply,
            StreamingPreview = t.StreamingPreview,
            Error = t.Error,
            CreatedAt = t.CreatedAt,
            CompletedAt = t.CompletedAt,
        })],
        CreatedAt = dto.CreatedAt,
    };

    private static RemoteBotGroupApproval MapBotGroupApproval(BotGroupApprovalDto dto) => new()
    {
        ApprovalId = dto.ApprovalId,
        GroupId = dto.GroupId,
        ThreadId = dto.ThreadId,
        BotId = dto.BotId,
        BotName = dto.BotName,
        ChatId = dto.ChatId,
        Title = dto.Title,
        Detail = dto.Detail,
        WarningMessage = dto.WarningMessage,
        Options = [.. dto.Options.Select(o => new RemoteBotGroupApprovalOption(o.Id, o.Label, o.Detail))],
    };
}
