using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Media;
using Octopus.App.Common.Abstractions;
using Octopus.Plugins.Manifests;
using Octopus.Plugins.Runtime;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;

namespace Octopus.App.Plugins;

/// <summary>
/// Active sandboxed loopback WebView session bound to one plugin view/panel/editor instance.
/// Dispose to revoke its 256-bit URL token and close any connected bridge WebSocket.
/// </summary>
public sealed class PluginWebviewSession : IDisposable
{
    private readonly PluginWebviewAssetServer _server;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly Queue<byte[]> _pendingOutbound = new();
    private readonly object _socketGate = new();
    private WebSocket? _socket;
    private int _disposed;

    internal PluginWebviewSession(
        PluginWebviewAssetServer server,
        PluginHost plugin,
        string instanceId,
        string token,
        string packageRoot,
        string entryRelativePath,
        Uri baseUri,
        Uri entryUri,
        Uri webSocketUri,
        string cspHeader)
    {
        _server = server;
        Plugin = plugin;
        InstanceId = instanceId;
        Token = token;
        PackageRoot = packageRoot;
        EntryRelativePath = entryRelativePath;
        BaseUri = baseUri;
        EntryUri = entryUri;
        WebSocketUri = webSocketUri;
        CspHeader = cspHeader;
    }

    public PluginHost Plugin { get; }
    public string PluginId => Plugin.Id;
    public string InstanceId { get; }
    public string Token { get; }
    public string PackageRoot { get; }
    public string EntryRelativePath { get; }
    public Uri BaseUri { get; }
    public Uri EntryUri { get; }
    public Uri WebSocketUri { get; }
    internal string CspHeader { get; }
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    internal void EnqueueOrSend(byte[] utf8Payload)
    {
        if (IsDisposed) return;
        WebSocket? active;
        lock (_socketGate)
        {
            active = _socket;
            if (active is null || active.State != WebSocketState.Open)
            {
                if (_pendingOutbound.Count >= PluginWebviewAssetServer.MaxQueuedOutboundMessages)
                {
                    _pendingOutbound.Dequeue();
                }
                _pendingOutbound.Enqueue(utf8Payload);
                return;
            }
        }
        _ = SendFrameAsync(active, utf8Payload);
    }

    internal async Task AttachSocketAsync(WebSocket socket, CancellationToken ct)
    {
        WebSocket? previous;
        List<byte[]>? queued = null;
        lock (_socketGate)
        {
            if (IsDisposed)
            {
                previous = socket;
            }
            else
            {
                previous = _socket;
                _socket = socket;
                if (_pendingOutbound.Count > 0)
                {
                    queued = [.. _pendingOutbound];
                    _pendingOutbound.Clear();
                }
            }
        }

        if (ReferenceEquals(previous, socket))
        {
            await CloseSocketQuietlyAsync(socket).ConfigureAwait(false);
            return;
        }
        if (previous is not null)
        {
            await CloseSocketQuietlyAsync(previous).ConfigureAwait(false);
        }

        if (queued is not null)
        {
            foreach (var payload in queued)
            {
                if (ct.IsCancellationRequested || socket.State != WebSocketState.Open) break;
                await SendFrameAsync(socket, payload).ConfigureAwait(false);
            }
        }
    }

    internal void DetachSocket(WebSocket socket)
    {
        lock (_socketGate)
        {
            if (ReferenceEquals(_socket, socket)) _socket = null;
        }
    }

    private async Task SendFrameAsync(WebSocket socket, byte[] utf8Payload)
    {
        if (IsDisposed || socket.State != WebSocketState.Open) return;
        var acquired = false;
        try
        {
            await _sendGate.WaitAsync().ConfigureAwait(false);
            acquired = true;
            if (IsDisposed || socket.State != WebSocketState.Open) return;
            await socket.SendAsync(utf8Payload, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e) when (e is WebSocketException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            DetachSocket(socket);
        }
        finally
        {
            if (acquired)
            {
                try { _sendGate.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    internal void CloseInternal()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        WebSocket? active;
        lock (_socketGate)
        {
            active = _socket;
            _socket = null;
            _pendingOutbound.Clear();
        }
        if (active is not null)
        {
            _ = CloseSocketQuietlyAsync(active);
        }
        _sendGate.Dispose();
    }

    public void Dispose() => _server.CloseSession(Token);

    private static async Task CloseSocketQuietlyAsync(WebSocket socket)
    {
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "closed", timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            try { socket.Dispose(); } catch (Exception) { }
        }
    }
}

/// <summary>
/// Lazy-started loopback HTTP/1.1 + RFC 6455 WebSocket asset server for sandboxed plugin WebViews.
/// Zero sockets or threads are allocated until the first plugin opens a <c>renderer: "webview"</c> surface.
/// Enforces per-instance 256-bit URL tokens, canonical package containment, strict CSP headers bound to
/// granted <c>net.hosts</c>, same-origin WebSocket verification, theme CSS variable sync, and message caps.
/// </summary>
public sealed class PluginWebviewAssetServer : IDisposable
{
    public const int MaxSessionsPerPlugin = 4;
    public const int MaxMessageBytes = 256 * 1024;
    public const long MaxAssetBytes = 32 * 1024 * 1024;
    public const int MaxQueuedOutboundMessages = 64;
    private const int MaxRequestHeaderBytes = 16 * 1024;
    private const string WebSocketMagicGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private static readonly Dictionary<string, string> MimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8",
        [".htm"] = "text/html; charset=utf-8",
        [".js"] = "text/javascript; charset=utf-8",
        [".mjs"] = "text/javascript; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".json"] = "application/json; charset=utf-8",
        [".map"] = "application/json; charset=utf-8",
        [".svg"] = "image/svg+xml",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".ico"] = "image/x-icon",
        [".avif"] = "image/avif",
        [".woff"] = "font/woff",
        [".woff2"] = "font/woff2",
        [".ttf"] = "font/ttf",
        [".otf"] = "font/otf",
        [".txt"] = "text/plain; charset=utf-8",
        [".xml"] = "application/xml; charset=utf-8",
        [".wasm"] = "application/wasm",
    };

    private readonly object _startGate = new();
    private readonly ConcurrentDictionary<string, PluginWebviewSession> _sessionsByToken = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string PluginId, string InstanceId), PluginWebviewSession> _sessionsByInstance = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private int _port;
    private bool _themeWired;
    private volatile string _themeJson = BuildFallbackThemeJson(isDark: true);
    private int _disposed;

    public bool IsStarted => _listener is not null;
    public int Port => _port;

    /// <summary>Creates a tokenized WebView session for <paramref name="plugin"/> and starts the loopback listener lazily.</summary>
    public PluginWebviewSession CreateSession(PluginHost plugin, string instanceId, string entryRelativePath)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        plugin.Grants.Require("webview");

        if (string.IsNullOrWhiteSpace(entryRelativePath))
        {
            throw new PluginApiException("InvalidArg", "WebView entry path is required.");
        }

        var packageRoot = PackagePath.RealPath(plugin.Package.Directory);
        if (!PackagePath.TryResolve(packageRoot, entryRelativePath, out var entryFullPath, out var error))
        {
            throw new PluginApiException("NotFound", $"WebView entry \"{entryRelativePath}\" {error}");
        }

        // Replace an existing session for the same (plugin, instance) before enforcing per-plugin caps.
        if (_sessionsByInstance.TryRemove((plugin.Id, instanceId), out var existing))
        {
            _sessionsByToken.TryRemove(existing.Token, out _);
            existing.CloseInternal();
        }

        var activeForPlugin = _sessionsByInstance.Keys.Count(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal));
        if (activeForPlugin >= MaxSessionsPerPlugin)
        {
            throw new PluginApiException("LimitExceeded", $"A plugin may open at most {MaxSessionsPerPlugin} WebView instances at once.");
        }

        EnsureStarted();
        RefreshThemeSnapshotOnUiIfAvailable();

        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var normalizedEntry = Path.GetRelativePath(packageRoot, entryFullPath).Replace(Path.DirectorySeparatorChar, '/');
        var escapedEntry = string.Join('/', normalizedEntry.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
        var baseUri = new Uri(string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{_port}/wv/{token}/"));
        var entryUri = new Uri(baseUri, escapedEntry);
        var wsUri = new Uri(string.Create(CultureInfo.InvariantCulture, $"ws://127.0.0.1:{_port}/wv/{token}/_ws"));
        var netHosts = plugin.Grants.Has("net") ? plugin.Grants.Details("net") : [];
        var csp = BuildContentSecurityPolicy(_port, netHosts);

        var session = new PluginWebviewSession(this, plugin, instanceId, token, packageRoot, normalizedEntry, baseUri, entryUri, wsUri, csp);
        _sessionsByToken[token] = session;
        _sessionsByInstance[(plugin.Id, instanceId)] = session;
        return session;
    }

    /// <summary>Posts a JSON message from the plugin JS worker to the live WebView page.</summary>
    public bool PostMessage(string pluginId, string instanceId, JsonNode? message)
    {
        if (!_sessionsByInstance.TryGetValue((pluginId, instanceId), out var session)) return false;
        var envelope = new JsonObject
        {
            ["type"] = "message",
            ["data"] = message?.DeepClone(),
        };
        var bytes = Encoding.UTF8.GetBytes(envelope.ToJsonString());
        if (bytes.Length > MaxMessageBytes)
        {
            session.Plugin.Write(PluginLogLevel.Warn, $"webview.postMessage dropped: payload exceeds {MaxMessageBytes} bytes.");
            return false;
        }
        session.EnqueueOrSend(bytes);
        return true;
    }

    /// <summary>Closes one WebView session by its URL token.</summary>
    public void CloseSession(string token)
    {
        if (_sessionsByToken.TryRemove(token, out var session))
        {
            _sessionsByInstance.TryRemove(new KeyValuePair<(string, string), PluginWebviewSession>((session.PluginId, session.InstanceId), session));
            session.CloseInternal();
        }
    }

    /// <summary>Closes all WebView sessions owned by <paramref name="plugin"/> (called on stop/disable/crash).</summary>
    public void RemoveAll(PluginHost plugin)
    {
        foreach (var (key, session) in _sessionsByInstance)
        {
            if (string.Equals(key.PluginId, plugin.Id, StringComparison.Ordinal))
            {
                if (_sessionsByInstance.TryRemove(key, out _))
                {
                    _sessionsByToken.TryRemove(session.Token, out _);
                    session.CloseInternal();
                }
            }
        }
    }

    private void EnsureStarted()
    {
        if (_listener is not null) return;
        lock (_startGate)
        {
            if (_listener is not null) return;
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            _port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _cts = new CancellationTokenSource();
            _listener = listener;
            _ = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));

            if (!_themeWired)
            {
                _themeWired = true;
                ArcTheme.Manager.StateChanged += OnThemeStateChanged;
            }
        }
    }

    private void OnThemeStateChanged(object? sender, ArcThemeChangedEventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        RefreshThemeSnapshotOnUiIfAvailable();
        var bytes = Encoding.UTF8.GetBytes(_themeJson);
        foreach (var session in _sessionsByToken.Values)
        {
            session.EnqueueOrSend(bytes);
        }
    }

    private void RefreshThemeSnapshotOnUiIfAvailable()
    {
        var isDark = ArcTheme.Manager.IsDark;
        if (UiDispatcher.Current.CheckAccess())
        {
            _themeJson = CaptureThemeJsonOnUi(isDark);
            return;
        }
        // Safe fallback when CreateSession is called outside the UI thread (e.g., unit tests).
        _themeJson = BuildFallbackThemeJson(isDark);
        if (Application.Current is not null)
        {
            UiDispatcher.Current.Post(() =>
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                _themeJson = CaptureThemeJsonOnUi(ArcTheme.Manager.IsDark);
            });
        }
    }

    private static string CaptureThemeJsonOnUi(bool isDark)
    {
        var vars = DefaultThemeVars(isDark);
        if (Application.Current is { } app)
        {
            TryOverride(app, ArcDesignTokenKind.Background, "--octopus-bg", vars);
            TryOverride(app, ArcDesignTokenKind.Surface, "--octopus-surface", vars);
            TryOverride(app, ArcDesignTokenKind.SurfaceMuted, "--octopus-surface-muted", vars);
            TryOverride(app, ArcDesignTokenKind.SurfaceRaised, "--octopus-surface-raised", vars);
            TryOverride(app, ArcDesignTokenKind.Foreground, "--octopus-fg", vars);
            TryOverride(app, ArcDesignTokenKind.TextSecondary, "--octopus-fg-secondary", vars);
            TryOverride(app, ArcDesignTokenKind.TextMuted, "--octopus-fg-muted", vars);
            TryOverride(app, ArcDesignTokenKind.Accent, "--octopus-accent", vars);
            TryOverride(app, ArcDesignTokenKind.AccentForeground, "--octopus-accent-fg", vars);
            TryOverride(app, ArcDesignTokenKind.Border, "--octopus-border", vars);
            TryOverride(app, ArcDesignTokenKind.BorderSubtle, "--octopus-border-subtle", vars);
            TryOverride(app, ArcDesignTokenKind.Success, "--octopus-success", vars);
            TryOverride(app, ArcDesignTokenKind.Warning, "--octopus-warning", vars);
            TryOverride(app, ArcDesignTokenKind.Danger, "--octopus-danger", vars);
        }
        return BuildThemeEnvelope(isDark, vars);
    }

    private static void TryOverride(Application app, ArcDesignTokenKind kind, string cssVar, Dictionary<string, string> vars)
    {
        if (!app.TryGetResource(ArcDesignTokens.Key(kind), app.ActualThemeVariant, out var value)) return;
        Color color;
        if (value is ISolidColorBrush brush) color = brush.Color;
        else if (value is Color c) color = c;
        else return;
        vars[cssVar] = color.A == 255
            ? $"#{color.R:X2}{color.G:X2}{color.B:X2}"
            : string.Create(CultureInfo.InvariantCulture, $"rgba({color.R},{color.G},{color.B},{color.A / 255.0:F3})");
    }

    private static Dictionary<string, string> DefaultThemeVars(bool isDark) => isDark
        ? new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["--octopus-bg"] = "#121316",
            ["--octopus-surface"] = "#181A1F",
            ["--octopus-surface-muted"] = "#1F2229",
            ["--octopus-surface-raised"] = "#242830",
            ["--octopus-fg"] = "#E6E8EC",
            ["--octopus-fg-secondary"] = "#B4BAC6",
            ["--octopus-fg-muted"] = "#848C9A",
            ["--octopus-accent"] = "#3B82F6",
            ["--octopus-accent-fg"] = "#FFFFFF",
            ["--octopus-border"] = "#2B303B",
            ["--octopus-border-subtle"] = "#22262F",
            ["--octopus-success"] = "#22C55E",
            ["--octopus-warning"] = "#F59E0B",
            ["--octopus-danger"] = "#EF4444",
        }
        : new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["--octopus-bg"] = "#FFFFFF",
            ["--octopus-surface"] = "#F8F9FB",
            ["--octopus-surface-muted"] = "#F1F3F6",
            ["--octopus-surface-raised"] = "#FFFFFF",
            ["--octopus-fg"] = "#181A1F",
            ["--octopus-fg-secondary"] = "#4A5160",
            ["--octopus-fg-muted"] = "#6E7687",
            ["--octopus-accent"] = "#2563EB",
            ["--octopus-accent-fg"] = "#FFFFFF",
            ["--octopus-border"] = "#DCE0E8",
            ["--octopus-border-subtle"] = "#EAECEF",
            ["--octopus-success"] = "#16A34A",
            ["--octopus-warning"] = "#D97706",
            ["--octopus-danger"] = "#DC2626",
        };

    private static string BuildFallbackThemeJson(bool isDark) => BuildThemeEnvelope(isDark, DefaultThemeVars(isDark));

    private static string BuildThemeEnvelope(bool isDark, Dictionary<string, string> vars)
    {
        var obj = new JsonObject();
        foreach (var (k, v) in vars) obj[k] = v;
        return new JsonObject
        {
            ["type"] = "theme",
            ["appearance"] = isDark ? "dark" : "light",
            ["vars"] = obj,
        }.ToJsonString();
    }

    // ---------------------------------------------------------------- HTTP + WebSocket loop

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested) break;
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 5000;
                using var stream = client.GetStream();

                var request = await ReadHttpRequestAsync(stream, ct).ConfigureAwait(false);
                if (request is null)
                {
                    await WriteStatusAsync(stream, 400, "Bad Request", ct).ConfigureAwait(false);
                    return;
                }

                var (method, rawTarget, headers) = request.Value;
                var isHead = method.Equals("HEAD", StringComparison.OrdinalIgnoreCase);
                if (!isHead && !method.Equals("GET", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteStatusAsync(stream, 405, "Method Not Allowed", ct).ConfigureAwait(false);
                    return;
                }

                var queryIdx = rawTarget.IndexOfAny(['?', '#']);
                var rawPath = queryIdx >= 0 ? rawTarget[..queryIdx] : rawTarget;
                if (rawPath.Contains('\0') || rawPath.Contains('\\') || !rawPath.StartsWith("/wv/", StringComparison.Ordinal))
                {
                    await WriteStatusAsync(stream, 403, "Forbidden", ct).ConfigureAwait(false);
                    return;
                }

                var afterPrefix = rawPath[4..];
                var slashIdx = afterPrefix.IndexOf('/');
                if (slashIdx <= 0)
                {
                    await WriteStatusAsync(stream, 403, "Forbidden", ct).ConfigureAwait(false);
                    return;
                }

                var token = afterPrefix[..slashIdx];
                if (!_sessionsByToken.TryGetValue(token, out var session) || session.IsDisposed)
                {
                    await WriteStatusAsync(stream, 403, "Forbidden", ct).ConfigureAwait(false);
                    return;
                }

                var rest = afterPrefix[(slashIdx + 1)..];
                if (string.Equals(rest, "_ws", StringComparison.Ordinal))
                {
                    await HandleWebSocketAsync(client, stream, headers, session, ct).ConfigureAwait(false);
                    return;
                }

                if (string.Equals(rest, "_octopus/bridge.js", StringComparison.Ordinal))
                {
                    await ServeBridgeScriptAsync(stream, session, isHead, ct).ConfigureAwait(false);
                    return;
                }

                await ServePackageAssetAsync(stream, session, rest, isHead, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException or WebSocketException)
            {
            }
        }
    }

    private async Task HandleWebSocketAsync(
        TcpClient client,
        NetworkStream stream,
        Dictionary<string, string> headers,
        PluginWebviewSession session,
        CancellationToken ct)
    {
        if (!headers.TryGetValue("upgrade", out var upgrade) || !upgrade.Equals("websocket", StringComparison.OrdinalIgnoreCase)
            || !headers.TryGetValue("sec-websocket-key", out var wsKey) || string.IsNullOrWhiteSpace(wsKey))
        {
            await WriteStatusAsync(stream, 400, "Bad Request", ct).ConfigureAwait(false);
            return;
        }

        // Reject cross-origin WebSocket upgrades from unrelated pages on the machine.
        var expectedOrigin = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{_port}");
        if (headers.TryGetValue("origin", out var origin) && !string.IsNullOrEmpty(origin)
            && !origin.Equals(expectedOrigin, StringComparison.OrdinalIgnoreCase))
        {
            await WriteStatusAsync(stream, 403, "Forbidden", ct).ConfigureAwait(false);
            return;
        }

#pragma warning disable CA5350 // RFC 6455 mandates SHA-1 for Sec-WebSocket-Accept handshake verification.
        var acceptHash = SHA1.HashData(Encoding.ASCII.GetBytes(wsKey.Trim() + WebSocketMagicGuid));
#pragma warning restore CA5350
        var acceptKey = Convert.ToBase64String(acceptHash);
        var handshake = $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {acceptKey}\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(handshake), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);

        // Long-lived WebSocket connection: disable the short HTTP header read/write timeout.
        client.ReceiveTimeout = 0;
        client.SendTimeout = 0;

        using var ws = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromSeconds(30));
        await session.AttachSocketAsync(ws, ct).ConfigureAwait(false);
        try
        {
            var buffer = new byte[8192];
            using var accumulator = new MemoryStream();
            while (!ct.IsCancellationRequested && !session.IsDisposed && ws.State == WebSocketState.Open)
            {
                accumulator.SetLength(0);
                WebSocketReceiveResult result;
                var oversized = false;
                do
                {
                    result = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        if (ws.State == WebSocketState.CloseReceived)
                        {
                            await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", ct).ConfigureAwait(false);
                        }
                        return;
                    }
                    if (result.Count > 0)
                    {
                        if (accumulator.Length + result.Count > MaxMessageBytes)
                        {
                            oversized = true;
                        }
                        else
                        {
                            accumulator.Write(buffer, 0, result.Count);
                        }
                    }
                }
                while (!result.EndOfMessage);

                if (oversized)
                {
                    await ws.CloseAsync(WebSocketCloseStatus.MessageTooBig, "Message exceeds 256 KB limit.", ct).ConfigureAwait(false);
                    return;
                }
                if (result.MessageType != WebSocketMessageType.Text || accumulator.Length == 0) continue;

                var text = Encoding.UTF8.GetString(accumulator.GetBuffer(), 0, (int)accumulator.Length);
                HandleInboundWebviewText(session, text);
            }
        }
        finally
        {
            session.DetachSocket(ws);
        }
    }

    private static void HandleInboundWebviewText(PluginWebviewSession session, string text)
    {
        try
        {
            if (JsonNode.Parse(text) is not JsonObject obj) return;
            var type = obj["type"] is JsonValue tv && tv.TryGetValue<string>(out var t) ? t : null;
            if (!string.Equals(type, "message", StringComparison.Ordinal)) return;
            var data = obj["data"];
            var instanceId = session.InstanceId;
            session.Plugin.Emit("view.webview.message", data, args => args?["instanceId"]?.GetValue<string>() == instanceId);
        }
        catch (JsonException)
        {
        }
    }

    private async Task ServeBridgeScriptAsync(NetworkStream stream, PluginWebviewSession session, bool isHead, CancellationToken ct)
    {
        var script = BuildBridgeScript(session.WebSocketUri.AbsoluteUri, _themeJson);
        var bytes = Encoding.UTF8.GetBytes(script);
        var header = string.Create(
            CultureInfo.InvariantCulture,
            $"HTTP/1.1 200 OK\r\nContent-Type: text/javascript; charset=utf-8\r\nContent-Length: {bytes.Length}\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), ct).ConfigureAwait(false);
        if (!isHead)
        {
            await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        }
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private async Task ServePackageAssetAsync(NetworkStream stream, PluginWebviewSession session, string encodedRest, bool isHead, CancellationToken ct)
    {
        var relative = string.IsNullOrEmpty(encodedRest) ? session.EntryRelativePath : DecodeRelativePath(encodedRest);
        if (relative is null || !PackagePath.TryResolve(session.PackageRoot, relative, out var fullPath, out _))
        {
            await WriteStatusAsync(stream, 403, "Forbidden", ct).ConfigureAwait(false);
            return;
        }

        if (Directory.Exists(fullPath))
        {
            var indexCandidate = Path.Combine(fullPath, "index.html");
            if (File.Exists(indexCandidate) && PackagePath.TryResolve(session.PackageRoot, Path.GetRelativePath(session.PackageRoot, indexCandidate), out var resolvedIndex, out _))
            {
                fullPath = resolvedIndex;
            }
            else
            {
                await WriteStatusAsync(stream, 404, "Not Found", ct).ConfigureAwait(false);
                return;
            }
        }

        var fileInfo = new FileInfo(fullPath);
        if (!fileInfo.Exists)
        {
            await WriteStatusAsync(stream, 404, "Not Found", ct).ConfigureAwait(false);
            return;
        }
        if (fileInfo.Length > MaxAssetBytes)
        {
            await WriteStatusAsync(stream, 413, "Payload Too Large", ct).ConfigureAwait(false);
            return;
        }

        var ext = Path.GetExtension(fullPath);
        var mime = MimeTypes.GetValueOrDefault(ext, "application/octet-stream");
        var isHtml = ext.Equals(".html", StringComparison.OrdinalIgnoreCase) || ext.Equals(".htm", StringComparison.OrdinalIgnoreCase);

        if (isHtml)
        {
            var html = await File.ReadAllTextAsync(fullPath, Encoding.UTF8, ct).ConfigureAwait(false);
            var injected = InjectBridgeScript(html, $"/wv/{session.Token}/_octopus/bridge.js");
            var body = Encoding.UTF8.GetBytes(injected);
            var headers = string.Create(
                CultureInfo.InvariantCulture,
                $"HTTP/1.1 200 OK\r\nContent-Type: {mime}\r\nContent-Length: {body.Length}\r\nContent-Security-Policy: {session.CspHeader}\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), ct).ConfigureAwait(false);
            if (!isHead)
            {
                await stream.WriteAsync(body, ct).ConfigureAwait(false);
            }
            await stream.FlushAsync(ct).ConfigureAwait(false);
            return;
        }

        var assetHeader = string.Create(
            CultureInfo.InvariantCulture,
            $"HTTP/1.1 200 OK\r\nContent-Type: {mime}\r\nContent-Length: {fileInfo.Length}\r\nContent-Security-Policy: {session.CspHeader}\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(assetHeader), ct).ConfigureAwait(false);
        if (!isHead)
        {
            await using var fileStream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 64 * 1024, useAsync: true);
            await fileStream.CopyToAsync(stream, ct).ConfigureAwait(false);
        }
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string? DecodeRelativePath(string encodedRest)
    {
        var segments = encodedRest.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var decoded = new string[segments.Length];
        for (var i = 0; i < segments.Length; i++)
        {
            string seg;
            try
            {
                seg = Uri.UnescapeDataString(segments[i]);
            }
            catch (UriFormatException)
            {
                return null;
            }
            if (seg is "" or "." or ".." || seg.Contains('/') || seg.Contains('\\') || seg.Contains('\0'))
            {
                return null;
            }
            decoded[i] = seg;
        }
        return string.Join('/', decoded);
    }

    internal static string InjectBridgeScript(string html, string bridgePath)
    {
        var tag = $"<script src=\"{bridgePath}\"></script>";
        var headIdx = html.IndexOf("<head", StringComparison.OrdinalIgnoreCase);
        if (headIdx >= 0)
        {
            var closeBracket = html.IndexOf('>', headIdx);
            if (closeBracket >= 0)
            {
                return html.Insert(closeBracket + 1, tag);
            }
        }
        return tag + html;
    }

    internal static string BuildContentSecurityPolicy(int port, IReadOnlyList<string> grantedNetHosts)
    {
        var extraOrigins = new List<string>();
        foreach (var raw in grantedNetHosts)
        {
            var sanitized = SanitizeCspHost(raw);
            if (sanitized is not null) extraOrigins.Add(sanitized);
        }
        var extra = extraOrigins.Count > 0 ? " " + string.Join(' ', extraOrigins) : "";
        return string.Create(
            CultureInfo.InvariantCulture,
            $"default-src 'self' data: blob:; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:{extra}; font-src 'self' data:; connect-src 'self' ws://127.0.0.1:{port}{extra}; object-src 'none'; frame-ancestors 'none'; base-uri 'self';");
    }

    private static string? SanitizeCspHost(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var host = raw.Trim();
        if (host.IndexOfAny([' ', '\t', '\r', '\n', ';', '\'', '"']) >= 0) return null;
        if (host.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || host.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return host;
        }
        return "https://" + host;
    }

    private static string BuildBridgeScript(string wsUrl, string initialThemeJson) =>
        $$"""
        (() => {
          if (window.octopus) return;
          const wsUrl = {{JsonValue.Create(wsUrl)!.ToJsonString()}};
          let theme = {{initialThemeJson}};
          const messageListeners = new Set();
          const themeListeners = new Set();
          const outboundQueue = [];
          let ws = null;
          let reconnects = 0;
          let resolveReady;
          const ready = new Promise(r => { resolveReady = r; });

          function applyTheme(t) {
            if (!t || typeof t !== 'object') return;
            theme = t;
            const root = document.documentElement;
            if (root) {
              root.dataset.octopusTheme = t.appearance || 'dark';
              root.style.colorScheme = t.appearance || 'dark';
              if (t.vars && typeof t.vars === 'object') {
                for (const [k, v] of Object.entries(t.vars)) {
                  root.style.setProperty(k, String(v));
                }
              }
            }
          }

          applyTheme(theme);

          function connect() {
            try {
              ws = new WebSocket(wsUrl);
            } catch {
              return;
            }
            ws.addEventListener('open', () => {
              reconnects = 0;
              resolveReady();
              while (outboundQueue.length > 0 && ws.readyState === WebSocket.OPEN) {
                ws.send(outboundQueue.shift());
              }
            });
            ws.addEventListener('message', ev => {
              let msg;
              try { msg = JSON.parse(ev.data); } catch { return; }
              if (msg && msg.type === 'theme') {
                applyTheme(msg);
                for (const fn of [...themeListeners]) { try { fn(theme); } catch {} }
              } else if (msg && msg.type === 'message') {
                for (const fn of [...messageListeners]) { try { fn(msg.data); } catch {} }
              }
            });
            ws.addEventListener('close', () => {
              if (reconnects < 5) {
                reconnects++;
                setTimeout(connect, Math.min(2000, 150 * reconnects));
              }
            });
          }

          connect();

          window.octopus = Object.freeze({
            ready,
            get theme() { return theme; },
            postMessage(data) {
              const payload = JSON.stringify({ type: 'message', data });
              if (ws && ws.readyState === WebSocket.OPEN) {
                ws.send(payload);
              } else if (outboundQueue.length < 64) {
                outboundQueue.push(payload);
              }
            },
            onMessage(fn) {
              if (typeof fn !== 'function') return () => {};
              messageListeners.add(fn);
              return () => messageListeners.delete(fn);
            },
            onThemeChange(fn) {
              if (typeof fn !== 'function') return () => {};
              themeListeners.add(fn);
              return () => themeListeners.delete(fn);
            },
          });
        })();
        """;

    private static async Task<(string Method, string Target, Dictionary<string, string> Headers)?> ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[MaxRequestHeaderBytes];
        var total = 0;
        var headerEnd = -1;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false);
            if (read == 0) return null;
            total += read;
            headerEnd = FindHeaderEnd(buffer.AsSpan(0, total));
            if (headerEnd >= 0) break;
        }
        if (headerEnd < 0) return null;

        var headerText = Encoding.ASCII.GetString(buffer, 0, headerEnd);
        var lines = headerText.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0) return null;
        var parts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return null;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            var name = lines[i][..colon].Trim();
            var value = lines[i][(colon + 1)..].Trim();
            headers[name] = value;
        }
        return (parts[0], parts[1], headers);
    }

    private static int FindHeaderEnd(ReadOnlySpan<byte> data)
    {
        for (var i = 0; i <= data.Length - 4; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
            {
                return i;
            }
        }
        return -1;
    }

    private static async Task WriteStatusAsync(NetworkStream stream, int code, string reason, CancellationToken ct)
    {
        var response = string.Create(
            CultureInfo.InvariantCulture,
            $"HTTP/1.1 {code} {reason}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(response), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_themeWired)
        {
            ArcTheme.Manager.StateChanged -= OnThemeStateChanged;
            _themeWired = false;
        }
        foreach (var session in _sessionsByToken.Values)
        {
            session.CloseInternal();
        }
        _sessionsByToken.Clear();
        _sessionsByInstance.Clear();

        try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
        try { _listener?.Stop(); } catch (SocketException) { }
        _cts?.Dispose();
        _cts = null;
        _listener = null;
    }
}
