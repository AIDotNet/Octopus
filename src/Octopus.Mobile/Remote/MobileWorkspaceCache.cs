using System.Text.Json;
using System.Text.Json.Serialization;
using Octopus.Remote.Protocol;

namespace Octopus.Mobile.Remote;

/// <summary>
/// NativeAOT-safe disk + in-memory cache of the phone's workspace topology (hosts, cloud machine metadata,
/// projects, project groups, sessions, bots, bot groups, and agent catalogs) along with their per-domain
/// <see cref="SyncDigest"/> hashes for incremental <c>workspace/sync</c> requests.
/// Never stores secrets, tokens, or credentials; cleared on sign-out or account switch.
/// </summary>
internal sealed class MobileWorkspaceCache
{
    public const int SchemaVersion = 1;

    private readonly string? _cacheRoot;
    private readonly string? _hostsDir;
    private readonly Lock _gate = new();
    private readonly Lock _ioGate = new();
    private CachedWorkspaceIndex? _index;
    private readonly Dictionary<string, CachedHostWorkspaceSnapshot> _hosts = new(StringComparer.Ordinal);

    public MobileWorkspaceCache(string? dataDirectory)
    {
        if (!string.IsNullOrWhiteSpace(dataDirectory))
        {
            _cacheRoot = Path.Combine(dataDirectory, "cache");
            _hostsDir = Path.Combine(_cacheRoot, "hosts");
        }
    }

    public string? CacheDirectory => _cacheRoot;

    /// <summary>Loads the workspace index if present and matching <paramref name="scopeKey"/>; returns null on miss or mismatch.</summary>
    public CachedWorkspaceIndex? TryLoadIndex(string scopeKey)
    {
        if (string.IsNullOrWhiteSpace(scopeKey)) return null;
        lock (_gate)
        {
            if (_index is { } mem && string.Equals(mem.ScopeKey, scopeKey, StringComparison.Ordinal))
            {
                return mem;
            }
        }

        var path = IndexFilePath();
        if (path is null || !File.Exists(path)) return null;

        try
        {
            string json;
            lock (_ioGate)
            {
                if (!File.Exists(path)) return null;
                json = File.ReadAllText(path);
            }
            var parsed = JsonSerializer.Deserialize(json, MobileCacheJsonContext.Default.CachedWorkspaceIndex);
            if (parsed is null
                || parsed.Version != SchemaVersion
                || !string.Equals(parsed.ScopeKey, scopeKey, StringComparison.Ordinal))
            {
                return null;
            }

            lock (_gate)
            {
                _index = parsed;
            }
            return parsed;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Loads the cached snapshot for <paramref name="hostId"/> from memory or disk; null on miss.</summary>
    public CachedHostWorkspaceSnapshot? TryLoadHost(string hostId)
    {
        if (string.IsNullOrWhiteSpace(hostId)) return null;
        lock (_gate)
        {
            if (_hosts.TryGetValue(hostId, out var mem))
            {
                return mem;
            }
        }

        var path = HostFilePath(hostId);
        if (path is null || !File.Exists(path)) return null;

        try
        {
            string json;
            lock (_ioGate)
            {
                if (!File.Exists(path)) return null;
                json = File.ReadAllText(path);
            }
            var parsed = JsonSerializer.Deserialize(json, MobileCacheJsonContext.Default.CachedHostWorkspaceSnapshot);
            if (parsed is null
                || parsed.Version != SchemaVersion
                || !string.Equals(parsed.HostId, hostId, StringComparison.Ordinal))
            {
                return null;
            }

            lock (_gate)
            {
                _hosts[hostId] = parsed;
            }
            return parsed;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public void SaveIndex(CachedWorkspaceIndex index)
    {
        lock (_gate)
        {
            _index = index;
        }

        var path = IndexFilePath();
        if (path is null) return;
        WriteAtomic(path, JsonSerializer.SerializeToUtf8Bytes(index, MobileCacheJsonContext.Default.CachedWorkspaceIndex));
    }

    public void SaveHost(CachedHostWorkspaceSnapshot snapshot)
    {
        lock (_gate)
        {
            _hosts[snapshot.HostId] = snapshot;
        }

        var path = HostFilePath(snapshot.HostId);
        if (path is null) return;
        WriteAtomic(path, JsonSerializer.SerializeToUtf8Bytes(snapshot, MobileCacheJsonContext.Default.CachedHostWorkspaceSnapshot));
    }

    public void RemoveHost(string hostId)
    {
        if (string.IsNullOrWhiteSpace(hostId)) return;
        lock (_gate)
        {
            _hosts.Remove(hostId);
        }

        var path = HostFilePath(hostId);
        if (path is null) return;
        lock (_ioGate)
        {
            TryDelete(path);
        }
    }

    public void ClearAll()
    {
        lock (_gate)
        {
            _index = null;
            _hosts.Clear();
        }

        if (_cacheRoot is null) return;
        lock (_ioGate)
        {
            if (IndexFilePath() is { } indexPath) TryDelete(indexPath);
            if (_hostsDir is not null && Directory.Exists(_hostsDir))
            {
                try
                {
                    foreach (var file in Directory.GetFiles(_hostsDir))
                    {
                        TryDelete(file);
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }

    private string? IndexFilePath() =>
        _cacheRoot is null ? null : Path.Combine(_cacheRoot, "workspace-index.json");

    private string? HostFilePath(string hostId) =>
        _hostsDir is null ? null : Path.Combine(_hostsDir, SafeFileSegment(hostId) + ".json");

    private void WriteAtomic(string path, byte[] bytes)
    {
        lock (_ioGate)
        {
            string? temp = null;
            try
            {
                var dir = Path.GetDirectoryName(path)!;
                Directory.CreateDirectory(dir);
                temp = Path.Combine(dir, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
                File.WriteAllBytes(temp, bytes);
                File.Move(temp, path, overwrite: true);
                temp = null;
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

    internal static string SafeFileSegment(string raw)
    {
        var safe = new string([.. raw.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').Take(48)]);
        if (safe.Length > 0 && string.Equals(safe, raw, StringComparison.Ordinal))
        {
            return safe;
        }
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw)).AsSpan(0, 8));
        return safe.Length > 0 ? $"{safe}-{hash}" : hash;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

internal sealed class CachedWorkspaceIndex
{
    public int Version { get; set; } = MobileWorkspaceCache.SchemaVersion;
    public string ScopeKey { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string? DevicesETag { get; set; }
    public string? CloudMachinesETag { get; set; }
    public bool CloudEnabled { get; set; }
    public CachedCloudMachine? CloudMachine { get; set; }
    public List<CachedHostSummary> Hosts { get; set; } = [];
    public List<CachedAccountDevice> OtherDevices { get; set; } = [];
}

internal sealed class CachedHostSummary
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsPaired { get; set; }
    public bool AccountOnline { get; set; }
    public bool AcceptsPassword { get; set; }
    public DateTimeOffset? LastSeen { get; set; }
    public string? Platform { get; set; }
    public bool IsCloud { get; set; }
    public string? CloudMachineId { get; set; }
    public string? CloudState { get; set; }
    public string? CloudStage { get; set; }
    public bool DesktopEnabled { get; set; }
}

internal sealed class CachedAccountDevice
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsCurrent { get; set; }
    public bool IsOnline { get; set; }
    public DateTimeOffset? LastSeen { get; set; }
    public string? Platform { get; set; }
}

internal sealed class CachedCloudMachine
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? DeviceId { get; set; }
    public string State { get; set; } = "";
    public string Stage { get; set; } = "";
    public bool Online { get; set; }
    public bool Throttled { get; set; }
    public int CpuMilli { get; set; }
    public int MemoryMb { get; set; }
    public int DiskGb { get; set; }
    public int TrafficGb { get; set; }
    public long TotalTrafficBytes { get; set; }
    public long TrafficLimitBytes { get; set; }
    public long DiskPeakBytes { get; set; }
    public long DiskLimitBytes { get; set; }
    public string? LastError { get; set; }
    public bool DesktopEnabled { get; set; } = true;
}

internal sealed class CachedHostWorkspaceSnapshot
{
    public int Version { get; set; } = MobileWorkspaceCache.SchemaVersion;
    public string HostId { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public string? AgentsHash { get; set; }
    public List<AgentMessage> Agents { get; set; } = [];

    public string? ProjectsHash { get; set; }
    public List<ProjectMessage> Projects { get; set; } = [];
    public List<ProjectGroupMessage> ProjectGroups { get; set; } = [];

    public Dictionary<string, string> ItemHashes { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, List<ItemMessage>> ItemsByProject { get; set; } = new(StringComparer.Ordinal);

    public string? BotsHash { get; set; }
    public List<BotMessage> Bots { get; set; } = [];

    public string? BotGroupsHash { get; set; }
    public List<BotGroupMessageDto> BotGroups { get; set; } = [];
}

internal sealed class CachedConversationSnapshot
{
    public int Version { get; set; } = MobileConversationCache.SchemaVersion;
    public string HostId { get; set; } = "";
    public string ItemId { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public AcpSnapshotMessage Snapshot { get; set; } = new();
    public Dictionary<string, string> EntryHashes { get; set; } = new(StringComparer.Ordinal);
}

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CachedWorkspaceIndex))]
[JsonSerializable(typeof(CachedHostSummary))]
[JsonSerializable(typeof(CachedAccountDevice))]
[JsonSerializable(typeof(CachedCloudMachine))]
[JsonSerializable(typeof(CachedHostWorkspaceSnapshot))]
[JsonSerializable(typeof(CachedConversationSnapshot))]
internal sealed partial class MobileCacheJsonContext : JsonSerializerContext;
