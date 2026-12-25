using Octopus.App.Activity;
using Octopus.Core.Projects;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;

namespace Octopus.Runtime.Headless;

// Devices whose conversation went away under them. Only one side may hold an ACP session, so when the desktop app takes
// it back the headless conversation closes while devices still show it. They hear about it once more when there is
// something new to read, by being told to attach again.
public sealed partial class HeadlessHostWorkspace
{
    private readonly Dictionary<string, List<WatchedAttachment>> _watchers = new(StringComparer.Ordinal);

    private WatchedAttachment Watch(HeadlessAcpConversation conversation, Action<AcpUpdateMessage> updated)
    {
        var watcher = new WatchedAttachment(this, conversation, updated, conversation.Attach(updated));
        lock (_watchers)
        {
            if (!_watchers.TryGetValue(conversation.ItemId, out var list)) _watchers[conversation.ItemId] = list = [];
            list.Add(watcher);
        }
        return watcher;
    }

    private void Forget(WatchedAttachment watcher)
    {
        lock (_watchers)
        {
            if (!_watchers.TryGetValue(watcher.Conversation.ItemId, out var list)) return;
            list.Remove(watcher);
            if (list.Count == 0) _watchers.Remove(watcher.Conversation.ItemId);
        }
    }

    private List<WatchedAttachment> LeftBehind(string itemId)
    {
        var current = _conversations.Find(itemId);
        lock (_watchers)
        {
            return _watchers.TryGetValue(itemId, out var list) ? [.. list.Where(watcher => !ReferenceEquals(watcher.Conversation, current))] : [];
        }
    }

    /// <summary>Makes the devices that still show a closed conversation of the item attach to the one there is now.</summary>
    private void ResyncLeftBehind(string itemId)
    {
        foreach (var watcher in LeftBehind(itemId)) watcher.Resync();
    }

    // Propagate desktop-originated activity changes (GUI & terminal sessions, plus bot chats) to connected remote
    // clients, and resync left-behind watchers when a desktop turn finishes.
    private void OnDesktopActivityChanged(object? sender, string itemId)
    {
        ItemMessage? message = null;
        var isBotChat = false;
        lock (_projectsGate)
        {
            var foundInProjects = false;
            foreach (var candidate in ActiveProjectsLocked())
            {
                var found = candidate.Items.FirstOrDefault(i => i.Id == itemId);
                if (found is null) continue;
                foundInProjects = true;
                // Only local projects are exported by HeadlessHostWorkspace; mirrored remote/SSH project activity
                // must not be echoed back to peers (which causes bidirectional Working <-> Idle oscillation loops).
                if (ProjectLocation.IsOnThisComputer(candidate) && IsSessionItem(found))
                {
                    message = ToItemMessage(candidate, found);
                }
                break;
            }

            if (!foundInProjects && TryFindBotItem(itemId, out var backing, out var botItem) && IsSessionItem(botItem))
            {
                message = ToItemMessage(backing, botItem);
                isBotChat = true;
            }
        }

        if (message is not null)
        {
            ItemChanged?.Invoke(message);
            if (isBotChat)
            {
                BotsChanged?.Invoke();
                Changed?.Invoke();
            }
        }

        var watchers = LeftBehind(itemId);
        if (watchers.Count == 0) return;
        var busy = _activity?.Of(itemId) is ItemActivity.Working or ItemActivity.Waiting;
        foreach (var watcher in watchers)
        {
            if (busy)
            {
                watcher.SawTurn = true;
            }
            else if (watcher.SawTurn)
            {
                watcher.SawTurn = false;
                watcher.Resync();
            }
        }
    }

    private sealed class WatchedAttachment(HeadlessHostWorkspace owner, HeadlessAcpConversation conversation, Action<AcpUpdateMessage> updated, IAcpAttachment inner)
        : IAcpAttachment
    {
        public HeadlessAcpConversation Conversation => conversation;
        /// <summary>The desktop app started a turn since the conversation closed.</summary>
        public bool SawTurn { get; set; }
        public AcpSnapshotMessage Snapshot => inner.Snapshot;

        public void Resync() => updated(new AcpUpdateMessage { ItemId = conversation.ItemId, Resync = true });

        public void Dispose()
        {
            owner.Forget(this);
            inner.Dispose();
        }
    }
}
