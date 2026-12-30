using System.Text;
using System.Text.Json.Nodes;
using Octopus.Acp.Protocol;
using Octopus.Core.Agents;
using Octopus.Core.Bots;

namespace Octopus.Acp.Process;

/// <summary>Builds escaped Pi native MCP registration payloads and a private, per-session extension script.</summary>
internal static class PiRpcMcpConfig
{
    internal const string McpServersEnvVariable = "OCTOPUS_PI_RPC_MCP_SERVERS";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    internal sealed record PrivateExtensionArtifact(string DirectoryPath, string ScriptPath);

    internal static string EscapeConfigValue(string value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        var escaped = value.Replace("$", "$$", StringComparison.Ordinal);
        return escaped.StartsWith('!') ? "$" + escaped : escaped;
    }

    internal static string NormalizeNamespaceKey(string serverName) =>
        serverName.Replace('-', '_').ToLowerInvariant();

    internal static (string? PayloadJson, List<AcpMcpAttachmentStatus> Report) BuildPayload(
        IReadOnlyList<AcpMcpServerConfig> servers)
    {
        var report = new List<AcpMcpAttachmentStatus>(servers.Count);
        var root = new JsonObject();
        var usedNamespaces = new HashSet<string>(StringComparer.Ordinal);

        foreach (var server in servers)
        {
            if (server is null || !server.Enabled) continue;
            var rawName = server.Name?.Trim() ?? "";
            var requested = string.IsNullOrWhiteSpace(server.Transport)
                ? "stdio"
                : server.Transport.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(rawName))
            {
                report.Add(new AcpMcpAttachmentStatus(
                    "(unnamed)",
                    requested,
                    null,
                    AcpMcpAttachmentState.SkippedInvalidConfig,
                    "Missing MCP server name."));
                continue;
            }

            if (requested == "sse")
            {
                report.Add(new AcpMcpAttachmentStatus(
                    rawName,
                    requested,
                    null,
                    AcpMcpAttachmentState.SkippedUnsupportedTransport,
                    "Pi native MCP supports stdio and streamable HTTP, not legacy SSE."));
                continue;
            }

            var effectiveTransport = requested;
            if (effectiveTransport == "auto")
            {
                if (IsValidHttpUrl(server.Url))
                {
                    effectiveTransport = "http";
                }
                else if (!string.IsNullOrWhiteSpace(server.Command))
                {
                    effectiveTransport = "stdio";
                }
                else
                {
                    report.Add(new AcpMcpAttachmentStatus(
                        rawName,
                        requested,
                        null,
                        AcpMcpAttachmentState.SkippedInvalidConfig,
                        "Missing valid HTTP URL or stdio fallback command."));
                    continue;
                }
            }

            string registeredName;
            JsonObject entry;
            if (effectiveTransport is "http" or "streamable-http")
            {
                if (!IsValidHttpUrl(server.Url))
                {
                    report.Add(new AcpMcpAttachmentStatus(
                        rawName,
                        requested,
                        null,
                        AcpMcpAttachmentState.SkippedInvalidConfig,
                        "Missing HTTP MCP server URL."));
                    continue;
                }
                registeredName = ReserveUniqueName(BaseNameFor(rawName), usedNamespaces, out var wasRenamed);
                entry = new JsonObject
                {
                    ["type"] = "streamable-http",
                    ["url"] = server.Url!.Trim(),
                    ["exposure"] = "direct",
                };
                if (server.Headers.Count > 0)
                {
                    var headers = new JsonObject();
                    foreach (var (k, v) in server.Headers)
                    {
                        headers[k] = EscapeConfigValue(v);
                    }
                    entry["headers"] = headers;
                }
                root[registeredName] = entry;
                report.Add(new AcpMcpAttachmentStatus(
                    rawName,
                    requested,
                    "http",
                    AcpMcpAttachmentState.Loaded,
                    wasRenamed ? $"Registered as '{registeredName}'." : null));
                continue;
            }

            if (effectiveTransport == "stdio")
            {
                if (string.IsNullOrWhiteSpace(server.Command))
                {
                    report.Add(new AcpMcpAttachmentStatus(
                        rawName,
                        requested,
                        null,
                        AcpMcpAttachmentState.SkippedInvalidConfig,
                        "Missing stdio command."));
                    continue;
                }
                registeredName = ReserveUniqueName(BaseNameFor(rawName), usedNamespaces, out var wasRenamed);
                var argsArray = new JsonArray();
                foreach (var arg in server.Args)
                {
                    argsArray.Add((JsonNode?)JsonValue.Create(arg));
                }
                entry = new JsonObject
                {
                    ["command"] = server.Command.Trim(),
                    ["args"] = argsArray,
                    ["exposure"] = "direct",
                };
                if (server.Env.Count > 0)
                {
                    var envObj = new JsonObject();
                    foreach (var (k, v) in server.Env)
                    {
                        envObj[k] = EscapeConfigValue(v);
                    }
                    entry["env"] = envObj;
                }
                root[registeredName] = entry;
                report.Add(new AcpMcpAttachmentStatus(
                    rawName,
                    requested,
                    "stdio",
                    AcpMcpAttachmentState.Loaded,
                    wasRenamed ? $"Registered as '{registeredName}'." : null));
                continue;
            }

            report.Add(new AcpMcpAttachmentStatus(
                rawName,
                requested,
                null,
                AcpMcpAttachmentState.SkippedUnsupportedTransport,
                $"Unsupported MCP transport '{requested}' for Pi."));
        }

        return (root.Count > 0 ? root.ToJsonString() : null, report);
    }

    internal static string GenerateExtensionScript()
    {
        var cacheKeyJson = JsonValue.Create($"octopus.piRpc.mcpServers.{Guid.NewGuid():N}")!.ToJsonString();
        var envKeyJson = JsonValue.Create(McpServersEnvVariable)!.ToJsonString();
        return $$"""
            const CACHE_KEY = Symbol.for({{cacheKeyJson}});
            const ENV_KEY = {{envKeyJson}};

            function readMcpServers() {
              const raw = process.env[ENV_KEY];
              delete process.env[ENV_KEY];
              if (!raw) return null;
              try {
                const parsed = JSON.parse(raw);
                if (!parsed || typeof parsed !== "object") return null;
                globalThis[CACHE_KEY] = parsed;
                return parsed;
              } catch {
                return null;
              }
            }

            const servers = (() => {
              if (globalThis[CACHE_KEY]) return globalThis[CACHE_KEY];
              return readMcpServers();
            })();

            export default function (pi) {
              if (!servers || typeof pi?.registerMcpServer !== "function") return;
              for (const [name, config] of Object.entries(servers)) {
                if (!name || !config || typeof config !== "object") continue;
                try {
                  pi.registerMcpServer(name, config);
                } catch (err) {
                  console.error(`[octopus] Failed to register MCP server '${name}':`, err?.message || String(err));
                }
              }
            }
            """.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
    }

    internal static PrivateExtensionArtifact WritePrivateExtension()
    {
        var dirPath = Directory.CreateTempSubdirectory("octopus-pi-rpc-").FullName;
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(dirPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            var scriptPath = Path.Combine(dirPath, "mcp.mjs");
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
            };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            var bytes = Utf8NoBom.GetBytes(GenerateExtensionScript());
            using (var fs = new FileStream(scriptPath, options))
            {
                fs.Write(bytes);
                fs.Flush();
            }
            return new PrivateExtensionArtifact(dirPath, scriptPath);
        }
        catch
        {
            CleanupPrivateExtension(new PrivateExtensionArtifact(dirPath, Path.Combine(dirPath, "mcp.mjs")));
            throw;
        }
    }

    internal static void CleanupPrivateExtension(PrivateExtensionArtifact? artifact)
    {
        if (artifact is null) return;
        TryDeleteFile(artifact.ScriptPath);
        try
        {
            if (Directory.Exists(artifact.DirectoryPath))
            {
                Directory.Delete(artifact.DirectoryPath, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string BaseNameFor(string rawName) => BotCatalog.NormalizeMcpServerName(rawName, fallback: "mcp");

    private static string ReserveUniqueName(string baseName, HashSet<string> usedNamespaces, out bool wasRenamed)
    {
        if (usedNamespaces.Add(NormalizeNamespaceKey(baseName)))
        {
            wasRenamed = false;
            return baseName;
        }

        for (var suffix = 2; ; suffix++)
        {
            var candidate = $"{baseName}-{suffix}";
            if (usedNamespaces.Add(NormalizeNamespaceKey(candidate)))
            {
                wasRenamed = true;
                return candidate;
            }
        }
    }

    private static bool IsValidHttpUrl(string? raw) =>
        !string.IsNullOrWhiteSpace(raw)
        && Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri)
        && (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));
}
