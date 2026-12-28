using System.Text.Json;
using Octopus.Remote.Protocol;

namespace Octopus.Mobile.Remote;

/// <summary>
/// Bounded LRU memory + disk cache of recent ACP GUI conversation snapshots and per-entry content digests.
/// Enables instant hydration and Tier 1 (epoch/sequence) + Tier 2 (entry-hash diff) incremental <c>acp/attach</c>
/// across page navigations, background resumes, reconnects, and cold app restarts.
/// </summary>
internal sealed class MobileConversationCache
{
    public const int SchemaVersion = 1;
    public const int DefaultMaxMemoryConversations = 8;
    public const int DefaultMaxDiskConversations = 24;
    public const long DefaultMaxDiskBytes = 16L * 1024 * 1024;

    private readonly string? _dir;
    private readonly int _maxMemory;
    private readonly int _maxDisk;
    private readonly long _maxDiskBytes;
    private readonly Lock _gate = new();
    private readonly Lock _ioGate = new();
    private readonly Dictionary<string, CachedConversationSnapshot> _memory = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _lru = new();

    public MobileConversationCache(
        string? dataDirectory,
        int maxMemory = DefaultMaxMemoryConversations,
        int maxDisk = DefaultMaxDiskConversations,
        long maxDiskBytes = DefaultMaxDiskBytes)
    {
        _dir = string.IsNullOrWhiteSpace(dataDirectory) ? null : Path.Combine(dataDirectory, "cache", "conversations");
        _maxMemory = Math.Max(1, maxMemory);
        _maxDisk = Math.Max(1, maxDisk);
        _maxDiskBytes = Math.Max(64 * 1024, maxDiskBytes);
    }

    public CachedConversationSnapshot? TryLoad(string hostId, string itemId)
    {
        if (string.IsNullOrWhiteSpace(hostId) || string.IsNullOrWhiteSpace(itemId)) return null;
        var key = KeyOf(hostId, itemId);
        lock (_gate)
        {
            if (_memory.TryGetValue(key, out var mem))
            {
                TouchLocked(key);
                return mem;
            }
        }

        var path = FilePath(hostId, itemId);
        if (path is null || !File.Exists(path)) return null;

        try
        {
            string json;
            lock (_ioGate)
            {
                if (!File.Exists(path)) return null;
                json = File.ReadAllText(path);
            }
            var parsed = JsonSerializer.Deserialize(json, MobileCacheJsonContext.Default.CachedConversationSnapshot);
            if (parsed is null
                || parsed.Version != SchemaVersion
                || !string.Equals(parsed.HostId, hostId, StringComparison.Ordinal)
                || !string.Equals(parsed.ItemId, itemId, StringComparison.Ordinal))
            {
                return null;
            }

            if (parsed.EntryHashes.Count == 0 && parsed.Snapshot.Entries.Count > 0)
            {
                foreach (var entry in parsed.Snapshot.Entries)
                {
                    parsed.EntryHashes[entry.Id] = SyncDigest.ComputeEntry(entry);
                }
            }

            lock (_gate)
            {
                PutMemoryLocked(key, parsed);
            }
            return parsed;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Merges an incoming <see cref="AcpSnapshotMessage"/> (full, Tier 1 resumed, or Tier 2 entry-hash diff) with
    /// any previously cached snapshot, stores the full authoritative result in memory, and optionally flushes to disk.
    /// </summary>
    public CachedConversationSnapshot MergeAndStore(string hostId, string itemId, AcpSnapshotMessage incoming, bool persistToDisk = true)
    {
        var previous = TryLoad(hostId, itemId);
        var merged = MergeSnapshot(hostId, itemId, previous, incoming);
        var key = KeyOf(hostId, itemId);
        lock (_gate)
        {
            PutMemoryLocked(key, merged);
        }
        if (persistToDisk)
        {
            Persist(merged);
        }
        return merged;
    }

    /// <summary>
    /// Applies a live <see cref="AcpUpdateMessage"/> to the in-memory cached snapshot so leaving the page or
    /// reconnecting immediately has exact hashes and sequence numbers without re-reading the UI model.
    /// </summary>
    public bool ApplyLiveUpdate(string hostId, string itemId, AcpUpdateMessage update)
    {
        var key = KeyOf(hostId, itemId);
        lock (_gate)
        {
            if (!_memory.TryGetValue(key, out var cached)) return false;
            var applied = ApplyUpdateToCached(cached, update);
            if (applied)
            {
                cached.UpdatedAt = DateTimeOffset.UtcNow;
                TouchLocked(key);
            }
            return applied;
        }
    }

    /// <summary>Flushes the in-memory snapshot for <paramref name="itemId"/> to disk (for example on page close or backgrounding).</summary>
    public void Flush(string hostId, string itemId)
    {
        var key = KeyOf(hostId, itemId);
        CachedConversationSnapshot? snapshot;
        lock (_gate)
        {
            if (!_memory.TryGetValue(key, out snapshot)) return;
        }
        Persist(snapshot);
    }

    /// <summary>Flushes all currently cached in-memory conversations to disk.</summary>
    public void FlushAll()
    {
        List<CachedConversationSnapshot> all;
        lock (_gate)
        {
            all = [.. _memory.Values];
        }
        foreach (var item in all)
        {
            Persist(item);
        }
    }

    public void Remove(string hostId, string itemId)
    {
        var key = KeyOf(hostId, itemId);
        lock (_gate)
        {
            if (_memory.Remove(key)) _lru.Remove(key);
        }
        var path = FilePath(hostId, itemId);
        if (path is null) return;
        lock (_ioGate)
        {
            TryDelete(path);
        }
    }

    public void RemoveHost(string hostId)
    {
        var prefix = hostId + "\0";
        lock (_gate)
        {
            foreach (var key in _memory.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            {
                _memory.Remove(key);
                _lru.Remove(key);
            }
        }
        if (_dir is null || !Directory.Exists(_dir)) return;
        var filePrefix = MobileWorkspaceCache.SafeFileSegment(hostId) + "_";
        lock (_ioGate)
        {
            try
            {
                foreach (var file in Directory.GetFiles(_dir))
                {
                    if (Path.GetFileName(file).StartsWith(filePrefix, StringComparison.Ordinal))
                    {
                        TryDelete(file);
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    public void ClearAll()
    {
        lock (_gate)
        {
            _memory.Clear();
            _lru.Clear();
        }
        if (_dir is null || !Directory.Exists(_dir)) return;
        lock (_ioGate)
        {
            try
            {
                foreach (var file in Directory.GetFiles(_dir))
                {
                    TryDelete(file);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// Builds an <see cref="AcpAttachMessage"/> populated with cached resume epoch, sequence, composer/switchable
    /// digests, and per-entry digests when available.
    /// </summary>
    public AcpAttachMessage BuildAttachRequest(string hostId, string itemId, bool reconnect, bool supportsResume)
    {
        var request = new AcpAttachMessage
        {
            ItemId = itemId,
            Reconnect = reconnect,
        };
        if (!supportsResume) return request;

        var cached = TryLoad(hostId, itemId);
        if (cached is null) return request;

        lock (_gate)
        {
            var snap = cached.Snapshot;
            if (!string.IsNullOrEmpty(snap.Epoch))
            {
                request.ResumeEpoch = snap.Epoch;
                request.ResumeSequence = snap.Sequence;
            }
            request.KnownComposerHash = snap.ComposerHash ?? SyncDigest.ComputeComposer(snap.Composer);
            request.KnownSwitchableAgentsHash = snap.SwitchableAgentsHash ?? SyncDigest.ComputeSwitchableAgents(snap.SwitchableAgents);
            if (cached.EntryHashes.Count > 0)
            {
                request.KnownEntryHashes = new Dictionary<string, string>(cached.EntryHashes, StringComparer.Ordinal);
            }
        }
        return request;
    }

    internal static CachedConversationSnapshot MergeSnapshot(
        string hostId,
        string itemId,
        CachedConversationSnapshot? previous,
        AcpSnapshotMessage incoming)
    {
        var prevSnap = previous?.Snapshot;
        var composer = incoming.ComposerUnchanged && prevSnap is not null ? prevSnap.Composer : incoming.Composer;
        var switchable = incoming.SwitchableAgentsUnchanged && prevSnap is not null ? prevSnap.SwitchableAgents : incoming.SwitchableAgents;
        var composerHash = incoming.ComposerHash ?? (incoming.ComposerUnchanged ? prevSnap?.ComposerHash : null) ?? SyncDigest.ComputeComposer(composer);
        var switchableHash = incoming.SwitchableAgentsHash ?? (incoming.SwitchableAgentsUnchanged ? prevSnap?.SwitchableAgentsHash : null) ?? SyncDigest.ComputeSwitchableAgents(switchable);

        if (incoming.Resumed && previous is not null && prevSnap is not null)
        {
            var cloned = CloneCached(previous);
            if (incoming.MissedUpdates is { Count: > 0 } missed)
            {
                foreach (var u in missed)
                {
                    ApplyUpdateToCached(cloned, u);
                }
            }
            var s = cloned.Snapshot;
            s.ItemId = itemId;
            s.ProtocolVersion = incoming.ProtocolVersion;
            s.Epoch = incoming.Epoch ?? s.Epoch;
            s.Sequence = Math.Max(s.Sequence, incoming.Sequence);
            s.Resumed = false;
            s.MissedUpdates = null;
            s.EntryOrder = null;
            s.State = incoming.State;
            s.StatusDetail = incoming.StatusDetail;
            s.ErrorText = incoming.ErrorText;
            s.AgentId = incoming.AgentId ?? s.AgentId;
            s.AgentName = incoming.AgentName;
            s.HasEarlier = incoming.HasEarlier;
            s.QueuedCount = incoming.QueuedCount;
            s.QueuedPrompts = incoming.QueuedPrompts;
            s.Composer = composer;
            s.ComposerUnchanged = false;
            s.ComposerHash = composerHash;
            s.SwitchableAgents = switchable;
            s.SwitchableAgentsUnchanged = false;
            s.SwitchableAgentsHash = switchableHash;
            s.Tasks = incoming.Tasks;
            s.Subagents = incoming.Subagents;
            s.Telemetry = incoming.Telemetry;
            s.PendingHandoffBanner = incoming.PendingHandoffBanner;
            s.CanFork = incoming.CanFork;
            s.CanListSessions = incoming.CanListSessions;
            cloned.UpdatedAt = DateTimeOffset.UtcNow;
            return cloned;
        }

        List<AcpEntryMessage> entries;
        Dictionary<string, string> hashes = new(StringComparer.Ordinal);

        if (incoming.EntryOrder is { } order && previous is not null && prevSnap is not null)
        {
            var prevById = prevSnap.Entries.GroupBy(e => e.Id, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var incomingById = incoming.Entries.GroupBy(e => e.Id, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            entries = [with(capacity: order.Count)];
            foreach (var id in order)
            {
                if (incomingById.TryGetValue(id, out var updated))
                {
                    entries.Add(updated);
                    hashes[id] = SyncDigest.ComputeEntry(updated);
                }
                else if (prevById.TryGetValue(id, out var kept))
                {
                    entries.Add(kept);
                    hashes[id] = previous.EntryHashes.TryGetValue(id, out var existingHash)
                        ? existingHash
                        : SyncDigest.ComputeEntry(kept);
                }
            }
        }
        else
        {
            entries = [.. incoming.Entries];
            foreach (var entry in entries)
            {
                hashes[entry.Id] = SyncDigest.ComputeEntry(entry);
            }
        }

        var normalized = new AcpSnapshotMessage
        {
            ItemId = itemId,
            ProtocolVersion = incoming.ProtocolVersion,
            Epoch = incoming.Epoch,
            Sequence = incoming.Sequence,
            State = incoming.State,
            StatusDetail = incoming.StatusDetail,
            ErrorText = incoming.ErrorText,
            AgentId = incoming.AgentId,
            AgentName = incoming.AgentName,
            SwitchableAgents = switchable,
            SwitchableAgentsHash = switchableHash,
            PendingHandoffBanner = incoming.PendingHandoffBanner,
            Entries = entries,
            HasEarlier = incoming.HasEarlier,
            QueuedCount = incoming.QueuedCount,
            QueuedPrompts = incoming.QueuedPrompts,
            Composer = composer,
            ComposerHash = composerHash,
            Tasks = incoming.Tasks,
            Subagents = incoming.Subagents,
            Telemetry = incoming.Telemetry,
            CanFork = incoming.CanFork,
            CanListSessions = incoming.CanListSessions,
        };

        return new CachedConversationSnapshot
        {
            Version = SchemaVersion,
            HostId = hostId,
            ItemId = itemId,
            UpdatedAt = DateTimeOffset.UtcNow,
            Snapshot = normalized,
            EntryHashes = hashes,
        };
    }

    internal static bool ApplyUpdateToCached(CachedConversationSnapshot cached, AcpUpdateMessage update)
    {
        var snap = cached.Snapshot;
        if (update.Sequence <= snap.Sequence) return false;
        if (update.Sequence > snap.Sequence + 1)
        {
            // Gap detected: clear epoch so next attach falls back to Tier 2 entry-hash diff instead of invalid Tier 1.
            snap.Epoch = null;
            return false;
        }

        snap.Sequence = update.Sequence;
        var entries = snap.Entries;

        foreach (var removedId in update.Removed)
        {
            cached.EntryHashes.Remove(removedId);
            for (var i = entries.Count - 1; i >= 0; i--)
            {
                if (string.Equals(entries[i].Id, removedId, StringComparison.Ordinal))
                {
                    entries.RemoveAt(i);
                }
            }
        }

        foreach (var upsert in update.Upserts)
        {
            var idx = IndexOfEntry(entries, upsert.Id);
            if (idx >= 0)
            {
                entries[idx] = upsert;
            }
            else
            {
                var afterIdx = upsert.AfterId is { } afterId ? IndexOfEntry(entries, afterId) : -1;
                if (afterIdx >= 0) entries.Insert(afterIdx + 1, upsert);
                else if (upsert.AfterId is null || !snap.HasEarlier) entries.Add(upsert);
            }
            cached.EntryHashes[upsert.Id] = SyncDigest.ComputeEntry(upsert);
        }

        if (update.BlockDeltas is { Count: > 0 } deltas)
        {
            HashSet<string>? dirtyEntries = null;
            foreach (var delta in deltas)
            {
                var idx = IndexOfEntry(entries, delta.EntryId);
                if (idx < 0) continue;
                var entry = entries[idx];
                entry.Blocks ??= [];
                var blockIdx = -1;
                for (var b = 0; b < entry.Blocks.Count; b++)
                {
                    if (string.Equals(entry.Blocks[b].Id, delta.BlockId, StringComparison.Ordinal))
                    {
                        blockIdx = b;
                        break;
                    }
                }
                if (blockIdx >= 0)
                {
                    var block = entry.Blocks[blockIdx];
                    if (!string.IsNullOrEmpty(delta.AppendText)) block.Text = (block.Text ?? "") + delta.AppendText;
                    if (delta.IsStreaming is { } streaming) block.IsStreaming = streaming;
                }
                else
                {
                    var created = new AcpBlockMessage
                    {
                        Id = delta.BlockId,
                        Kind = delta.Kind,
                        Text = delta.AppendText ?? "",
                        IsStreaming = delta.IsStreaming ?? true,
                    };
                    var afterBlockIdx = -1;
                    if (!string.IsNullOrEmpty(delta.AfterBlockId))
                    {
                        for (var b = 0; b < entry.Blocks.Count; b++)
                        {
                            if (string.Equals(entry.Blocks[b].Id, delta.AfterBlockId, StringComparison.Ordinal))
                            {
                                afterBlockIdx = b;
                                break;
                            }
                        }
                    }
                    if (afterBlockIdx >= 0) entry.Blocks.Insert(afterBlockIdx + 1, created);
                    else entry.Blocks.Add(created);
                }

                // Also keep legacy flattened Text/Thought fields aligned for v1 hash parity.
                if (delta.Kind == AcpBlockKinds.Markdown && !string.IsNullOrEmpty(delta.AppendText))
                {
                    entry.Text = (entry.Text ?? "") + delta.AppendText;
                }
                else if (delta.Kind == AcpBlockKinds.Thought && !string.IsNullOrEmpty(delta.AppendText))
                {
                    entry.Thought = (entry.Thought ?? "") + delta.AppendText;
                }

                (dirtyEntries ??= new HashSet<string>(StringComparer.Ordinal)).Add(entry.Id);
            }

            if (dirtyEntries is not null)
            {
                foreach (var id in dirtyEntries)
                {
                    var idx = IndexOfEntry(entries, id);
                    if (idx >= 0) cached.EntryHashes[id] = SyncDigest.ComputeEntry(entries[idx]);
                }
            }
        }

        if (entries.Count > AcpLimits.SnapshotEntries)
        {
            var excess = entries.Count - AcpLimits.SnapshotEntries;
            for (var i = 0; i < excess; i++)
            {
                cached.EntryHashes.Remove(entries[i].Id);
            }
            entries.RemoveRange(0, excess);
            snap.HasEarlier = true;
        }

        if (update.State is { } state)
        {
            snap.State = state;
            if (update.StatusDetail is null) snap.StatusDetail = null;
            if (update.ErrorText is null && state != AcpStates.Error) snap.ErrorText = null;
        }
        if (update.StatusDetail is not null) snap.StatusDetail = update.StatusDetail;
        if (update.ErrorText is not null) snap.ErrorText = update.ErrorText;
        if (update.AgentId is not null) snap.AgentId = update.AgentId;
        if (update.AgentName is not null) snap.AgentName = update.AgentName;
        if (update.QueuedPrompts is not null)
        {
            snap.QueuedPrompts = update.QueuedPrompts;
            snap.QueuedCount = update.QueuedPrompts.Count;
        }
        else if (update.QueuedCount is { } qc)
        {
            snap.QueuedCount = qc;
            if (qc == 0) snap.QueuedPrompts = null;
        }
        if (update.Composer is not null)
        {
            snap.Composer = update.Composer;
            snap.ComposerHash = SyncDigest.ComputeComposer(update.Composer);
        }
        if (update.SwitchableAgents is not null)
        {
            snap.SwitchableAgents = update.SwitchableAgents;
            snap.SwitchableAgentsHash = SyncDigest.ComputeSwitchableAgents(update.SwitchableAgents);
        }
        if (update.Tasks is not null) snap.Tasks = update.Tasks;
        if (update.Subagents is not null) snap.Subagents = update.Subagents;
        if (update.Telemetry is not null) snap.Telemetry = update.Telemetry;
        if (update.PendingHandoffBanner is not null) snap.PendingHandoffBanner = update.PendingHandoffBanner.Length == 0 ? null : update.PendingHandoffBanner;

        return true;
    }

    private static CachedConversationSnapshot CloneCached(CachedConversationSnapshot source)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(source, MobileCacheJsonContext.Default.CachedConversationSnapshot);
        return JsonSerializer.Deserialize(bytes, MobileCacheJsonContext.Default.CachedConversationSnapshot)
            ?? new CachedConversationSnapshot { HostId = source.HostId, ItemId = source.ItemId };
    }

    private static int IndexOfEntry(List<AcpEntryMessage> entries, string id)
    {
        for (var i = 0; i < entries.Count; i++)
        {
            if (string.Equals(entries[i].Id, id, StringComparison.Ordinal)) return i;
        }
        return -1;
    }

    private void PutMemoryLocked(string key, CachedConversationSnapshot snapshot)
    {
        _memory[key] = snapshot;
        TouchLocked(key);
        while (_memory.Count > _maxMemory && _lru.Last is { } oldest)
        {
            _lru.RemoveLast();
            _memory.Remove(oldest.Value);
        }
    }

    private void TouchLocked(string key)
    {
        _lru.Remove(key);
        _lru.AddFirst(key);
    }

    private void Persist(CachedConversationSnapshot snapshot)
    {
        var path = FilePath(snapshot.HostId, snapshot.ItemId);
        if (path is null) return;

        byte[] bytes;
        lock (_gate)
        {
            bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, MobileCacheJsonContext.Default.CachedConversationSnapshot);
        }

        lock (_ioGate)
        {
            string? temp = null;
            try
            {
                Directory.CreateDirectory(_dir!);
                temp = Path.Combine(_dir!, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
                File.WriteAllBytes(temp, bytes);
                File.Move(temp, path, overwrite: true);
                temp = null;
                PruneDiskLocked();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
            finally
            {
                if (temp is not null) TryDelete(temp);
            }
        }
    }

    private void PruneDiskLocked()
    {
        if (_dir is null || !Directory.Exists(_dir)) return;
        try
        {
            var files = Directory.GetFiles(_dir, "*.json")
                .Select(static p => new FileInfo(p))
                .OrderByDescending(static f => f.LastWriteTimeUtc)
                .ToList();
            long totalBytes = 0;
            for (var i = 0; i < files.Count; i++)
            {
                totalBytes += files[i].Length;
                if (i >= _maxDisk || totalBytes > _maxDiskBytes)
                {
                    TryDelete(files[i].FullName);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private string? FilePath(string hostId, string itemId) =>
        _dir is null
            ? null
            : Path.Combine(_dir, $"{MobileWorkspaceCache.SafeFileSegment(hostId)}_{MobileWorkspaceCache.SafeFileSegment(itemId)}.json");

    private static string KeyOf(string hostId, string itemId) => $"{hostId}\0{itemId}";

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
