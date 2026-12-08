using System.Text.Json;
using System.Text.Json.Serialization;
using Octopus.Core.Agents;
using Octopus.Core.Mcp;
using Octopus.Core.Sandboxes;

namespace Octopus.Core.Projects;

/// <summary>Origin tags for merged configuration records so UI can distinguish read-only team-sourced entries.</summary>
public static class ConfigOrigins
{
    public const string Team = "team";
}

/// <summary>
/// Project-scoped shared team configuration persisted in <c>&lt;workspaceRoot&gt;/.octopus/team.json</c>.
/// Never stores literal credentials, local accounts, or machine-specific home paths.
/// </summary>
public sealed class TeamConfigDocument
{
    public const int CurrentSchemaVersion = 1;
    public const string RelativeFilePath = ".octopus/team.json";

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    /// <summary>Optional default agent id preferred for this project (non-executable default).</summary>
    public string? DefaultAgentId { get; set; }

    /// <summary>Optional non-secret per-agent default presets keyed by agent id.</summary>
    public Dictionary<string, TeamAgentDefaults> AgentDefaults { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Project-scoped MCP server definitions (executable surface — gated on Workspace Trust).</summary>
    public List<TeamMcpServerConfig> McpServers { get; set; } = [];

    /// <summary>Shared Run/Test configurations (executable surface — gated on Workspace Trust).</summary>
    public List<TeamRunConfiguration> RunConfigurations { get; set; } = [];

    /// <summary>Optional non-path sandbox policy defaults (network policy, git mount mode, worktree mode).</summary>
    public TeamSandboxDefaults? Sandbox { get; set; }
}

/// <summary>Non-secret per-agent preset stored inside <c>.octopus/team.json</c>.</summary>
public sealed class TeamAgentDefaults
{
    public string? Model { get; set; }
    public string? Effort { get; set; }
    public string? Permission { get; set; }
    public AgentSurface? Surface { get; set; }
    public bool? Fast { get; set; }
}

/// <summary>
/// Project-scoped MCP server entry inside <c>.octopus/team.json</c>.
/// <see cref="Env"/> and <see cref="Headers"/> allow only plain non-secrets, <c>${ENV_VAR}</c>, or
/// <c>octo-secret://team/&lt;project&gt;/&lt;key&gt;</c> placeholders — never literal secrets.
/// </summary>
public sealed class TeamMcpServerConfig
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string Transport { get; set; } = McpTransportKinds.Stdio;
    public bool Enabled { get; set; } = true;

    // stdio transport (bare command or workspace-relative path; never traversal or absolute home path)
    public string? Command { get; set; }
    public List<string> Args { get; set; } = [];
    public Dictionary<string, string> Env { get; set; } = new(StringComparer.Ordinal);

    // http / sse transport
    public string? Url { get; set; }
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.Ordinal);

    // per-agent assignment
    public string AssignMode { get; set; } = McpAssignModes.All;
    public List<string> AssignedAgentIds { get; set; } = [];
}

/// <summary>Shared Run/Test command entry inside <c>.octopus/team.json</c>.</summary>
public sealed class TeamRunConfiguration
{
    /// <summary>Optional stable id; falls back to normalized name when omitted.</summary>
    public string? Id { get; set; }
    public string Name { get; set; } = "";
    public string Command { get; set; } = "";

    /// <summary>Optional working directory relative to the active worktree/project root (validated against traversal).</summary>
    public string? WorkingDirectory { get; set; }

    /// <summary>Non-secret environment variables.</summary>
    public Dictionary<string, string> Env { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Secret environment variable keys whose values each teammate supplies locally in <c>ISecretStore</c>.</summary>
    public List<string> SecretEnvKeys { get; set; } = [];
}

/// <summary>Non-path sandbox policy defaults inside <c>.octopus/team.json</c> (no host mounts, endpoints, or init commands).</summary>
public sealed class TeamSandboxDefaults
{
    public SandboxNetworkPolicy? NetworkPolicy { get; set; }
    public SandboxGitMountMode? GitMountMode { get; set; }
    public SandboxWorktreeMode? WorktreeMode { get; set; }
    public SandboxLifecyclePolicy? LifecyclePolicy { get; set; }
    public string? Image { get; set; }
    public List<string>? AllowedDomains { get; set; }
    public List<int>? ExposedPorts { get; set; }
    public bool? BlockSensitiveHostPaths { get; set; }
}

public enum TeamConfigWarningKind
{
    SchemaVersionUnsupported,
    InvalidJson,
    SecretDetected,
    PathTraversalRejected,
    AbsolutePathStripped,
    InvalidEntry,
}

/// <summary>Validation, secret-redaction, or export notice surfaced to the user.</summary>
public sealed record TeamConfigWarning(
    TeamConfigWarningKind Kind,
    string Location,
    string Message);

/// <summary>Effective non-secret per-agent defaults after applying <c>BuiltIn &lt; Global User &lt; .octopus/team.json &lt; Local Override</c>.</summary>
public sealed record EffectiveAgentDefaults(
    string? Model,
    string? Effort,
    string? Permission,
    AgentSurface? Surface,
    bool? Fast);

/// <summary>Result of loading and validating <c>&lt;workspaceRoot&gt;/.octopus/team.json</c> including Workspace Trust status.</summary>
public sealed record TeamConfigLoadResult(
    bool Exists,
    bool IsValid,
    string? FilePath,
    string? EffectiveRoot,
    string? TrustKey,
    string? DefaultAgentId,
    IReadOnlyDictionary<string, TeamAgentDefaults> AgentDefaults,
    TeamSandboxDefaults? Sandbox,
    IReadOnlyList<McpServerRecord> AllMcpServers,
    IReadOnlyList<ProjectRunConfiguration> AllRunConfigurations,
    bool IsTrusted,
    bool RequiresTrust,
    string? ExecutableHash,
    IReadOnlyList<TeamConfigWarning> Warnings)
{
    public static TeamConfigLoadResult Empty { get; } = new(
        Exists: false,
        IsValid: true,
        FilePath: null,
        EffectiveRoot: null,
        TrustKey: null,
        DefaultAgentId: null,
        AgentDefaults: new Dictionary<string, TeamAgentDefaults>(StringComparer.OrdinalIgnoreCase),
        Sandbox: null,
        AllMcpServers: [],
        AllRunConfigurations: [],
        IsTrusted: true,
        RequiresTrust: false,
        ExecutableHash: null,
        Warnings: []);

    /// <summary>Executable MCP servers active for launch (empty until Workspace Trust is approved).</summary>
    public IReadOnlyList<McpServerRecord> TrustedMcpServers => IsTrusted ? AllMcpServers : [];

    /// <summary>Executable Run/Test configurations active for launch (empty until Workspace Trust is approved).</summary>
    public IReadOnlyList<ProjectRunConfiguration> TrustedRunConfigurations => IsTrusted ? AllRunConfigurations : [];

    public int ExecutableMcpCount => AllMcpServers.Count;
    public int ExecutableRunConfigCount => AllRunConfigurations.Count;
    public int ExecutableItemCount => AllMcpServers.Count + AllRunConfigurations.Count;
    public bool HasExecutableEntries => ExecutableItemCount > 0;
    public bool HasSecretWarnings => Warnings.Any(w => w.Kind == TeamConfigWarningKind.SecretDetected);
}

/// <summary>Options controlling what <c>ExportAsync</c> / <c>PreviewExportAsync</c> writes into <c>.octopus/team.json</c>.</summary>
public sealed class TeamConfigExportOptions
{
    public bool IncludeDefaultAgent { get; set; } = true;
    public bool IncludeAgentDefaults { get; set; } = true;
    public bool IncludeMcpServers { get; set; } = true;
    public bool IncludeGlobalMcpServers { get; set; }
    public bool IncludeRunConfigurations { get; set; } = true;
    public bool IncludeSandboxDefaults { get; set; } = true;
    /// <summary>Optional target workspace directory override; null writes into <c>project.Path</c>.</summary>
    public string? WorkspaceRootOverride { get; set; }
    /// <summary>When true (default), approves the newly exported executable hash locally for this project.</summary>
    public bool TrustExportedFile { get; set; } = true;
}

/// <summary>Sanitized export preview returned before writing <c>.octopus/team.json</c>.</summary>
public sealed record TeamConfigExportPreview(
    string TargetPath,
    TeamConfigDocument Document,
    string PreviewJson,
    IReadOnlyList<TeamConfigWarning> Warnings,
    int StrippedSecretCount,
    int StrippedPathCount)
{
    public int McpServerCount => Document.McpServers.Count;
    public int RunConfigCount => Document.RunConfigurations.Count;
    public int AgentDefaultCount => Document.AgentDefaults.Count;
    public bool HasWarnings => Warnings.Count > 0;
}

/// <summary>Result of writing <c>.octopus/team.json</c>.</summary>
public sealed record TeamConfigExportResult(
    bool Success,
    string TargetPath,
    TeamConfigExportPreview? Preview = null,
    string? Error = null);

/// <summary>NativeAOT-compatible source-generated JSON serializer context for <c>.octopus/team.json</c>.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
    Converters = [
        typeof(TeamConfigJsonContext.AgentSurfaceConverter),
        typeof(TeamConfigJsonContext.SandboxNetworkPolicyConverter),
        typeof(TeamConfigJsonContext.SandboxGitMountModeConverter),
        typeof(TeamConfigJsonContext.SandboxWorktreeModeConverter),
        typeof(TeamConfigJsonContext.SandboxLifecyclePolicyConverter),
    ])]
[JsonSerializable(typeof(TeamConfigDocument))]
[JsonSerializable(typeof(TeamAgentDefaults))]
[JsonSerializable(typeof(TeamMcpServerConfig))]
[JsonSerializable(typeof(TeamRunConfiguration))]
[JsonSerializable(typeof(TeamSandboxDefaults))]
public sealed partial class TeamConfigJsonContext : JsonSerializerContext
{
    public sealed class AgentSurfaceConverter() : JsonStringEnumConverter<AgentSurface>(JsonNamingPolicy.CamelCase);
    public sealed class SandboxNetworkPolicyConverter() : JsonStringEnumConverter<SandboxNetworkPolicy>(JsonNamingPolicy.CamelCase);
    public sealed class SandboxGitMountModeConverter() : JsonStringEnumConverter<SandboxGitMountMode>(JsonNamingPolicy.CamelCase);
    public sealed class SandboxWorktreeModeConverter() : JsonStringEnumConverter<SandboxWorktreeMode>(JsonNamingPolicy.CamelCase);
    public sealed class SandboxLifecyclePolicyConverter() : JsonStringEnumConverter<SandboxLifecyclePolicy>(JsonNamingPolicy.CamelCase);
}
