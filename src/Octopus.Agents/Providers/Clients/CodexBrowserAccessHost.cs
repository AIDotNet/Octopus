using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Octopus.Platform;

namespace Octopus.Agents.Providers;

/// <summary>
/// Implements Codex's local <c>codex.browserAccess.v1</c> host IPC protocol so Codex's <c>node_repl</c> browser
/// plugin (<c>browser-service.mjs</c> / <c>browser-service-core.mjs</c>) can authenticate browser access requests when
/// launched by Octopus instead of failing with <c>The browser access host is unavailable</c>.
/// </summary>
/// <remarks>
/// Codex's browser service connects to <see cref="PipePathEnv"/>, sends a 4-byte native-endian length-prefixed
/// JSON-RPC 2.0 <c>browser/access</c> request carrying <c>(executorId, sessionId, turnId, nonce)</c>, and verifies the
/// Ed25519 signature over the canonical JSON payload using the SPKI/DER public key injected in
/// <see cref="VerifyingIdentityEnv"/>.
/// </remarks>
public sealed class CodexBrowserAccessHost : IDisposable
{
    public const string PipePathEnv = "BROWSER_USE_ACCESS_PIPE_PATH";
    public const string ExecutorIdEnv = "BROWSER_USE_ACCESS_EXECUTOR_ID";
    public const string VerifyingIdentityEnv = "BROWSER_USE_ACCESS_VERIFYING_IDENTITY";
    public const string AccessMethod = "browser/access";
    public const string ProtocolDomain = "codex.browserAccess.v1";

    private const int MaxFrameBytes = 1024 * 1024;
    private const int MaxSocketPathBytes = 95;
    private const string RootDirectoryName = "codex-browser-access";
    private const string SocketFileName = "a.sock";
    private const string OwnerFileName = "owner.pid";
    private const string WindowsPipePrefix = @"\\.\pipe\";

    private readonly IAppPaths? _paths;
    private readonly Ed25519Signer _signer;
    private readonly string _verifyingIdentity;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();

    private Socket? _listener;
    private NamedPipeServerStream? _listeningPipe;
    private string? _directory;
    private string? _pipePath;
    private bool _disposed;

    public CodexBrowserAccessHost(IAppPaths? paths = null, string? executorId = null)
        : this(paths, executorId, Ed25519Signer.Create())
    {
    }

    internal CodexBrowserAccessHost(IAppPaths? paths, string? executorId, Ed25519Signer signer)
    {
        _paths = paths;
        _signer = signer;
        _verifyingIdentity = signer.ExportSubjectPublicKeyInfoBase64();
        ExecutorId = string.IsNullOrWhiteSpace(executorId)
            ? "octopus-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))
            : executorId.Trim();
    }

    public string ExecutorId { get; }

    public string VerifyingIdentityBase64 => _verifyingIdentity;

    public string? PipePath
    {
        get
        {
            lock (_gate)
            {
                return _pipePath;
            }
        }
    }

    public bool IsRunning => PipePath is not null;

    /// <summary>
    /// Starts listening on a per-process current-user Named Pipe (Windows) or private Unix domain socket (macOS/Linux).
    /// Idempotent across repeated calls.
    /// </summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _pipePath is not null)
            {
                return;
            }

            _pipePath = OperatingSystem.IsWindows() ? StartPipe() : StartSocket();
        }
    }

    /// <summary>
    /// Injects <see cref="PipePathEnv"/>, <see cref="ExecutorIdEnv"/>, and <see cref="VerifyingIdentityEnv"/> into
    /// <paramref name="environment"/> unless the caller already provided a complete triplet. Starts the IPC host on
    /// demand and swallows listener startup failures so launching Codex is never blocked.
    /// </summary>
    public bool ApplyEnvironment(
        IDictionary<string, string> environment,
        IReadOnlyDictionary<string, string>? existingEnvironment = null)
    {
        ArgumentNullException.ThrowIfNull(environment);

        if (HasCompleteAccessEnvironment(environment, existingEnvironment))
        {
            return false;
        }

        if (!TryEnsureStarted(out var pipePath))
        {
            return false;
        }

        environment[PipePathEnv] = pipePath;
        environment[ExecutorIdEnv] = ExecutorId;
        environment[VerifyingIdentityEnv] = _verifyingIdentity;
        return true;
    }

    public static bool HasCompleteAccessEnvironment(
        IDictionary<string, string> environment,
        IReadOnlyDictionary<string, string>? fallbackEnvironment = null) =>
        HasNonEmptyEnvValue(environment, fallbackEnvironment, PipePathEnv)
        && HasNonEmptyEnvValue(environment, fallbackEnvironment, ExecutorIdEnv)
        && HasNonEmptyEnvValue(environment, fallbackEnvironment, VerifyingIdentityEnv);

    private bool TryEnsureStarted(out string pipePath)
    {
        try
        {
            Start();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SocketException or PlatformNotSupportedException)
        {
            pipePath = "";
            return false;
        }

        var current = PipePath;
        if (string.IsNullOrWhiteSpace(current))
        {
            pipePath = "";
            return false;
        }

        pipePath = current;
        return true;
    }

    /// <summary>
    /// Builds the exact canonical JSON string expected by Codex's <c>browser-service</c> (<c>JSON.stringify</c>
    /// field order and ECMA-262 string escaping).
    /// </summary>
    internal static string BuildCanonicalPayload(
        string executorId,
        string sessionId,
        string turnId,
        string nonce,
        bool allowed,
        string? browserSessionId = null,
        string? sessionPipeKey = null)
    {
        var sb = new StringBuilder(256);
        sb.Append("{\"domain\":");
        AppendJsJsonString(sb, ProtocolDomain);
        sb.Append(",\"request\":{\"executorId\":");
        AppendJsJsonString(sb, executorId);
        sb.Append(",\"sessionId\":");
        AppendJsJsonString(sb, sessionId);
        sb.Append(",\"turnId\":");
        AppendJsJsonString(sb, turnId);
        sb.Append(",\"nonce\":");
        AppendJsJsonString(sb, nonce);
        sb.Append("},\"allowed\":");
        sb.Append(allowed ? "true" : "false");

        if (sessionPipeKey is not null)
        {
            if (browserSessionId is not null)
            {
                sb.Append(",\"browserSessionId\":");
                AppendJsJsonString(sb, browserSessionId);
            }

            sb.Append(",\"sessionPipeKey\":");
            AppendJsJsonString(sb, sessionPipeKey);
        }

        sb.Append('}');
        return sb.ToString();
    }

    internal (string Payload, string Signature) SignAccessDecision(
        string executorId,
        string sessionId,
        string turnId,
        string nonce,
        bool allowed,
        string? browserSessionId = null,
        string? sessionPipeKey = null)
    {
        var payload = BuildCanonicalPayload(executorId, sessionId, turnId, nonce, allowed, browserSessionId, sessionPipeKey);
        var signature = Convert.ToBase64String(_signer.Sign(Encoding.UTF8.GetBytes(payload)));
        return (payload, signature);
    }

    internal byte[]? ProcessJsonRpcMessage(ReadOnlyMemory<byte> messageBytes)
    {
        using var doc = JsonDocument.Parse(messageBytes);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!root.TryGetProperty("id", out var idElement) || idElement.ValueKind == JsonValueKind.Undefined)
        {
            // JSON-RPC notification: no response expected.
            return null;
        }

        var method = root.TryGetProperty("method", out var methodElement) && methodElement.ValueKind == JsonValueKind.String
            ? methodElement.GetString()
            : null;
        if (!string.Equals(method, AccessMethod, StringComparison.Ordinal))
        {
            return BuildErrorResponse(idElement, -1, $"No handler registered for method: {method ?? ""}");
        }

        if (!root.TryGetProperty("params", out var paramsElement) || paramsElement.ValueKind != JsonValueKind.Object)
        {
            return BuildErrorResponse(idElement, 1, "Invalid browser/access request parameters.");
        }

        if (!TryGetNonEmptyString(paramsElement, "executorId", out var executorId)
            || !TryGetNonEmptyString(paramsElement, "sessionId", out var sessionId)
            || !TryGetNonEmptyString(paramsElement, "turnId", out var turnId)
            || !TryGetNonEmptyString(paramsElement, "nonce", out var nonce))
        {
            return BuildErrorResponse(idElement, 1, "Missing required browser/access request fields.");
        }

        var allowed = string.Equals(executorId, ExecutorId, StringComparison.Ordinal);
        var (payload, signature) = SignAccessDecision(executorId, sessionId, turnId, nonce, allowed);
        return BuildSuccessResponse(idElement, payload, signature);
    }

    private static byte[] BuildSuccessResponse(JsonElement idElement, string payload, string signature)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WritePropertyName("id");
            idElement.WriteTo(writer);
            writer.WritePropertyName("result");
            writer.WriteStartObject();
            writer.WriteString("payload", payload);
            writer.WriteString("signature", signature);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] BuildErrorResponse(JsonElement idElement, int code, string message)
    {
        var buffer = new ArrayBufferWriter<byte>(128);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WritePropertyName("id");
            idElement.WriteTo(writer);
            writer.WritePropertyName("error");
            writer.WriteStartObject();
            writer.WriteNumber("code", code);
            writer.WriteString("message", message);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static bool TryGetNonEmptyString(JsonElement obj, string propertyName, out string value)
    {
        if (obj.TryGetProperty(propertyName, out var prop)
            && prop.ValueKind == JsonValueKind.String
            && prop.GetString() is { Length: > 0 } str)
        {
            value = str;
            return true;
        }

        value = "";
        return false;
    }

    // Matches ECMA-262 QuoteJSONString so JSON.stringify comparisons succeed even with '+', '<', '>', '&', '\'', or Unicode.
    private static void AppendJsJsonString(StringBuilder sb, string value)
    {
        sb.Append('"');
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (ch < 0x20)
                    {
                        sb.Append("\\u");
                        sb.Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(ch);
                    }
                    break;
            }
        }
        sb.Append('"');
    }

    private static bool HasNonEmptyEnvValue(
        IDictionary<string, string> primary,
        IReadOnlyDictionary<string, string>? fallback,
        string key)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        foreach (var (k, v) in primary)
        {
            if (comparer.Equals(k, key))
            {
                return !string.IsNullOrWhiteSpace(v);
            }
        }

        if (fallback is not null)
        {
            foreach (var (k, v) in fallback)
            {
                if (comparer.Equals(k, key))
                {
                    return !string.IsNullOrWhiteSpace(v);
                }
            }
        }

        return false;
    }

    // ---- Unix domain socket transport (macOS / Linux) ----

    [UnsupportedOSPlatform("windows")]
    private string StartSocket()
    {
        string directory;
        if (_paths is not null && !string.IsNullOrWhiteSpace(_paths.CacheDirectory))
        {
            var root = Path.Combine(_paths.CacheDirectory, RootDirectoryName);
            Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            RemoveStaleDirectories(root);
            directory = CreatePrivateDirectory(root);
        }
        else
        {
            directory = Directory.CreateTempSubdirectory("octoba").FullName;
        }

        var path = Path.Combine(directory, SocketFileName);
        if (Encoding.UTF8.GetByteCount(path) > MaxSocketPathBytes)
        {
            TryDeleteDirectory(directory);
            directory = Directory.CreateTempSubdirectory("octoba").FullName;
            path = Path.Combine(directory, SocketFileName);
            if (Encoding.UTF8.GetByteCount(path) > MaxSocketPathBytes)
            {
                TryDeleteDirectory(directory);
                throw new IOException("No directory short enough for the Codex browser access Unix socket.");
            }
        }

        _directory = directory;
        File.WriteAllText(Path.Combine(directory, OwnerFileName), Environment.ProcessId.ToString(CultureInfo.InvariantCulture));

        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(path));
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            listener.Listen(32);
        }
        catch
        {
            listener.Dispose();
            TryDeleteDirectory(directory);
            _directory = null;
            throw;
        }

        _listener = listener;
        var token = _stop.Token;
        _ = Task.Run(() => AcceptSocketsAsync(listener, token), CancellationToken.None);
        return path;
    }

    [UnsupportedOSPlatform("windows")]
    private static string CreatePrivateDirectory(string root)
    {
        const UnixFileMode privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var directory = Path.Combine(root, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6)));
            if (Directory.Exists(directory))
            {
                continue;
            }

            Directory.CreateDirectory(directory, privateMode);
            File.SetUnixFileMode(directory, privateMode);
            return directory;
        }

        throw new IOException("Could not create a private directory for the Codex browser access socket.");
    }

    private static void RemoveStaleDirectories(string root)
    {
        try
        {
            foreach (var directory in Directory.GetDirectories(root))
            {
                var owner = Path.Combine(directory, OwnerFileName);
                if (File.Exists(owner)
                    && int.TryParse(File.ReadAllText(owner).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
                    && IsProcessRunning(pid))
                {
                    continue;
                }

                if (!File.Exists(owner) && Directory.GetLastWriteTimeUtc(directory) > DateTime.UtcNow.AddDays(-1))
                {
                    continue;
                }

                TryDeleteDirectory(directory);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool IsProcessRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private async Task AcceptSocketsAsync(Socket listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await listener.AcceptAsync(token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (Exception)
            {
                try
                {
                    await Task.Delay(100, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                continue;
            }

            Dispatch(new NetworkStream(client, ownsSocket: true), token);
        }
    }

    // ---- Windows named pipe transport ----

    [SupportedOSPlatform("windows")]
    private string StartPipe()
    {
        var name = "octopus-codex-browser-access-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var first = CreatePipe(name, first: true);
        _listeningPipe = first;
        var token = _stop.Token;
        _ = Task.Run(() => AcceptPipesAsync(name, first, token), CancellationToken.None);
        return WindowsPipePrefix + name;
    }

    [SupportedOSPlatform("windows")]
    private static NamedPipeServerStream CreatePipe(string name, bool first) => new(
        name,
        PipeDirection.InOut,
        NamedPipeServerStream.MaxAllowedServerInstances,
        PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None));

    [SupportedOSPlatform("windows")]
    private async Task AcceptPipesAsync(string name, NamedPipeServerStream server, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await server.WaitForConnectionAsync(token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                server.Dispose();
                return;
            }
            catch (Exception)
            {
                server.Dispose();
                if (await NextPipeAsync(name, token).ConfigureAwait(false) is not { } replacement)
                {
                    return;
                }

                server = replacement;
                continue;
            }

            var connected = server;
            var next = await NextPipeAsync(name, token).ConfigureAwait(false);
            Dispatch(connected, token);
            if (next is null)
            {
                return;
            }

            server = next;
        }

        server.Dispose();
    }

    [SupportedOSPlatform("windows")]
    private async Task<NamedPipeServerStream?> NextPipeAsync(string name, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var pipe = CreatePipe(name, first: false);
                lock (_gate)
                {
                    if (_disposed)
                    {
                        pipe.Dispose();
                        return null;
                    }

                    _listeningPipe = pipe;
                }

                return pipe;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                try
                {
                    await Task.Delay(100, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return null;
                }
            }
        }

        return null;
    }

    // ---- Framed JSON-RPC connection loop ----

    private void Dispatch(Stream stream, CancellationToken token) =>
        _ = Task.Run(() => ServeConnectionAsync(stream, token), CancellationToken.None);

    private async Task ServeConnectionAsync(Stream stream, CancellationToken token)
    {
        await using (stream.ConfigureAwait(false))
        {
            var header = new byte[4];
            while (!token.IsCancellationRequested)
            {
                var headerRead = await ReadHeaderAsync(stream, header, token).ConfigureAwait(false);
                if (!headerRead)
                {
                    return;
                }

                var length = ReadNativeUInt32(header);
                if (length == 0 || length > MaxFrameBytes)
                {
                    return;
                }

                var body = new byte[length];
                try
                {
                    await stream.ReadExactlyAsync(body, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is EndOfStreamException or IOException or ObjectDisposedException or OperationCanceledException)
                {
                    return;
                }

                byte[]? responseBytes;
                try
                {
                    responseBytes = ProcessJsonRpcMessage(body);
                }
                catch (JsonException)
                {
                    return;
                }

                if (responseBytes is null)
                {
                    continue;
                }

                var framed = new byte[4 + responseBytes.Length];
                WriteNativeUInt32(framed.AsSpan(0, 4), (uint)responseBytes.Length);
                responseBytes.CopyTo(framed, 4);

                try
                {
                    await stream.WriteAsync(framed, token).ConfigureAwait(false);
                    await stream.FlushAsync(token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private static async Task<bool> ReadHeaderAsync(Stream stream, byte[] header, CancellationToken token)
    {
        var offset = 0;
        while (offset < 4)
        {
            int read;
            try
            {
                read = await stream.ReadAsync(header.AsMemory(offset, 4 - offset), token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
            {
                return false;
            }

            if (read == 0)
            {
                return false;
            }

            offset += read;
        }

        return true;
    }

    internal static uint ReadNativeUInt32(ReadOnlySpan<byte> source) =>
        BitConverter.IsLittleEndian
            ? BinaryPrimitives.ReadUInt32LittleEndian(source)
            : BinaryPrimitives.ReadUInt32BigEndian(source);

    internal static void WriteNativeUInt32(Span<byte> destination, uint value)
    {
        if (BitConverter.IsLittleEndian)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(destination, value);
        }
        else
        {
            BinaryPrimitives.WriteUInt32BigEndian(destination, value);
        }
    }

    private static void TryDeleteDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public void Dispose()
    {
        Socket? listener;
        NamedPipeServerStream? pipe;
        string? directory;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _pipePath = null;
            listener = _listener;
            _listener = null;
            pipe = _listeningPipe;
            _listeningPipe = null;
            directory = _directory;
            _directory = null;
        }

        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
        try { listener?.Dispose(); } catch (ObjectDisposedException) { }
        try { pipe?.Dispose(); } catch (ObjectDisposedException) { }
        try { _stop.Dispose(); } catch (ObjectDisposedException) { }
        TryDeleteDirectory(directory);
    }
}
