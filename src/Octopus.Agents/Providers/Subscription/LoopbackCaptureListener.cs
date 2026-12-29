using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Octopus.Agents.Providers.Subscription;

/// <summary>Outcome rendered on the local browser callback confirmation page.</summary>
public sealed record LoopbackCaptureResult(bool Ok, string Message);

/// <summary>
/// Temporarily binds both IPv4 (<c>127.0.0.1</c>) and IPv6 (<c>::1</c>) loopback sockets on one of the allowed
/// callback ports (e.g. <c>1455</c> / <c>1457</c> for Codex OAuth) so <c>http://localhost:{port}/auth/callback</c>
/// works reliably regardless of which loopback family the browser resolves first.
/// </summary>
public sealed class LoopbackCaptureListener : IDisposable, IAsyncDisposable
{
    private readonly List<TcpListener> _listeners = [];
    private readonly CancellationTokenSource _cts = new();
    private readonly string _path;
    private int _disposed;

    private LoopbackCaptureListener(
        int port,
        string path,
        Func<IReadOnlyDictionary<string, string>, Task<LoopbackCaptureResult>> onCallback,
        Action? onCompleted)
    {
        _path = path;
        try
        {
            var actualPort = port;
            var ipv4 = new TcpListener(IPAddress.Loopback, actualPort);
            ipv4.Start();
            actualPort = ((IPEndPoint)ipv4.LocalEndpoint).Port;
            _listeners.Add(ipv4);

            // Best-effort IPv6 loopback binding on the same port; some Linux containers disable IPv6.
            try
            {
                var ipv6 = new TcpListener(IPAddress.IPv6Loopback, actualPort);
                ipv6.Start();
                _listeners.Add(ipv6);
            }
            catch (SocketException)
            {
            }

            Port = actualPort;
            foreach (var listener in _listeners)
            {
                _ = Task.Run(() => AcceptLoopAsync(listener, onCallback, onCompleted), CancellationToken.None);
            }
        }
        catch (SocketException)
        {
            Stop();
            throw;
        }
    }

    public int Port { get; }

    public string RedirectUri => $"http://localhost:{Port}{_path}";

    public static LoopbackCaptureListener? TryStart(
        IReadOnlyList<int> ports,
        string path,
        Func<IReadOnlyDictionary<string, string>, Task<LoopbackCaptureResult>> onCallback,
        Action? onCompleted = null)
    {
        foreach (var port in ports.Distinct())
        {
            try
            {
                return new LoopbackCaptureListener(port, path, onCallback, onCompleted);
            }
            catch (SocketException)
            {
            }
        }

        return null;
    }

    private async Task AcceptLoopAsync(
        TcpListener listener,
        Func<IReadOnlyDictionary<string, string>, Task<LoopbackCaptureResult>> onCallback,
        Action? onCompleted)
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            _ = Task.Run(() => HandleClientAsync(client, onCallback, onCompleted), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(
        TcpClient client,
        Func<IReadOnlyDictionary<string, string>, Task<LoopbackCaptureResult>> onCallback,
        Action? onCompleted)
    {
        using (client)
        {
            var result = new LoopbackCaptureResult(true, "Authorization complete. You may return to Octopus.");
            var handled = false;
            try
            {
                var requestLine = await ReadRequestLineAsync(client, _cts.Token).ConfigureAwait(false);
                var target = requestLine?.Split(' ') is { Length: >= 2 } parts ? parts[1] : "";
                var (path, query) = SplitTarget(target);
                if (string.Equals(path, _path, StringComparison.Ordinal) && query.Count > 0)
                {
                    handled = true;
                    result = await onCallback(query).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException or OperationCanceledException)
            {
                result = new LoopbackCaptureResult(false, $"Authorization callback failed: {ex.Message}");
            }

            await WriteHtmlResponseAsync(client, result).ConfigureAwait(false);
            if (handled)
            {
                onCompleted?.Invoke();
            }
        }
    }

    private static async Task<string?> ReadRequestLineAsync(TcpClient client, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        var total = 0;
        var stream = client.GetStream();
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return null;
            }

            total += read;
            var text = Encoding.ASCII.GetString(buffer, 0, total);
            var nl = text.IndexOf('\n');
            if (nl >= 0)
            {
                return text[..nl].TrimEnd('\r');
            }
        }

        return null;
    }

    private static (string Path, Dictionary<string, string> Query) SplitTarget(string target)
    {
        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        var qIdx = target.IndexOf('?');
        var path = qIdx < 0 ? target : target[..qIdx];
        if (qIdx < 0)
        {
            return (path, query);
        }

        foreach (var pair in target[(qIdx + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq < 0)
            {
                query[Uri.UnescapeDataString(pair)] = "";
            }
            else
            {
                var k = Uri.UnescapeDataString(pair[..eq]);
                var v = Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
                query[k] = v;
            }
        }

        return (path, query);
    }

    private static async Task WriteHtmlResponseAsync(TcpClient client, LoopbackCaptureResult result)
    {
        var accent = result.Ok ? "#22c55e" : "#ef4444";
        var icon = result.Ok ? "&#10003;" : "&#10005;";
        var safeMessage = WebUtility.HtmlEncode(result.Message);
        var html = $$"""
            <!doctype html>
            <html lang="en">
            <head><meta charset="utf-8"><title>Octopus</title></head>
            <body style="font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',sans-serif;background:#0b0b0e;color:#e5e5e7;display:grid;place-items:center;height:100vh;margin:0">
              <div style="text-align:center;max-width:440px;padding:24px">
                <div style="width:56px;height:56px;border-radius:50%;background:{{accent}}22;color:{{accent}};font-size:28px;line-height:56px;margin:0 auto 16px">{{icon}}</div>
                <div style="font-size:17px;font-weight:600;margin-bottom:8px">Octopus</div>
                <p style="font-size:14px;color:#a1a1aa;line-height:1.6;margin:0">{{safeMessage}}</p>
                <p style="font-size:12px;color:#71717a;margin-top:18px">You can close this tab and return to Octopus.</p>
              </div>
            </body>
            </html>
            """;
        var body = Encoding.UTF8.GetBytes(html);
        var header = Encoding.UTF8.GetBytes(
            $"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");

        try
        {
            var stream = client.GetStream();
            await stream.WriteAsync(header).ConfigureAwait(false);
            await stream.WriteAsync(body).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
        }
    }

    public void Dispose() => Stop();

    public ValueTask DisposeAsync()
    {
        Stop();
        return ValueTask.CompletedTask;
    }

    private void Stop()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        foreach (var listener in _listeners)
        {
            try { listener.Stop(); } catch (SocketException) { }
        }

        _listeners.Clear();
        try { _cts.Dispose(); } catch (ObjectDisposedException) { }
    }
}
