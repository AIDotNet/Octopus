using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Agents;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;

namespace Octopus.App.Collab;

/// <summary>
/// Prepares per-session MCP configuration arguments and environment variables so native terminal CLI tabs can invoke
/// Octopus's local collaboration MCP gateway without exposing bearer tokens in process launch arguments or plaintext
/// config files. The route comes from the agent definition's <see cref="AgentDefinition.CliMcp"/> capability; agents
/// without a known private route fail closed without a token.
/// </summary>
public sealed class CollabCliMcpInjector(CollabMcpServer server, IAppPaths paths, IAgentCatalog catalog) : IDisposable
{
    private const string FolderName = "collab-mcp";
    internal const string DefaultCliLeaseId = "cli";

    private sealed record TrackedLease(long Generation, string? ArtifactPath);

    private sealed class LeaseHandle(CollabCliMcpInjector injector, string itemId, string leaseId, long generation) : IDisposable
    {
        private CollabCliMcpInjector? _injector = injector;

        public void Dispose()
        {
            Interlocked.Exchange(ref _injector, null)?.ReleaseLease(itemId, leaseId, generation);
        }
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Dictionary<string, TrackedLease>> _trackedLeases = new(StringComparer.Ordinal);
    private bool _disposed;

    /// <summary>
    /// Computes extra CLI arguments and environment variables that wire <c>octopus-collab</c> into a terminal agent.
    /// Does not modify any of the user's own config files; per-session files or a plugin directory live under a private
    /// directory inside the Octopus cache directory and reference runtime environment variables rather than literal
    /// bearer tokens. Returns null (fail-closed, without issuing a token) when the server is stopped, shutting down, the
    /// forwarder is absent, the effective command is not the agent's recognized executable, or the agent lacks a
    /// supported private attachment mechanism.
    /// </summary>
    public CollabCliAttachment? Plan(
        AgentDefinition definition,
        ProjectItem item,
        string? forwarderExecutable,
        string? effectiveExecutable) =>
        PlanCore(definition, item, forwarderExecutable, effectiveExecutable, DefaultCliLeaseId, perLeaseFilename: false);

    /// <summary>
    /// Plans a CLI collaboration attachment bound to a dedicated per-process credential lease and per-lease artifact.
    /// Disposing <see cref="CollabCliAttachment.Lease"/> revokes only that lease generation and removes only its artifact.
    /// </summary>
    internal CollabCliAttachment? PlanLease(
        AgentDefinition definition,
        ProjectItem item,
        string? forwarderExecutable,
        string? effectiveExecutable,
        string? leaseId = null) =>
        PlanCore(
            definition,
            item,
            forwarderExecutable,
            effectiveExecutable,
            string.IsNullOrWhiteSpace(leaseId) ? CollabMcpServer.NewLeaseId() : leaseId,
            perLeaseFilename: true);

    private CollabCliAttachment? PlanCore(
        AgentDefinition definition,
        ProjectItem item,
        string? forwarderExecutable,
        string? effectiveExecutable,
        string leaseId,
        bool perLeaseFilename)
    {
        lock (_gate)
        {
            if (_disposed) return null;
        }

        if (!server.IsRunning || string.IsNullOrWhiteSpace(server.EndpointUrl))
        {
            return null;
        }

        var hasForwarder = !string.IsNullOrWhiteSpace(forwarderExecutable) && File.Exists(forwarderExecutable);
        if (!hasForwarder)
        {
            return null;
        }

        var mode = ResolveMode(definition, effectiveExecutable);
        if (mode is null)
        {
            // Fail closed: an unknown declaration, an explicit unsupported route, or a replaced executable gets no
            // config file and no live token.
            return null;
        }

        var args = new List<string>();
        string? artifactPath = null;
        switch (mode)
        {
            case AgentCliMcpModes.ClaudeConfig:
                artifactPath = WriteClaudeMcpConfig(item.Id, perLeaseFilename ? leaseId : null, forwarderExecutable!);
                if (artifactPath is null)
                {
                    return null;
                }
                args.Add("--mcp-config");
                args.Add(artifactPath);
                break;
            case AgentCliMcpModes.CodexConfig:
                AppendCodexArguments(args, forwarderExecutable!);
                break;
            case AgentCliMcpModes.CursorPlugin:
                artifactPath = WriteCursorPlugin(item.Id, perLeaseFilename ? leaseId : null, forwarderExecutable!);
                if (artifactPath is null)
                {
                    return null;
                }
                args.Add("--plugin-dir");
                args.Add(artifactPath);
                break;
            default:
                return null;
        }

        string token;
        string endpointUrl;
        long generation;
        string? replacedArtifactPath = null;
        lock (_gate)
        {
            if (_disposed || !server.TryIssueLease(item.Id, leaseId, out token, out endpointUrl, out generation))
            {
                if (artifactPath is not null) DeleteArtifact(artifactPath);
                return null;
            }
            if (!_trackedLeases.TryGetValue(item.Id, out var map))
            {
                map = new Dictionary<string, TrackedLease>(StringComparer.Ordinal);
                _trackedLeases[item.Id] = map;
            }
            if (map.TryGetValue(leaseId, out var previous)
                && !string.IsNullOrWhiteSpace(previous.ArtifactPath)
                && !string.Equals(previous.ArtifactPath, artifactPath, StringComparison.Ordinal))
            {
                replacedArtifactPath = previous.ArtifactPath;
            }
            map[leaseId] = new TrackedLease(generation, artifactPath);
        }

        if (replacedArtifactPath is not null)
        {
            DeleteArtifact(replacedArtifactPath);
        }

        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [CollabMcpServer.UrlEnvVariable] = endpointUrl,
            [CollabMcpServer.TokenEnvVariable] = token,
            [CollabMcpServer.ItemIdEnvVariable] = item.Id,
        };

        return new CollabCliAttachment(args, env)
        {
            Lease = new LeaseHandle(this, item.Id, leaseId, generation),
        };
    }

    /// <summary>
    /// Resolves the route from what the definition declares, falling back to the original built-in definition only
    /// when the declaration is absent (a user file written before this metadata existed). An explicit unknown or
    /// unsupported declaration wins and disables attachment. In both cases the compiled executable must still be one
    /// of the built-in definition's recognized names, so a profile that starts another program gets nothing.
    /// </summary>
    private string? ResolveMode(AgentDefinition definition, string? effectiveExecutable)
    {
        var builtIn = catalog.FindBuiltIn(definition.Id);
        var identity = builtIn ?? definition;
        if (!AgentExecutables.IsRecognized(identity, effectiveExecutable))
        {
            return null;
        }
        if (definition.CliMcp is { } declared)
        {
            return AgentCliMcpModes.IsSupported(declared.Mode) ? declared.Mode : null;
        }
        return builtIn?.CliMcp is { } inherited && AgentCliMcpModes.IsSupported(inherited.Mode)
            ? inherited.Mode
            : null;
    }

    internal void ReleaseLease(string itemId, string? leaseId, long? expectedGeneration = null)
    {
        if (string.IsNullOrWhiteSpace(itemId) || string.IsNullOrWhiteSpace(leaseId)) return;
        string? artifactPath = null;
        var shouldRevoke = true;
        lock (_gate)
        {
            if (_trackedLeases.TryGetValue(itemId, out var map) && map.TryGetValue(leaseId, out var current))
            {
                if (expectedGeneration is { } expected && current.Generation != expected)
                {
                    shouldRevoke = false;
                }
                else
                {
                    map.Remove(leaseId);
                    artifactPath = current.ArtifactPath;
                    if (map.Count == 0)
                    {
                        _trackedLeases.Remove(itemId);
                    }
                }
            }
        }
        if (shouldRevoke)
        {
            server.RevokeLease(itemId, leaseId, expectedGeneration);
            if (!string.IsNullOrWhiteSpace(artifactPath))
            {
                DeleteArtifact(artifactPath);
            }
        }
    }

    internal void ReleaseDefaultLease(string itemId) => ReleaseLease(itemId, DefaultCliLeaseId);

    public void CleanupItem(string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return;
        List<string> pathsToDelete = [];
        lock (_gate)
        {
            if (_trackedLeases.Remove(itemId, out var map))
            {
                foreach (var entry in map.Values)
                {
                    if (!string.IsNullOrWhiteSpace(entry.ArtifactPath))
                    {
                        pathsToDelete.Add(entry.ArtifactPath);
                    }
                }
            }
        }
        server.RevokeToken(itemId);
        foreach (var path in pathsToDelete)
        {
            DeleteArtifact(path);
        }
        DeleteConfigFile(itemId);
    }

    public void Dispose()
    {
        List<(string ItemId, string LeaseId, long Generation, string? ArtifactPath)> snapshot = [];
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var (itemId, map) in _trackedLeases)
            {
                foreach (var (leaseId, entry) in map)
                {
                    snapshot.Add((itemId, leaseId, entry.Generation, entry.ArtifactPath));
                }
            }
            _trackedLeases.Clear();
        }
        foreach (var (itemId, leaseId, generation, path) in snapshot)
        {
            server.RevokeLease(itemId, leaseId, generation);
            if (!string.IsNullOrWhiteSpace(path))
            {
                DeleteArtifact(path);
            }
        }
    }

    private static void AppendCodexArguments(List<string> args, string forwarderPath)
    {
        // Codex CLI forwards listed environment variables from the child process environment via env_vars,
        // keeping the collaboration bearer token out of argv.
        var escapedCmd = EscapeTomlString(forwarderPath);
        args.Add("-c");
        args.Add($"mcp_servers.octopus_collab.command=\"{escapedCmd}\"");
        args.Add("-c");
        args.Add("mcp_servers.octopus_collab.args=[\"--mcp\"]");
        args.Add("-c");
        args.Add($"mcp_servers.octopus_collab.env_vars=[\"{CollabMcpServer.UrlEnvVariable}\",\"{CollabMcpServer.TokenEnvVariable}\",\"{CollabMcpServer.ItemIdEnvVariable}\"]");
    }

    private string? WriteClaudeMcpConfig(string itemId, string? leaseId, string forwarderPath)
    {
        string? tempPath = null;
        try
        {
            var dir = EnsurePrivateDirectory();
            if (dir is null)
            {
                return null;
            }

            var fileStem = ArtifactStem(itemId, leaseId);
            var path = Path.Combine(dir, $"{fileStem}.json");
            if (IsSymlinkOrReparsePoint(path))
            {
                return null;
            }

            // Claude Code expands ${VAR} references in --mcp-config env entries from the process environment,
            // so the secret bearer token is never written to disk.
            var doc = new JsonObject
            {
                ["mcpServers"] = new JsonObject
                {
                    [CollabMcpServer.ServerName] = new JsonObject
                    {
                        ["command"] = forwarderPath,
                        ["args"] = new JsonArray("--mcp"),
                        ["env"] = new JsonObject
                        {
                            [CollabMcpServer.UrlEnvVariable] = $"${{{CollabMcpServer.UrlEnvVariable}}}",
                            [CollabMcpServer.TokenEnvVariable] = $"${{{CollabMcpServer.TokenEnvVariable}}}",
                            [CollabMcpServer.ItemIdEnvVariable] = $"${{{CollabMcpServer.ItemIdEnvVariable}}}",
                        },
                    },
                },
            };

            var content = Encoding.UTF8.GetBytes(doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            tempPath = Path.Combine(dir, $".{fileStem}.{Guid.NewGuid():N}.tmp");
            WritePrivateAtomic(tempPath, path, content);
            tempPath = null;
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            if (tempPath is not null)
            {
                try { File.Delete(tempPath); } catch { }
            }
            return null;
        }
    }

    private string? WriteCursorPlugin(string itemId, string? leaseId, string forwarderPath)
    {
        string? pluginDir = null;
        try
        {
            var root = EnsurePrivateDirectory();
            if (root is null)
            {
                return null;
            }

            // Cursor loads a local plugin from --plugin-dir and reads .cursor-plugin/plugin.json plus mcp.json.
            // ${env:...} references are resolved from the process environment, so no token is written to disk.
            pluginDir = EnsurePrivateSubdirectory(root, $"{ArtifactStem(itemId, leaseId)}-plugin");
            if (pluginDir is null)
            {
                return null;
            }
            var manifestDir = EnsurePrivateSubdirectory(pluginDir, ".cursor-plugin");
            if (manifestDir is null)
            {
                return null;
            }

            var manifestPath = Path.Combine(manifestDir, "plugin.json");
            var mcpPath = Path.Combine(pluginDir, "mcp.json");
            if (IsSymlinkOrReparsePoint(manifestPath) || IsSymlinkOrReparsePoint(mcpPath))
            {
                return null;
            }

            var manifest = new JsonObject
            {
                ["name"] = "octopus-collab",
                ["version"] = "1.0.0",
                ["mcpServers"] = "./mcp.json",
            };
            var mcp = new JsonObject
            {
                ["mcpServers"] = new JsonObject
                {
                    [CollabMcpServer.ServerName] = new JsonObject
                    {
                        ["type"] = "stdio",
                        ["command"] = forwarderPath,
                        ["args"] = new JsonArray("--mcp"),
                        ["env"] = new JsonObject
                        {
                            [CollabMcpServer.UrlEnvVariable] = $"${{env:{CollabMcpServer.UrlEnvVariable}}}",
                            [CollabMcpServer.TokenEnvVariable] = $"${{env:{CollabMcpServer.TokenEnvVariable}}}",
                            [CollabMcpServer.ItemIdEnvVariable] = $"${{env:{CollabMcpServer.ItemIdEnvVariable}}}",
                        },
                    },
                },
            };

            var options = new JsonSerializerOptions { WriteIndented = true };
            WritePrivateAtomic(
                Path.Combine(manifestDir, $".plugin.{Guid.NewGuid():N}.tmp"),
                manifestPath,
                Encoding.UTF8.GetBytes(manifest.ToJsonString(options)));
            WritePrivateAtomic(
                Path.Combine(pluginDir, $".mcp.{Guid.NewGuid():N}.tmp"),
                mcpPath,
                Encoding.UTF8.GetBytes(mcp.ToJsonString(options)));
            return pluginDir;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            if (pluginDir is not null)
            {
                DeleteArtifact(pluginDir);
            }
            return null;
        }
    }

    private static string? EnsurePrivateSubdirectory(string parent, string name)
    {
        var dir = Path.Combine(parent, name);
        if (IsSymlinkOrReparsePoint(dir))
        {
            return null;
        }
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(dir);
            return IsSymlinkOrReparsePoint(dir) ? null : dir;
        }

        const UnixFileMode privateDirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(dir, privateDirMode);
        if (IsSymlinkOrReparsePoint(dir))
        {
            return null;
        }
        File.SetUnixFileMode(dir, privateDirMode);
        return dir;
    }

    private string? EnsurePrivateDirectory()
    {
        var dir = Path.Combine(paths.CacheDirectory, FolderName);
        if (IsSymlinkOrReparsePoint(dir))
        {
            return null;
        }
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(dir);
            return IsSymlinkOrReparsePoint(dir) ? null : dir;
        }

        const UnixFileMode privateDirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(dir, privateDirMode);
        if (IsSymlinkOrReparsePoint(dir))
        {
            return null;
        }
        File.SetUnixFileMode(dir, privateDirMode);
        return dir;
    }

    private static void WritePrivateAtomic(string tempPath, string destinationPath, byte[] content)
    {
        try
        {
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

            using (var fs = new FileStream(tempPath, options))
            {
                fs.Write(content);
                fs.Flush();
            }
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            File.Move(tempPath, destinationPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private void DeleteConfigFile(string itemId)
    {
        var dir = Path.Combine(paths.CacheDirectory, FolderName);
        if (IsSymlinkOrReparsePoint(dir)) return;
        DeleteArtifact(Path.Combine(dir, $"{Sanitize(itemId)}.json"));
        DeleteArtifact(Path.Combine(dir, $"{Sanitize(itemId)}-plugin"));
    }

    private void DeleteArtifact(string path)
    {
        try
        {
            var dir = Path.Combine(paths.CacheDirectory, FolderName);
            if (IsSymlinkOrReparsePoint(dir)) return;
            if (IsSymlinkOrReparsePoint(path))
            {
                // Delete the link itself, never the target.
                File.Delete(path);
            }
            else if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
            else if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool IsSymlinkOrReparsePoint(string path)
    {
        try
        {
            // Check lstat/LinkTarget directly without Path.Exists so dangling symlinks are still detected on Unix.
            if (new FileInfo(path).LinkTarget is not null)
            {
                return true;
            }
            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static string EscapeTomlString(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    private static string ArtifactStem(string itemId, string? leaseId) =>
        string.IsNullOrWhiteSpace(leaseId)
            ? Sanitize(itemId)
            : $"{Sanitize(itemId)}-{Sanitize(leaseId)}";

    private static string Sanitize(string itemId)
    {
        var sb = new StringBuilder(itemId.Length);
        foreach (var ch in itemId)
        {
            sb.Append(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');
        }
        return sb.Length > 0 ? sb.ToString() : "session";
    }
}

public sealed record CollabCliAttachment(
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> Environment)
{
    /// <summary>Per-process credential/config lease handle disposed when the process exits, fails, restarts, or closes.</summary>
    internal IDisposable? Lease { get; init; }
}
