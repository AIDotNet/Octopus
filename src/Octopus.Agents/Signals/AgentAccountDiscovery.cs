using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Storage;

namespace Octopus.Agents.Signals;

/// <summary>Finds every account of an agent on this machine, not only the ones that already sent a signal.</summary>
public interface IAgentAccountDiscovery
{
    /// <summary>
    /// The accounts of the agent: its default directory, the one the login environment names, the directories the
    /// hub or an earlier run has seen and, for Claude, the configuration folders found on disk. Each is registered
    /// on the hub, so probes and signals can name it. The scan is remembered for a few minutes.
    /// </summary>
    Task<IReadOnlyList<AgentAccount>> DiscoverAsync(string agentId, CancellationToken cancellationToken = default);
}

/// <summary>
/// The accounts a user has, found without waiting for them to report (design/plugins/12 §3). Directories are kept in
/// <c>agent-accounts.json</c> so an account seen once (a session Octopus started with its own <c>CODEX_HOME</c>) is
/// still queried after a restart; a directory that no longer exists is dropped. Only Claude's folders are searched
/// for on disk: <c>.claude.json</c> marks one, while <c>auth.json</c> and <c>config.toml</c> are shared by Codex and
/// Grok, so a stray folder could be mistaken for the wrong agent.
/// </summary>
public sealed class AgentAccountDiscovery : IAgentAccountDiscovery
{
    /// <summary>A scan walks the home directory's hidden folders: not worth repeating on every query.</summary>
    public static readonly TimeSpan ScanEvery = TimeSpan.FromMinutes(30);

    private const string FileName = "agent-accounts.json";

    private readonly ISignalHub _hub;
    private readonly IAgentCatalog _catalog;
    private readonly ILoginEnvironment _login;
    private readonly IAccountStore? _accountStore;
    private readonly string _dataDirectory;
    private readonly string? _legacyDataDirectory;
    private readonly string _file;
    private readonly string _home;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, DateTimeOffset> _scanned = new(StringComparer.Ordinal);
    private Dictionary<string, HashSet<string>>? _remembered;

    public AgentAccountDiscovery(
        ISignalHub hub,
        IAgentCatalog catalog,
        ILoginEnvironment login,
        IAppPaths paths,
        TimeProvider? time = null,
        string? home = null,
        IAccountStore? accountStore = null)
    {
        _hub = hub;
        _catalog = catalog;
        _login = login;
        _accountStore = accountStore;
        _home = home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _dataDirectory = SignalAccounts.NormalizeDirectory(paths.DataDirectory, _home);
        _legacyDataDirectory = string.IsNullOrWhiteSpace(paths.LegacyDataDirectory)
            ? null
            : SignalAccounts.NormalizeDirectory(paths.LegacyDataDirectory, _home);
        _file = Path.Combine(paths.DataDirectory, FileName);
        _time = time ?? TimeProvider.System;
    }

    public async Task<IReadOnlyList<AgentAccount>> DiscoverAsync(string agentId, CancellationToken cancellationToken = default)
    {
        var definition = _catalog.Find(agentId);
        var envVar = definition?.Signals?.Account?.Env;
        if (string.IsNullOrEmpty(envVar) && definition?.Accounts is { Mode: AccountModes.EnvDir, Env.Length: > 0 } acc)
        {
            envVar = acc.Env;
        }
        if (definition is null || string.IsNullOrEmpty(envVar)) return _hub.Accounts(agentId);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var pathComparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
            var configured = (_accountStore?.Current.Accounts ?? [])
                .Where(a => a.AgentId == definition.Id && !string.IsNullOrWhiteSpace(a.Directory))
                .ToList();
            var configuredDirs = new HashSet<string>(pathComparer);
            foreach (var record in configured)
            {
                if (Directory.Exists(record.Directory))
                {
                    configuredDirs.Add(SignalAccounts.NormalizeDirectory(record.Directory!, _home));
                    _hub.RegisterAccount(definition.Id, record.Directory!, record.Label);
                }
            }

            var pruned = false;
            foreach (var account in _hub.Accounts(definition.Id))
            {
                if (ShouldExclude(account.Directory, definition.Id, configuredDirs))
                {
                    pruned |= _hub.UnregisterAccount(definition.Id, account.Directory);
                }
            }

            var now = _time.GetUtcNow();
            if (_scanned.TryGetValue(definition.Id, out var last) && now - last < ScanEvery)
            {
                var cached = _hub.Accounts(definition.Id);
                if (pruned)
                {
                    Remember(definition.Id, cached.Select(a => a.Directory));
                }
                return cached;
            }

            var environment = await _login.GetAsync(cancellationToken).ConfigureAwait(false);
            var remembered = Remembered();
            var candidates = new List<string>();
            void Add(string? directory)
            {
                if (!string.IsNullOrWhiteSpace(directory) && !ShouldExclude(directory, definition.Id, configuredDirs))
                {
                    candidates.Add(directory);
                }
            }

            Add(SignalAccounts.ResolveDirectory(definition, null, _home));
            Add(SignalAccounts.ResolveDirectory(definition, environment.GetValueOrDefault(envVar), _home));
            foreach (var directory in remembered.GetValueOrDefault(definition.Id) ?? []) Add(directory);
            foreach (var account in _hub.Accounts(definition.Id)) Add(account.Directory);
            if (definition.Id == "claude")
            {
                var variable = environment.GetValueOrDefault(envVar);
                var found = await Task.Run(() => ClaudeConfigDirectories.Find(_home, variable), cancellationToken).ConfigureAwait(false);
                foreach (var directory in found) Add(directory);
            }

            foreach (var directory in candidates)
            {
                var named = configured.FirstOrDefault(r => string.Equals(
                    SignalAccounts.NormalizeDirectory(r.Directory!, _home),
                    SignalAccounts.NormalizeDirectory(directory, _home),
                    OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase));
                _hub.RegisterAccount(definition.Id, directory, named?.Label);
            }
            _scanned[definition.Id] = now;

            var accounts = _hub.Accounts(definition.Id);
            Remember(definition.Id, accounts.Select(a => a.Directory));
            return accounts;
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool ShouldExclude(string directory, string agentId, HashSet<string> configuredDirs) =>
        !Directory.Exists(directory)
        || IsProviderHome(directory, agentId)
        || IsOrphanedManagedAccount(directory, agentId, configuredDirs);

    /// <summary>
    /// Provider overlays (<c>provider-homes/&lt;agent&gt;/...</c>) are API-key overlays, not subscription accounts.
    /// </summary>
    private bool IsProviderHome(string directory, string agentId)
    {
        var normalized = SignalAccounts.NormalizeDirectory(directory, _home);
        var currentRoot = SignalAccounts.NormalizeDirectory(Path.Combine(_dataDirectory, "provider-homes", agentId), _home);
        if (IsUnderRoot(normalized, currentRoot)) return true;
        if (_legacyDataDirectory is not null)
        {
            var legacyRoot = SignalAccounts.NormalizeDirectory(Path.Combine(_legacyDataDirectory, "provider-homes", agentId), _home);
            if (IsUnderRoot(normalized, legacyRoot)) return true;
        }
        return false;
    }

    /// <summary>
    /// Managed account directories (<c>accounts/&lt;agent&gt;/...</c>, including legacy migrated paths) that are no
    /// longer in <c>accounts.json</c> were deleted or orphaned and must not be probed as active accounts.
    /// </summary>
    private bool IsOrphanedManagedAccount(string directory, string agentId, HashSet<string> configuredDirs)
    {
        if (_accountStore is null) return false;
        var normalized = SignalAccounts.NormalizeDirectory(directory, _home);
        if (configuredDirs.Contains(normalized)) return false;
        var currentRoot = SignalAccounts.NormalizeDirectory(Path.Combine(_dataDirectory, "accounts", agentId), _home);
        if (IsUnderRoot(normalized, currentRoot)) return true;
        if (_legacyDataDirectory is not null)
        {
            var legacyRoot = SignalAccounts.NormalizeDirectory(Path.Combine(_legacyDataDirectory, "accounts", agentId), _home);
            if (IsUnderRoot(normalized, legacyRoot)) return true;
        }
        return false;
    }

    private static bool IsUnderRoot(string normalizedDirectory, string root)
    {
        if (normalizedDirectory.Length <= root.Length) return false;
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (!normalizedDirectory.StartsWith(root, comparison)) return false;
        var next = normalizedDirectory[root.Length];
        return next == Path.DirectorySeparatorChar || next == Path.AltDirectorySeparatorChar;
    }

    private Dictionary<string, HashSet<string>> Remembered()
    {
        if (_remembered is not null) return _remembered;
        _remembered = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        try
        {
            if (File.Exists(_file) && JsonNode.Parse(File.ReadAllText(_file)) is JsonObject root)
            {
                foreach (var (agent, list) in root)
                {
                    if (list is not JsonArray array) continue;
                    _remembered[agent] = [.. array.Select(n => n?.GetValue<string>()).OfType<string>()];
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            // An unreadable file is the same as none: the next scan writes it again.
        }
        return _remembered;
    }

    private void Remember(string agentId, IEnumerable<string> directories)
    {
        var known = Remembered();
        var next = new HashSet<string>(directories, StringComparer.Ordinal);
        if (known.TryGetValue(agentId, out var existing) && existing.SetEquals(next))
        {
            return;
        }
        if (next.Count == 0 && !known.ContainsKey(agentId))
        {
            return;
        }
        if (next.Count == 0)
        {
            known.Remove(agentId);
        }
        else
        {
            known[agentId] = next;
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var root = new JsonObject();
            foreach (var (agent, list) in known)
            {
                var array = new JsonArray();
                foreach (var dir in list.Order(StringComparer.Ordinal))
                {
                    array.Add((JsonNode)JsonValue.Create(dir)!);
                }
                root[agent] = array;
            }
            var temp = $"{_file}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(temp, root.ToJsonString());
            File.Move(temp, _file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Remembering is a convenience: the directories are found again by the next scan.
        }
    }
}
