using System.Text.Json;
using Octopus.Core.Projects;
using Octopus.Remote.Relay;

namespace Octopus.Host;

/// <summary>
/// Synchronizes Layer 3 (Team Cloud Config) and Layer 6 (<see cref="TeamEnforcedPolicy"/>) from
/// <c>Octopus-Server</c> (<c>GET /v1/teams/{teamId}/config</c>) into <see cref="ITeamConfigService"/>
/// on startup, periodically, and immediately whenever a verified team ticket reports a new
/// <c>enforcedPolicyHash</c>.
/// </summary>
internal sealed class TeamConfigSyncService : IDisposable
{
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMinutes(5);

    private readonly string _teamId;
    private readonly ITeamConfigService _teamConfig;
    private readonly Func<CancellationToken, Task<RelayEndpoint?>> _getEndpoint;
    private readonly Uri? _serverBaseUrlOverride;
    private readonly TimeSpan _pollInterval;
    private readonly HttpClient? _httpClient;
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly object _stateLock = new();

    private string? _lastObservedPolicyHash;
    private string? _lastSyncedPolicyHash;
    private long? _lastSyncedVersion;
    private bool _disposed;

    public TeamConfigSyncService(
        string teamId,
        ITeamConfigService teamConfig,
        Func<CancellationToken, Task<RelayEndpoint?>> getEndpoint,
        Uri? serverBaseUrlOverride = null,
        TimeSpan? pollInterval = null,
        HttpClient? httpClient = null)
    {
        if (string.IsNullOrWhiteSpace(teamId))
        {
            throw new ArgumentException("Team ID is required.", nameof(teamId));
        }

        _teamId = teamId.Trim();
        _teamConfig = teamConfig ?? throw new ArgumentNullException(nameof(teamConfig));
        _getEndpoint = getEndpoint ?? throw new ArgumentNullException(nameof(getEndpoint));
        _serverBaseUrlOverride = serverBaseUrlOverride;
        _pollInterval = pollInterval is { } interval && interval > TimeSpan.Zero ? interval : DefaultPollInterval;
        _httpClient = httpClient;
    }

    public string TeamId => _teamId;

    public long? LastSyncedVersion
    {
        get { lock (_stateLock) return _lastSyncedVersion; }
    }

    public string? LastSyncedPolicyHash
    {
        get { lock (_stateLock) return _lastSyncedPolicyHash; }
    }

    /// <summary>
    /// Parses a wire <see cref="TeamConfigInfo"/> into a <see cref="TeamCloudConfigSnapshot"/>,
    /// tolerating empty or malformed JSON sections without crashing host startup.
    /// </summary>
    public static TeamCloudConfigSnapshot ParseSnapshot(TeamConfigInfo wire)
    {
        ArgumentNullException.ThrowIfNull(wire);

        TeamConfigDocument? cloudConfig = null;
        if (!string.IsNullOrWhiteSpace(wire.TeamConfigJson))
        {
            try
            {
                cloudConfig = JsonSerializer.Deserialize(wire.TeamConfigJson, TeamConfigJsonContext.Default.TeamConfigDocument);
            }
            catch (JsonException ex)
            {
                Console.Error.WriteLine($"[octopus-host] ignoring malformed teamConfigJson for team={wire.TeamId}: {ex.Message}");
            }
        }

        TeamEnforcedPolicy? enforcedPolicy = null;
        if (!string.IsNullOrWhiteSpace(wire.EnforcedPolicyJson))
        {
            try
            {
                enforcedPolicy = JsonSerializer.Deserialize(wire.EnforcedPolicyJson, TeamConfigJsonContext.Default.TeamEnforcedPolicy);
            }
            catch (JsonException ex)
            {
                Console.Error.WriteLine($"[octopus-host] ignoring malformed enforcedPolicyJson for team={wire.TeamId}: {ex.Message}");
            }
        }

        return new TeamCloudConfigSnapshot(
            TeamId: wire.TeamId,
            Version: wire.Version,
            CloudConfig: cloudConfig,
            EnforcedPolicy: enforcedPolicy,
            UpdatedAt: wire.UpdatedAt);
    }

    /// <summary>Fetches <c>GET /v1/teams/{teamId}/config</c> once and applies it to <see cref="ITeamConfigService"/>.</summary>
    public async Task<bool> SyncOnceAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed)) return false;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        var ct = linked.Token;

        await _syncGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed)) return false;

            var endpoint = await _getEndpoint(ct).ConfigureAwait(false);
            if (endpoint is null)
            {
                return false;
            }

            var effectiveEndpoint = ResolveEffectiveEndpoint(endpoint);
            var wire = await RelayTeamClient.GetTeamConfigAsync(effectiveEndpoint, _teamId, ct, _httpClient).ConfigureAwait(false);
            var snapshot = ParseSnapshot(wire);
            _teamConfig.SetTeamCloudConfig(snapshot);

            lock (_stateLock)
            {
                _lastSyncedVersion = snapshot.Version;
                if (!string.IsNullOrWhiteSpace(wire.EnforcedPolicyHash))
                {
                    _lastSyncedPolicyHash = wire.EnforcedPolicyHash.Trim();
                    _lastObservedPolicyHash = _lastSyncedPolicyHash;
                }
                else if (_lastObservedPolicyHash is not null)
                {
                    _lastSyncedPolicyHash = _lastObservedPolicyHash;
                }
            }

            Console.WriteLine($"[octopus-host] synced team config team={_teamId} version={snapshot.Version} maxPermission={snapshot.EnforcedPolicy?.MaxPermissionMode ?? "unrestricted"}");
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _disposeCts.IsCancellationRequested)
        {
            throw;
        }
        catch (RelayException ex)
        {
            Console.Error.WriteLine($"[octopus-host] team config sync failed for team={_teamId}: {ex.Message}");
            return false;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[octopus-host] unexpected team config sync error for team={_teamId}: {ex.Message}");
            return false;
        }
        finally
        {
            _syncGate.Release();
        }
    }

    /// <summary>
    /// Called when a verified team ticket reports <c>enforcedPolicyHash</c>. If the hash changed, triggers an
    /// asynchronous config refresh in the background.
    /// </summary>
    public bool NotifyPolicyHashObserved(string teamId, string? policyHash)
    {
        if (!ShouldTriggerForPolicyHash(teamId, policyHash))
        {
            return false;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await SyncOnceAsync(_disposeCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        });
        return true;
    }

    /// <summary>Awaitable variant of <see cref="NotifyPolicyHashObserved"/> for deterministic testing.</summary>
    internal async Task<bool> HandlePolicyHashObservedAsync(string teamId, string? policyHash, CancellationToken cancellationToken = default)
    {
        if (!ShouldTriggerForPolicyHash(teamId, policyHash))
        {
            return false;
        }

        return await SyncOnceAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs the periodic background sync loop until cancelled.</summary>
    public async Task RunPeriodicLoopAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        var ct = linked.Token;
        using var timer = new PeriodicTimer(_pollInterval);

        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                await SyncOnceAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private bool ShouldTriggerForPolicyHash(string teamId, string? policyHash)
    {
        if (Volatile.Read(ref _disposed)) return false;
        if (!string.Equals(teamId?.Trim(), _teamId, StringComparison.Ordinal)) return false;
        if (string.IsNullOrWhiteSpace(policyHash)) return false;

        var trimmed = policyHash.Trim();
        lock (_stateLock)
        {
            if (string.Equals(_lastObservedPolicyHash, trimmed, StringComparison.Ordinal)
                || string.Equals(_lastSyncedPolicyHash, trimmed, StringComparison.Ordinal))
            {
                return false;
            }

            _lastObservedPolicyHash = trimmed;
            return true;
        }
    }

    private RelayEndpoint ResolveEffectiveEndpoint(RelayEndpoint endpoint)
    {
        if (_serverBaseUrlOverride is null) return endpoint;
        return RelayEndpoint.TryCreate(_serverBaseUrlOverride.AbsoluteUri, endpoint.Token) ?? endpoint;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, true)) return;
        try { _disposeCts.Cancel(); } catch { }
        _disposeCts.Dispose();
        _syncGate.Dispose();
    }
}
