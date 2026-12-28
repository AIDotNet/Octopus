using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Core.Agents;

namespace Octopus.Agents.Providers;

/// <summary>Process-local model API only. Supports single-provider leases and unified multi-provider model routing.</summary>
public sealed class ProviderGateway : IDisposable
{
    private readonly IModelProviderService _providers;
    private readonly Func<ICoWorkProviderBridge?>? _coworkFactory;
    private readonly Func<ITeamProviderBridge?>? _teamBridgeFactory;

    public ProviderGateway(
        IModelProviderService providers,
        Func<ICoWorkProviderBridge?>? coworkFactory = null,
        Func<ITeamProviderBridge?>? teamBridgeFactory = null)
    {
        _providers = providers;
        _coworkFactory = coworkFactory;
        _teamBridgeFactory = teamBridgeFactory;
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
    private HttpListener? _listener;
    private bool _disposed;
    public int Port { get; private set; }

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
        string? sharedKey = null)
    {
        Start();
        var route = new ProviderRoute(defaultProviderId ?? "", protocol, IsUnifiedPool: true, AllowedProviderIds: allowedProviderIds);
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

    /// <summary>Builds the aggregated enabled model catalog exposed by the unified local gateway for <paramref name="protocol"/>.</summary>
    internal List<ManagedModelSpec> BuildPoolModels(ProviderProtocol protocol, IReadOnlyList<string>? allowedProviderIds = null)
    {
        var route = new ProviderRoute("", protocol, IsUnifiedPool: true, AllowedProviderIds: allowedProviderIds);
        var result = new List<ManagedModelSpec>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var provider in _providers.ListProviders())
        {
            if (!provider.Enabled || !provider.SupportsProtocol(protocol) || !route.AllowsProvider(provider.Id))
            {
                continue;
            }

            if (TeamProviderIds.IsTeamProvider(provider.Id))
            {
                continue;
            }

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
            var effectivePath = rawPath;
            ModelProviderRecord? resolvedProvider;

            if (route.IsUnifiedPool)
            {
                if (incoming.HasEntityBody && !incoming.IsWebSocketRequest)
                {
                    using var ms = new MemoryStream();
                    await incoming.InputStream.CopyToAsync(ms, cancellationToken).ConfigureAwait(false);
                    bufferedBody = ms.ToArray();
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

            var projected = resolvedProvider.WithProtocolView(route.Protocol);
            string? key;
            Uri? origin;

            if (CoWorkProviderIds.IsCoWorkProvider(projected.Id))
            {
                var bridge = _coworkFactory?.Invoke();
                var runtime = bridge is null ? null : await bridge.ResolveRuntimeEndpointAsync(route.Protocol, cancellationToken).ConfigureAwait(false);
                if (runtime is null || !Uri.TryCreate(runtime.BaseUrl, UriKind.Absolute, out origin))
                {
                    await ErrorAsync(response, 503, "CoWork provider unavailable.", cancellationToken).ConfigureAwait(false);
                    return;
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
                    return;
                }
                projected.BaseUrl = runtime.BaseUrl;
                key = runtime.LocalApiKey;
            }
            else
            {
                if (!ProviderRoute.TryGetOrigin(projected, out origin) || origin is null || (origin.IsLoopback && origin.Port == Port))
                {
                    await ErrorAsync(response, 403, "Provider unavailable.", cancellationToken).ConfigureAwait(false);
                    return;
                }

                key = await _providers.ReadSecretAsync(projected.Id, cancellationToken).ConfigureAwait(false);
                var latest = _providers.Find(projected.Id);
                if (latest is not { Enabled: true } || !latest.SupportsProtocol(route.Protocol)
                    || latest.WithProtocolView(route.Protocol).BaseUrl != projected.BaseUrl)
                {
                    await ErrorAsync(response, 503, "Provider changed. Retry this request.", cancellationToken).ConfigureAwait(false);
                    return;
                }
                if (string.IsNullOrWhiteSpace(key) && !origin.IsLoopback)
                {
                    await ErrorAsync(response, 503, "Provider credential unavailable.", cancellationToken).ConfigureAwait(false);
                    return;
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
                return;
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
                started = true;
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var send = PumpAsync(downstream, upstream, linked.Token);
                var receive = PumpAsync(upstream, downstream, linked.Token);
                await Task.WhenAny(send, receive).ConfigureAwait(false);
                await linked.CancelAsync().ConfigureAwait(false);
                await Task.WhenAll(send, receive).ConfigureAwait(false);
                return;
            }
            using var result = await _http.SendAsync(outbound, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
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
                started = true;
                await response.OutputStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                await response.OutputStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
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

    private (ModelProviderRecord? Provider, byte[]? RewrittenBody, string EffectivePath) ResolveUnifiedTarget(
        ProviderRoute route,
        string rawPath,
        byte[]? body)
    {
        var eligible = _providers.ListProviders()
            .Where(p => p.Enabled && p.SupportsProtocol(route.Protocol) && route.AllowsProvider(p.Id) && !TeamProviderIds.IsTeamProvider(p.Id))
            .ToList();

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
        var models = BuildPoolModels(route.Protocol, route.AllowedProviderIds);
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

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _providers.Changed -= OnProvidersChanged;
            _stop.Cancel();
            _listener?.Close();
            foreach (var entry in _routes.Values) entry.Dispose();
            _routes.Clear();
            _http.Dispose();
            _stop.Dispose();
        }
    }
}

public sealed class ProviderSessionLease : IDisposable
{
    private readonly ProviderGateway _gateway;
    private readonly bool _isShared;
    private int _disposed;
    internal string Token { get; }
    public string? CurrentProviderId => _gateway.CurrentProviderId(ProviderGateway.Fingerprint(Token));

    internal ProviderSessionLease(ProviderGateway gateway, string token, bool isShared = false)
    {
        _gateway = gateway;
        _isShared = isShared;
        Token = token;
    }

    // Only identical process environments (apart from the credential) can be safely retargeted in place.
    public bool TrySwitchTo(ProviderSessionLease next, IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> after)
    {
        if (!ReferenceEquals(_gateway, next._gateway) || before.Count != after.Count) return false;
        foreach (var (name, value) in before)
        {
            if (!after.TryGetValue(name, out var replacement) || replacement != (value == Token ? next.Token : value)) return false;
        }
        return _gateway.TrySwitch(ProviderGateway.Fingerprint(Token), ProviderGateway.Fingerprint(next.Token));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        var fp = ProviderGateway.Fingerprint(Token);
        if (_isShared) _gateway.Release(fp);
        else _gateway.Revoke(fp);
    }
}
