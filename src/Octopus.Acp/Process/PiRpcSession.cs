using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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
public sealed partial class PiRpcSession : IAcpSession
{
    internal const string McpServersEnvVariable = PiRpcMcpConfig.McpServersEnvVariable;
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
    private readonly PiRpcToolTracker _toolTracker = new();

    private OwnedProcess? _process;
    private Action? _processExitedHandler;
    private CancellationTokenSource? _readerCts;
    private Task? _readLoopTask;
    private Task? _stderrLoopTask;
    private Task? _disposeTask;
    private PiRpcMcpConfig.PrivateExtensionArtifact? _tempExtension;
    private string _effectiveCwd;

    private long _nextRequestId;
    private long _messageCounter;
    private int _contextUsageRefreshState;
    private string? _currentMessageId;
    private string? _sessionId;
    private AcpInitializeResult? _initialized;
    private AcpSessionModelState? _models;
    private List<AcpSessionConfigOption> _configOptions = [];
    private List<AcpAvailableCommand> _availableCommands = [];
    private List<AcpMcpAttachmentStatus> _mcpAttachments = [];
    private PiActiveTurn? _activeTurn;
    private bool _starting;
    private bool _started;
    private bool _disposed;

    private sealed class PiActiveTurn
    {
        public TaskCompletionSource<AcpPromptResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Settled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool CallerAbandoned { get; set; }
        public long InputTokens { get; set; }
        public long OutputTokens { get; set; }
        public long TotalTokens { get; set; }
        public long ThoughtTokens { get; set; }
        public long CachedReadTokens { get; set; }
        public long CachedWriteTokens { get; set; }
        public bool HasUsage { get; set; }
        public string? LastStopReason { get; set; }
        public string? LastErrorMessage { get; set; }
        public bool InAutoRetry { get; set; }
    }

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
        _effectiveCwd = plan.WorkingDirectory;
    }

    internal TimeSpan PriorTurnIdleTimeout { get; init; } = TimeSpan.FromSeconds(5);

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
                return _activeTurn is { Settled.Task.IsCompleted: false };
            }
        }
    }

    public Task WaitForIdleAsync(CancellationToken cancellationToken = default)
    {
        Task? settled;
        lock (_stateGate)
        {
            settled = _activeTurn is { Settled.Task.IsCompleted: false } active ? active.Settled.Task : null;
        }
        return settled is not null ? settled.WaitAsync(cancellationToken) : Task.CompletedTask;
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
        bool alreadyStarted;
        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_starting)
            {
                throw new InvalidOperationException("Pi RPC session is already starting.");
            }
            alreadyStarted = _started;
            if (!alreadyStarted)
            {
                _starting = true;
            }
        }
        if (alreadyStarted)
        {
            if (!string.IsNullOrWhiteSpace(resumeSessionId))
            {
                return await SwitchSessionAsync(workingDirectory, resumeSessionId, cancellationToken).ConfigureAwait(false);
            }
            throw new InvalidOperationException("Pi RPC session is already started.");
        }

        PiRpcMcpConfig.PrivateExtensionArtifact? extArtifact = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            var effectiveCwd = Directory.Exists(workingDirectory) ? workingDirectory : _plan.WorkingDirectory;
            var resolvedMcp = AcpMcpCommandResolver.Resolve(
                _callbacks.McpServers,
                _locator,
                _plan.Environment,
                effectiveCwd,
                AppendDiagnostic);

            var (mcpPayloadJson, mcpReport) = BuildMcpPayload(resolvedMcp);
            if (!string.IsNullOrEmpty(mcpPayloadJson))
            {
                extArtifact = PiRpcMcpConfig.WritePrivateExtension();
            }

            var resumeRequested = !string.IsNullOrWhiteSpace(resumeSessionId);
            var sessionArg = resumeRequested
                ? PiRpcSessionStore.TryFindSessionFile(_plan, resumeSessionId!, effectiveCwd) ?? resumeSessionId
                : null;
            string? resumeFallbackReason = null;

            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    var resumingSessionId = resumeRequested && resumeFallbackReason is null && sessionArg is not null
                        ? resumeSessionId
                        : null;
                    return await StartProcessAndInitializeAsync(
                        effectiveCwd,
                        sessionArg,
                        extArtifact,
                        mcpPayloadJson,
                        mcpReport,
                        resumingSessionId,
                        resumeFallbackReason,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (attempt == 0
                    && sessionArg is not null
                    && resumeSessionId is not null
                    && ex is not OperationCanceledException
                    && ex is not AcpTimeoutException
                    && !cancellationToken.IsCancellationRequested)
                {
                    if (!await IsMissingSessionStartupFailureAsync().ConfigureAwait(false))
                    {
                        throw;
                    }
                    await TearDownFailedProcessAttemptAsync().ConfigureAwait(false);
                    resumeFallbackReason = $"Previous Pi session '{resumeSessionId}' was not found; started a new session.";
                    AppendDiagnostic(resumeFallbackReason);
                    sessionArg = null;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            PiRpcMcpConfig.CleanupPrivateExtension(extArtifact);
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
        catch (AcpTimeoutException)
        {
            PiRpcMcpConfig.CleanupPrivateExtension(extArtifact);
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
        catch (ObjectDisposedException)
        {
            PiRpcMcpConfig.CleanupPrivateExtension(extArtifact);
            throw;
        }
        catch (Exception ex)
        {
            PiRpcMcpConfig.CleanupPrivateExtension(extArtifact);
            await DisposeAsync().ConfigureAwait(false);
            var stderr = GetStderrOnly().Trim();
            if (!string.IsNullOrWhiteSpace(stderr) && !ex.Message.Contains(stderr, StringComparison.Ordinal))
            {
                var tail = string.Join("\n", stderr.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(6));
                throw new AcpException($"{ex.Message}\n{tail}", ex);
            }
            throw;
        }
        finally
        {
            lock (_stateGate)
            {
                _starting = false;
            }
        }
    }

    private async Task<AcpSessionStartResult> StartProcessAndInitializeAsync(
        string effectiveCwd,
        string? sessionArg,
        PiRpcMcpConfig.PrivateExtensionArtifact? extArtifact,
        string? mcpPayloadJson,
        List<AcpMcpAttachmentStatus> mcpReport,
        string? resumingSessionId,
        string? resumeFallbackReason,
        CancellationToken cancellationToken)
    {
        var proc = StartProcess(effectiveCwd, sessionArg, extArtifact?.ScriptPath, mcpPayloadJson);
        var readerCts = new CancellationTokenSource();
        Action onExited = () =>
        {
            bool current;
            lock (_stateGate)
            {
                current = _started && ReferenceEquals(_process, proc) && !_disposed;
            }
            if (current)
            {
                _processExited.TrySetResult();
            }
        };
        proc.Exited += onExited;

        var disposedBeforeAssign = false;
        lock (_stateGate)
        {
            if (_disposed)
            {
                disposedBeforeAssign = true;
            }
            else
            {
                _process = proc;
                _processExitedHandler = onExited;
                _readerCts = readerCts;
                _tempExtension = extArtifact;
                _effectiveCwd = effectiveCwd;
                _mcpAttachments = mcpReport;
            }
        }

        if (disposedBeforeAssign)
        {
            try { proc.Exited -= onExited; } catch { }
            try { proc.CloseStandardInput(); } catch { }
            try { await proc.TerminateGroupAsync(TimeSpan.FromMilliseconds(300), CancellationToken.None).ConfigureAwait(false); } catch { }
            try { proc.Dispose(); } catch { }
            readerCts.Dispose();
            PiRpcMcpConfig.CleanupPrivateExtension(extArtifact);
            throw new ObjectDisposedException(nameof(PiRpcSession));
        }

        _stderrLoopTask = Task.Run(() => PumpStderrAsync(proc.StandardError));
        _readLoopTask = Task.Run(() => PumpStdoutAsync(proc.StandardOutput, readerCts.Token));

        var initTimeout = _plan.InitializeTimeout ?? TimeSpan.FromSeconds(60);
        using var initCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        initCts.CancelAfter(initTimeout);
        var initStep = "get_state";

        try
        {
            var stateData = await SendCommandAsync("get_state", payload: null, initCts.Token).ConfigureAwait(false);
            var sessionId = TryGetString(stateData, "sessionId")
                ?? TryGetString(stateData, "sessionFile")
                ?? Guid.NewGuid().ToString("N");
            var currentThinking = TryGetString(stateData, "thinkingLevel");
            var currentModelId = ExtractModelKey(stateData, "model");

            initStep = "get_available_models";
            var modelsState = await QueryModelsAsync(currentModelId, initCts.Token).ConfigureAwait(false);
            initStep = "get_available_thinking_levels";
            var configOptions = await QueryThinkingConfigOptionsAsync(currentThinking, initCts.Token).ConfigureAwait(false);
            initStep = "get_commands";
            var commands = await QueryCommandsAsync(initCts.Token).ConfigureAwait(false);

            var initialized = CreateInitializeResult();
            lock (_stateGate)
            {
                _sessionId = sessionId;
                _initialized = initialized;
                _models = modelsState;
                _configOptions = configOptions;
                _availableCommands = commands;
                _started = true;
            }

            if (resumingSessionId is not null)
            {
                initStep = "get_messages";
                await ReplaySessionMessagesAsync(sessionId, effectiveCwd, initCts.Token).ConfigureAwait(false);
                await TryRefreshContextUsageAsync(initCts.Token).ConfigureAwait(false);
            }

            EmitStartupUpdatedEvents(modelsState, configOptions, commands, sessionId);

            return new AcpSessionStartResult
            {
                Kind = resumingSessionId is not null ? "resume" : "new",
                SessionId = sessionId,
                Models = modelsState,
                ConfigOptions = configOptions,
                AvailableCommands = commands,
                ResumeFallbackReason = resumeFallbackReason,
                McpAttachments = mcpReport,
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && initCts.IsCancellationRequested)
        {
            throw new AcpTimeoutException(initStep, initTimeout);
        }
    }

    private AcpInitializeResult CreateInitializeResult() => new()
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
                SupportsList = true,
                SupportsCompaction = true,
            },
        },
    };

    private void EmitStartupUpdatedEvents(
        AcpSessionModelState? modelsState,
        List<AcpSessionConfigOption> configOptions,
        List<AcpAvailableCommand> commands,
        string sessionId)
    {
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
    }

    private async Task<bool> IsMissingSessionStartupFailureAsync()
    {
        bool started;
        lock (_stateGate)
        {
            started = _started;
        }
        if (started) return false;

        var stderrLoop = _stderrLoopTask;
        if (stderrLoop is not null)
        {
            try { await stderrLoop.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); }
            catch (TimeoutException) { }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { }
        }

        var stripped = AnsiEscapeRegex().Replace(GetStderrOnly(), "");
        return stripped.Contains("No session found", StringComparison.OrdinalIgnoreCase)
            || stripped.Contains("Session file not found", StringComparison.OrdinalIgnoreCase);
    }

    private async Task TearDownFailedProcessAttemptAsync()
    {
        OwnedProcess? proc;
        Action? exitedHandler;
        CancellationTokenSource? readerCts;
        Task? readLoop;
        Task? stderrLoop;
        PiActiveTurn? activeTurn;

        lock (_stateGate)
        {
            proc = _process;
            exitedHandler = _processExitedHandler;
            readerCts = _readerCts;
            readLoop = _readLoopTask;
            stderrLoop = _stderrLoopTask;
            activeTurn = _activeTurn;
            _process = null;
            _processExitedHandler = null;
            _readerCts = null;
            _readLoopTask = null;
            _stderrLoopTask = null;
            _activeTurn = null;
            _started = false;
            _initialized = null;
            _sessionId = null;
        }

        if (activeTurn is not null)
        {
            activeTurn.Result.TrySetException(new AcpConnectionClosedException("Pi RPC process exited."));
            activeTurn.Settled.TrySetResult();
        }
        FailAllPendingRequests(new AcpConnectionClosedException("Pi RPC process exited."));

        if (proc is not null)
        {
            if (exitedHandler is not null)
            {
                try { proc.Exited -= exitedHandler; } catch { }
            }
            try { proc.CloseStandardInput(); } catch { }
            try { await proc.TerminateGroupAsync(TimeSpan.FromMilliseconds(300), CancellationToken.None).ConfigureAwait(false); } catch { }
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
            try { proc.Dispose(); } catch { }
        }
        readerCts?.Dispose();
        _toolTracker.Clear();
        lock (_stderrGate)
        {
            _stderr.Clear();
        }
    }

    [GeneratedRegex(@"\x1B\[[0-?]*[ -/]*[@-~]", RegexOptions.CultureInvariant)]
    private static partial Regex AnsiEscapeRegex();

    internal static (string? PayloadJson, List<AcpMcpAttachmentStatus> Report) BuildMcpPayload(IReadOnlyList<AcpMcpServerConfig> servers) =>
        PiRpcMcpConfig.BuildPayload(servers);

    internal static string GenerateMcpExtensionScript() => PiRpcMcpConfig.GenerateExtensionScript();

    public Task<AcpSessionListResult> ListSessionsAsync(
        string? workingDirectory = null,
        string? cursor = null,
        CancellationToken cancellationToken = default) =>
        PiRpcSessionStore.ListSessionsAsync(_plan, workingDirectory, cursor, cancellationToken);

    private async Task<AcpSessionStartResult> SwitchSessionAsync(
        string workingDirectory,
        string resumeSessionId,
        CancellationToken cancellationToken)
    {
        EnsureStarted();
        var effectiveCwd = Directory.Exists(workingDirectory) ? workingDirectory : _effectiveCwd;
        var sessionPath = PiRpcSessionStore.TryFindSessionFile(_plan, resumeSessionId, effectiveCwd)
            ?? PiRpcSessionStore.TryFindSessionFileAnyCwd(_plan, resumeSessionId);

        var switched = false;
        if (sessionPath is not null)
        {
            try
            {
                var switchPayload = new JsonObject { ["sessionPath"] = sessionPath };
                var switchData = await SendCommandAsync("switch_session", switchPayload, cancellationToken).ConfigureAwait(false);
                var cancelled = switchData.TryGetProperty("cancelled", out var c) && c.ValueKind == JsonValueKind.True;
                switched = !cancelled;
            }
            catch (AcpException ex)
            {
                AppendDiagnostic($"switch_session failed: {ex.Message}");
            }
        }

        string? resumeFallbackReason = null;
        if (!switched)
        {
            await SendCommandAsync("new_session", payload: null, cancellationToken).ConfigureAwait(false);
            resumeFallbackReason = $"Previous Pi session '{resumeSessionId}' was not found; started a new session.";
            AppendDiagnostic(resumeFallbackReason);
        }

        _toolTracker.Clear();
        var stateData = await SendCommandAsync("get_state", payload: null, cancellationToken).ConfigureAwait(false);
        var sessionId = TryGetString(stateData, "sessionId")
            ?? TryGetString(stateData, "sessionFile")
            ?? Guid.NewGuid().ToString("N");
        var currentThinking = TryGetString(stateData, "thinkingLevel");
        var currentModelId = ExtractModelKey(stateData, "model");

        var modelsState = await QueryModelsAsync(currentModelId, cancellationToken).ConfigureAwait(false);
        var configOptions = await QueryThinkingConfigOptionsAsync(currentThinking, cancellationToken).ConfigureAwait(false);
        var commands = await QueryCommandsAsync(cancellationToken).ConfigureAwait(false);

        string activeSessionId;
        lock (_stateGate)
        {
            _effectiveCwd = effectiveCwd;
            _sessionId = sessionId;
            _models = modelsState;
            _configOptions = configOptions;
            _availableCommands = commands;
            activeSessionId = _sessionId;
        }

        EmitStartupUpdatedEvents(modelsState, configOptions, commands, activeSessionId);

        if (switched)
        {
            await ReplaySessionMessagesAsync(activeSessionId, effectiveCwd, cancellationToken).ConfigureAwait(false);
        }
        await TryRefreshContextUsageAsync(cancellationToken).ConfigureAwait(false);

        return new AcpSessionStartResult
        {
            Kind = switched ? "resume" : "new",
            SessionId = activeSessionId,
            Models = modelsState,
            ConfigOptions = configOptions,
            AvailableCommands = commands,
            ResumeFallbackReason = resumeFallbackReason,
            McpAttachments = McpAttachments.ToList(),
        };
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

        var trimmedStart = text.TrimStart();
        if (IsCompactCommand(trimmedStart))
        {
            var customInstructions = trimmedStart.Length > "/compact".Length
                ? trimmedStart["/compact".Length..].Trim()
                : "";
            return await CompactAsync(customInstructions, onPromptWritten, cancellationToken).ConfigureAwait(false);
        }

        await WaitForPriorTurnIdleAsync(cancellationToken).ConfigureAwait(false);

        var turn = new PiActiveTurn();
        lock (_stateGate)
        {
            if (_activeTurn is { Settled.Task.IsCompleted: false })
            {
                throw new AcpPriorTurnNotIdleException();
            }
            _activeTurn = turn;
            _currentMessageId = $"pi-msg-{Interlocked.Increment(ref _messageCounter)}";
        }

        var payload = new JsonObject();
        var (messageText, images) = BuildPromptPayload(text, attachments);
        payload["message"] = messageText;
        if (images is { Count: > 0 })
        {
            payload["images"] = images;
        }

        var promptWritten = false;
        void OnWritten()
        {
            promptWritten = true;
            onPromptWritten?.Invoke();
        }

        var promptTask = SendCommandAsync("prompt", payload, CancellationToken.None, OnWritten);
        JsonElement responseData;
        try
        {
            responseData = await promptTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (promptWritten)
            {
                HandleCallerAbandonedPrompt(turn, promptTask);
            }
            else
            {
                ClearAndSettleTurn(turn);
            }
            throw;
        }
        catch (AcpException ex) when (ex.Message.Contains("already processing", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("compaction is in progress", StringComparison.OrdinalIgnoreCase))
        {
            ClearAndSettleTurn(turn);
            throw new AcpPriorTurnNotIdleException();
        }
        catch (Exception)
        {
            ClearAndSettleTurn(turn);
            turn.Result.TrySetCanceled();
            throw;
        }

        var disposition = TryGetString(responseData, "disposition");
        if (string.Equals(disposition, "handled", StringComparison.OrdinalIgnoreCase))
        {
            ClearAndSettleTurn(turn);
            var handled = new AcpPromptResult { StopReason = "end_turn" };
            turn.Result.TrySetResult(handled);
            return handled;
        }

        try
        {
            using var cancelReg = cancellationToken.Register(() =>
            {
                turn.CallerAbandoned = true;
                _ = Task.Run(async () => { try { await CancelAsync().ConfigureAwait(false); } catch { } });
            });
            return await turn.Result.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (!turn.CallerAbandoned)
            {
                turn.CallerAbandoned = true;
                _ = Task.Run(async () => { try { await CancelAsync().ConfigureAwait(false); } catch { } });
            }
            throw;
        }
    }

    private void HandleCallerAbandonedPrompt(PiActiveTurn turn, Task<JsonElement> promptTask)
    {
        turn.CallerAbandoned = true;
        _ = Task.Run(async () => { try { await CancelAsync().ConfigureAwait(false); } catch { } });
        _ = Task.Run(async () =>
        {
            try
            {
                var data = await promptTask.ConfigureAwait(false);
                if (string.Equals(TryGetString(data, "disposition"), "handled", StringComparison.OrdinalIgnoreCase))
                {
                    ClearAndSettleTurn(turn);
                    turn.Result.TrySetResult(new AcpPromptResult { StopReason = "end_turn" });
                }
            }
            catch
            {
                ClearAndSettleTurn(turn);
                turn.Result.TrySetCanceled();
            }
        });
    }

    private void ClearAndSettleTurn(PiActiveTurn turn)
    {
        lock (_stateGate)
        {
            if (ReferenceEquals(_activeTurn, turn))
            {
                _activeTurn = null;
            }
        }
        turn.Settled.TrySetResult();
    }

    private async Task WaitForPriorTurnIdleAsync(CancellationToken cancellationToken)
    {
        Task? priorSettled;
        lock (_stateGate)
        {
            priorSettled = _activeTurn is { Settled.Task.IsCompleted: false } prior ? prior.Settled.Task : null;
        }
        if (priorSettled is null) return;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(PriorTurnIdleTimeout);
        try
        {
            await priorSettled.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AcpPriorTurnNotIdleException();
        }
    }

    private static bool IsCompactCommand(string trimmedStart) =>
        trimmedStart.Length >= "/compact".Length
        && trimmedStart.StartsWith("/compact", StringComparison.OrdinalIgnoreCase)
        && (trimmedStart.Length == "/compact".Length || char.IsWhiteSpace(trimmedStart["/compact".Length]));

    private async Task<AcpPromptResult> CompactAsync(
        string customInstructions,
        Action? onPromptWritten,
        CancellationToken cancellationToken)
    {
        await WaitForPriorTurnIdleAsync(cancellationToken).ConfigureAwait(false);

        var payload = new JsonObject();
        if (!string.IsNullOrEmpty(customInstructions))
        {
            payload["customInstructions"] = customInstructions;
        }

        var data = await SendCommandAsync("compact", payload, cancellationToken, onPromptWritten).ConfigureAwait(false);
        if (TryGetString(data, "summary") is { Length: > 0 } summary)
        {
            Emit(new AcpTextDeltaEvent("assistant", summary, $"pi-msg-{Interlocked.Increment(ref _messageCounter)}") { SessionId = SessionId });
        }

        TriggerContextUsageRefresh();
        return new AcpPromptResult { StopReason = "end_turn" };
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
        PiRpcMcpConfig.PrivateExtensionArtifact? extArtifact;
        PiActiveTurn? activeTurn;

        lock (_stateGate)
        {
            proc = _process;
            exitedHandler = _processExitedHandler;
            readerCts = _readerCts;
            readLoop = _readLoopTask;
            stderrLoop = _stderrLoopTask;
            extArtifact = _tempExtension;
            activeTurn = _activeTurn;
            _process = null;
            _processExitedHandler = null;
            _readerCts = null;
            _readLoopTask = null;
            _stderrLoopTask = null;
            _tempExtension = null;
            _activeTurn = null;
            _starting = false;
            _started = false;
        }

        _toolTracker.Clear();
        var closedEx = new AcpConnectionClosedException("Pi RPC session disposed.");
        if (activeTurn is not null)
        {
            if (activeTurn.CallerAbandoned) activeTurn.Result.TrySetCanceled();
            else activeTurn.Result.TrySetException(closedEx);
        }
        activeTurn?.Settled.TrySetResult();
        FailAllPendingRequests(closedEx);

        if (proc is not null)
        {
            // Drain any in-flight writer briefly before closing stdin so Pi performs an orderly shutdown on EOF.
            var acquired = await _writeLock.WaitAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
            try
            {
                try { proc.CloseStandardInput(); } catch { }
            }
            finally
            {
                if (acquired) _writeLock.Release();
            }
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
        // Do not dispose _writeLock: in-flight writers may still unwind through finally { _writeLock.Release(); }.
        // A SemaphoreSlim whose AvailableWaitHandle is never accessed holds no unmanaged OS handle.
        PiRpcMcpConfig.CleanupPrivateExtension(extArtifact);
        _processExited.TrySetResult();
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
        else
        {
            psi.Environment.Remove(McpServersEnvVariable);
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
            lock (_stateGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (!ReferenceEquals(_process, proc))
                {
                    throw new AcpConnectionClosedException("Pi RPC process is not running.");
                }
            }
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
            PiActiveTurn? activeTurn;
            bool shouldEmitClose;
            lock (_stateGate)
            {
                activeTurn = _activeTurn;
                _activeTurn = null;
                shouldEmitClose = _started && !_disposed;
            }
            if (activeTurn is not null)
            {
                if (activeTurn.CallerAbandoned) activeTurn.Result.TrySetCanceled();
                else activeTurn.Result.TrySetException(reason);
            }
            activeTurn?.Settled.TrySetResult();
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
                case "message_end":
                    HandleMessageEnd(root);
                    break;
                case "auto_retry_start":
                    HandleAutoRetryStart(root);
                    break;
                case "auto_retry_end":
                    HandleAutoRetryEnd(root);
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
            {
                var reason = TryGetString(evt, "reason") ?? "error";
                var errText = ExtractErrorText(evt, "error") ?? reason;
                PiActiveTurn? activeTurn;
                lock (_stateGate)
                {
                    activeTurn = _activeTurn;
                    if (activeTurn is not null)
                    {
                        activeTurn.LastStopReason = reason;
                        activeTurn.LastErrorMessage = errText;
                    }
                }
                if (activeTurn is null)
                {
                    Emit(new AcpSessionNoticeEvent(new AcpSessionNotice
                    {
                        Severity = "error",
                        Title = "Pi stream error",
                        Description = errText,
                        Code = reason,
                        WillRetry = false,
                    })
                    { SessionId = sessionId });
                }
                break;
            }
        }
    }

    private void HandleMessageEnd(JsonElement root)
    {
        if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object)
        {
            return;
        }
        if (!string.Equals(TryGetString(message, "role"), "assistant", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var stopReason = TryGetString(message, "stopReason");
        var errorMessage = TryGetString(message, "errorMessage");
        var isError = string.Equals(stopReason, "error", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(errorMessage);

        PiActiveTurn? activeTurn;
        lock (_stateGate)
        {
            activeTurn = _activeTurn;
            if (activeTurn is not null)
            {
                if (message.TryGetProperty("usage", out var usageElem) && usageElem.ValueKind == JsonValueKind.Object)
                {
                    var input = TryGetInt64(usageElem, "input") ?? 0;
                    var output = TryGetInt64(usageElem, "output") ?? 0;
                    var cacheRead = TryGetInt64(usageElem, "cacheRead") ?? 0;
                    var cacheWrite = TryGetInt64(usageElem, "cacheWrite") ?? 0;
                    var reasoning = TryGetInt64(usageElem, "reasoning") ?? 0;
                    var total = TryGetInt64(usageElem, "totalTokens") ?? 0;
                    var stepTotal = total > 0 ? total : input + output + cacheRead + cacheWrite;

                    activeTurn.InputTokens += input;
                    activeTurn.OutputTokens += output;
                    activeTurn.CachedReadTokens += cacheRead;
                    activeTurn.CachedWriteTokens += cacheWrite;
                    activeTurn.ThoughtTokens += reasoning;
                    activeTurn.TotalTokens += stepTotal;
                    activeTurn.HasUsage = true;
                }

                if (isError)
                {
                    activeTurn.LastStopReason = stopReason ?? "error";
                    activeTurn.LastErrorMessage = errorMessage ?? "Pi model request failed.";
                }
                else if (stopReason is "stop" or "length" or "toolUse")
                {
                    activeTurn.LastStopReason = stopReason;
                    activeTurn.LastErrorMessage = null;
                }
            }
        }

        if (activeTurn is null && isError)
        {
            var errMsg = errorMessage ?? "Pi model request failed.";
            Emit(new AcpSessionNoticeEvent(new AcpSessionNotice
            {
                Severity = "error",
                Title = "Pi model request failed",
                Description = errMsg,
                Code = stopReason ?? "error",
                WillRetry = false,
            })
            { SessionId = SessionId });
        }

        TriggerContextUsageRefresh();
    }

    private void HandleAutoRetryStart(JsonElement root)
    {
        var attempt = TryGetInt64(root, "attempt");
        var maxAttempts = TryGetInt64(root, "maxAttempts");
        var delayMs = TryGetInt64(root, "delayMs");
        var errorMessage = TryGetString(root, "errorMessage");

        lock (_stateGate)
        {
            if (_activeTurn is { } turn)
            {
                turn.InAutoRetry = true;
            }
        }

        var title = attempt is > 0 && maxAttempts is > 0
            ? $"Pi model request failed; retrying ({attempt}/{maxAttempts})"
            : "Pi model request failed; retrying";
        if (delayMs is > 0)
        {
            title += $" in {delayMs} ms";
        }

        Emit(new AcpSessionNoticeEvent(new AcpSessionNotice
        {
            Severity = "warning",
            Title = title,
            Description = errorMessage,
            Code = "auto_retry",
            WillRetry = true,
        })
        { SessionId = SessionId });
    }

    private void HandleAutoRetryEnd(JsonElement root)
    {
        var success = root.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.True;
        var finalError = TryGetString(root, "finalError");

        bool unownedFailed;
        lock (_stateGate)
        {
            if (_activeTurn is { } turn)
            {
                turn.InAutoRetry = false;
                if (success)
                {
                    turn.LastErrorMessage = null;
                }
                else if (!string.IsNullOrWhiteSpace(finalError))
                {
                    turn.LastErrorMessage = finalError;
                    turn.LastStopReason = "error";
                }
                unownedFailed = false;
            }
            else
            {
                unownedFailed = !success;
            }
        }

        if (unownedFailed)
        {
            Emit(new AcpSessionNoticeEvent(new AcpSessionNotice
            {
                Severity = "error",
                Title = "Pi model retry failed",
                Description = finalError ?? "Pi model request failed after retries.",
                Code = "auto_retry_failed",
                WillRetry = false,
            })
            { SessionId = SessionId });
        }
    }

    private static string? ExtractErrorText(JsonElement parent, string propertyName)
    {
        if (!parent.TryGetProperty(propertyName, out var prop)) return null;
        if (prop.ValueKind == JsonValueKind.String) return prop.GetString();
        if (prop.ValueKind == JsonValueKind.Object)
        {
            return TryGetString(prop, "errorMessage") ?? TryGetString(prop, "message");
        }
        return null;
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
        _toolTracker.OnToolStart(update, toolCallId, toolName, args, _effectiveCwd);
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
        _toolTracker.OnToolEnd(update, toolCallId, toolName, isError, rawOutput, _effectiveCwd);
        Emit(new AcpToolCallEvent(update) { IsToolCallUpdate = true, SessionId = SessionId });
    }

    private void HandleAgentSettled(JsonElement root)
    {
        var aborted = root.TryGetProperty("aborted", out var a) && a.ValueKind == JsonValueKind.True;
        PiActiveTurn? turn;
        lock (_stateGate)
        {
            turn = _activeTurn;
            _activeTurn = null;
        }
        _toolTracker.Clear();
        if (turn is null) return;

        AcpUsage? usage = null;
        if (turn.HasUsage)
        {
            usage = new AcpUsage
            {
                InputTokens = turn.InputTokens,
                OutputTokens = turn.OutputTokens,
                TotalTokens = turn.TotalTokens,
                ThoughtTokens = turn.ThoughtTokens > 0 ? turn.ThoughtTokens : null,
                CachedReadTokens = turn.CachedReadTokens > 0 ? turn.CachedReadTokens : null,
                CachedWriteTokens = turn.CachedWriteTokens > 0 ? turn.CachedWriteTokens : null,
            };
        }

        if (aborted || string.Equals(turn.LastStopReason, "aborted", StringComparison.OrdinalIgnoreCase))
        {
            if (turn.CallerAbandoned)
            {
                turn.Result.TrySetCanceled();
            }
            else
            {
                turn.Result.TrySetResult(new AcpPromptResult { StopReason = "cancelled", Usage = usage });
            }
        }
        else if (string.Equals(turn.LastStopReason, "error", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(turn.LastErrorMessage))
        {
            var errMsg = turn.LastErrorMessage ?? "Pi model turn failed.";
            AppendDiagnostic($"Pi turn error: {errMsg}");
            Emit(new AcpDiagnosticEvent(errMsg) { SessionId = SessionId });
            if (turn.CallerAbandoned)
            {
                Emit(new AcpSessionNoticeEvent(new AcpSessionNotice
                {
                    Severity = "error",
                    Title = "Pi model request failed",
                    Description = errMsg,
                    Code = "model_error",
                    WillRetry = false,
                })
                { SessionId = SessionId });
                turn.Result.TrySetCanceled();
            }
            else
            {
                turn.Result.TrySetException(new AcpException(errMsg));
            }
        }
        else
        {
            turn.Result.TrySetResult(new AcpPromptResult
            {
                StopReason = string.Equals(turn.LastStopReason, "length", StringComparison.OrdinalIgnoreCase) ? "max_tokens" : "end_turn",
                Usage = usage,
            });
        }

        turn.Settled.TrySetResult();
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
        TriggerContextUsageRefresh();
    }

    private void TriggerContextUsageRefresh()
    {
        if (Interlocked.CompareExchange(ref _contextUsageRefreshState, 1, 0) != 0)
        {
            Interlocked.CompareExchange(ref _contextUsageRefreshState, 2, 1);
            return;
        }

        _ = Task.Run(async () =>
        {
            while (true)
            {
                await TryRefreshContextUsageAsync(CancellationToken.None).ConfigureAwait(false);
                if (Interlocked.CompareExchange(ref _contextUsageRefreshState, 0, 1) == 1)
                {
                    return;
                }
                Interlocked.Exchange(ref _contextUsageRefreshState, 1);
            }
        });
    }

    private async Task<bool> TryRefreshContextUsageAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            var data = await SendCommandAsync("get_session_stats", payload: null, cts.Token).ConfigureAwait(false);
            if (!data.TryGetProperty("contextUsage", out var contextUsage) || contextUsage.ValueKind != JsonValueKind.Object)
            {
                return true;
            }

            long? tokens = contextUsage.TryGetProperty("tokens", out var tokensProp)
                && tokensProp.ValueKind == JsonValueKind.Number
                && tokensProp.TryGetInt64(out var t)
                    ? t
                    : null;
            var contextWindow = TryGetInt64(contextUsage, "contextWindow") ?? 0;
            double? costAmount = null;
            if ((data.TryGetProperty("cost", out var topCostProp)
                || contextUsage.TryGetProperty("cost", out topCostProp))
                && topCostProp.ValueKind == JsonValueKind.Number
                && topCostProp.TryGetDouble(out var cost)
                && cost > 0)
            {
                costAmount = cost;
            }

            if (tokens is { } used && contextWindow > 0)
            {
                Emit(new AcpUsageEvent(new AcpContextUsage
                {
                    Used = used,
                    Size = contextWindow,
                    CostAmount = costAmount,
                    CostCurrency = costAmount is not null ? "USD" : null,
                })
                { SessionId = SessionId });
            }
            return true;
        }
        catch (Exception ex) when (ex is AcpException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            return false;
        }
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
        var commands = new List<AcpAvailableCommand>();
        try
        {
            var data = await SendCommandAsync("get_commands", payload: null, cancellationToken).ConfigureAwait(false);
            if (data.TryGetProperty("commands", out var cmdsProp) && cmdsProp.ValueKind == JsonValueKind.Array)
            {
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
                        InputHint = TryGetString(item, "inputHint"),
                        IsSkill = string.Equals(source, "skill", StringComparison.OrdinalIgnoreCase),
                    });
                }
            }
        }
        catch (AcpException ex)
        {
            AppendDiagnostic($"get_commands failed: {ex.Message}");
        }

        if (!commands.Any(static c => string.Equals(c.Name, "compact", StringComparison.OrdinalIgnoreCase)))
        {
            commands.Add(new AcpAvailableCommand
            {
                Name = "compact",
                Description = "Compact conversation context to free up token budget",
                InputHint = "optional custom instructions",
            });
        }
        return commands;
    }

    private async Task ReplaySessionMessagesAsync(string sessionId, string effectiveCwd, CancellationToken cancellationToken)
    {
        JsonElement data;
        try
        {
            data = await SendCommandAsync("get_messages", payload: null, cancellationToken).ConfigureAwait(false);
        }
        catch (AcpException ex)
        {
            AppendDiagnostic($"get_messages failed: {ex.Message}");
            return;
        }

        if (!data.TryGetProperty("messages", out var messagesProp) || messagesProp.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        Emit(new AcpReplayResetEvent { SessionId = sessionId, IsReplay = true });
        var replayedToolCalls = new Dictionary<string, (string Name, JsonElement? Args)>(StringComparer.Ordinal);
        var index = 0;
        foreach (var msg in messagesProp.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            index++;
            if (msg.ValueKind != JsonValueKind.Object) continue;
            var role = TryGetString(msg, "role");
            var msgId = TryGetString(msg, "id") ?? $"pi-replay-{index}";

            switch (role)
            {
                case "user":
                    EmitReplayUserContent(msg, msgId, sessionId);
                    break;
                case "assistant":
                    if (msg.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                    {
                        EmitReplayAssistantBlocks(content, msgId, sessionId, replayedToolCalls);
                    }
                    break;
                case "toolResult":
                    EmitReplayToolResult(msg, effectiveCwd, sessionId, replayedToolCalls);
                    break;
                case "compactionSummary":
                    if (TryGetString(msg, "summary") is { Length: > 0 } summary)
                    {
                        Emit(new AcpCompactionEvent(new AcpCompactionUpdate
                        {
                            CompactionId = "pi-compaction",
                            Status = "completed",
                            Summary = summary,
                            PreTokens = TryGetInt64(msg, "tokensBefore"),
                        })
                        {
                            IsReplay = true,
                            SessionId = sessionId,
                        });
                    }
                    break;
            }
        }
    }

    private void EmitReplayUserContent(JsonElement msg, string msgId, string sessionId)
    {
        if (!msg.TryGetProperty("content", out var content)) return;
        if (content.ValueKind == JsonValueKind.String)
        {
            if (content.GetString() is { } text)
            {
                Emit(new AcpUserMessageEvent(text, msgId) { IsReplay = true, SessionId = sessionId });
            }
            return;
        }
        if (content.ValueKind != JsonValueKind.Array) return;

        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object) continue;
            switch (TryGetString(block, "type"))
            {
                case "text":
                    if (TryGetString(block, "text") is { Length: > 0 } text)
                    {
                        Emit(new AcpUserMessageEvent(text, msgId) { IsReplay = true, SessionId = sessionId });
                    }
                    break;
                case "image":
                {
                    var data = TryGetString(block, "data") ?? TryGetString(block, "base64");
                    if (data is { Length: > 0 })
                    {
                        Emit(new AcpUserImageEvent(new AcpImageContent
                        {
                            Base64Data = data,
                            MimeType = TryGetString(block, "mimeType") ?? "image/png",
                        }, msgId)
                        {
                            IsReplay = true,
                            SessionId = sessionId,
                        });
                    }
                    break;
                }
            }
        }
    }

    private void EmitReplayAssistantBlocks(
        JsonElement content,
        string msgId,
        string sessionId,
        Dictionary<string, (string Name, JsonElement? Args)> replayedToolCalls)
    {
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object) continue;
            switch (TryGetString(block, "type"))
            {
                case "thinking":
                    if ((TryGetString(block, "thinking") ?? TryGetString(block, "text")) is { Length: > 0 } thinking)
                    {
                        Emit(new AcpTextDeltaEvent("reasoning", thinking, msgId) { IsReplay = true, SessionId = sessionId });
                    }
                    break;
                case "text":
                    if (TryGetString(block, "text") is { Length: > 0 } text)
                    {
                        Emit(new AcpTextDeltaEvent("assistant", text, msgId) { IsReplay = true, SessionId = sessionId });
                    }
                    break;
                case "toolCall":
                {
                    var toolCallId = TryGetString(block, "id") ?? TryGetString(block, "toolCallId");
                    if (string.IsNullOrEmpty(toolCallId)) break;
                    var name = TryGetString(block, "name") ?? "tool";
                    JsonElement? args = block.TryGetProperty("arguments", out var argProp) && argProp.ValueKind != JsonValueKind.Null
                        ? argProp.Clone()
                        : block.TryGetProperty("args", out var aProp) && aProp.ValueKind != JsonValueKind.Null
                            ? aProp.Clone()
                            : null;
                    replayedToolCalls[toolCallId] = (name, args);

                    Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                    {
                        ToolCallId = toolCallId,
                        Name = name,
                        Status = "in_progress",
                        Kind = MapToolKind(name),
                        Title = BuildToolTitle(name, args),
                        Command = args is { ValueKind: JsonValueKind.Object } obj ? TryGetString(obj, "command") : null,
                        RawInput = args,
                    })
                    {
                        IsToolCallUpdate = false,
                        IsReplay = true,
                        SessionId = sessionId,
                    });
                    break;
                }
            }
        }
    }

    private void EmitReplayToolResult(
        JsonElement msg,
        string effectiveCwd,
        string sessionId,
        Dictionary<string, (string Name, JsonElement? Args)> replayedToolCalls)
    {
        var toolCallId = TryGetString(msg, "toolCallId") ?? TryGetString(msg, "id");
        if (string.IsNullOrEmpty(toolCallId)) return;

        replayedToolCalls.TryGetValue(toolCallId, out var saved);
        var toolName = TryGetString(msg, "toolName") ?? (string.IsNullOrEmpty(saved.Name) ? "tool" : saved.Name);
        var isError = msg.TryGetProperty("isError", out var errProp) && errProp.ValueKind == JsonValueKind.True;

        var update = new AcpToolCallUpdate
        {
            ToolCallId = toolCallId,
            Name = toolName,
            Title = BuildToolTitle(toolName, saved.Args),
            Kind = MapToolKind(toolName),
            Status = isError ? "failed" : "completed",
            RawOutput = msg.Clone(),
        };
        var text = ExtractToolResultText(msg);
        if (!string.IsNullOrEmpty(text))
        {
            update.TextOutputs.Add(text);
            if (string.Equals(toolName, "bash", StringComparison.OrdinalIgnoreCase))
            {
                if (isError) update.Stderr = text;
                else update.Stdout = text;
            }
        }

        PiRpcToolTracker.PopulateReplayToolCall(update, toolName, saved.Args, msg, isError, effectiveCwd);
        Emit(new AcpToolCallEvent(update)
        {
            IsToolCallUpdate = true,
            IsReplay = true,
            SessionId = sessionId,
        });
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

}
