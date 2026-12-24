using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Acp.Dialects;
using Octopus.Acp.Protocol;
using Octopus.Acp.Transport;
using Octopus.Core.Agents;
using Octopus.Platform;

namespace Octopus.Acp.Process;

/// <summary>
/// Native <see cref="IAcpSession"/> implementation that drives <c>pi --mode rpc</c> directly over LF-framed JSONL
/// and injects all ACP MCP servers through a private temporary <c>--extension</c> script calling
/// <c>pi.registerMcpServer()</c>, removing the dependency on <c>pi-acp</c>.
/// </summary>
public sealed class PiRpcSession : IAcpSession
{
    internal const string McpServersEnvVariable = "OCTOPUS_PI_RPC_MCP_SERVERS";
    private const string ThinkingConfigId = "thinking";
    private const int MaxStderrChars = 64 * 1024;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly AcpLaunchPlan _plan;
    private readonly IAcpDialect _dialect;
    private readonly AcpSessionCallbacks _callbacks;
    private readonly IExecutableLocator? _locator;

    private readonly Lock _stateGate = new();
    private readonly Lock _stderrGate = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly StringBuilder _stderr = new();
    private readonly StringBuilder _diagnostics = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pendingRequests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Provider, string ModelId)> _modelLookup = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource _processExited = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private OwnedProcess? _process;
    private Action? _processExitedHandler;
    private CancellationTokenSource? _readerCts;
    private Task? _readLoopTask;
    private Task? _stderrLoopTask;
    private Task? _disposeTask;
    private string? _tempExtensionPath;

    private long _nextRequestId;
    private long _messageCounter;
    private string? _currentMessageId;
    private string? _sessionId;
    private AcpInitializeResult? _initialized;
    private AcpSessionModelState? _models;
    private List<AcpSessionConfigOption> _configOptions = [];
    private List<AcpAvailableCommand> _availableCommands = [];
    private List<AcpMcpAttachmentStatus> _mcpAttachments = [];
    private AcpUsage? _lastTurnUsage;
    private TaskCompletionSource<AcpPromptResult>? _activeTurn;
    private bool _started;
    private bool _disposed;

    public PiRpcSession(
        AcpLaunchPlan plan,
        IAcpDialect dialect,
        AcpSessionCallbacks callbacks,
        IExecutableLocator? locator = null)
    {
        _plan = plan;
        _dialect = dialect;
        _callbacks = callbacks;
        _locator = locator;
    }

    public event Action<AcpRuntimeEvent>? EventReceived;

    public bool IsConnected
    {
        get
        {
            lock (_stateGate)
            {
                return _started && !_disposed && _process is { HasExited: false };
            }
        }
    }

    public bool IsAwaitingIdle
    {
        get
        {
            lock (_stateGate)
            {
                return _activeTurn is { Task.IsCompleted: false };
            }
        }
    }

    public Task ProcessExited => _processExited.Task;
    public string? SessionId { get { lock (_stateGate) return _sessionId; } }
    public AcpInitializeResult? Initialized { get { lock (_stateGate) return _initialized; } }
    public AcpSessionModeState? Modes => null;
    public IReadOnlyList<AcpSessionConfigOption> ConfigOptions { get { lock (_stateGate) return _configOptions.ToList(); } }
    public AcpSessionModelState? Models { get { lock (_stateGate) return _models; } }
    public IReadOnlyList<AcpAvailableCommand> AvailableCommands { get { lock (_stateGate) return _availableCommands.ToList(); } }
    public IReadOnlyList<AcpMcpAttachmentStatus> McpAttachments { get { lock (_stateGate) return _mcpAttachments.ToList(); } }
    public IAcpDialect Dialect => _dialect;
    public string SourceLabel => _plan.SourceLabel;

    public string GetStderrSnapshot()
    {
        lock (_stderrGate)
        {
            if (_diagnostics.Length == 0) return _stderr.ToString();
            if (_stderr.Length == 0) return _diagnostics.ToString();
            return $"{_stderr}\n--- Pi RPC Diagnostics ---\n{_diagnostics}";
        }
    }

    public async Task<AcpSessionStartResult> StartAsync(
        string workingDirectory,
        IReadOnlyList<string>? additionalDirectories = null,
        string? resumeSessionId = null,
        CancellationToken cancellationToken = default)
    {
        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started)
            {
                throw new InvalidOperationException("Pi RPC session is already started.");
            }
        }

        var effectiveCwd = Directory.Exists(workingDirectory) ? workingDirectory : _plan.WorkingDirectory;
        var resolvedMcp = AcpMcpCommandResolver.Resolve(
            _callbacks.McpServers,
            _locator,
            _plan.Environment,
            effectiveCwd,
            AppendDiagnostic);

        var (mcpPayloadJson, mcpReport) = BuildMcpPayload(resolvedMcp);
        string? extensionPath = null;
        if (!string.IsNullOrEmpty(mcpPayloadJson))
        {
            extensionPath = WritePrivateMcpExtension();
        }

        OwnedProcess? proc = null;
        try
        {
            proc = StartProcess(effectiveCwd, resumeSessionId, extensionPath, mcpPayloadJson);
            var readerCts = new CancellationTokenSource();
            Action onExited = () =>
            {
                _processExited.TrySetResult();
            };
            proc.Exited += onExited;

            lock (_stateGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _process = proc;
                _processExitedHandler = onExited;
                _readerCts = readerCts;
                _tempExtensionPath = extensionPath;
                _mcpAttachments = mcpReport;
            }

            _stderrLoopTask = Task.Run(() => PumpStderrAsync(proc.StandardError));
            _readLoopTask = Task.Run(() => PumpStdoutAsync(proc.StandardOutput, readerCts.Token));

            var initTimeout = _plan.InitializeTimeout ?? TimeSpan.FromSeconds(60);
            using var initCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            initCts.CancelAfter(initTimeout);

            var stateData = await SendCommandAsync("get_state", payload: null, initCts.Token).ConfigureAwait(false);
            var sessionId = TryGetString(stateData, "sessionId")
                ?? TryGetString(stateData, "sessionFile")
                ?? Guid.NewGuid().ToString("N");
            var currentThinking = TryGetString(stateData, "thinkingLevel");
            var currentModelId = ExtractModelKey(stateData, "model");

            var modelsState = await QueryModelsAsync(currentModelId, initCts.Token).ConfigureAwait(false);
            var configOptions = await QueryThinkingConfigOptionsAsync(currentThinking, initCts.Token).ConfigureAwait(false);
            var commands = await QueryCommandsAsync(initCts.Token).ConfigureAwait(false);

            var initialized = new AcpInitializeResult
            {
                ProtocolVersion = AcpProtocolConstants.ProtocolVersion,
                AgentInfo = new AcpImplementation
                {
                    Name = "pi",
                    Title = "Pi",
                    Version = _plan.AgentVersion ?? "",
                },
                AgentCapabilities = new AcpAgentCapabilities
                {
                    LoadSession = true,
                    PromptCapabilities = new AcpPromptCapabilities
                    {
                        Image = true,
                    },
                    McpCapabilities = new AcpMcpCapabilities
                    {
                        Http = true,
                        Sse = false,
                    },
                    SessionCapabilities = new AcpSessionCapabilities
                    {
                        SupportsResume = true,
                    },
                },
            };

            lock (_stateGate)
            {
                _sessionId = sessionId;
                _initialized = initialized;
                _models = modelsState;
                _configOptions = configOptions;
                _availableCommands = commands;
                _started = true;
            }

            if (modelsState is not null)
            {
                Emit(new AcpModelsUpdatedEvent(modelsState) { SessionId = sessionId });
            }
            if (configOptions.Count > 0)
            {
                Emit(new AcpConfigOptionsUpdatedEvent(configOptions) { SessionId = sessionId });
            }
            if (commands.Count > 0)
            {
                Emit(new AcpCommandsUpdatedEvent(commands) { SessionId = sessionId });
            }

            return new AcpSessionStartResult
            {
                Kind = string.IsNullOrWhiteSpace(resumeSessionId) ? "new" : "resume",
                SessionId = sessionId,
                Models = modelsState,
                ConfigOptions = configOptions,
                AvailableCommands = commands,
                McpAttachments = mcpReport,
            };
        }
        catch (Exception ex)
        {
            if (proc is null && extensionPath is not null)
            {
                TryDeleteFile(extensionPath);
            }
            await DisposeAsync().ConfigureAwait(false);
            var stderr = GetStderrOnly().Trim();
            if (!string.IsNullOrWhiteSpace(stderr) && !ex.Message.Contains(stderr, StringComparison.Ordinal))
            {
                var tail = string.Join("\n", stderr.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(6));
                throw new AcpException($"{ex.Message}\n{tail}", ex);
            }
            throw;
        }
    }

    public Task<AcpPromptResult> PromptAsync(
        string text,
        IReadOnlyList<AcpPromptAttachment>? attachments = null,
        CancellationToken cancellationToken = default) =>
        PromptWithSubmissionCallbackAsync(text, attachments, onPromptWritten: null, cancellationToken);

    public async Task<AcpPromptResult> PromptWithSubmissionCallbackAsync(
        string text,
        IReadOnlyList<AcpPromptAttachment>? attachments,
        Action? onPromptWritten,
        CancellationToken cancellationToken = default)
    {
        EnsureStarted();

        var turnTcs = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_stateGate)
        {
            if (_activeTurn is { Task.IsCompleted: false })
            {
                throw new InvalidOperationException("A Pi RPC prompt turn is already in progress.");
            }
            _activeTurn = turnTcs;
            _lastTurnUsage = null;
            _currentMessageId = $"pi-msg-{Interlocked.Increment(ref _messageCounter)}";
        }

        try
        {
            var payload = new JsonObject();
            var (messageText, images) = BuildPromptPayload(text, attachments);
            payload["message"] = messageText;
            if (images is { Count: > 0 })
            {
                payload["images"] = images;
            }

            var responseData = await SendCommandAsync("prompt", payload, cancellationToken, onPromptWritten).ConfigureAwait(false);
            var disposition = TryGetString(responseData, "disposition");
            if (string.Equals(disposition, "handled", StringComparison.OrdinalIgnoreCase))
            {
                var handled = new AcpPromptResult { StopReason = "end_turn" };
                CompleteActiveTurn(turnTcs, handled);
                return handled;
            }

            using var cancelReg = cancellationToken.Register(() =>
            {
                _ = Task.Run(async () =>
                {
                    try { await CancelAsync().ConfigureAwait(false); } catch { }
                });
            });

            return await turnTcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            FailActiveTurn(turnTcs, ex);
            throw;
        }
    }

    public async Task CancelAsync()
    {
        if (!IsConnected) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await SendCommandAsync("abort", payload: null, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or AcpException or IOException or ObjectDisposedException)
        {
        }
    }

    public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public async Task SetModelAsync(string modelId, CancellationToken cancellationToken = default)
    {
        EnsureStarted();
        if (string.IsNullOrWhiteSpace(modelId)) return;

        var (provider, bareId) = ResolveModelPair(modelId);
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(bareId))
        {
            throw new AcpException($"Pi RPC set_model requires provider and model id; could not resolve '{modelId}'.");
        }

        var payload = new JsonObject
        {
            ["provider"] = provider,
            ["modelId"] = bareId,
        };
        var data = await SendCommandAsync("set_model", payload, cancellationToken).ConfigureAwait(false);
        var updatedKey = ExtractModelKey(data, propertyName: null) ?? $"{provider}/{bareId}";
        AcpSessionModelState? updatedModels = null;
        string? sessionId;
        lock (_stateGate)
        {
            sessionId = _sessionId;
            if (_models is not null)
            {
                _models = new AcpSessionModelState
                {
                    CurrentModelId = updatedKey,
                    AvailableModels = _models.AvailableModels,
                };
                updatedModels = _models;
            }
        }
        if (updatedModels is not null)
        {
            Emit(new AcpModelsUpdatedEvent(updatedModels) { SessionId = sessionId });
        }

        // Thinking levels can change when switching models.
        var refreshedConfig = await QueryThinkingConfigOptionsAsync(currentLevel: null, cancellationToken).ConfigureAwait(false);
        if (refreshedConfig.Count > 0)
        {
            lock (_stateGate)
            {
                _configOptions = refreshedConfig;
            }
            Emit(new AcpConfigOptionsUpdatedEvent(refreshedConfig) { SessionId = sessionId });
        }
    }

    public async Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default)
    {
        EnsureStarted();
        if (!string.Equals(configId, ThinkingConfigId, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(configId, "effort", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(configId, "thought_level", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var payload = new JsonObject { ["level"] = value };
        await SendCommandAsync("set_thinking_level", payload, cancellationToken).ConfigureAwait(false);
        UpdateThinkingLevelState(value);
    }

    public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public ValueTask DisposeAsync() => new(EnsureDisposeTask());

    private Task EnsureDisposeTask()
    {
        TaskCompletionSource? completion = null;
        Task task;
        lock (_stateGate)
        {
            if (_disposeTask is not null) return _disposeTask;
            _disposed = true;
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _disposeTask = completion.Task;
            task = completion.Task;
        }
        _ = Task.Run(async () =>
        {
            try { await DisposeCoreAsync().ConfigureAwait(false); }
            catch { }
            completion.TrySetResult();
        });
        return task;
    }

    private async Task DisposeCoreAsync()
    {
        OwnedProcess? proc;
        Action? exitedHandler;
        CancellationTokenSource? readerCts;
        Task? readLoop;
        Task? stderrLoop;
        string? extPath;
        TaskCompletionSource<AcpPromptResult>? activeTurn;

        lock (_stateGate)
        {
            proc = _process;
            exitedHandler = _processExitedHandler;
            readerCts = _readerCts;
            readLoop = _readLoopTask;
            stderrLoop = _stderrLoopTask;
            extPath = _tempExtensionPath;
            activeTurn = _activeTurn;
            _process = null;
            _processExitedHandler = null;
            _readerCts = null;
            _readLoopTask = null;
            _stderrLoopTask = null;
            _tempExtensionPath = null;
            _activeTurn = null;
            _started = false;
        }

        var closedEx = new AcpConnectionClosedException("Pi RPC session disposed.");
        activeTurn?.TrySetException(closedEx);
        FailAllPendingRequests(closedEx);

        if (proc is not null)
        {
            // Pi performs an orderly shutdown on stdin EOF.
            try { proc.CloseStandardInput(); } catch { }
            try
            {
                if (!proc.HasExited)
                {
                    using var graceCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(600));
                    try { await proc.WaitForExitAsync(graceCts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                }
                await proc.TerminateGroupAsync(TimeSpan.FromMilliseconds(300), CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
        }

        if (readerCts is not null)
        {
            try { await readerCts.CancelAsync().ConfigureAwait(false); } catch { }
        }

        if (readLoop is not null)
        {
            try { await readLoop.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); } catch { }
        }
        if (stderrLoop is not null)
        {
            try { await stderrLoop.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); } catch { }
        }

        if (proc is not null)
        {
            if (exitedHandler is not null)
            {
                try { proc.Exited -= exitedHandler; } catch { }
            }
            try { proc.Dispose(); } catch { }
        }

        readerCts?.Dispose();
        _writeLock.Dispose();
        if (extPath is not null)
        {
            TryDeleteFile(extPath);
        }
        _processExited.TrySetResult();
    }

    internal static (string? PayloadJson, List<AcpMcpAttachmentStatus> Report) BuildMcpPayload(
        IReadOnlyList<AcpMcpServerConfig> servers)
    {
        var report = new List<AcpMcpAttachmentStatus>(servers.Count);
        var root = new JsonObject();

        foreach (var server in servers)
        {
            if (server is null || !server.Enabled) continue;
            var name = server.Name?.Trim() ?? "";
            var requested = string.IsNullOrWhiteSpace(server.Transport) ? "stdio" : server.Transport.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(name))
            {
                report.Add(new AcpMcpAttachmentStatus("(unnamed)", requested, null, AcpMcpAttachmentState.SkippedInvalidConfig, "Missing MCP server name."));
                continue;
            }

            if (requested is "sse")
            {
                report.Add(new AcpMcpAttachmentStatus(
                    name,
                    requested,
                    null,
                    AcpMcpAttachmentState.SkippedUnsupportedTransport,
                    "Pi native MCP supports stdio and streamable HTTP, not legacy SSE."));
                continue;
            }

            var effectiveTransport = requested;
            if (effectiveTransport is "auto")
            {
                // Pi 0.99.0+ supports both Streamable HTTP and stdio natively. Prefer direct Streamable HTTP when a
                // valid HTTP(S) endpoint is configured (avoiding an extra stdio bridge process), otherwise fall back
                // to the stdio bridge command.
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
                        name,
                        requested,
                        null,
                        AcpMcpAttachmentState.SkippedInvalidConfig,
                        "Missing valid HTTP URL or stdio fallback command."));
                    continue;
                }
            }

            if (effectiveTransport is "http" or "streamable-http")
            {
                if (!IsValidHttpUrl(server.Url))
                {
                    report.Add(new AcpMcpAttachmentStatus(name, requested, null, AcpMcpAttachmentState.SkippedInvalidConfig, "Missing HTTP MCP server URL."));
                    continue;
                }
                var entry = new JsonObject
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
                        headers[k] = v;
                    }
                    entry["headers"] = headers;
                }
                root[name] = entry;
                report.Add(new AcpMcpAttachmentStatus(name, requested, "http", AcpMcpAttachmentState.Loaded));
                continue;
            }

            if (effectiveTransport is "stdio")
            {
                if (string.IsNullOrWhiteSpace(server.Command))
                {
                    report.Add(new AcpMcpAttachmentStatus(name, requested, null, AcpMcpAttachmentState.SkippedInvalidConfig, "Missing stdio command."));
                    continue;
                }
                var argsArray = new JsonArray();
                foreach (var arg in server.Args)
                {
                    argsArray.Add((JsonNode?)JsonValue.Create(arg));
                }
                var entry = new JsonObject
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
                        envObj[k] = v;
                    }
                    entry["env"] = envObj;
                }
                root[name] = entry;
                report.Add(new AcpMcpAttachmentStatus(name, requested, "stdio", AcpMcpAttachmentState.Loaded));
                continue;
            }

            report.Add(new AcpMcpAttachmentStatus(
                name,
                requested,
                null,
                AcpMcpAttachmentState.SkippedUnsupportedTransport,
                $"Unsupported MCP transport '{requested}' for Pi."));
        }

        return (root.Count > 0 ? root.ToJsonString() : null, report);
    }

    private static bool IsValidHttpUrl(string? raw) =>
        !string.IsNullOrWhiteSpace(raw)
        && Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri)
        && (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));

    internal static string GenerateMcpExtensionScript()
    {
        var envKeyJson = JsonValue.Create(McpServersEnvVariable)!.ToJsonString();
        return $$"""
            const CACHE_KEY = Symbol.for("octopus.piRpc.mcpServers");
            const ENV_KEY = {{envKeyJson}};

            function readMcpServers() {
              const cached = globalThis[CACHE_KEY];
              if (cached) return cached;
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

            const servers = readMcpServers();

            export default function (pi) {
              if (!servers || typeof pi?.registerMcpServer !== "function") return;
              for (const [name, config] of Object.entries(servers)) {
                if (!name || !config || typeof config !== "object") continue;
                pi.registerMcpServer(name, config);
              }
            }
            """.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
    }

    private static string WritePrivateMcpExtension()
    {
        var root = Path.Combine(Path.GetTempPath(), "octopus-pi-rpc");
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(root);
        }
        else
        {
            const UnixFileMode dirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Directory.CreateDirectory(root, dirMode);
            File.SetUnixFileMode(root, dirMode);
        }

        var path = Path.Combine(root, $"mcp-{Guid.NewGuid():N}.mjs");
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
        var bytes = Utf8NoBom.GetBytes(GenerateMcpExtensionScript());
        using (var fs = new FileStream(path, options))
        {
            fs.Write(bytes);
            fs.Flush();
        }
        return path;
    }

    private OwnedProcess StartProcess(string effectiveCwd, string? resumeSessionId, string? extensionPath, string? mcpPayloadJson)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _plan.Executable,
            WorkingDirectory = effectiveCwd,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in _plan.Arguments)
        {
            psi.ArgumentList.Add(arg);
        }
        if (!string.IsNullOrWhiteSpace(resumeSessionId))
        {
            psi.ArgumentList.Add("--session");
            psi.ArgumentList.Add(resumeSessionId);
        }
        if (!string.IsNullOrWhiteSpace(extensionPath))
        {
            psi.ArgumentList.Add("--extension");
            psi.ArgumentList.Add(extensionPath);
        }

        psi.Environment.Clear();
        foreach (var (k, v) in _plan.Environment)
        {
            psi.Environment[k] = v;
        }
        foreach (var unset in _plan.UnsetEnvironment)
        {
            psi.Environment.Remove(unset);
        }
        if (!string.IsNullOrEmpty(mcpPayloadJson))
        {
            psi.Environment[McpServersEnvVariable] = mcpPayloadJson;
        }

        return OwnedProcess.Start(psi);
    }

    private async Task<JsonElement> SendCommandAsync(
        string commandType,
        JsonObject? payload,
        CancellationToken cancellationToken,
        Action? onWritten = null)
    {
        var reqId = $"req-{Interlocked.Increment(ref _nextRequestId)}";
        var msg = payload ?? new JsonObject();
        msg["id"] = reqId;
        msg["type"] = commandType;

        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRequests[reqId] = tcs;

        try
        {
            await WriteJsonLineAsync(msg.ToJsonString(), cancellationToken).ConfigureAwait(false);
            onWritten?.Invoke();
            return await tcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _pendingRequests.TryRemove(reqId, out _);
            throw;
        }
    }

    private async Task WriteJsonLineAsync(string jsonLine, CancellationToken cancellationToken)
    {
        OwnedProcess? proc;
        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            proc = _process;
        }
        if (proc is null)
        {
            throw new AcpConnectionClosedException("Pi RPC process is not running.");
        }

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_callbacks.EnableWireLogging)
            {
                _callbacks.OnWireLog?.Invoke($"--> {jsonLine}");
            }
            var bytes = Utf8NoBom.GetBytes(jsonLine + "\n");
            await proc.StandardInput.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await proc.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task PumpStdoutAsync(Stream stdout, CancellationToken cancellationToken)
    {
        var framer = new NdjsonLineFramer();
        var buffer = new byte[16 * 1024];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var read = await stdout.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                framer.Feed(buffer.AsSpan(0, read), HandleRecord, OnNonJsonLine, OnOversizedLine);
            }
            framer.Complete(HandleRecord, OnNonJsonLine, OnOversizedLine);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            AppendDiagnostic($"Pi RPC stdout closed: {ex.Message}");
        }
        finally
        {
            var reason = new AcpConnectionClosedException("Pi RPC process closed stdout.");
            FailAllPendingRequests(reason);
            TaskCompletionSource<AcpPromptResult>? activeTurn;
            bool shouldEmitClose;
            lock (_stateGate)
            {
                activeTurn = _activeTurn;
                _activeTurn = null;
                shouldEmitClose = _started && !_disposed;
            }
            activeTurn?.TrySetException(reason);
            if (shouldEmitClose)
            {
                Emit(new AcpClosedEvent(reason) { SessionId = SessionId });
            }
        }
    }

    private void OnNonJsonLine(string line)
    {
        if (!string.IsNullOrWhiteSpace(line))
        {
            AppendDiagnostic($"[stdout] {line}");
        }
    }

    private void OnOversizedLine(OversizedAcpLine oversized)
    {
        AppendDiagnostic($"Pi RPC dropped oversized JSONL record ({oversized.ByteCount} bytes).");
    }

    private void HandleRecord(JsonDocument doc)
    {
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            if (_callbacks.EnableWireLogging)
            {
                _callbacks.OnWireLog?.Invoke($"<-- {root.GetRawText()}");
            }
            var type = TryGetString(root, "type");
            if (string.IsNullOrEmpty(type)) return;

            switch (type)
            {
                case "response":
                    HandleCommandResponse(root);
                    break;
                case "message_update":
                    HandleMessageUpdate(root);
                    break;
                case "tool_execution_start":
                    HandleToolExecutionStart(root);
                    break;
                case "tool_execution_update":
                    HandleToolExecutionUpdate(root);
                    break;
                case "tool_execution_end":
                    HandleToolExecutionEnd(root);
                    break;
                case "agent_settled":
                    HandleAgentSettled(root);
                    break;
                case "thinking_level_changed":
                    if (TryGetString(root, "level") is { Length: > 0 } level)
                    {
                        UpdateThinkingLevelState(level);
                    }
                    break;
                case "session_info_changed":
                    if (TryGetString(root, "name") is { Length: > 0 } title)
                    {
                        Emit(new AcpTitleUpdatedEvent(title) { SessionId = SessionId });
                    }
                    break;
                case "compaction_start":
                    var startUpdate = new AcpCompactionUpdate
                    {
                        CompactionId = "pi-compaction",
                        Status = "started",
                    };
                    Emit(new AcpCompactionEvent(startUpdate) { SessionId = SessionId });
                    break;
                case "compaction_end":
                    HandleCompactionEnd(root);
                    break;
                case "extension_error":
                    HandleExtensionError(root);
                    break;
                case "extension_ui_request":
                    HandleExtensionUiRequest(root);
                    break;
                default:
                    break;
            }
        }
    }

    private void HandleCommandResponse(JsonElement root)
    {
        var id = TryGetString(root, "id");
        if (string.IsNullOrEmpty(id) || !_pendingRequests.TryRemove(id, out var tcs))
        {
            if (root.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.False)
            {
                var err = TryGetString(root, "error") ?? "Pi RPC command parse error.";
                AppendDiagnostic(err);
            }
            return;
        }

        var success = root.TryGetProperty("success", out var successProp) && successProp.ValueKind == JsonValueKind.True;
        if (!success)
        {
            var command = TryGetString(root, "command") ?? "unknown";
            var error = TryGetString(root, "error") ?? $"Pi RPC command '{command}' failed.";
            tcs.TrySetException(new AcpException(error));
            return;
        }

        if (root.TryGetProperty("data", out var data))
        {
            tcs.TrySetResult(data.Clone());
        }
        else
        {
            using var empty = JsonDocument.Parse("{}");
            tcs.TrySetResult(empty.RootElement.Clone());
        }
    }

    private void HandleMessageUpdate(JsonElement root)
    {
        if (root.TryGetProperty("usage", out var usageElem) && usageElem.ValueKind == JsonValueKind.Object)
        {
            var usage = ParseUsage(usageElem);
            if (usage is not null)
            {
                lock (_stateGate)
                {
                    _lastTurnUsage = usage;
                }
            }
        }

        if (!root.TryGetProperty("assistantMessageEvent", out var evt) || evt.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var kind = TryGetString(evt, "type");
        var sessionId = SessionId;
        var messageId = _currentMessageId;

        switch (kind)
        {
            case "text_delta":
                if (TryGetString(evt, "delta") is { Length: > 0 } textDelta)
                {
                    Emit(new AcpTextDeltaEvent("assistant", textDelta, messageId) { SessionId = sessionId });
                }
                break;
            case "thinking_delta":
                if (TryGetString(evt, "delta") is { Length: > 0 } thinkingDelta)
                {
                    Emit(new AcpTextDeltaEvent("reasoning", thinkingDelta, messageId) { SessionId = sessionId });
                }
                break;
            case "error":
                var reason = TryGetString(evt, "reason") ?? "error";
                var errText = TryGetString(evt, "error") ?? reason;
                var errorNotice = new AcpSessionNotice
                {
                    Severity = "error",
                    Title = "Pi stream error",
                    Description = errText,
                    Code = reason,
                };
                Emit(new AcpSessionNoticeEvent(errorNotice) { SessionId = sessionId });
                break;
        }
    }

    private void HandleToolExecutionStart(JsonElement root)
    {
        var toolCallId = TryGetString(root, "toolCallId");
        if (string.IsNullOrEmpty(toolCallId)) return;
        var toolName = TryGetString(root, "toolName") ?? "tool";
        JsonElement? args = root.TryGetProperty("args", out var a) ? a.Clone() : null;

        var update = new AcpToolCallUpdate
        {
            ToolCallId = toolCallId,
            Name = toolName,
            Title = BuildToolTitle(toolName, args),
            Kind = MapToolKind(toolName),
            Status = "in_progress",
            Command = args is { ValueKind: JsonValueKind.Object } obj ? TryGetString(obj, "command") : null,
            RawInput = args,
        };
        Emit(new AcpToolCallEvent(update) { IsToolCallUpdate = false, SessionId = SessionId });
    }

    private void HandleToolExecutionUpdate(JsonElement root)
    {
        var toolCallId = TryGetString(root, "toolCallId");
        if (string.IsNullOrEmpty(toolCallId)) return;
        var toolName = TryGetString(root, "toolName") ?? "tool";
        var partialText = root.TryGetProperty("partialResult", out var pr) ? ExtractToolResultText(pr) : null;

        var update = new AcpToolCallUpdate
        {
            ToolCallId = toolCallId,
            Name = toolName,
            Kind = MapToolKind(toolName),
            Status = "in_progress",
        };
        if (!string.IsNullOrEmpty(partialText))
        {
            update.TextOutputs.Add(partialText);
            if (string.Equals(toolName, "bash", StringComparison.OrdinalIgnoreCase))
            {
                update.Stdout = partialText;
            }
        }
        Emit(new AcpToolCallEvent(update) { IsToolCallUpdate = true, SessionId = SessionId });
    }

    private void HandleToolExecutionEnd(JsonElement root)
    {
        var toolCallId = TryGetString(root, "toolCallId");
        if (string.IsNullOrEmpty(toolCallId)) return;
        var toolName = TryGetString(root, "toolName") ?? "tool";
        var isError = root.TryGetProperty("isError", out var errProp) && errProp.ValueKind == JsonValueKind.True;
        JsonElement? rawOutput = root.TryGetProperty("result", out var res) ? res.Clone() : null;
        var outputText = rawOutput is { } r ? ExtractToolResultText(r) : null;

        var update = new AcpToolCallUpdate
        {
            ToolCallId = toolCallId,
            Name = toolName,
            Kind = MapToolKind(toolName),
            Status = isError ? "failed" : "completed",
            RawOutput = rawOutput,
        };
        if (!string.IsNullOrEmpty(outputText))
        {
            update.TextOutputs.Add(outputText);
            if (string.Equals(toolName, "bash", StringComparison.OrdinalIgnoreCase))
            {
                if (isError) update.Stderr = outputText;
                else update.Stdout = outputText;
            }
        }
        Emit(new AcpToolCallEvent(update) { IsToolCallUpdate = true, SessionId = SessionId });
    }

    private void HandleAgentSettled(JsonElement root)
    {
        var aborted = root.TryGetProperty("aborted", out var a) && a.ValueKind == JsonValueKind.True;
        TaskCompletionSource<AcpPromptResult>? activeTurn;
        AcpUsage? usage;
        lock (_stateGate)
        {
            activeTurn = _activeTurn;
            _activeTurn = null;
            usage = _lastTurnUsage;
            _lastTurnUsage = null;
        }
        activeTurn?.TrySetResult(new AcpPromptResult
        {
            StopReason = aborted ? "cancelled" : "end_turn",
            Usage = usage,
        });
    }

    private void HandleCompactionEnd(JsonElement root)
    {
        var aborted = root.TryGetProperty("aborted", out var a) && a.ValueKind == JsonValueKind.True;
        var hasResult = root.TryGetProperty("result", out var res) && res.ValueKind == JsonValueKind.Object;
        var update = new AcpCompactionUpdate
        {
            CompactionId = "pi-compaction",
            Status = hasResult ? "completed" : "failed",
            Summary = hasResult ? TryGetString(res, "summary") : TryGetString(root, "errorMessage") ?? (aborted ? "Compaction aborted." : null),
            PreTokens = hasResult ? TryGetInt64(res, "tokensBefore") : null,
            PostTokens = hasResult ? TryGetInt64(res, "estimatedTokensAfter") : null,
        };
        Emit(new AcpCompactionEvent(update) { SessionId = SessionId });
    }

    private void HandleExtensionError(JsonElement root)
    {
        var extPath = TryGetString(root, "extensionPath") ?? "extension";
        var evtName = TryGetString(root, "event") ?? "unknown";
        var error = TryGetString(root, "error") ?? "Extension error";
        var msg = $"Pi extension error ({extPath} [{evtName}]): {error}";
        AppendDiagnostic(msg);
        Emit(new AcpDiagnosticEvent(msg) { SessionId = SessionId });
    }

    private void HandleExtensionUiRequest(JsonElement root)
    {
        var method = TryGetString(root, "method");
        var id = TryGetString(root, "id");
        if (string.IsNullOrEmpty(method)) return;

        switch (method)
        {
            case "notify":
                var message = TryGetString(root, "message") ?? "";
                var notifyType = TryGetString(root, "notifyType") ?? "info";
                if (!string.IsNullOrWhiteSpace(message))
                {
                    var notice = new AcpSessionNotice
                    {
                        Severity = notifyType is "warning" or "error" ? notifyType : "info",
                        Title = message,
                    };
                    Emit(new AcpSessionNoticeEvent(notice) { SessionId = SessionId });
                }
                break;
            case "setTitle":
                if (TryGetString(root, "title") is { Length: > 0 } title)
                {
                    Emit(new AcpTitleUpdatedEvent(title) { SessionId = SessionId });
                }
                break;
            case "select":
            case "confirm":
            case "input":
            case "editor":
                // Dismiss blocking extension dialogs promptly so Pi never stalls waiting for terminal UI input.
                if (!string.IsNullOrEmpty(id))
                {
                    var response = new JsonObject
                    {
                        ["type"] = "extension_ui_response",
                        ["id"] = id,
                        ["cancelled"] = true,
                    };
                    var line = response.ToJsonString();
                    _ = Task.Run(async () =>
                    {
                        try { await WriteJsonLineAsync(line, CancellationToken.None).ConfigureAwait(false); }
                        catch { }
                    });
                }
                break;
        }
    }

    private async Task<AcpSessionModelState?> QueryModelsAsync(string? currentModelId, CancellationToken cancellationToken)
    {
        try
        {
            var data = await SendCommandAsync("get_available_models", payload: null, cancellationToken).ConfigureAwait(false);
            if (!data.TryGetProperty("models", out var modelsProp) || modelsProp.ValueKind != JsonValueKind.Array)
            {
                return currentModelId is not null ? new AcpSessionModelState { CurrentModelId = currentModelId } : null;
            }

            var available = new List<AcpModelInfo>();
            lock (_stateGate)
            {
                _modelLookup.Clear();
                foreach (var item in modelsProp.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var id = TryGetString(item, "id");
                    var provider = TryGetString(item, "provider");
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    var key = string.IsNullOrWhiteSpace(provider) ? id : $"{provider}/{id}";
                    var name = TryGetString(item, "name") ?? id;
                    available.Add(new AcpModelInfo
                    {
                        ModelId = key,
                        Name = name,
                        Description = provider,
                    });
                    if (!string.IsNullOrWhiteSpace(provider))
                    {
                        _modelLookup[key] = (provider, id);
                        _modelLookup.TryAdd(id, (provider, id));
                    }
                }
            }

            return new AcpSessionModelState
            {
                CurrentModelId = currentModelId ?? available.FirstOrDefault()?.ModelId ?? "",
                AvailableModels = available,
            };
        }
        catch (AcpException ex)
        {
            AppendDiagnostic($"get_available_models failed: {ex.Message}");
            return currentModelId is not null ? new AcpSessionModelState { CurrentModelId = currentModelId } : null;
        }
    }

    private async Task<List<AcpSessionConfigOption>> QueryThinkingConfigOptionsAsync(string? currentLevel, CancellationToken cancellationToken)
    {
        try
        {
            var data = await SendCommandAsync("get_available_thinking_levels", payload: null, cancellationToken).ConfigureAwait(false);
            if (!data.TryGetProperty("levels", out var levelsProp) || levelsProp.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var options = new List<AcpConfigSelectOption>();
            foreach (var item in levelsProp.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) continue;
                var level = item.GetString();
                if (string.IsNullOrWhiteSpace(level)) continue;
                options.Add(new AcpConfigSelectOption
                {
                    Value = level,
                    Name = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(level),
                });
            }

            if (options.Count == 0) return [];
            var effectiveCurrent = currentLevel;
            if (string.IsNullOrWhiteSpace(effectiveCurrent))
            {
                lock (_stateGate)
                {
                    effectiveCurrent = _configOptions.FirstOrDefault(o => o.Id == ThinkingConfigId)?.CurrentValue;
                }
            }
            effectiveCurrent ??= options[0].Value;

            return
            [
                new AcpSessionConfigOption
                {
                    Id = ThinkingConfigId,
                    Name = "Thinking",
                    Category = "thought_level",
                    Type = "select",
                    CurrentValue = effectiveCurrent,
                    Options = options,
                },
            ];
        }
        catch (AcpException ex)
        {
            AppendDiagnostic($"get_available_thinking_levels failed: {ex.Message}");
            return [];
        }
    }

    private async Task<List<AcpAvailableCommand>> QueryCommandsAsync(CancellationToken cancellationToken)
    {
        try
        {
            var data = await SendCommandAsync("get_commands", payload: null, cancellationToken).ConfigureAwait(false);
            if (!data.TryGetProperty("commands", out var cmdsProp) || cmdsProp.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var commands = new List<AcpAvailableCommand>();
            foreach (var item in cmdsProp.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var name = TryGetString(item, "name");
                if (string.IsNullOrWhiteSpace(name)) continue;
                var source = TryGetString(item, "source");
                commands.Add(new AcpAvailableCommand
                {
                    Name = name,
                    Description = TryGetString(item, "description") ?? "",
                    IsSkill = string.Equals(source, "skill", StringComparison.OrdinalIgnoreCase),
                });
            }
            return commands;
        }
        catch (AcpException ex)
        {
            AppendDiagnostic($"get_commands failed: {ex.Message}");
            return [];
        }
    }

    private void UpdateThinkingLevelState(string level)
    {
        List<AcpSessionConfigOption>? updated = null;
        string? sessionId;
        lock (_stateGate)
        {
            sessionId = _sessionId;
            if (_configOptions.Count > 0)
            {
                foreach (var opt in _configOptions)
                {
                    if (opt.Id == ThinkingConfigId)
                    {
                        opt.CurrentValue = level;
                    }
                }
                updated = _configOptions.ToList();
            }
        }
        if (updated is not null)
        {
            Emit(new AcpConfigOptionsUpdatedEvent(updated) { SessionId = sessionId });
        }
    }

    private (string? Provider, string? ModelId) ResolveModelPair(string modelId)
    {
        var trimmed = modelId.Trim();
        lock (_stateGate)
        {
            if (_modelLookup.TryGetValue(trimmed, out var known))
            {
                return known;
            }
        }
        var slash = trimmed.IndexOf('/');
        if (slash > 0 && slash < trimmed.Length - 1)
        {
            return (trimmed[..slash], trimmed[(slash + 1)..]);
        }
        return (null, null);
    }

    private static (string Message, JsonArray? Images) BuildPromptPayload(
        string text,
        IReadOnlyList<AcpPromptAttachment>? attachments)
    {
        if (attachments is not { Count: > 0 })
        {
            return (text, null);
        }

        JsonArray? images = null;
        var extraText = new StringBuilder();
        foreach (var attachment in attachments)
        {
            if (attachment is null) continue;
            if (string.Equals(attachment.Kind, "image", StringComparison.OrdinalIgnoreCase))
            {
                var base64 = attachment.Base64Data;
                if (string.IsNullOrWhiteSpace(base64) && !string.IsNullOrWhiteSpace(attachment.Path) && File.Exists(attachment.Path))
                {
                    try { base64 = Convert.ToBase64String(File.ReadAllBytes(attachment.Path)); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                if (!string.IsNullOrWhiteSpace(base64))
                {
                    images ??= new JsonArray();
                    var imgObj = new JsonObject
                    {
                        ["type"] = "image",
                        ["data"] = base64,
                        ["mimeType"] = string.IsNullOrWhiteSpace(attachment.MimeType) ? "image/png" : attachment.MimeType,
                    };
                    images.Add((JsonNode)imgObj);
                }
                continue;
            }

            if (!string.IsNullOrWhiteSpace(attachment.TextContent))
            {
                var header = !string.IsNullOrWhiteSpace(attachment.DisplayName) ? attachment.DisplayName : attachment.Path;
                extraText.Append("\n\n");
                if (!string.IsNullOrWhiteSpace(header))
                {
                    extraText.Append('[').Append(header).Append("]\n");
                }
                extraText.Append(attachment.TextContent);
            }
            else if (!string.IsNullOrWhiteSpace(attachment.Path))
            {
                extraText.Append("\n\n[Attached file: ").Append(attachment.Path).Append(']');
            }
        }

        var finalMessage = extraText.Length == 0 ? text : $"{text}{extraText}";
        return (finalMessage, images);
    }

    private async Task PumpStderrAsync(Stream stderr)
    {
        try
        {
            using var reader = new StreamReader(stderr, Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
            var buffer = new char[4096];
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false);
                if (read == 0) break;
                var chunk = AcpSignInUrlRedactor.Redact(new string(buffer, 0, read));
                lock (_stderrGate)
                {
                    _stderr.Append(chunk);
                    if (_stderr.Length > MaxStderrChars)
                    {
                        _stderr.Remove(0, _stderr.Length - MaxStderrChars);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    private string GetStderrOnly()
    {
        lock (_stderrGate) return _stderr.ToString();
    }

    private void AppendDiagnostic(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        message = AcpSignInUrlRedactor.Redact(message);
        lock (_stderrGate)
        {
            if (_diagnostics.Length > 0) _diagnostics.Append('\n');
            _diagnostics.Append(message);
            if (_diagnostics.Length > MaxStderrChars)
            {
                _diagnostics.Remove(0, _diagnostics.Length - MaxStderrChars);
            }
        }
    }

    private void EnsureStarted()
    {
        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_started || _process is null)
            {
                throw new InvalidOperationException("Pi RPC session is not started.");
            }
        }
    }

    private void Emit(AcpRuntimeEvent evt)
    {
        try
        {
            EventReceived?.Invoke(evt);
        }
        catch (Exception ex)
        {
            AppendDiagnostic($"Event listener threw: {ex.Message}");
        }
    }

    private void CompleteActiveTurn(TaskCompletionSource<AcpPromptResult> expected, AcpPromptResult result)
    {
        lock (_stateGate)
        {
            if (ReferenceEquals(_activeTurn, expected))
            {
                _activeTurn = null;
            }
        }
        expected.TrySetResult(result);
    }

    private void FailActiveTurn(TaskCompletionSource<AcpPromptResult> expected, Exception ex)
    {
        lock (_stateGate)
        {
            if (ReferenceEquals(_activeTurn, expected))
            {
                _activeTurn = null;
            }
        }
        expected.TrySetException(ex);
    }

    private void FailAllPendingRequests(Exception ex)
    {
        foreach (var kv in _pendingRequests)
        {
            if (_pendingRequests.TryRemove(kv.Key, out var tcs))
            {
                tcs.TrySetException(ex);
            }
        }
    }

    private static string? ExtractModelKey(JsonElement parent, string? propertyName)
    {
        var modelElem = parent;
        if (propertyName is not null)
        {
            if (!parent.TryGetProperty(propertyName, out modelElem) || modelElem.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
        }
        if (modelElem.ValueKind != JsonValueKind.Object) return null;
        var id = TryGetString(modelElem, "id");
        var provider = TryGetString(modelElem, "provider");
        if (string.IsNullOrWhiteSpace(id)) return null;
        return string.IsNullOrWhiteSpace(provider) ? id : $"{provider}/{id}";
    }

    private static AcpUsage? ParseUsage(JsonElement usage)
    {
        var input = TryGetInt64(usage, "input") ?? 0;
        var output = TryGetInt64(usage, "output") ?? 0;
        var total = TryGetInt64(usage, "totalTokens") ?? (input + output);
        if (input == 0 && output == 0 && total == 0) return null;
        return new AcpUsage
        {
            InputTokens = input,
            OutputTokens = output,
            TotalTokens = total,
            CachedReadTokens = TryGetInt64(usage, "cacheRead"),
            CachedWriteTokens = TryGetInt64(usage, "cacheWrite"),
        };
    }

    private static string? ExtractToolResultText(JsonElement result)
    {
        if (result.ValueKind == JsonValueKind.String) return result.GetString();
        if (result.ValueKind != JsonValueKind.Object) return null;
        if (!result.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        var sb = new StringBuilder();
        foreach (var item in content.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object && TryGetString(item, "text") is { Length: > 0 } text)
            {
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(text);
            }
        }
        return sb.Length > 0 ? sb.ToString() : null;
    }

    private static string BuildToolTitle(string toolName, JsonElement? args)
    {
        if (args is { ValueKind: JsonValueKind.Object } obj)
        {
            if (TryGetString(obj, "command") is { Length: > 0 } cmd) return $"{toolName}: {cmd}";
            if (TryGetString(obj, "path") is { Length: > 0 } path) return $"{toolName}: {path}";
        }
        return toolName;
    }

    private static string MapToolKind(string toolName) =>
        toolName.ToLowerInvariant() switch
        {
            "read" => "read",
            "edit" or "write" => "edit",
            "bash" => "execute",
            "grep" or "find" or "ls" or "tool_search" => "search",
            _ => "other",
        };

    private static string? TryGetString(JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(propertyName, out var prop)
        && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static long? TryGetInt64(JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(propertyName, out var prop)
        && prop.ValueKind == JsonValueKind.Number
        && prop.TryGetInt64(out var val)
            ? val
            : null;

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
