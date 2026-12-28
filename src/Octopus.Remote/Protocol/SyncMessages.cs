using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Octopus.Remote.Protocol;

/// <summary>
/// Deterministic, NativeAOT-safe content digests shared by host and client for incremental workspace,
/// ACP conversation, and Bot Group synchronization. Using canonical JSON SHA-256 prefixes guarantees
/// change detection across reconnects and host restarts without maintaining fragile cross-layer revision counters.
/// </summary>
public static class SyncDigest
{
    private const int DigestBytes = 16;

    /// <summary>Computes a 32-character lowercase hex SHA-256 prefix over the serialized JSON of <paramref name="value"/>.</summary>
    public static string Compute<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        var utf8 = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(utf8, hash);
        return Convert.ToHexStringLower(hash[..DigestBytes]);
    }

    public static string ComputeAgents(IReadOnlyList<AgentMessage> agents) =>
        Compute(new AgentListMessage { Agents = agents is List<AgentMessage> list ? list : [.. agents] }, RemoteJsonContext.Default.AgentListMessage);

    public static string ComputeProjects(IReadOnlyList<ProjectMessage> projects, IReadOnlyList<ProjectGroupMessage>? groups) =>
        Compute(new ProjectListMessage
        {
            Projects = projects is List<ProjectMessage> pList ? pList : [.. projects],
            Groups = groups is null ? null : groups is List<ProjectGroupMessage> gList ? gList : [.. groups],
        }, RemoteJsonContext.Default.ProjectListMessage);

    public static string ComputeItems(IReadOnlyList<ItemMessage> items) =>
        Compute(new ItemListMessage { Items = items is List<ItemMessage> list ? list : [.. items] }, RemoteJsonContext.Default.ItemListMessage);

    public static string ComputeBots(IReadOnlyList<BotMessage> bots) =>
        Compute(new BotListMessage { Bots = bots is List<BotMessage> list ? list : [.. bots] }, RemoteJsonContext.Default.BotListMessage);

    public static string ComputeBotGroups(IReadOnlyList<BotGroupMessageDto> groups) =>
        Compute(new BotGroupListMessage { Groups = groups is List<BotGroupMessageDto> list ? list : [.. groups] }, RemoteJsonContext.Default.BotGroupListMessage);

    public static string ComputeComposer(AcpComposerMessage composer) =>
        Compute(composer, RemoteJsonContext.Default.AcpComposerMessage);

    public static string ComputeSwitchableAgents(IReadOnlyList<AcpSwitchableAgentMessage>? switchable) =>
        switchable is not { Count: > 0 }
            ? "empty"
            : Compute(switchable is List<AcpSwitchableAgentMessage> list ? list : [.. switchable], RemoteJsonContext.Default.ListAcpSwitchableAgentMessage);

    public static string ComputeEntry(AcpEntryMessage entry) =>
        Compute(entry, RemoteJsonContext.Default.AcpEntryMessage);

    public static string ComputeBotGroupEntry(BotGroupEntryDto entry) =>
        Compute(entry, RemoteJsonContext.Default.BotGroupEntryDto);

    public static string ComputeBotGroupApprovals(IReadOnlyList<BotGroupApprovalDto> approvals) =>
        approvals.Count == 0
            ? "empty"
            : Compute(approvals is List<BotGroupApprovalDto> list ? list : [.. approvals], RemoteJsonContext.Default.ListBotGroupApprovalDto);
}

/// <summary>
/// Parameters for <see cref="RemoteMethods.WorkspaceSync"/> (<see cref="RemoteMethods.CapabilityWorkspaceSyncV2"/>).
/// The client sends content hashes from its local cache; the host returns only domains and project item lists
/// whose current digest differs, turning a 4 + N full reload into a single minimal-payload RPC.
/// </summary>
public sealed class WorkspaceSyncRequestMessage
{
    public bool IncludeAgents { get; set; } = true;
    public bool IncludeBots { get; set; } = true;
    public bool IncludeBotGroups { get; set; } = true;
    public string? AgentsHash { get; set; }
    public string? ProjectsHash { get; set; }
    public Dictionary<string, string>? ItemHashes { get; set; }
    public string? BotsHash { get; set; }
    public string? BotGroupsHash { get; set; }
}

/// <summary>
/// Incremental workspace sync response for <see cref="RemoteMethods.WorkspaceSync"/>.
/// Any domain whose hash matched the client's request is omitted (null). When <see cref="Unchanged"/> is true,
/// every requested domain matched and no payloads are transferred.
/// </summary>
public sealed class WorkspaceSyncMessage
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Unchanged { get; set; }

    public string? AgentsHash { get; set; }
    public List<AgentMessage>? Agents { get; set; }

    public string? ProjectsHash { get; set; }
    public List<ProjectMessage>? Projects { get; set; }
    public List<ProjectGroupMessage>? ProjectGroups { get; set; }

    /// <summary>Current per-project item list hashes for all active projects (omitted when <see cref="Unchanged"/> is true).</summary>
    public Dictionary<string, string>? ItemHashes { get; set; }

    /// <summary>Item lists only for projects whose hash differed from <see cref="WorkspaceSyncRequestMessage.ItemHashes"/>.</summary>
    public Dictionary<string, List<ItemMessage>>? Items { get; set; }

    /// <summary>Project IDs present in <see cref="WorkspaceSyncRequestMessage.ItemHashes"/> that no longer exist on the host.</summary>
    public List<string>? RemovedProjectIds { get; set; }

    public string? BotsHash { get; set; }
    public List<BotMessage>? Bots { get; set; }

    public string? BotGroupsHash { get; set; }
    public List<BotGroupMessageDto>? BotGroups { get; set; }
}
