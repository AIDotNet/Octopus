using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Agents.Providers.Subscription;
using Octopus.Core.Agents;

namespace Octopus.Agents.Providers;

/// <summary>Process-local model API only. Supports single-provider leases and unified multi-provider model routing.</summary>
public sealed partial class ProviderGateway : IDisposable
{
    private static readonly TimeSpan AuthRejectCooldown = TimeSpan.FromMinutes(10);

    private readonly IModelProviderService _providers;
    private readonly Func<ICoWorkProviderBridge?>? _coworkFactory;
    private readonly Func<ITeamProviderBridge?>? _teamBridgeFactory;
    private readonly Func<IProviderSubscriptionService?>? _subscriptionFactory;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, HttpClient> _proxyClients = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ProviderSessionLease> _tunnelLeases = new(StringComparer.Ordinal);

    public ProviderGateway(
        IModelProviderService providers,
        Func<ICoWorkProviderBridge?>? coworkFactory = null,
        Func<ITeamProviderBridge?>? teamBridgeFactory = null,
        Func<IProviderSubscriptionService?>? subscriptionFactory = null,
        TimeProvider? timeProvider = null,
        HttpClient? httpClient = null)
    {
        _providers = providers;
        _coworkFactory = coworkFactory;
        _teamBridgeFactory = teamBridgeFactory;
        _subscriptionFactory = subscriptionFactory;
        _clock = timeProvider ?? TimeProvider.System;
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        providers.Changed += OnProvidersChanged;
    }

    // The route and its lifetime are captured together. Only an inherited session has a parent;
    // two explicit launches of the very same provider are still independent authorizations.
    private sealed class Registration(ProviderRoute route, string? parent, string? sharedKey = null) : IDisposable
    {
        private readonly CancellationTokenSource _lifetime = new();
        private CancellationTokenSource? _sockets;
        public ProviderRoute Route { get; private set; } = route;
        public string? Parent { get; private set; } = parent;
        public string? SharedKey { get; } = sharedKey;
        public int RefCount { get; set; } = 1;

        public CancellationToken Lifetime(bool socket) => socket
            ? (_sockets ??= CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token)).Token
            : _lifetime.Token;

        public void Retarget(ProviderRoute next, string? parent)
        {
            // HTTP/SSE requests finish on their original snapshot. A persistent Responses socket
            // can carry multiple turns, so it must reconnect before sending another turn.
            if (Route != next && _sockets is not null)
            {
                _sockets.Cancel();
                _sockets.Dispose();
                _sockets = null;
            }
            Route = next;
            Parent = parent;
        }

        public void Dispose()
        {
            _lifetime.Cancel();
            _sockets?.Dispose();
            _lifetime.Dispose();
        }
    }

    private void OnProvidersChanged(object? sender, EventArgs args)
    {
        lock (_gate)
        {
            foreach (var (id, entry) in _routes)
            {
                if (entry.Route.IsUnifiedPool)
                {
                    continue;
                }
                var current = _providers.Find(entry.Route.ProviderId);
                if (current is not { Enabled: true } || !current.SupportsProtocol(entry.Route.Protocol))
                {
                    if (entry.SharedKey is not null
                        && _sharedTokens.TryGetValue(entry.SharedKey, out var shared)
                        && shared.Fingerprint == id)
                    {
                        _sharedTokens.Remove(entry.SharedKey);
                        _tunnelLeases.TryRemove(entry.SharedKey, out _);
                    }
                    _routes[id] = new Registration(entry.Route, entry.Parent);
                    entry.Dispose();
                }
            }
        }
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Registration> _routes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Fingerprint, string Token)> _sharedTokens = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ActivityHeadersPropagator = null,
        ConnectTimeout = TimeSpan.FromSeconds(20),
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
    })
    { Timeout = Timeout.InfiniteTimeSpan };
    private readonly bool _ownsHttp = true;
    private HttpListener? _listener;
    private bool _disposed;
    public int Port { get; private set; }

    /// <summary>
    /// Ensures a long-lived local loopback endpoint for forwarding a managed or OAuth subscription provider
    /// through Octopus's encrypted remote tunnel without ever sending real upstream tokens off this device.
    /// </summary>
    public (string BaseUrl, string LocalToken) EnsureTunnelEndpoint(ModelProviderRecord provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var projected = provider.WithProtocolView(provider.Protocol);
        var key = $"tunnel:{projected.Id}:{projected.Protocol}";
        while (true)
        {
            var lease = _tunnelLeases.GetOrAdd(key, k => Open(projected, parent: null, sharedKey: k));
            if (CurrentProviderId(Fingerprint(lease.Token)) is not null)
            {
                return (ClientUrl(projected.Protocol), lease.Token);
            }

            if (_tunnelLeases.TryRemove(new KeyValuePair<string, ProviderSessionLease>(key, lease)))
            {
                lease.Dispose();
            }
        }
    }

    internal static string NewToken() => "oct-local-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    internal static string Fingerprint(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    internal void Start(int port = 0)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_listener is not null)
            {
                if (port != 0 && Port != port) throw new InvalidOperationException("Provider gateway port changed.");
                return;
            }
            for (var attempt = 0; ; attempt++)
            {
                var selected = port;
                if (selected == 0)
                {
                    using var probe = new TcpListener(IPAddress.Loopback, 0);
                    probe.Start();
                    selected = ((IPEndPoint)probe.LocalEndpoint).Port;
                }
                var listener = new HttpListener();
                try
                {
                    listener.Prefixes.Add($"http://127.0.0.1:{selected}/");
                    listener.Start();
                    Port = selected;
                    _listener = listener;
                    _ = AcceptAsync(listener, _stop.Token);
                    return;
                }
                catch (HttpListenerException)
                {
                    listener.Close();
                    if (port != 0 || attempt >= 4) throw new InvalidOperationException("Provider gateway port unavailable.");
                }
            }
        }
    }

    internal string RootUrl => $"http://127.0.0.1:{Port}";
    internal string ClientUrl(ProviderProtocol protocol) => RootUrl +
        (protocol is ProviderProtocol.OpenAIChat or ProviderProtocol.OpenAIResponses ? "/v1" : "");

    internal ProviderSessionLease Open(ModelProviderRecord provider, string? parent = null, string? sharedKey = null)
    {
        Start();
        var route = new ProviderRoute(provider.Id, provider.Protocol);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (parent is not null && (!_routes.TryGetValue(parent, out var binding) || binding.Route != route))
            {
                throw new InvalidOperationException("The agent takeover changed during launch. Retry the launch.");
            }
            if (sharedKey is not null
                && _sharedTokens.TryGetValue(sharedKey, out var shared)
                && _routes.TryGetValue(shared.Fingerprint, out var existing)
                && existing.Route == route
                && existing.Parent == parent)
            {
                existing.RefCount++;
                return new ProviderSessionLease(this, shared.Token, isShared: true);
            }
            var token = NewToken();
            var fp = Fingerprint(token);
            _routes.Add(fp, new Registration(route, parent, sharedKey));
            if (sharedKey is not null)
            {
                _sharedTokens[sharedKey] = (fp, token);
            }
            return new ProviderSessionLease(this, token, isShared: sharedKey is not null);
        }
    }

    internal ProviderSessionLease OpenPool(
        ProviderProtocol protocol,
        string? defaultProviderId = null,
        IReadOnlyList<string>? allowedProviderIds = null,
        string? parent = null,
        string? sharedKey = null,
        string? agentId = null,
        string? remoteDeviceId = null)
    {
        Start();
        var route = new ProviderRoute(defaultProviderId ?? "", protocol, IsUnifiedPool: true, AllowedProviderIds: allowedProviderIds,
            AgentId: agentId, RemoteDeviceId: remoteDeviceId);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (parent is not null && (!_routes.TryGetValue(parent, out var binding) || !binding.Route.IsUnifiedPool || binding.Route.Protocol != protocol))
            {
                throw new InvalidOperationException("The agent takeover changed during launch. Retry the launch.");
            }
            if (sharedKey is not null
                && _sharedTokens.TryGetValue(sharedKey, out var shared)
                && _routes.TryGetValue(shared.Fingerprint, out var existing)
                && existing.Route == route
                && existing.Parent == parent)
            {
                existing.RefCount++;
                return new ProviderSessionLease(this, shared.Token, isShared: true);
            }
            var token = NewToken();
            var fp = Fingerprint(token);
            _routes.Add(fp, new Registration(route, parent, sharedKey));
            if (sharedKey is not null)
            {
                _sharedTokens[sharedKey] = (fp, token);
            }
            return new ProviderSessionLease(this, token, isShared: sharedKey is not null);
        }
    }

    internal void Bind(string fingerprint, ProviderRoute route)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_routes.TryGetValue(fingerprint, out var binding))
            {
                _routes.Add(fingerprint, new Registration(route, null));
                return;
            }
            binding.Retarget(route, null);
            foreach (var child in _routes.Values)
            {
                if (child.Parent == fingerprint) child.Retarget(route, fingerprint);
            }
        }
    }

    internal void Release(string fingerprint)
    {
        lock (_gate)
        {
            if (!_routes.TryGetValue(fingerprint, out var entry)) return;
            if (entry.RefCount > 1)
            {
                entry.RefCount--;
                return;
            }
            _routes.Remove(fingerprint);
            RemoveSharedTokenLocked(entry, fingerprint);
            entry.Dispose();
        }
    }

    internal void Revoke(string fingerprint, bool includeFollowers = false)
    {
        lock (_gate)
        {
            if (_routes.Remove(fingerprint, out var entry))
            {
                RemoveSharedTokenLocked(entry, fingerprint);
                entry.Dispose();
            }
            if (!includeFollowers) return;
            foreach (var (id, child) in _routes)
            {
                if (child.Parent == fingerprint && _routes.Remove(id))
                {
                    RemoveSharedTokenLocked(child, id);
                    child.Dispose();
                }
            }
        }
    }

    private void RemoveSharedTokenLocked(Registration entry, string fingerprint)
    {
        if (entry.SharedKey is not null
            && _sharedTokens.TryGetValue(entry.SharedKey, out var shared)
            && shared.Fingerprint == fingerprint)
        {
            _sharedTokens.Remove(entry.SharedKey);
        }
    }

    internal string? CurrentProviderId(string fingerprint)
    {
        lock (_gate) return _routes.GetValueOrDefault(fingerprint)?.Route.ProviderId;
    }

    internal bool TrySwitch(string from, string to)
    {
        lock (_gate)
        {
            if (!_routes.TryGetValue(from, out var current) || !_routes.TryGetValue(to, out var next)
                || current.Route.Protocol != next.Route.Protocol || current.Route.Protocol == ProviderProtocol.OpenAIResponses)
            {
                return false;
            }
            current.Retarget(next.Route, next.Parent);
            return true;
        }
    }

    private IEnumerable<ModelProviderRecord> PoolProviders(ProviderRoute route) =>
        PoolProviders(_providers.ListProviders(), route.Protocol, route.AllowedProviderIds);

    private static IEnumerable<ModelProviderRecord> PoolProviders(
        IReadOnlyList<ModelProviderRecord> allProviders,
        ProviderProtocol protocol,
        IReadOnlyList<string>? allowedProviderIds)
    {
        var route = new ProviderRoute("", protocol, IsUnifiedPool: true, AllowedProviderIds: allowedProviderIds);
        var candidates = allProviders
            .Where(p => p.Enabled && p.SupportsProtocol(protocol) && route.AllowsProvider(p.Id) && !TeamProviderIds.IsTeamProvider(p.Id));
        if (allowedProviderIds is not { Count: > 0 } ordered) return candidates;

        var order = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < ordered.Count; i++) order.TryAdd(ordered[i], i);
        return candidates.OrderBy(p => order[p.Id]);
    }

    /// <summary>Builds the aggregated enabled model catalog exposed by the unified local gateway for <paramref name="protocol"/>.</summary>
    internal List<ManagedModelSpec> BuildPoolModels(ProviderProtocol protocol, IReadOnlyList<string>? allowedProviderIds = null) =>
        BuildPoolModels(_providers.ListProviders(), protocol, allowedProviderIds);

    internal static List<ManagedModelSpec> BuildPoolModels(
        IReadOnlyList<ModelProviderRecord> allProviders,
        ProviderProtocol protocol,
        IReadOnlyList<string>? allowedProviderIds = null)
    {
        var result = new List<ManagedModelSpec>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var provider in PoolProviders(allProviders, protocol, allowedProviderIds))
        {
            var providerLabel = string.IsNullOrWhiteSpace(provider.Name) ? provider.Id : provider.Name.Trim();
            foreach (var model in provider.Models)
            {
                if (!model.Enabled || string.IsNullOrWhiteSpace(model.Id) || !model.SupportsProtocol(protocol))
                {
                    continue;
                }

                var routedId = AgentBackendRefs.FormatRoutedModel(provider.Id, model.Id);
                if (!seen.Add(routedId))
                {
                    continue;
                }

                result.Add(new ManagedModelSpec
                {
                    Id = routedId,
                    DisplayName = $"{model.EffectiveLabel} · {providerLabel}",
                    Enabled = true,
                    Tier = model.Tier,
                    SupportedEfforts = model.SupportedEfforts is { Count: > 0 } ? [.. model.SupportedEfforts] : null,
                    ContextWindow = model.ContextWindow,
                });
            }
        }

        return result;
    }

    private (ProviderRoute Route, CancellationToken Lifetime)? Snapshot(string fingerprint, bool socket)
    {
        lock (_gate)
        {
            return _routes.TryGetValue(fingerprint, out var entry) ? (entry.Route, entry.Lifetime(socket)) : null;
        }
    }

    private async Task AcceptAsync(HttpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var context = await listener.GetContextAsync().ConfigureAwait(false);
                _ = HandleAsync(context, cancellationToken);
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                if (!listener.IsListening) return;
            }
        }
    }

    private async Task HandleAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        var incoming = context.Request;
        var response = context.Response;
        var started = false;
        try
        {
            // Do not reuse the loopback connection for a subsequent POST while the listener is
            // finishing the preceding request body. The upstream connection is still pooled.
            if (!incoming.IsWebSocketRequest && incoming.HasEntityBody) response.KeepAlive = false;
            var token = incoming.Headers["Authorization"] is { } auth && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? auth[7..] : incoming.Headers["x-api-key"] ?? incoming.Headers["x-goog-api-key"] ?? incoming.QueryString["key"];
            var fingerprint = token is { Length: 74 } ? Fingerprint(token) : "";
            if (Snapshot(fingerprint, incoming.IsWebSocketRequest) is not (var route, var lifetime))
            {
                await ErrorAsync(response, 401, "Invalid local authorization.", cancellationToken).ConfigureAwait(false);
                return;
            }
            using var requestLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime);
            cancellationToken = requestLifetime.Token;

            var rawPath = incoming.RawUrl?.Split('?')[0] ?? "";

            // Muse resolves its catalog against the origin, ignoring the configured API path.
            if (route.Protocol == ProviderProtocol.OpenAIResponses && incoming.HttpMethod == "GET" && rawPath == "/muse-code/models")
            {
                rawPath = "/v1/models";
            }

            // Unified pool GET /models returns the aggregated catalog directly without hitting a single upstream.
            if (route.IsUnifiedPool
                && !incoming.IsWebSocketRequest
                && string.Equals(incoming.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
                && IsModelsListPath(rawPath, route.Protocol))
            {
                await WriteAggregatedModelsAsync(response, route, cancellationToken).ConfigureAwait(false);
                return;
            }

            byte[]? bufferedBody = null;
            var bodyDecompressed = false;
            var effectivePath = rawPath;
            ModelProviderRecord? resolvedProvider;

            if (route.IsUnifiedPool)
            {
                if (incoming.HasEntityBody && !incoming.IsWebSocketRequest)
                {
                    using var ms = new MemoryStream();
                    await incoming.InputStream.CopyToAsync(ms, cancellationToken).ConfigureAwait(false);
                    bufferedBody = CodexGatewayShaping.DecompressIfNeeded(ms.ToArray(), incoming.Headers["Content-Encoding"]);
                    bodyDecompressed = true;
                }

                if (route.AgentId is not null)
                {
                    var targets = AgentTargets(route, rawPath, bufferedBody);
                    for (var i = 0; i < targets.Count; i++)
                    {
                        var hasNext = i + 1 < targets.Count;
                        try
                        {
                            if (await TryForwardAsync(context, route, targets[i], rawPath, bufferedBody, bodyDecompressed,
                                hasNext, () => started = true, cancellationToken).ConfigureAwait(false))
                            {
                                return;
                            }
                        }
                        catch (HttpRequestException e) when (hasNext && !started && !cancellationToken.IsCancellationRequested
                            && e.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError)
                        {
                            // No upstream connection. The next matching provider can safely receive this request.
                        }
                    }
                    await ErrorAsync(response, 403, "Model unavailable for this agent.", cancellationToken).ConfigureAwait(false);
                    return;
                }

                (resolvedProvider, bufferedBody, effectivePath) = ResolveUnifiedTarget(route, rawPath, bufferedBody);
            }
            else
            {
                resolvedProvider = _providers.Find(route.ProviderId);
            }

            if (resolvedProvider is not { Enabled: true } || !resolvedProvider.SupportsProtocol(route.Protocol))
            {
                await ErrorAsync(response, 403, "Provider unavailable.", cancellationToken).ConfigureAwait(false);
                return;
            }

            _ = await TryForwardAsync(context, route, resolvedProvider, effectivePath, bufferedBody, bodyDecompressed,
                false, () => started = true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or HttpRequestException or HttpListenerException or ObjectDisposedException
            or System.Security.Cryptography.CryptographicException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
            or InvalidOperationException or OperationCanceledException or WebSocketException or ArgumentException or FormatException or NotSupportedException)
        {
            if (!started && !cancellationToken.IsCancellationRequested)
            {
                try { await ErrorAsync(response, e is OperationCanceledException ? 504 : 502, "Provider request failed.", cancellationToken).ConfigureAwait(false); }
                catch (Exception closed) when (closed is IOException or HttpListenerException or InvalidOperationException or OperationCanceledException) { }
            }
            else if (!incoming.IsWebSocketRequest)
            {
                response.Abort();
            }
        }
        finally
        {
            try { response.Close(); }
            catch (Exception e) when (e is IOException or HttpListenerException or ObjectDisposedException) { }
        }
    }

    private async Task<bool> TryForwardAsync(
        HttpListenerContext context, ProviderRoute route, ModelProviderRecord resolvedProvider,
        string effectivePath, byte[]? bufferedBody, bool bodyDecompressed, bool hasNext,
        Action markStarted, CancellationToken cancellationToken)
    {
        var incoming = context.Request;
        var response = context.Response;
        var projected = resolvedProvider.WithProtocolView(route.Protocol);
        if (projected.IsCodexSubscription)
        {
            return await HandleCodexSubscriptionAsync(
                context,
                route,
                projected,
                effectivePath,
                bufferedBody,
                bodyDecompressed,
                hasNext,
                markStarted,
                cancellationToken).ConfigureAwait(false);
        }

        string? key;
        Uri? origin;

        if (CoWorkProviderIds.IsCoWorkProvider(projected.Id))
        {
            var bridge = _coworkFactory?.Invoke();
            var runtime = bridge is null ? null : await bridge.ResolveRuntimeEndpointAsync(route.Protocol, cancellationToken).ConfigureAwait(false);
            if (runtime is null || !Uri.TryCreate(runtime.BaseUrl, UriKind.Absolute, out origin))
            {
                if (hasNext) return false;
                await ErrorAsync(response, 503, "CoWork provider unavailable.", cancellationToken).ConfigureAwait(false);
                return true;
            }
            projected.BaseUrl = runtime.BaseUrl;
            key = runtime.LocalApiKey;
        }
        else if (TeamProviderIds.TryParse(projected.Id, out var teamId, out _))
        {
            var bridge = _teamBridgeFactory?.Invoke();
            var runtime = bridge is null ? null : await bridge.ResolveRuntimeEndpointAsync(teamId, route.Protocol, cancellationToken).ConfigureAwait(false);
            if (runtime is null || !Uri.TryCreate(runtime.BaseUrl, UriKind.Absolute, out origin))
            {
                await ErrorAsync(response, 503, "Team provider unavailable.", cancellationToken).ConfigureAwait(false);
                return true;
            }
            projected.BaseUrl = runtime.BaseUrl;
            key = runtime.LocalApiKey;
        }
        else
        {
            if (!ProviderRoute.TryGetOrigin(projected, out origin) || origin is null || (origin.IsLoopback && origin.Port == Port))
            {
                if (hasNext) return false;
                await ErrorAsync(response, 403, "Provider unavailable.", cancellationToken).ConfigureAwait(false);
                return true;
            }

            key = await _providers.ReadSecretAsync(projected.Id, cancellationToken).ConfigureAwait(false);
            var latest = _providers.Find(projected.Id);
            if (latest is not { Enabled: true } || !latest.SupportsProtocol(route.Protocol)
                || (route.RemoteDeviceId is not null && !latest.AllowRemoteTunnel)
                || latest.WithProtocolView(route.Protocol).BaseUrl != projected.BaseUrl)
            {
                if (hasNext) return false;
                await ErrorAsync(response, 503, "Provider changed. Retry this request.", cancellationToken).ConfigureAwait(false);
                return true;
            }
            if (string.IsNullOrWhiteSpace(key) && !origin.IsLoopback)
            {
                if (hasNext) return false;
                await ErrorAsync(response, 503, "Provider credential unavailable.", cancellationToken).ConfigureAwait(false);
                return true;
            }
        }

        // Never forward a Gemini SDK's local ?key=, even when the client also sent a header.
        var query = string.Join('&', incoming.QueryString.AllKeys.OfType<string>()
            .Where(static keyName => keyName.ToLowerInvariant() is "alt" or "beta" or "page" or "limit" or "pagetoken" or "pagesize"
                or "before_id" or "after_id" or "api-version" or "client_version")
            .Select(keyName => $"{Uri.EscapeDataString(keyName)}={Uri.EscapeDataString(incoming.QueryString[keyName] ?? "")}"));
        var target = route.Target(origin, incoming.HttpMethod, effectivePath, query, incoming.IsWebSocketRequest);
        if (target is null)
        {
            await ErrorAsync(response, 404, "Unsupported model API.", cancellationToken).ConfigureAwait(false);
            return true;
        }

        using var outbound = new HttpRequestMessage(new HttpMethod(incoming.HttpMethod), target);
        if (bufferedBody is not null)
        {
            outbound.Content = new ByteArrayContent(bufferedBody);
        }
        else if (incoming.HasEntityBody)
        {
            outbound.Content = new StreamContent(incoming.InputStream);
            if (incoming.ContentLength64 >= 0) outbound.Content.Headers.ContentLength = incoming.ContentLength64;
        }
        foreach (var name in incoming.Headers.AllKeys.OfType<string>())
        {
            if (ProviderRoute.Reserved(name)) continue;
            if (bodyDecompressed && string.Equals(name, "Content-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
            if (!outbound.Headers.TryAddWithoutValidation(name, incoming.Headers[name]))
            {
                outbound.Content?.Headers.TryAddWithoutValidation(name, incoming.Headers[name]);
            }
        }
        ProviderRoute.Authenticate(outbound, projected, key);
        if (incoming.IsWebSocketRequest)
        {
            using var upstream = new ClientWebSocket();
            foreach (var header in outbound.Headers) upstream.Options.SetRequestHeader(header.Key, string.Join(", ", header.Value));
            var socketUri = new UriBuilder(target) { Scheme = target.Scheme == "https" ? "wss" : "ws", Port = target.Port }.Uri;
            await upstream.ConnectAsync(socketUri, _http, cancellationToken).ConfigureAwait(false);
            using var downstream = (await context.AcceptWebSocketAsync(null).ConfigureAwait(false)).WebSocket;
            markStarted();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var send = PumpAsync(downstream, upstream, linked.Token);
            var receive = PumpAsync(upstream, downstream, linked.Token);
            await Task.WhenAny(send, receive).ConfigureAwait(false);
            await linked.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(send, receive).ConfigureAwait(false);
            return true;
        }
        using var result = await _http.SendAsync(outbound, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (hasNext && Retryable(result.StatusCode)) return false;
        response.StatusCode = (int)result.StatusCode;
        foreach (var (name, values) in result.Headers.Concat(result.Content.Headers))
        {
            if (!ProviderRoute.Reserved(name)) response.Headers[name] = string.Join(", ", values);
        }
        if (result.Content.Headers.ContentLength is { } length) response.ContentLength64 = length;
        else response.SendChunked = true;
        await using var body = await result.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var buffer = new byte[16384];
        while (await body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false) is > 0 and var read)
        {
            markStarted();
            await response.OutputStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            await response.OutputStream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        return true;
    }

    private (ModelProviderRecord? Provider, byte[]? RewrittenBody, string EffectivePath) ResolveUnifiedTarget(
        ProviderRoute route,
        string rawPath,
        byte[]? body)
    {
        var eligible = PoolProviders(route).ToList();

        if (eligible.Count == 0)
        {
            return (null, body, rawPath);
        }

        // 1. Gemini path-based model routing (/v1beta/models/<provider>~<model>:generateContent or bare <model>)
        if (route.Protocol is ProviderProtocol.Gemini or ProviderProtocol.GeminiOfficialKey)
        {
            var marker = "/models/";
            var idx = rawPath.IndexOf(marker, StringComparison.Ordinal);
            if (idx >= 0)
            {
                var rest = rawPath[(idx + marker.Length)..];
                var colon = rest.IndexOf(':');
                var modelToken = colon > 0 ? rest[..colon] : rest;
                var suffix = colon > 0 ? rest[colon..] : "";
                var sep = modelToken.IndexOf('~');
                if (sep > 0 && sep < modelToken.Length - 1)
                {
                    var pid = modelToken[..sep];
                    var upstreamModel = modelToken[(sep + 1)..];
                    var byPrefix = eligible.FirstOrDefault(p => string.Equals(p.Id, pid, StringComparison.OrdinalIgnoreCase));
                    if (byPrefix is not null)
                    {
                        var rewrittenPath = rawPath[..(idx + marker.Length)] + upstreamModel + suffix;
                        return (byPrefix, body, rewrittenPath);
                    }
                }

                var byModel = FindProviderOwningModel(eligible, route.ProviderId, modelToken, route.Protocol);
                return (byModel, body, rawPath);
            }
        }

        // 2. JSON body "model" field routing (Anthropic, OpenAI Chat, OpenAI Responses)
        if (body is { Length: > 0 })
        {
            try
            {
                var node = JsonNode.Parse(body);
                if (node is JsonObject obj && obj["model"]?.GetValueKind() == JsonValueKind.String)
                {
                    var requestedModel = obj["model"]!.GetValue<string>();
                    if (AgentBackendRefs.TrySplitRoutedModel(requestedModel, out var candidatePid, out var upstreamModel))
                    {
                        var byPrefix = eligible.FirstOrDefault(p => string.Equals(p.Id, candidatePid, StringComparison.OrdinalIgnoreCase));
                        if (byPrefix is not null)
                        {
                            obj["model"] = upstreamModel;
                            var rewritten = Encoding.UTF8.GetBytes(obj.ToJsonString());
                            return (byPrefix, rewritten, rawPath);
                        }
                    }

                    var matched = FindProviderOwningModel(eligible, route.ProviderId, requestedModel, route.Protocol);
                    return (matched, body, rawPath);
                }
            }
            catch (JsonException)
            {
            }
        }

        var fallback = !string.IsNullOrWhiteSpace(route.ProviderId)
            ? eligible.FirstOrDefault(p => string.Equals(p.Id, route.ProviderId, StringComparison.OrdinalIgnoreCase)) ?? eligible[0]
            : eligible[0];
        return (fallback, body, rawPath);
    }

    private static ModelProviderRecord FindProviderOwningModel(
        List<ModelProviderRecord> eligible,
        string defaultProviderId,
        string modelId,
        ProviderProtocol protocol)
    {
        if (!string.IsNullOrWhiteSpace(defaultProviderId))
        {
            var preferred = eligible.FirstOrDefault(p => string.Equals(p.Id, defaultProviderId, StringComparison.OrdinalIgnoreCase));
            if (preferred is not null && preferred.Models.Any(m => m.Enabled && m.SupportsProtocol(protocol) && string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase)))
            {
                return preferred;
            }
        }

        var owner = eligible.FirstOrDefault(p =>
            p.Models.Any(m => m.Enabled && m.SupportsProtocol(protocol) && string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase)));
        if (owner is not null)
        {
            return owner;
        }

        if (!string.IsNullOrWhiteSpace(defaultProviderId))
        {
            var preferred = eligible.FirstOrDefault(p => string.Equals(p.Id, defaultProviderId, StringComparison.OrdinalIgnoreCase));
            if (preferred is not null)
            {
                return preferred;
            }
        }

        return eligible[0];
    }

    private static bool IsModelsListPath(string path, ProviderProtocol protocol)
    {
        var trimmed = path.TrimEnd('/');
        if (protocol is ProviderProtocol.Gemini or ProviderProtocol.GeminiOfficialKey)
        {
            return trimmed is "/v1beta/models" or "/models";
        }

        return trimmed is "/v1/models" or "/models";
    }

    private async Task WriteAggregatedModelsAsync(HttpListenerResponse response, ProviderRoute route, CancellationToken cancellationToken)
    {
        var models = route.AgentId is null
            ? BuildPoolModels(route.Protocol, route.AllowedProviderIds)
            : BuildAgentModels(route.Protocol, route.AllowedProviderIds, route.RemoteDeviceId is not null);
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            if (route.Protocol is ProviderProtocol.Gemini or ProviderProtocol.GeminiOfficialKey)
            {
                writer.WritePropertyName("models");
                writer.WriteStartArray();
                foreach (var model in models)
                {
                    var geminiName = model.Id.Replace('/', '~');
                    writer.WriteStartObject();
                    writer.WriteString("name", "models/" + geminiName);
                    writer.WriteString("displayName", model.EffectiveLabel);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }
            else
            {
                writer.WriteString("object", "list");
                writer.WritePropertyName("data");
                writer.WriteStartArray();
                foreach (var model in models)
                {
                    writer.WriteStartObject();
                    writer.WriteString("id", model.Id);
                    writer.WriteString("object", "model");
                    writer.WriteString("display_name", model.EffectiveLabel);
                    if (model.ContextWindow is > 0)
                    {
                        writer.WriteNumber("context_length", model.ContextWindow.Value);
                    }
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
        }

        var bytes = buffer.WrittenSpan.ToArray();
        response.StatusCode = 200;
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
    }

    private static async Task PumpAsync(WebSocket input, WebSocket output, CancellationToken cancellationToken)
    {
        var buffer = new Memory<byte>(new byte[16384]);
        while (true)
        {
            var message = await input.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (message.MessageType == WebSocketMessageType.Close)
            {
                await output.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, cancellationToken).ConfigureAwait(false);
                return;
            }
            await output.SendAsync(buffer[..message.Count], message.MessageType, message.EndOfMessage, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task ErrorAsync(HttpListenerResponse response, int status, string message, CancellationToken cancellationToken)
    {
        response.StatusCode = status;
        response.ContentType = "application/json";
        // Some SDKs repeatedly retry an expired local credential after restore. Only mark gateway
        // authorization errors as terminal; upstream errors and retry hints are forwarded unchanged.
        if (status is 401 or 403) response.Headers["x-should-retry"] = "false";
        var type = status switch { 401 => "authentication_error", 403 => "permission_error", _ => "api_error" };
        var content = Encoding.UTF8.GetBytes($$$"""{"type":"error","error":{"type":"{{{type}}}","message":"{{{message}}}"}}""");
        response.ContentLength64 = content.Length;
        await response.OutputStream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> HandleCodexSubscriptionAsync(
        HttpListenerContext context,
        ProviderRoute route,
        ModelProviderRecord projected,
        string effectivePath,
        byte[]? bufferedBody,
        bool bodyAlreadyDecompressed,
        bool hasNext,
        Action markStarted,
        CancellationToken cancellationToken)
    {
        var incoming = context.Request;
        var response = context.Response;

        var subscriptions = _subscriptionFactory?.Invoke();
        if (subscriptions is null)
        {
            if (hasNext) return false;
            await ErrorAsync(response, 503, "Subscription service unavailable.", cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (!ProviderRoute.TryGetOrigin(projected, out var origin) || origin is null || (origin.IsLoopback && origin.Port == Port))
        {
            if (hasNext) return false;
            await ErrorAsync(response, 403, "Provider unavailable.", cancellationToken).ConfigureAwait(false);
            return true;
        }

        var queryPairs = incoming.QueryString.AllKeys.OfType<string>()
            .Where(static keyName => keyName.ToLowerInvariant() is "alt" or "beta" or "page" or "limit" or "pagetoken" or "pagesize"
                or "before_id" or "after_id" or "api-version" or "client_version")
            .Select(keyName => (Key: keyName, Value: incoming.QueryString[keyName] ?? ""))
            .ToList();

        var isModelsRequest = !incoming.IsWebSocketRequest
            && string.Equals(incoming.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
            && IsModelsListPath(effectivePath, route.Protocol);
        if (isModelsRequest && !queryPairs.Any(static p => string.Equals(p.Key, "client_version", StringComparison.OrdinalIgnoreCase)))
        {
            queryPairs.Add(("client_version", subscriptions.ResolveCodexClientVersion(projected)));
        }

        var query = string.Join('&', queryPairs.Select(static p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}"));
        var target = route.Target(origin, incoming.HttpMethod, effectivePath, query, incoming.IsWebSocketRequest);
        if (target is null)
        {
            await ErrorAsync(response, 404, "Unsupported model API.", cancellationToken).ConfigureAwait(false);
            return true;
        }

        var isResponsesPost = !incoming.IsWebSocketRequest
            && string.Equals(incoming.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
            && effectivePath.TrimEnd('/') is "/v1/responses" or "/responses";

        var plainBody = bufferedBody;
        if (plainBody is null && incoming.HasEntityBody && !incoming.IsWebSocketRequest)
        {
            using var ms = new MemoryStream();
            await incoming.InputStream.CopyToAsync(ms, cancellationToken).ConfigureAwait(false);
            plainBody = ms.ToArray();
        }

        if (!bodyAlreadyDecompressed && plainBody is { Length: > 0 })
        {
            plainBody = CodexGatewayShaping.DecompressIfNeeded(plainBody, incoming.Headers["Content-Encoding"]);
        }

        var clientWantedStream = true;
        string? promptCacheKey = null;
        if (isResponsesPost && plainBody is { Length: > 0 })
        {
            var shaped = CodexGatewayShaping.ShapeResponsesRequestBody(plainBody);
            plainBody = shaped.Body;
            clientWantedStream = shaped.ClientWantedStream;
            promptCacheKey = shaped.PromptCacheKey;
        }

        var stickyKey = CodexGatewayShaping.ExtractStickyKey(incoming.Headers, promptCacheKey);
        var switchMode = ProviderSubscriptionSwitchModes.Normalize(projected.Subscription?.SwitchMode);
        var failoverEnabled = ProviderSubscriptionSwitchModes.SupportsFailover(switchMode);
        var tried = new HashSet<string>(StringComparer.Ordinal);
        string? forcedAccountId = null;

        while (true)
        {
            ResolvedSubscriptionCredentials creds;
            try
            {
                creds = await subscriptions.ResolveCredentialsAsync(
                    projected,
                    stickyKey,
                    tried,
                    forcedAccountId,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (SubscriptionAuthException ex)
            {
                if (failoverEnabled && !string.IsNullOrWhiteSpace(ex.AccountId))
                {
                    tried.Add(ex.AccountId);
                    var next = await subscriptions.FailOverAsync(
                        projected.Id,
                        ex.AccountId,
                        cooldownUntil: null,
                        ex.Message,
                        tried,
                        cancellationToken).ConfigureAwait(false);
                    if (next is not null)
                    {
                        forcedAccountId = ProviderSubscriptionSwitchModes.UsesScheduler(switchMode) ? null : next;
                        continue;
                    }
                }

                await ErrorAsync(response, 401, ex.Message, cancellationToken).ConfigureAwait(false);
                return true;
            }

            using (creds)
            {
                if (incoming.IsWebSocketRequest)
                {
                    var (wsHandled, retryNext) = await TryProxyCodexWebSocketAsync(
                        context,
                        target,
                        projected,
                        creds,
                        subscriptions,
                        failoverEnabled,
                        tried,
                        markStarted,
                        cancellationToken).ConfigureAwait(false);
                    if (wsHandled)
                    {
                        return true;
                    }

                    if (retryNext is { } nextWs)
                    {
                        forcedAccountId = ProviderSubscriptionSwitchModes.UsesScheduler(switchMode) ? null : nextWs;
                        continue;
                    }

                    await ErrorAsync(response, 502, "Failed to establish Codex WebSocket session.", cancellationToken).ConfigureAwait(false);
                    return true;
                }

                var client = ResolveHttpClientForProxy(creds.HttpProxy);
                var currentCreds = creds;
                HttpResponseMessage? upstream = null;
                try
                {
                    upstream = await SendCodexHttpOnceAsync(client, incoming, target, projected, currentCreds, plainBody, isResponsesPost, cancellationToken).ConfigureAwait(false);

                    // On 401, force-refresh this account once before considering failover.
                    if (upstream.StatusCode == HttpStatusCode.Unauthorized && currentCreds.CanRefresh)
                    {
                        upstream.Dispose();
                        upstream = null;
                        try
                        {
                            var refreshed = await subscriptions.RefreshAfterUnauthorizedAsync(projected, currentCreds.AccountId, cancellationToken).ConfigureAwait(false);
                            currentCreds = refreshed;
                            client = ResolveHttpClientForProxy(currentCreds.HttpProxy);
                            upstream = await SendCodexHttpOnceAsync(client, incoming, target, projected, currentCreds, plainBody, isResponsesPost, cancellationToken).ConfigureAwait(false);
                        }
                        catch (SubscriptionAuthException ex)
                        {
                            if (failoverEnabled)
                            {
                                tried.Add(currentCreds.AccountId);
                                var next = await subscriptions.FailOverAsync(
                                    projected.Id,
                                    currentCreds.AccountId,
                                    cooldownUntil: null,
                                    ex.Message,
                                    tried,
                                    cancellationToken).ConfigureAwait(false);
                                if (next is not null)
                                {
                                    forcedAccountId = ProviderSubscriptionSwitchModes.UsesScheduler(switchMode) ? null : next;
                                    continue;
                                }
                            }

                            await ErrorAsync(response, 401, ex.Message, cancellationToken).ConfigureAwait(false);
                            return true;
                        }
                    }

                    if (failoverEnabled && upstream.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    {
                        var until = _clock.GetUtcNow() + AuthRejectCooldown;
                        tried.Add(currentCreds.AccountId);
                        var next = await subscriptions.FailOverAsync(
                            projected.Id,
                            currentCreds.AccountId,
                            until,
                            $"{(int)upstream.StatusCode} Upstream rejected account.",
                            tried,
                            cancellationToken).ConfigureAwait(false);
                        if (next is not null)
                        {
                            upstream.Dispose();
                            upstream = null;
                            forcedAccountId = ProviderSubscriptionSwitchModes.UsesScheduler(switchMode) ? null : next;
                            continue;
                        }
                    }

                    if (failoverEnabled && (int)upstream.StatusCode == 429)
                    {
                        var until = CodexGatewayShaping.ParseRateLimitReset(upstream, _clock.GetUtcNow());
                        tried.Add(currentCreds.AccountId);
                        var next = await subscriptions.FailOverAsync(
                            projected.Id,
                            currentCreds.AccountId,
                            until,
                            $"429 Rate limited until {until.UtcDateTime:yyyy-MM-dd HH:mm} UTC.",
                            tried,
                            cancellationToken).ConfigureAwait(false);
                        if (next is not null)
                        {
                            upstream.Dispose();
                            upstream = null;
                            forcedAccountId = ProviderSubscriptionSwitchModes.UsesScheduler(switchMode) ? null : next;
                            continue;
                        }
                    }

                    if (hasNext && Retryable(upstream.StatusCode)) return false;

                    // Collapse forced SSE stream back into a single JSON object if the downstream client wanted stream:false.
                    var responseContentType = upstream.Content.Headers.ContentType?.MediaType ?? "";
                    if (isResponsesPost
                        && !clientWantedStream
                        && upstream.IsSuccessStatusCode
                        && responseContentType.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase))
                    {
                        await using var sseStream = await upstream.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                        var collapsed = await CodexGatewayShaping.CollapseSseToCompletedResponseJsonAsync(sseStream, cancellationToken).ConfigureAwait(false);
                        if (collapsed is null)
                        {
                            await ErrorAsync(response, 502, "Upstream Codex stream ended without a completed response.", cancellationToken).ConfigureAwait(false);
                            return true;
                        }

                        response.StatusCode = 200;
                        response.ContentType = "application/json; charset=utf-8";
                        response.ContentLength64 = collapsed.Length;
                        markStarted();
                        await response.OutputStream.WriteAsync(collapsed, cancellationToken).ConfigureAwait(false);
                        await response.OutputStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                        return true;
                    }

                    response.StatusCode = (int)upstream.StatusCode;
                    foreach (var (name, values) in upstream.Headers.Concat(upstream.Content.Headers))
                    {
                        if (!ProviderRoute.Reserved(name))
                        {
                            response.Headers[name] = string.Join(", ", values);
                        }
                    }

                    if (upstream.Content.Headers.ContentLength is { } contentLen)
                    {
                        response.ContentLength64 = contentLen;
                    }
                    else
                    {
                        response.SendChunked = true;
                    }

                    await using var bodyStream = await upstream.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                    var buffer = new byte[16384];
                    while (await bodyStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false) is > 0 and var read)
                    {
                        markStarted();
                        await response.OutputStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        await response.OutputStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                    }

                    return true;
                }
                finally
                {
                    upstream?.Dispose();
                }
            }
        }
    }

    private async Task<HttpResponseMessage> SendCodexHttpOnceAsync(
        HttpClient client,
        HttpListenerRequest incoming,
        Uri target,
        ModelProviderRecord projected,
        ResolvedSubscriptionCredentials creds,
        byte[]? plainBody,
        bool isResponsesPost,
        CancellationToken cancellationToken)
    {
        using var outbound = new HttpRequestMessage(new HttpMethod(incoming.HttpMethod), target);
        if (plainBody is not null)
        {
            if (isResponsesPost && plainBody.Length > 0)
            {
                var compressed = CodexGatewayShaping.CompressZstd(plainBody);
                outbound.Content = new ByteArrayContent(compressed);
                outbound.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
                outbound.Content.Headers.ContentEncoding.Add("zstd");
            }
            else
            {
                outbound.Content = new ByteArrayContent(plainBody);
                if (!string.IsNullOrWhiteSpace(incoming.ContentType))
                {
                    outbound.Content.Headers.TryAddWithoutValidation("Content-Type", incoming.ContentType);
                }
            }
        }

        foreach (var name in incoming.Headers.AllKeys.OfType<string>())
        {
            if (ProviderRoute.Reserved(name)
                || string.Equals(name, "Content-Encoding", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!outbound.Headers.TryAddWithoutValidation(name, incoming.Headers[name]))
            {
                outbound.Content?.Headers.TryAddWithoutValidation(name, incoming.Headers[name]);
            }
        }

        foreach (var (name, value) in projected.Headers)
        {
            if (ProviderRoute.Reserved(name) || value.Contains('\r') || value.Contains('\n'))
            {
                continue;
            }

            outbound.Headers.Remove(name);
            outbound.Headers.TryAddWithoutValidation(name, value);
        }

        CodexGatewayShaping.ApplyCodexRequestHeaders(outbound, creds, stream: isResponsesPost);
        return await client.SendAsync(outbound, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(bool Handled, string? NextAccountId)> TryProxyCodexWebSocketAsync(
        HttpListenerContext context,
        Uri target,
        ModelProviderRecord projected,
        ResolvedSubscriptionCredentials creds,
        IProviderSubscriptionService subscriptions,
        bool failoverEnabled,
        HashSet<string> tried,
        Action markStarted,
        CancellationToken cancellationToken)
    {
        var current = creds;
        var retriedRefresh = false;

        while (true)
        {
            using var upstream = new ClientWebSocket();
            var hasOpenAiBeta = false;
            foreach (var name in context.Request.Headers.AllKeys.OfType<string>())
            {
                if (ProviderRoute.Reserved(name) || IsRestrictedWebSocketHeader(name))
                {
                    continue;
                }

                var val = context.Request.Headers[name];
                if (!string.IsNullOrWhiteSpace(val))
                {
                    if (string.Equals(name, "OpenAI-Beta", StringComparison.OrdinalIgnoreCase)) hasOpenAiBeta = true;
                    upstream.Options.SetRequestHeader(name, val);
                }
            }

            foreach (var (name, value) in projected.Headers)
            {
                if (!ProviderRoute.Reserved(name) && !IsRestrictedWebSocketHeader(name) && !value.Contains('\r') && !value.Contains('\n'))
                {
                    if (string.Equals(name, "OpenAI-Beta", StringComparison.OrdinalIgnoreCase)) hasOpenAiBeta = true;
                    upstream.Options.SetRequestHeader(name, value);
                }
            }

            if (!hasOpenAiBeta)
            {
                upstream.Options.SetRequestHeader("OpenAI-Beta", CodexSubscriptionProtocol.OpenAiBetaHeader);
            }

            upstream.Options.SetRequestHeader("Authorization", $"Bearer {current.AccessToken}");
            upstream.Options.SetRequestHeader("originator", CodexSubscriptionProtocol.Originator);
            upstream.Options.SetRequestHeader("User-Agent", current.UserAgent);
            if (!string.IsNullOrWhiteSpace(current.ChatGptAccountId))
            {
                upstream.Options.SetRequestHeader("chatgpt-account-id", current.ChatGptAccountId);
            }

            var socketUri = new UriBuilder(target)
            {
                Scheme = target.Scheme == "https" ? "wss" : "ws",
                Port = target.Port,
            }.Uri;

            var accepted = false;
            try
            {
                var client = ResolveHttpClientForProxy(current.HttpProxy);
                await upstream.ConnectAsync(socketUri, client, cancellationToken).ConfigureAwait(false);
                using var downstream = (await context.AcceptWebSocketAsync(null).ConfigureAwait(false)).WebSocket;
                accepted = true;
                markStarted();
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var send = PumpAsync(downstream, upstream, linked.Token);
                var receive = PumpAsync(upstream, downstream, linked.Token);
                await Task.WhenAny(send, receive).ConfigureAwait(false);
                await linked.CancelAsync().ConfigureAwait(false);
                await Task.WhenAll(send, receive).ConfigureAwait(false);
                return (true, null);
            }
            catch (WebSocketException ex) when (!accepted && ex.Message.Contains("401", StringComparison.Ordinal) && current.CanRefresh && !retriedRefresh)
            {
                retriedRefresh = true;
                try
                {
                    current = await subscriptions.RefreshAfterUnauthorizedAsync(projected, current.AccountId, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                catch (SubscriptionAuthException)
                {
                    if (!failoverEnabled) return (false, null);
                    tried.Add(current.AccountId);
                    var next = await subscriptions.FailOverAsync(projected.Id, current.AccountId, null, "401 WebSocket refresh failed.", tried, cancellationToken).ConfigureAwait(false);
                    return (false, next);
                }
            }
            catch (WebSocketException ex) when (!accepted && failoverEnabled && (ex.Message.Contains("429", StringComparison.Ordinal) || ex.Message.Contains("401", StringComparison.Ordinal) || ex.Message.Contains("403", StringComparison.Ordinal)))
            {
                tried.Add(current.AccountId);
                var is429 = ex.Message.Contains("429", StringComparison.Ordinal);
                var until = _clock.GetUtcNow() + (is429 ? TimeSpan.FromMinutes(5) : AuthRejectCooldown);
                var reason = is429 ? "429 WebSocket rate limited." : "401 WebSocket rejected by upstream.";
                var next = await subscriptions.FailOverAsync(projected.Id, current.AccountId, until, reason, tried, cancellationToken).ConfigureAwait(false);
                return (false, next);
            }
            catch (WebSocketException) when (accepted)
            {
                // WebSocket was already upgraded; do not attempt HTTP error fallback or retry.
                return (true, null);
            }
        }
    }

    private static bool IsRestrictedWebSocketHeader(string name) => name.ToLowerInvariant() is
        "accept" or "content-type" or "content-encoding" or "date" or "expect" or "if-modified-since" or "range";

    private HttpClient ResolveHttpClientForProxy(string? httpProxy)
    {
        if (string.IsNullOrWhiteSpace(httpProxy))
        {
            return _http;
        }

        return _proxyClients.GetOrAdd(httpProxy.Trim(), static proxy => CodexSubscriptionProtocol.CreateHttpClient(proxy, Timeout.InfiniteTimeSpan));
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _providers.Changed -= OnProvidersChanged;
            _stop.Cancel();
            _listener?.Close();
            foreach (var lease in _tunnelLeases.Values) lease.Dispose();
            _tunnelLeases.Clear();
            foreach (var entry in _routes.Values) entry.Dispose();
            _routes.Clear();
            foreach (var proxyClient in _proxyClients.Values) proxyClient.Dispose();
            _proxyClients.Clear();
            if (_ownsHttp) _http.Dispose();
            _stop.Dispose();
        }
    }
}

public sealed class ProviderSessionLease : IDisposable
{
    private readonly ProviderGateway? _gateway;
    private readonly IDisposable? _remoteLease;
    private readonly bool _isShared;
    private int _disposed;
    internal string Token { get; }
    public string? CurrentProviderId => _gateway?.CurrentProviderId(ProviderGateway.Fingerprint(Token));

    internal ProviderSessionLease(IDisposable remoteLease)
    {
        _remoteLease = remoteLease;
        Token = "";
    }

    internal ProviderSessionLease(ProviderGateway gateway, string token, bool isShared = false)
    {
        _gateway = gateway;
        _isShared = isShared;
        Token = token;
    }

    // Only identical process environments (apart from the credential) can be safely retargeted in place.
    public bool TrySwitchTo(ProviderSessionLease next, IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> after)
    {
        if (_gateway is null || !ReferenceEquals(_gateway, next._gateway) || before.Count != after.Count) return false;
        foreach (var (name, value) in before)
        {
            if (!after.TryGetValue(name, out var replacement) || replacement != (value == Token ? next.Token : value)) return false;
        }
        return _gateway.TrySwitch(ProviderGateway.Fingerprint(Token), ProviderGateway.Fingerprint(next.Token));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_gateway is null)
        {
            _remoteLease?.Dispose();
            return;
        }
        var fp = ProviderGateway.Fingerprint(Token);
        if (_isShared) _gateway.Release(fp);
        else _gateway.Revoke(fp);
    }
}
