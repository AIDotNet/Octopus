using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Acp.Transport;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>GUI launch regressions driven through the real ACP runtime/parser over an in-memory wire fixture.</summary>
public sealed class AgentGuiAcpWireTests
{
    private static async Task WaitUntilAsync(Func<bool> predicate, string what, int timeoutMs = 8000)
    {
        var end = Environment.TickCount64 + timeoutMs;
        while (!predicate() && Environment.TickCount64 < end)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Assert.True(predicate(), what);
    }

    [AvaloniaFact]
    public async Task Devin_v1_launch_effort_is_attempted_after_mode_and_before_the_first_prompt_without_being_reported_when_rejected()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-devin-wire-").FullName;
        var wire = new DevinV1WireSession.Server(rejectThoughtLevelWrite: true, initialThoughtLevel: "low");
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new DevinV1WireSession(plan, callbacks, wire);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "devin-wire");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions
        {
            Model = "swe-2-1-medium",
            Effort = "xhigh",
            Surface = AgentSurface.Gui,
            Prompt = "reply with the wire marker",
        })!;
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => wire.Calls.Any(c => c.Method == "session/prompt") && vm.State == AgentGuiState.Ready,
                "the first prompt did not complete through the wire fixture");

            var ordered = wire.OrderedMethods().ToArray();
            Assert.Equal(["initialize", "session/new", "session/set_config_option", "session/set_config_option", "session/prompt"], ordered);
            var modeWrite = wire.Calls.First(c => c.Method == "session/set_config_option");
            var effortWrite = wire.Calls.Last(c => c.Method == "session/set_config_option");
            Assert.Equal("mode", modeWrite.ConfigId);
            Assert.Equal("ask", modeWrite.Value);
            Assert.Equal("thought_level", effortWrite.ConfigId);
            Assert.Equal("xhigh", effortWrite.Value);
            Assert.Null(effortWrite.Type);
            Assert.Equal("low", vm.Composer.SelectedEffortId);
            Assert.False(vm.Composer.ShowEffortSelector);
        }
        finally
        {
            factory.CreateOverride = null;
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await wire.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Devin_v1_launch_effort_already_reported_by_the_provider_gets_no_extra_mutation_before_the_first_prompt()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-devin-wire-").FullName;
        var wire = new DevinV1WireSession.Server(rejectThoughtLevelWrite: false, initialThoughtLevel: "xhigh");
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new DevinV1WireSession(plan, callbacks, wire);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "devin-wire");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions
        {
            Model = "swe-2-1-medium",
            Effort = "xhigh",
            Surface = AgentSurface.Gui,
            Prompt = "reply with the wire marker",
        })!;
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => wire.Calls.Any(c => c.Method == "session/prompt") && vm.State == AgentGuiState.Ready,
                "the first prompt did not complete through the wire fixture");

            Assert.Equal(
                ["initialize", "session/new", "session/set_config_option", "session/prompt"],
                wire.OrderedMethods().ToArray());
            Assert.DoesNotContain(wire.Calls, c => c.Method == "session/set_config_option" && c.ConfigId == "thought_level");
            Assert.Equal("xhigh", vm.Composer.SelectedEffortId);
        }
        finally
        {
            factory.CreateOverride = null;
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await wire.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Devin_v1_launch_effort_uses_the_session_config_snapshot_while_the_composer_is_still_rebuilding()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-devin-wire-").FullName;
        var wire = new DevinV1WireSession.Server(rejectThoughtLevelWrite: false, initialThoughtLevel: "low", deferEffortConfig: true, suppressConfigOptionUpdateEvents: true);
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new DevinV1WireSession(plan, callbacks, wire);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "devin-wire");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions
        {
            Model = "swe-2-1-medium",
            Effort = "xhigh",
            Surface = AgentSurface.Gui,
            Prompt = "reply with the wire marker",
        })!;
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => wire.Calls.Any(c => c.Method == "session/prompt") && vm.State == AgentGuiState.Ready,
                "the first prompt did not complete through the wire fixture");

            Assert.Null(vm.Composer.EffortConfigId);
            Assert.Equal(
                ["initialize", "session/new", "session/set_config_option", "session/set_config_option", "session/prompt"],
                wire.OrderedMethods().ToArray());
            var effortWrite = wire.Calls.Last(c => c.Method == "session/set_config_option");
            Assert.Equal("thought_level", effortWrite.ConfigId);
            Assert.Equal("xhigh", effortWrite.Value);
            Assert.Null(effortWrite.Type);
        }
        finally
        {
            factory.CreateOverride = null;
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await wire.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Devin_v1_configured_full_access_is_not_clobbered_by_startup_accept_edits_notifications()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-devin-wire-perm-").FullName;
        var wire = new DevinV1WireSession.Server(
            rejectThoughtLevelWrite: false,
            initialThoughtLevel: "medium",
            initialMode: "accept-edits",
            emitStartupModeUpdatesBeforeNewResponse: true);
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new DevinV1WireSession(plan, callbacks, wire);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var settings = AppHost.Get<ISettingsStore>();
        var hadProfile = settings.Current.Agents.Profiles.TryGetValue("devin", out var previousProfile);
        var previousProfilePerm = previousProfile?.Permission;
        settings.Update(s =>
        {
            if (!s.Agents.Profiles.TryGetValue("devin", out var p))
            {
                p = new AgentProfile();
                s.Agents.Profiles["devin"] = p;
            }
            p.Permission = PermissionModes.Full;
        });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "devin-wire-perm");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions
        {
            Surface = AgentSurface.Gui,
            Prompt = "check permission mode",
        })!;
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => wire.Calls.Any(c => c.Method == "session/prompt") && vm.State == AgentGuiState.Ready,
                "Devin session did not complete initial prompt with startup mode updates");

            Assert.Equal(PermissionModes.Full, vm.Composer.SelectedPermissionId);
            var modeWrites = wire.Calls.Where(c => c.Method == "session/set_config_option" && c.ConfigId == "mode").ToArray();
            var modeWrite = Assert.Single(modeWrites);
            Assert.Equal("bypass", modeWrite.Value);

            // After startup completes, an agent-initiated mode update (e.g. /plan) must still update the UI selector.
            await wire.SendModeUpdateAsync("plan");
            await WaitUntilAsync(
                () => vm.Composer.SelectedPermissionId == PermissionModes.Plan,
                "post-startup mode update to plan was not reflected in Composer.SelectedPermissionId");
        }
        finally
        {
            settings.Update(s =>
            {
                if (hadProfile && s.Agents.Profiles.TryGetValue("devin", out var p)) p.Permission = previousProfilePerm;
                else if (!hadProfile) s.Agents.Profiles.Remove("devin");
            });
            factory.CreateOverride = null;
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await wire.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Devin_v1_explicit_launch_full_access_is_not_clobbered_by_startup_accept_edits_notifications()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-devin-wire-remote-perm-").FullName;
        var wire = new DevinV1WireSession.Server(
            rejectThoughtLevelWrite: false,
            initialThoughtLevel: "medium",
            initialMode: "accept-edits",
            emitStartupModeUpdatesBeforeNewResponse: true);
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new DevinV1WireSession(plan, callbacks, wire);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "devin-wire-remote-perm");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions
        {
            Permission = PermissionModes.Full,
            Surface = AgentSurface.Gui,
            Prompt = "check delegated permission mode",
        })!;
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => wire.Calls.Any(c => c.Method == "session/prompt") && vm.State == AgentGuiState.Ready,
                "Devin delegated session did not complete initial prompt");

            Assert.Equal(PermissionModes.Full, vm.Composer.SelectedPermissionId);
            var modeWrites = wire.Calls.Where(c => c.Method == "session/set_config_option" && c.ConfigId == "mode").ToArray();
            var modeWrite = Assert.Single(modeWrites);
            Assert.Equal("bypass", modeWrite.Value);
        }
        finally
        {
            factory.CreateOverride = null;
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await wire.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    /// <summary>An <see cref="IAcpSession"/> backed by the production runtime/parser, with the agent replaced by the wire server.</summary>
    private sealed class DevinV1WireSession : IAcpSession
    {
        private readonly AcpSessionRuntime _runtime;
        private readonly Server _server;

        public DevinV1WireSession(AcpLaunchPlan plan, AcpSessionCallbacks callbacks, Server server)
        {
            _server = server;
            var clientToAgentServer = new AnonymousPipeServerStream(PipeDirection.In);
            var clientToAgentClient = new AnonymousPipeClientStream(PipeDirection.Out, clientToAgentServer.ClientSafePipeHandle);
            var agentToClientServer = new AnonymousPipeServerStream(PipeDirection.Out);
            var agentToClientClient = new AnonymousPipeClientStream(PipeDirection.In, agentToClientServer.ClientSafePipeHandle);
            _server.Attach(clientToAgentServer, agentToClientServer);
            _runtime = new AcpSessionRuntime(
                agentToClientClient,
                clientToAgentClient,
                new AcpSessionRuntimeOptions
                {
                    Dialect = new AcpDialectRegistry().Resolve(plan.DialectId),
                    PermissionStrategy = plan.PermissionStrategy,
                    PreferredProtocolVersion = callbacks.PreferredProtocolVersion,
                    EnableFormElicitation = callbacks.EnableFormElicitation,
                    EnableUrlElicitation = callbacks.EnableUrlElicitation,
                    EnableClientFileSystem = callbacks.EnableClientFileSystem,
                    EnableClientTerminal = callbacks.EnableClientTerminal,
                    EnableTerminalAuth = callbacks.EnableTerminalAuth,
                    McpServers = callbacks.McpServers,
                    OnPermissionRequest = callbacks.OnPermissionRequest,
                    OnQuestionRequest = callbacks.OnQuestionRequest,
                    OnFormElicitationRequest = callbacks.OnFormElicitationRequest,
                    OnUrlElicitationRequest = callbacks.OnUrlElicitationRequest,
                });
            _runtime.EventReceived += evt =>
            {
                if (!server.SuppressConfigOptionUpdateEvents || evt is not AcpConfigOptionsUpdatedEvent)
                {
                    EventReceived?.Invoke(evt);
                }
            };
        }

        public event Action<AcpRuntimeEvent>? EventReceived;
        public bool IsConnected => !_runtime.IsClosed;
        public string? SessionId => _runtime.SessionId;
        public AcpInitializeResult? Initialized => _runtime.Initialized;
        public AcpSessionModeState? Modes => _runtime.Modes;
        public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => _runtime.ConfigOptions;
        public AcpSessionModelState? Models => _runtime.Models;
        public IReadOnlyList<AcpAvailableCommand> AvailableCommands => _runtime.AvailableCommands;
        public IAcpDialect Dialect => _runtime.Dialect;
        public string SourceLabel => "devin-v1-wire";
        public string GetStderrSnapshot() => "";
        public Task<AcpSessionStartResult> StartAsync(string workingDirectory, IReadOnlyList<string>? additionalDirectories = null, string? resumeSessionId = null, CancellationToken cancellationToken = default) =>
            _runtime.StartSessionAsync(workingDirectory, additionalDirectories, resumeSessionId, cancellationToken);
        public Task<AcpPromptResult> PromptAsync(string text, IReadOnlyList<AcpPromptAttachment>? attachments = null, CancellationToken cancellationToken = default) =>
            _runtime.PromptAsync(text, attachments, cancellationToken);
        public Task CancelAsync() => _runtime.CancelAsync();
        public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => _runtime.SetModeAsync(modeId, cancellationToken);
        public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) => _runtime.SetModelAsync(modelId, cancellationToken);
        public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) => _runtime.SetConfigOptionAsync(configId, value, cancellationToken);
        public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) => _runtime.SetBooleanConfigOptionAsync(configId, value, cancellationToken);
        public async ValueTask DisposeAsync() => await _runtime.DisposeAsync();

        public sealed record Call(string Method, string? ConfigId, string? Value, string? Type);

        public sealed class Server : IAsyncDisposable
        {
            private readonly bool _rejectThoughtLevelWrite;
            private readonly bool _deferEffortConfig;
            private readonly bool _suppressConfigOptionUpdateEvents;
            private readonly bool _includeAllDevinModes;
            private readonly bool _emitStartupModeUpdatesBeforeNewResponse;
            private readonly TaskCompletionSource? _modeWriteGate;
            private readonly int? _gateOnlyModeWriteAttempt;
            private readonly TaskCompletionSource? _effortWriteGate;
            private readonly TaskCompletionSource? _firstPromptGate;
            private readonly bool _rejectModeWrite;
            private readonly int _modeWriteErrorCode;
            private readonly bool _closeTransportOnModeWrite;
            private readonly Func<string?, int, bool>? _rejectModePredicate;
            private readonly Func<string?, int, bool>? _silentKeepCurrentModePredicate;
            private readonly bool _throwAuthRequiredOnPrompt;
            private readonly object _gate = new();
            private readonly SemaphoreSlim _writeGate = new(1, 1);
            private readonly List<Call> _calls = [];
            private int _modeWriteCount;
            private int _promptCount;
            private string _mode;
            private string _thoughtLevel;
            private AnonymousPipeServerStream? _input;
            private AnonymousPipeServerStream? _output;
            private StreamWriter? _writer;
            private Task? _task;

            public Server(
                bool rejectThoughtLevelWrite,
                string initialThoughtLevel,
                bool deferEffortConfig = false,
                bool suppressConfigOptionUpdateEvents = false,
                string initialMode = "ask",
                bool includeAllDevinModes = true,
                bool emitStartupModeUpdatesBeforeNewResponse = false,
                TaskCompletionSource? modeWriteGate = null,
                int? gateOnlyModeWriteAttempt = null,
                bool rejectModeWrite = false,
                int modeWriteErrorCode = -32602,
                bool closeTransportOnModeWrite = false,
                Func<string?, bool>? rejectModePredicate = null,
                Func<string?, int, bool>? rejectModeByAttempt = null,
                Func<string?, int, bool>? silentKeepCurrentModeByAttempt = null,
                TaskCompletionSource? firstPromptGate = null,
                TaskCompletionSource? effortWriteGate = null,
                bool throwAuthRequiredOnPrompt = false)
            {
                _rejectThoughtLevelWrite = rejectThoughtLevelWrite;
                _deferEffortConfig = deferEffortConfig;
                _suppressConfigOptionUpdateEvents = suppressConfigOptionUpdateEvents;
                _mode = initialMode;
                _includeAllDevinModes = includeAllDevinModes;
                _emitStartupModeUpdatesBeforeNewResponse = emitStartupModeUpdatesBeforeNewResponse;
                _modeWriteGate = modeWriteGate;
                _gateOnlyModeWriteAttempt = gateOnlyModeWriteAttempt;
                _effortWriteGate = effortWriteGate;
                _firstPromptGate = firstPromptGate;
                _rejectModeWrite = rejectModeWrite;
                _modeWriteErrorCode = modeWriteErrorCode;
                _closeTransportOnModeWrite = closeTransportOnModeWrite;
                _rejectModePredicate = rejectModeByAttempt ?? (rejectModePredicate is not null ? (v, _) => rejectModePredicate(v) : null);
                _silentKeepCurrentModePredicate = silentKeepCurrentModeByAttempt;
                _throwAuthRequiredOnPrompt = throwAuthRequiredOnPrompt;
                _thoughtLevel = initialThoughtLevel;
            }

            public bool SuppressConfigOptionUpdateEvents => _suppressConfigOptionUpdateEvents;
            public TaskCompletionSource ModeWriteObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource SecondModeWriteObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource EffortWriteObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource FirstPromptObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public void CloseTransportNow()
            {
                try { _input?.Dispose(); } catch { }
                try { _output?.Dispose(); } catch { }
            }

            public IReadOnlyList<Call> Calls
            {
                get { lock (_gate) return _calls.ToArray(); }
            }

            public IEnumerable<string> OrderedMethods()
            {
                lock (_gate) return _calls.Select(c => c.Method).ToArray();
            }

            public void Attach(AnonymousPipeServerStream input, AnonymousPipeServerStream output)
            {
                _input = input;
                _output = output;
                _task = Task.Run(() => RunAsync(input, output));
            }

            public async Task EmitServerModeUpdateAsync(string newMode)
            {
                lock (_gate) _mode = newMode;
                await SendAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["method"] = "session/update",
                    ["params"] = new JsonObject
                    {
                        ["sessionId"] = "devin-wire-session",
                        ["update"] = new JsonObject
                        {
                            ["sessionUpdate"] = "config_option_update",
                            ["configOptions"] = ConfigOptions(includeEffort: !_deferEffortConfig),
                        },
                    },
                }).ConfigureAwait(false);
                await SendAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["method"] = "session/update",
                    ["params"] = new JsonObject
                    {
                        ["sessionId"] = "devin-wire-session",
                        ["update"] = new JsonObject
                        {
                            ["sessionUpdate"] = "current_mode_update",
                            ["currentModeId"] = newMode,
                        },
                    },
                }).ConfigureAwait(false);
            }

            public Task SendFormElicitationRequestAsync(string requestId) => SendAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = requestId,
                ["method"] = "elicitation/create",
                ["params"] = new JsonObject
                {
                    ["message"] = "Confirm startup option",
                    ["requestedSchema"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["choice"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["title"] = "Pick option",
                                ["enum"] = new JsonArray("A", "B"),
                            },
                        },
                    },
                },
            });

            private async Task SendAsync(JsonObject payload)
            {
                await _writeGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (_writer is not null)
                    {
                        await _writer.WriteLineAsync(payload.ToJsonString()).ConfigureAwait(false);
                    }
                }
                finally
                {
                    _writeGate.Release();
                }
            }

            private JsonArray ConfigOptions(bool includeEffort = true)
            {
                string currentMode;
                lock (_gate) currentMode = _mode;
                var modeChoices = _includeAllDevinModes
                    ? new JsonArray(
                        new JsonObject { ["value"] = "ask", ["name"] = "Ask" },
                        new JsonObject { ["value"] = "accept-edits", ["name"] = "Accept edits" },
                        new JsonObject { ["value"] = "plan", ["name"] = "Plan" },
                        new JsonObject { ["value"] = "smart", ["name"] = "Smart" },
                        new JsonObject { ["value"] = "bypass", ["name"] = "Bypass" })
                    : new JsonArray(
                        new JsonObject { ["value"] = "ask", ["name"] = "Ask" },
                        new JsonObject { ["value"] = "smart", ["name"] = "Smart" });
                var config = new JsonArray
                {
                    Select("mode", "mode", currentMode, modeChoices),
                    Select("model", "model", "swe-2-1-medium", new JsonArray(
                        new JsonObject { ["value"] = "swe-2-1-medium", ["name"] = "SWE 2.1 Medium" })),
                };
                if (includeEffort)
                {
                    config.Add(Select("thought_level", "thought_level", _thoughtLevel, new JsonArray()));
                }
                config.Add(Select("speed", "model_config", "normal", new JsonArray(
                    new JsonObject { ["value"] = "normal", ["name"] = "Normal" })));
                return config;
            }

            public Task SendModeUpdateAsync(string modeId) => EmitServerModeUpdateAsync(modeId);

            private JsonObject ModesState()
            {
                string currentMode;
                lock (_gate) currentMode = _mode;
                return new JsonObject
                {
                    ["currentModeId"] = currentMode,
                    ["availableModes"] = new JsonArray(
                        new JsonObject { ["id"] = "ask", ["name"] = "Ask" },
                        new JsonObject { ["id"] = "accept-edits", ["name"] = "Accept edits" },
                        new JsonObject { ["id"] = "plan", ["name"] = "Plan" },
                        new JsonObject { ["id"] = "smart", ["name"] = "Smart" },
                        new JsonObject { ["id"] = "bypass", ["name"] = "Bypass" }),
                };
            }

            private static JsonObject Select(string id, string category, string current, JsonArray options) => new()
            {
                ["id"] = id,
                ["name"] = id,
                ["category"] = category,
                ["type"] = "select",
                ["currentValue"] = current,
                ["options"] = options,
            };

            private async Task RunAsync(AnonymousPipeServerStream input, AnonymousPipeServerStream output)
            {
                try
                {
                    using var reader = new StreamReader(input, Encoding.UTF8);
                    await using var writer = new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true };
                    _writer = writer;
                    while (await reader.ReadLineAsync() is { } line)
                    {
                        using var doc = JsonDocument.Parse(line);
                        var root = doc.RootElement;
                        if (!root.TryGetProperty("method", out var methodEl) || methodEl.GetString() is not { } method) continue;
                        if (!root.TryGetProperty("id", out var idEl))
                        {
                            lock (_gate) _calls.Add(new Call(method, null, null, null));
                            continue;
                        }
                        var id = idEl.GetInt32();
                        string? configId = null;
                        string? value = null;
                        string? type = null;
                        if (method == "session/set_config_option")
                        {
                            var p = root.GetProperty("params");
                            configId = p.GetProperty("configId").GetString();
                            value = p.TryGetProperty("value", out var valueEl) && valueEl.ValueKind == JsonValueKind.String ? valueEl.GetString() : null;
                            type = p.TryGetProperty("type", out var typeEl) ? typeEl.GetString() : null;
                        }
                        JsonObject response;
                        lock (_gate) _calls.Add(new Call(method, configId, value, type));
                        if (method == "initialize")
                        {
                            response = Result(id, new JsonObject
                            {
                                ["protocolVersion"] = 1,
                                ["agentInfo"] = new JsonObject { ["name"] = "devin-wire", ["version"] = "v1" },
                                ["agentCapabilities"] = new JsonObject(),
                            });
                        }
                        else if (method == "session/new")
                        {
                            if (_emitStartupModeUpdatesBeforeNewResponse)
                            {
                                string currentMode;
                                lock (_gate) currentMode = _mode;
                                await EmitServerModeUpdateAsync(currentMode).ConfigureAwait(false);
                            }
                            var newResult = new JsonObject
                            {
                                ["sessionId"] = "devin-wire-session",
                                ["configOptions"] = ConfigOptions(includeEffort: !_deferEffortConfig),
                            };
                            if (_includeAllDevinModes)
                            {
                                newResult["modes"] = ModesState();
                            }
                            response = Result(id, newResult);
                        }
                        else if (method == "session/set_config_option")
                        {
                            if (configId == "mode")
                            {
                                var modeWriteAttempt = Interlocked.Increment(ref _modeWriteCount);
                                ModeWriteObserved.TrySetResult();
                                if (modeWriteAttempt >= 2) SecondModeWriteObserved.TrySetResult();
                                if (_closeTransportOnModeWrite)
                                {
                                    break;
                                }
                                var shouldReject = _rejectModeWrite || (_rejectModePredicate?.Invoke(value, modeWriteAttempt) == true);
                                var shouldSilentKeep = !shouldReject && (_silentKeepCurrentModePredicate?.Invoke(value, modeWriteAttempt) == true);
                                if (shouldReject)
                                {
                                    response = new JsonObject
                                    {
                                        ["jsonrpc"] = "2.0",
                                        ["id"] = id,
                                        ["error"] = new JsonObject
                                        {
                                            ["code"] = _modeWriteErrorCode,
                                            ["message"] = _modeWriteErrorCode == -32000 ? "authentication required" : "provider rejected mode",
                                        },
                                    };
                                }
                                else if (shouldSilentKeep)
                                {
                                    response = Result(id, new JsonObject { ["configOptions"] = ConfigOptions() });
                                }
                                else
                                {
                                    if (value is not null)
                                    {
                                        lock (_gate) _mode = value;
                                    }
                                    response = Result(id, new JsonObject { ["configOptions"] = ConfigOptions() });
                                }
                                var emitPreResponseModeUpdate = !shouldReject
                                    && !shouldSilentKeep
                                    && _emitStartupModeUpdatesBeforeNewResponse
                                    && !_suppressConfigOptionUpdateEvents
                                    && value is not null;
                                var appliedMode = value;
                                if (_modeWriteGate is { } modeWriteGate
                                    && (_gateOnlyModeWriteAttempt is null || _gateOnlyModeWriteAttempt == modeWriteAttempt))
                                {
                                    var deferred = response;
                                    _ = Task.Run(async () =>
                                    {
                                        try
                                        {
                                            await modeWriteGate.Task.ConfigureAwait(false);
                                            if (emitPreResponseModeUpdate && appliedMode is not null)
                                            {
                                                await EmitServerModeUpdateAsync(appliedMode).ConfigureAwait(false);
                                            }
                                            await SendAsync(deferred).ConfigureAwait(false);
                                        }
                                        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
                                        {
                                        }
                                    });
                                    continue;
                                }
                                if (emitPreResponseModeUpdate && appliedMode is not null)
                                {
                                    await EmitServerModeUpdateAsync(appliedMode).ConfigureAwait(false);
                                }
                            }
                            else if (configId == "thought_level" && _rejectThoughtLevelWrite)
                            {
                                response = new JsonObject
                                {
                                    ["jsonrpc"] = "2.0",
                                    ["id"] = id,
                                    ["error"] = new JsonObject { ["code"] = -32602, ["message"] = "provider rejected thought_level" },
                                };
                            }
                            else
                            {
                                if (configId == "thought_level")
                                {
                                    EffortWriteObserved.TrySetResult();
                                    if (value is not null) _thoughtLevel = value;
                                }
                                response = Result(id, new JsonObject { ["configOptions"] = ConfigOptions() });
                                if (configId == "thought_level" && _effortWriteGate is not null)
                                {
                                    var deferred = response;
                                    _ = Task.Run(async () =>
                                    {
                                        try
                                        {
                                            await _effortWriteGate.Task.ConfigureAwait(false);
                                            await SendAsync(deferred).ConfigureAwait(false);
                                        }
                                        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
                                        {
                                        }
                                    });
                                    continue;
                                }
                            }
                        }
                        else if (method == "session/prompt")
                        {
                            var promptNumber = Interlocked.Increment(ref _promptCount);
                            if (promptNumber == 1)
                            {
                                FirstPromptObserved.TrySetResult();
                            }
                            response = _throwAuthRequiredOnPrompt
                                ? new JsonObject
                                {
                                    ["jsonrpc"] = "2.0",
                                    ["id"] = id,
                                    ["error"] = new JsonObject
                                    {
                                        ["code"] = -32000,
                                        ["message"] = "authentication required",
                                    },
                                }
                                : Result(id, new JsonObject { ["stopReason"] = "end_turn" });
                            if (promptNumber == 1 && _firstPromptGate is not null)
                            {
                                var deferred = response;
                                _ = Task.Run(async () =>
                                {
                                    try
                                    {
                                        await _firstPromptGate.Task.ConfigureAwait(false);
                                        await SendAsync(deferred).ConfigureAwait(false);
                                    }
                                    catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
                                    {
                                    }
                                });
                                continue;
                            }
                        }
                        else
                        {
                            response = new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = id,
                                ["error"] = new JsonObject { ["code"] = -32601, ["message"] = $"Method not found: {method}" },
                            };
                        }

                        await SendAsync(response).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
                {
                }
                finally
                {
                    _writer = null;
                }
            }

            private static JsonObject Result(int id, JsonObject result) => new()
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["result"] = result,
            };

            public async ValueTask DisposeAsync()
            {
                _modeWriteGate?.TrySetResult();
                _effortWriteGate?.TrySetResult();
                _firstPromptGate?.TrySetResult();
                try { _input?.Dispose(); } catch { }
                try { _output?.Dispose(); } catch { }
                if (_task is not null)
                {
                    try { await _task.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
                }
            }
        }
    }

    [AvaloniaFact]
    public async Task CodeBuddy_queued_send_now_recovers_from_post_cancel_spurious_cancelled_and_slow_turn1_settlement()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-codebuddy-interrupt-").FullName;
        var wire = new CodeBuddyInterruptWireSession.Server();
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new CodeBuddyInterruptWireSession(plan, callbacks, wire);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "codebuddy", Path = "/usr/local/bin/codebuddy" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "codebuddy-interrupt");
        var item = AppHost.Get<IItemOpener>().OpenAgent("codebuddy", new AgentLaunchOptions
        {
            Surface = AgentSurface.Gui,
        })!;
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        vm.CancelGraceTimeout = TimeSpan.FromMilliseconds(60);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready, "CodeBuddy tab did not reach Ready.");

            // Scenario A (Issue #229): Turn 1 executes 2 steps, user queues "用htm比较好了", clicks ⚡ 立即发送;
            // CodeBuddy replies cancelled to Turn 1 and spuriously returns zero-output cancelled to Turn 2's first attempt.
            vm.InputText = "帮我做一个复杂方案";
            var turn1Task = vm.SendPromptAsync();
            await WaitUntilAsync(
                () => vm.State == AgentGuiState.Working && vm.Timeline.OfType<AssistantTurnItem>().Any(t => t.ToolCalls.Count == 2),
                "Turn 1 did not emit 2 tool steps.");

            // Plain SendPromptAsync while active MUST queue without interrupting Turn 1.
            vm.InputText = "用htm比较好了";
            await vm.SendPromptAsync();
            Assert.Single(vm.QueuedPrompts);
            Assert.Equal(AgentGuiState.Working, vm.State);
            Assert.Equal(0, wire.CancelCount);

            // Click ⚡ 立即发送 on the queued item.
            await vm.QueuedPrompts[0].SendNowCommand.ExecuteAsync(null);
            await turn1Task;
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && !vm.HasQueuedPrompts, "Turn 2 did not settle.");

            var turnsAfterA = vm.Timeline.OfType<AssistantTurnItem>().ToList();
            Assert.Equal(2, turnsAfterA.Count);
            Assert.Equal(2, turnsAfterA[0].ToolCalls.Count);
            Assert.False(turnsAfterA[0].IsStreaming);
            Assert.False(turnsAfterA[1].IsStreaming);
            Assert.False(turnsAfterA[1].HasError);
            Assert.Contains("好的，已改用 HTML 输出。", turnsAfterA[1].MarkdownText);
            Assert.Equal(2, wire.Turn2PromptAttempts);

            // Scenario B: Slow Turn 3 exceeds CancelGraceTimeout (60ms), emits zombie chunk before settling at 160ms;
            // Turn 4 must wait for Turn 3's server reply, suppress zombie text, and complete cleanly.
            vm.InputText = "慢速任务";
            var turn3Task = vm.SendPromptAsync();
            await WaitUntilAsync(() => wire.SlowTurnStarted.Task.IsCompleted && vm.State == AgentGuiState.Working, "Slow Turn 3 did not start.");

            vm.InputText = "立即续发任务";
            await vm.SendPromptAsync();
            Assert.Single(vm.QueuedPrompts);

            await vm.QueuedPrompts[0].SendNowCommand.ExecuteAsync(null);
            await turn3Task;
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && !vm.HasQueuedPrompts, "Turn 4 did not settle.");

            var turnsAfterB = vm.Timeline.OfType<AssistantTurnItem>().ToList();
            Assert.Equal(4, turnsAfterB.Count);
            Assert.False(turnsAfterB[3].IsStreaming);
            Assert.False(turnsAfterB[3].HasError);
            Assert.Contains("续发执行完成", turnsAfterB[3].MarkdownText);
            Assert.DoesNotContain("ZOMBIE_TURN_3", turnsAfterB[3].MarkdownText);
            Assert.False(wire.Turn4ArrivedBeforeSlowTurnReplied);
        }
        finally
        {
            factory.CreateOverride = null;
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await wire.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Send_queued_prompt_now_while_waiting_on_permission_card_rejects_approval_and_runs_urgent_prompt()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-perm-sendnow-").FullName;
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        var prompts = new List<string>();

        factory.ConfigureNext = session =>
        {
            session.PromptHandler = async (s, prompt, _, ct) =>
            {
                prompts.Add(prompt);
                if (prompt == "Run dangerous tool")
                {
                    var chosen = await s.Callbacks.OnPermissionRequest!(new AcpPermissionRequest
                    {
                        RequestId = "perm-sendnow",
                        SessionId = s.SessionId ?? "s1",
                        ToolCall = new AcpToolCallUpdate { ToolCallId = "tc-p", Kind = "execute", Title = "rm -rf tmp" },
                        Options =
                        [
                            new AcpPermissionOption { OptionId = "allow", Name = "Allow", Kind = "allow_once" },
                            new AcpPermissionOption { OptionId = "deny", Name = "Deny", Kind = "reject_once" },
                        ],
                    }, ct);
                    Assert.Null(chosen);
                    return new AcpPromptResult { StopReason = "cancelled" };
                }
                s.Emit(new AcpTextDeltaEvent("assistant", $"Done: {prompt}", null));
                return new AcpPromptResult { StopReason = "end_turn" };
            };
        };

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "perm-sendnow");
        var item = AppHost.Get<IItemOpener>().OpenAgent("codebuddy", new AgentLaunchOptions
        {
            Surface = AgentSurface.Gui,
        })!;
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready, "Tab did not reach Ready.");

            vm.InputText = "Run dangerous tool";
            var turn1Task = vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Waiting && vm.PendingApprovals.Count == 1, "Permission card did not appear.");

            vm.InputText = "改做这个";
            await vm.SendPromptAsync();
            Assert.Single(vm.QueuedPrompts);
            Assert.Equal(AgentGuiState.Waiting, vm.State);

            await vm.QueuedPrompts[0].SendNowCommand.ExecuteAsync(null);
            await turn1Task;
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && !vm.HasQueuedPrompts, "Urgent turn did not finish.");

            Assert.Empty(vm.PendingApprovals);
            Assert.Equal(["Run dangerous tool", "改做这个"], prompts);
            var lastTurn = vm.Timeline.OfType<AssistantTurnItem>().Last();
            Assert.Contains("Done: 改做这个", lastTurn.MarkdownText);
            Assert.False(lastTurn.HasError);
        }
        finally
        {
            factory.ConfigureNext = null;
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    private sealed class CodeBuddyInterruptWireSession : IAcpSession
    {
        private readonly AcpSessionRuntime _runtime;

        public CodeBuddyInterruptWireSession(AcpLaunchPlan plan, AcpSessionCallbacks callbacks, Server server)
        {
            var clientToAgentServer = new AnonymousPipeServerStream(PipeDirection.In);
            var clientToAgentClient = new AnonymousPipeClientStream(PipeDirection.Out, clientToAgentServer.ClientSafePipeHandle);
            var agentToClientServer = new AnonymousPipeServerStream(PipeDirection.Out);
            var agentToClientClient = new AnonymousPipeClientStream(PipeDirection.In, agentToClientServer.ClientSafePipeHandle);
            server.Attach(clientToAgentServer, agentToClientServer);
            _runtime = new AcpSessionRuntime(
                agentToClientClient,
                clientToAgentClient,
                new AcpSessionRuntimeOptions
                {
                    Dialect = new AcpDialectRegistry().Resolve(plan.DialectId),
                    PermissionStrategy = plan.PermissionStrategy,
                    PriorPromptSettleTimeout = TimeSpan.FromSeconds(5),
                    PostCancelRetryDelays = [TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(20)],
                    OnPermissionRequest = callbacks.OnPermissionRequest,
                    OnQuestionRequest = callbacks.OnQuestionRequest,
                    OnFormElicitationRequest = callbacks.OnFormElicitationRequest,
                    OnUrlElicitationRequest = callbacks.OnUrlElicitationRequest,
                });
            _runtime.EventReceived += evt => EventReceived?.Invoke(evt);
        }

        public event Action<AcpRuntimeEvent>? EventReceived;
        public bool IsConnected => !_runtime.IsClosed;
        public string? SessionId => _runtime.SessionId;
        public AcpInitializeResult? Initialized => _runtime.Initialized;
        public AcpSessionModeState? Modes => _runtime.Modes;
        public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => _runtime.ConfigOptions;
        public AcpSessionModelState? Models => _runtime.Models;
        public IReadOnlyList<AcpAvailableCommand> AvailableCommands => _runtime.AvailableCommands;
        public IAcpDialect Dialect => _runtime.Dialect;
        public string SourceLabel => "codebuddy-interrupt-wire";
        public string GetStderrSnapshot() => "";
        public Task<AcpSessionStartResult> StartAsync(string workingDirectory, IReadOnlyList<string>? additionalDirectories = null, string? resumeSessionId = null, CancellationToken cancellationToken = default) =>
            _runtime.StartSessionAsync(workingDirectory, additionalDirectories, resumeSessionId, cancellationToken);
        public Task<AcpPromptResult> PromptAsync(string text, IReadOnlyList<AcpPromptAttachment>? attachments = null, CancellationToken cancellationToken = default) =>
            _runtime.PromptAsync(text, attachments, cancellationToken);
        public Task CancelAsync() => _runtime.CancelAsync();
        public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => _runtime.SetModeAsync(modeId, cancellationToken);
        public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) => _runtime.SetModelAsync(modelId, cancellationToken);
        public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) => _runtime.SetConfigOptionAsync(configId, value, cancellationToken);
        public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) => _runtime.SetBooleanConfigOptionAsync(configId, value, cancellationToken);
        public async ValueTask DisposeAsync() => await _runtime.DisposeAsync();

        public sealed class Server : IAsyncDisposable
        {
            private Stream? _input;
            private Stream? _output;
            private Task? _task;
            private int _cancelCount;
            private int _turn2PromptAttempts;
            private volatile bool _slowTurnReplied;

            public int CancelCount => Volatile.Read(ref _cancelCount);
            public int Turn2PromptAttempts => Volatile.Read(ref _turn2PromptAttempts);
            public bool Turn4ArrivedBeforeSlowTurnReplied { get; private set; }
            public TaskCompletionSource SlowTurnStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public void Attach(Stream input, Stream output)
            {
                _input = input;
                _output = output;
                _task = Task.Run(() => ServeAsync(input, output));
            }

            private async Task ServeAsync(Stream input, Stream output)
            {
                try
                {
                    using var reader = new StreamReader(input, Encoding.UTF8);
                    await using var writer = new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true };
                    var writeGate = new SemaphoreSlim(1, 1);
                    async Task SendAsync(JsonObject obj)
                    {
                        await writeGate.WaitAsync();
                        try { await writer.WriteLineAsync(obj.ToJsonString()); }
                        finally { writeGate.Release(); }
                    }

                    int? activePromptId = null;
                    string? activePromptText = null;

                    while (await reader.ReadLineAsync() is { } line)
                    {
                        using var doc = JsonDocument.Parse(line);
                        var root = doc.RootElement;
                        if (!root.TryGetProperty("method", out var mEl)) continue;
                        var method = mEl.GetString()!;
                        var hasId = root.TryGetProperty("id", out var idEl);
                        var id = hasId ? idEl.GetInt32() : 0;

                        if (method == "initialize")
                        {
                            await SendAsync(new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = id,
                                ["result"] = new JsonObject
                                {
                                    ["protocolVersion"] = 1,
                                    ["agentInfo"] = new JsonObject { ["name"] = "codebuddy", ["version"] = "2.185.0" },
                                    ["agentCapabilities"] = new JsonObject(),
                                },
                            });
                        }
                        else if (method == "session/new")
                        {
                            await SendAsync(new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = id,
                                ["result"] = new JsonObject { ["sessionId"] = "cb-wire-1" },
                            });
                        }
                        else if (method == "session/set_mode")
                        {
                            await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject() });
                        }
                        else if (method == "session/cancel")
                        {
                            Interlocked.Increment(ref _cancelCount);
                            if (activePromptId is { } pid)
                            {
                                var promptText = activePromptText;
                                activePromptId = null;
                                activePromptText = null;
                                if (promptText == "慢速任务")
                                {
                                    // Settle slower than CancelGraceTimeout (60ms) and emit a late zombie chunk first.
                                    _ = Task.Run(async () =>
                                    {
                                        await Task.Delay(160);
                                        await SendAsync(new JsonObject
                                        {
                                            ["jsonrpc"] = "2.0",
                                            ["method"] = "session/update",
                                            ["params"] = new JsonObject
                                            {
                                                ["sessionId"] = "cb-wire-1",
                                                ["update"] = new JsonObject
                                                {
                                                    ["sessionUpdate"] = "agent_message_chunk",
                                                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = "ZOMBIE_TURN_3" },
                                                },
                                            },
                                        });
                                        _slowTurnReplied = true;
                                        await SendAsync(new JsonObject
                                        {
                                            ["jsonrpc"] = "2.0",
                                            ["id"] = pid,
                                            ["result"] = new JsonObject { ["stopReason"] = "cancelled" },
                                        });
                                    });
                                }
                                else
                                {
                                    await SendAsync(new JsonObject
                                    {
                                        ["jsonrpc"] = "2.0",
                                        ["id"] = pid,
                                        ["result"] = new JsonObject { ["stopReason"] = "cancelled" },
                                    });
                                }
                            }
                        }
                        else if (method == "session/prompt")
                        {
                            var text = root.GetProperty("params").GetProperty("prompt")[0].GetProperty("text").GetString() ?? "";
                            if (text == "帮我做一个复杂方案")
                            {
                                activePromptId = id;
                                activePromptText = text;
                                for (var step = 1; step <= 2; step++)
                                {
                                    await SendAsync(new JsonObject
                                    {
                                        ["jsonrpc"] = "2.0",
                                        ["method"] = "session/update",
                                        ["params"] = new JsonObject
                                        {
                                            ["sessionId"] = "cb-wire-1",
                                            ["update"] = new JsonObject
                                            {
                                                ["sessionUpdate"] = "tool_call",
                                                ["toolCallId"] = $"tc-{step}",
                                                ["title"] = $"Step {step}",
                                                ["kind"] = "read",
                                                ["status"] = "completed",
                                            },
                                        },
                                    });
                                }
                            }
                            else if (text == "用htm比较好了")
                            {
                                var attempt = Interlocked.Increment(ref _turn2PromptAttempts);
                                if (attempt == 1)
                                {
                                    // Lingering cancel state right after session/cancel!
                                    await SendAsync(new JsonObject
                                    {
                                        ["jsonrpc"] = "2.0",
                                        ["id"] = id,
                                        ["result"] = new JsonObject { ["stopReason"] = "cancelled" },
                                    });
                                }
                                else
                                {
                                    await SendAsync(new JsonObject
                                    {
                                        ["jsonrpc"] = "2.0",
                                        ["method"] = "session/update",
                                        ["params"] = new JsonObject
                                        {
                                            ["sessionId"] = "cb-wire-1",
                                            ["update"] = new JsonObject
                                            {
                                                ["sessionUpdate"] = "agent_message_chunk",
                                                ["content"] = new JsonObject { ["type"] = "text", ["text"] = "好的，已改用 HTML 输出。" },
                                            },
                                        },
                                    });
                                    await SendAsync(new JsonObject
                                    {
                                        ["jsonrpc"] = "2.0",
                                        ["id"] = id,
                                        ["result"] = new JsonObject { ["stopReason"] = "end_turn" },
                                    });
                                }
                            }
                            else if (text == "慢速任务")
                            {
                                activePromptId = id;
                                activePromptText = text;
                                SlowTurnStarted.TrySetResult();
                            }
                            else if (text == "立即续发任务")
                            {
                                if (!_slowTurnReplied) Turn4ArrivedBeforeSlowTurnReplied = true;
                                await SendAsync(new JsonObject
                                {
                                    ["jsonrpc"] = "2.0",
                                    ["method"] = "session/update",
                                    ["params"] = new JsonObject
                                    {
                                        ["sessionId"] = "cb-wire-1",
                                        ["update"] = new JsonObject
                                        {
                                            ["sessionUpdate"] = "agent_message_chunk",
                                            ["content"] = new JsonObject { ["type"] = "text", ["text"] = "续发执行完成" },
                                        },
                                    },
                                });
                                await SendAsync(new JsonObject
                                {
                                    ["jsonrpc"] = "2.0",
                                    ["id"] = id,
                                    ["result"] = new JsonObject { ["stopReason"] = "end_turn" },
                                });
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
                {
                }
            }

            public async ValueTask DisposeAsync()
            {
                try { _input?.Dispose(); } catch { }
                try { _output?.Dispose(); } catch { }
                if (_task is not null)
                {
                    try { await _task.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
                }
            }
        }
    }

    [AvaloniaFact]
    public async Task Devin_global_default_full_preserves_bypass_through_startup_events_and_blocks_prompts_until_mode_write_finishes()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-devin-perm-full-").FullName;
        var settings = AppHost.Get<ISettingsStore>();
        var prevDefaultPerm = settings.Current.Agents.DefaultPermission;
        var prevDevinProfilePerm = settings.Current.Agents.ProfileOf("devin").Permission;
        settings.Update(s =>
        {
            s.Agents.DefaultPermission = PermissionModes.Full;
            s.Agents.ProfileOf("devin").Permission = null;
        });

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wire = new DevinV1WireSession.Server(
            rejectThoughtLevelWrite: false,
            initialThoughtLevel: "low",
            initialMode: "accept-edits",
            includeAllDevinModes: true,
            emitStartupModeUpdatesBeforeNewResponse: true,
            modeWriteGate: gate);
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new DevinV1WireSession(plan, callbacks, wire);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "devin-perm-full");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions
        {
            Surface = AgentSurface.Gui,
        });
        Assert.NotNull(item);
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => wire.ModeWriteObserved.Task.IsCompleted,
                "Devin session did not issue startup mode write.");

            var modeWrite = Assert.Single(wire.Calls, c => c.Method == "session/set_config_option" && c.ConfigId == "mode");
            Assert.Equal("bypass", modeWrite.Value);
            vm.InputText = "draft while connecting";
            Assert.Equal(AgentGuiState.Connecting, vm.State);
            Assert.False(vm.CanSend);

            var collabAccepted = await vm.DeliverCollabPromptAsync(
                new CollabDeliveryRequest("collab while connecting", ThreadId: "t-perm-1", ExpectReply: false));
            var externalAccepted = await vm.SendExternalPromptAsync("external while connecting", []);
            Assert.True(collabAccepted);
            Assert.True(externalAccepted);
            Assert.Equal(2, vm.QueuedPrompts.Count);

            await vm.SendQueuedPromptNowAsync(vm.QueuedPrompts[0]);

            for (var i = 0; i < 10; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }
            Assert.DoesNotContain(wire.Calls, c => c.Method == "session/prompt");
            Assert.Equal(2, vm.QueuedPrompts.Count);

            gate.TrySetResult();
            await WaitUntilAsync(
                () => wire.Calls.Count(c => c.Method == "session/prompt") == 2 && vm.State == AgentGuiState.Ready && !vm.IsTurnActive,
                "Queued prompts did not complete after mode write gate released.");

            Assert.Equal(PermissionModes.Full, vm.Composer.SelectedPermissionId);
            var methods = wire.OrderedMethods().ToList();
            var modeIdx = methods.IndexOf("session/set_config_option");
            var firstPromptIdx = methods.IndexOf("session/prompt");
            Assert.True(modeIdx >= 0 && firstPromptIdx > modeIdx, $"Expected mode write before first prompt, got: [{string.Join(", ", methods)}]");
        }
        finally
        {
            gate.TrySetResult();
            factory.CreateOverride = null;
            settings.Update(s =>
            {
                s.Agents.DefaultPermission = prevDefaultPerm;
                s.Agents.ProfileOf("devin").Permission = prevDevinProfilePerm;
            });
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await wire.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Devin_explicit_launch_permission_full_applies_bypass_before_first_prompt()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-devin-explicit-full-").FullName;
        var settings = AppHost.Get<ISettingsStore>();
        var prevDefaultPerm = settings.Current.Agents.DefaultPermission;
        settings.Update(s => s.Agents.DefaultPermission = PermissionModes.Default);

        var wire = new DevinV1WireSession.Server(
            rejectThoughtLevelWrite: false,
            initialThoughtLevel: "low",
            initialMode: "accept-edits",
            includeAllDevinModes: true,
            emitStartupModeUpdatesBeforeNewResponse: true);
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new DevinV1WireSession(plan, callbacks, wire);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "devin-explicit-full");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions
        {
            Surface = AgentSurface.Gui,
            Permission = PermissionModes.Full,
            Prompt = "delegated task",
        });
        Assert.NotNull(item);
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => wire.Calls.Any(c => c.Method == "session/prompt") && vm.State == AgentGuiState.Ready && !vm.IsTurnActive,
                "Delegated Devin prompt did not complete.");

            var methods = wire.OrderedMethods().ToList();
            Assert.Equal(["initialize", "session/new", "session/set_config_option", "session/prompt"], methods);
            var modeWrite = Assert.Single(wire.Calls, c => c.Method == "session/set_config_option");
            Assert.Equal("mode", modeWrite.ConfigId);
            Assert.Equal("bypass", modeWrite.Value);
            Assert.Equal(PermissionModes.Full, vm.Composer.SelectedPermissionId);
        }
        finally
        {
            factory.CreateOverride = null;
            settings.Update(s => s.Agents.DefaultPermission = prevDefaultPerm);
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await wire.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Devin_explicit_launch_permission_rejected_fails_startup_with_zero_prompts()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-devin-explicit-reject-").FullName;
        var wire = new DevinV1WireSession.Server(
            rejectThoughtLevelWrite: false,
            initialThoughtLevel: "low",
            initialMode: "accept-edits",
            includeAllDevinModes: true,
            emitStartupModeUpdatesBeforeNewResponse: true,
            rejectModeWrite: true);
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new DevinV1WireSession(plan, callbacks, wire);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "devin-explicit-reject");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions
        {
            Surface = AgentSurface.Gui,
            Permission = PermissionModes.Plan,
            Prompt = "must never run",
        });
        Assert.NotNull(item);
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => vm.State == AgentGuiState.Error,
                "Tab did not enter Error state after explicit Launch.Permission was rejected.");

            Assert.True(vm.HasErrorBanner);
            Assert.Contains("plan", vm.ErrorBanner ?? "", StringComparison.OrdinalIgnoreCase);
            var modeWrite = Assert.Single(wire.Calls, c => c.Method == "session/set_config_option" && c.ConfigId == "mode");
            Assert.Equal("plan", modeWrite.Value);
            Assert.DoesNotContain(wire.Calls, c => c.Method == "session/prompt");
        }
        finally
        {
            factory.CreateOverride = null;
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await wire.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Devin_implicit_default_full_rejected_surfaces_error_and_reconciles_to_server_mode()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-devin-implicit-reject-").FullName;
        var settings = AppHost.Get<ISettingsStore>();
        var prevDefaultPerm = settings.Current.Agents.DefaultPermission;
        var prevDevinProfilePerm = settings.Current.Agents.ProfileOf("devin").Permission;
        settings.Update(s =>
        {
            s.Agents.DefaultPermission = PermissionModes.Full;
            s.Agents.ProfileOf("devin").Permission = null;
        });

        var wire = new DevinV1WireSession.Server(
            rejectThoughtLevelWrite: false,
            initialThoughtLevel: "low",
            initialMode: "accept-edits",
            includeAllDevinModes: true,
            emitStartupModeUpdatesBeforeNewResponse: true,
            rejectModeWrite: true);
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new DevinV1WireSession(plan, callbacks, wire);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "devin-implicit-reject");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions
        {
            Surface = AgentSurface.Gui,
        });
        Assert.NotNull(item);
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => vm.State == AgentGuiState.Ready && wire.ModeWriteObserved.Task.IsCompleted,
                "Interactive tab did not settle to Ready after implicit permission rejection.");

            var modeWrite = Assert.Single(wire.Calls, c => c.Method == "session/set_config_option" && c.ConfigId == "mode");
            Assert.Equal("bypass", modeWrite.Value);
            Assert.True(vm.HasErrorBanner);
            Assert.Equal(PermissionModes.AcceptEdits, vm.Composer.SelectedPermissionId);
        }
        finally
        {
            factory.CreateOverride = null;
            settings.Update(s =>
            {
                s.Agents.DefaultPermission = prevDefaultPerm;
                s.Agents.ProfileOf("devin").Permission = prevDevinProfilePerm;
            });
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await wire.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Devin_post_ready_server_mode_update_reconciles_composer_permission()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-devin-post-ready-").FullName;
        var settings = AppHost.Get<ISettingsStore>();
        var prevDefaultPerm = settings.Current.Agents.DefaultPermission;
        var prevDevinProfilePerm = settings.Current.Agents.ProfileOf("devin").Permission;
        settings.Update(s =>
        {
            s.Agents.DefaultPermission = PermissionModes.Full;
            s.Agents.ProfileOf("devin").Permission = null;
        });

        var wire = new DevinV1WireSession.Server(
            rejectThoughtLevelWrite: false,
            initialThoughtLevel: "low",
            initialMode: "accept-edits",
            includeAllDevinModes: true,
            emitStartupModeUpdatesBeforeNewResponse: true);
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new DevinV1WireSession(plan, callbacks, wire);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "devin-post-ready");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions
        {
            Surface = AgentSurface.Gui,
        });
        Assert.NotNull(item);
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => vm.State == AgentGuiState.Ready && vm.Composer.SelectedPermissionId == PermissionModes.Full,
                "Devin tab did not reach Ready in Full permission mode.");

            await wire.EmitServerModeUpdateAsync("plan");

            await WaitUntilAsync(
                () => vm.Composer.SelectedPermissionId == PermissionModes.Plan,
                "Post-ready server mode update did not reconcile Composer.SelectedPermissionId to Plan.");
        }
        finally
        {
            factory.CreateOverride = null;
            settings.Update(s =>
            {
                s.Agents.DefaultPermission = prevDefaultPerm;
                s.Agents.ProfileOf("devin").Permission = prevDevinProfilePerm;
            });
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await wire.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Legacy_set_mode_agent_applies_full_before_ready_survives_reconnect_and_ignores_stale_generation_mode_events()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-claude-mode-reconnect-").FullName;
        var settings = AppHost.Get<ISettingsStore>();
        var prevDefaultPerm = settings.Current.Agents.DefaultPermission;
        var prevClaudeProfilePerm = settings.Current.Agents.ProfileOf("claude").Permission;
        settings.Update(s =>
        {
            s.Agents.DefaultPermission = PermissionModes.Full;
            s.Agents.ProfileOf("claude").Permission = null;
        });

        var gate1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var servers = new List<LegacyModeWireSession.Server>();
        var sessions = new List<LegacyModeWireSession>();
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) =>
        {
            var gate = servers.Count == 0 ? gate1 : gate2;
            var server = new LegacyModeWireSession.Server(initialMode: "default", modeWriteGate: gate);
            servers.Add(server);
            var session = new LegacyModeWireSession(plan, callbacks, server);
            sessions.Add(session);
            return session;
        };
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "claude", Path = "/usr/local/bin/claude" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "claude-mode-reconnect");
        var item = AppHost.Get<IItemOpener>().OpenAgent("claude", new AgentLaunchOptions
        {
            Surface = AgentSurface.Gui,
            Prompt = "initial prompt",
        });
        Assert.NotNull(item);
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => servers.Count == 1 && servers[0].ModeWriteObserved.Task.IsCompleted,
                "First legacy session did not send session/set_mode.");

            var firstModeCall = Assert.Single(servers[0].Calls, c => c.Method == "session/set_mode");
            Assert.Equal("bypassPermissions", firstModeCall.ModeId);
            Assert.Equal(AgentGuiState.Connecting, vm.State);
            Assert.False(vm.CanSend);
            Assert.DoesNotContain(servers[0].Calls, c => c.Method == "session/prompt");

            gate1.TrySetResult();
            await WaitUntilAsync(
                () => servers[0].Calls.Any(c => c.Method == "session/prompt") && vm.State == AgentGuiState.Ready && !vm.IsTurnActive,
                "First legacy session did not complete initial prompt.");
            Assert.Equal(PermissionModes.Full, vm.Composer.SelectedPermissionId);

            var restartTask = vm.RestartAsync();
            await WaitUntilAsync(
                () => servers.Count == 2 && servers[1].ModeWriteObserved.Task.IsCompleted,
                "Reconnected legacy session did not send session/set_mode.");

            var secondModeCall = Assert.Single(servers[1].Calls, c => c.Method == "session/set_mode");
            Assert.Equal("bypassPermissions", secondModeCall.ModeId);
            Assert.Equal(AgentGuiState.Connecting, vm.State);

            Assert.True(await vm.DeliverCollabPromptAsync(
                new CollabDeliveryRequest("queued on reconnect", ThreadId: "t-reconnect-1", ExpectReply: false)));
            sessions[0].DispatchLateEventToAbandonedSubscribers(new AcpClosedEvent(new IOException("stale connecting close")));

            gate2.TrySetResult();
            await restartTask;
            await WaitUntilAsync(
                () => vm.State == AgentGuiState.Ready && servers[1].Calls.Any(c => c.Method == "session/prompt"),
                "Reconnected legacy session did not reach Ready and run queued delivery.");
            Assert.Equal(PermissionModes.Full, vm.Composer.SelectedPermissionId);

            sessions[0].DispatchLateEventToAbandonedSubscribers(new AcpModesUpdatedEvent(new AcpSessionModeState
            {
                CurrentModeId = "plan",
                AvailableModes =
                [
                    new AcpSessionMode { Id = "default", Name = "Default" },
                    new AcpSessionMode { Id = "acceptEdits", Name = "Accept edits" },
                    new AcpSessionMode { Id = "plan", Name = "Plan" },
                    new AcpSessionMode { Id = "auto", Name = "Auto" },
                    new AcpSessionMode { Id = "bypassPermissions", Name = "Full access" },
                ],
            }));
            sessions[0].DispatchLateEventToAbandonedSubscribers(new AcpClosedEvent(new IOException("stale transport closed")));
            for (var i = 0; i < 6; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }
            Assert.Equal(AgentGuiState.Ready, vm.State);
            Assert.Equal(PermissionModes.Full, vm.Composer.SelectedPermissionId);
        }
        finally
        {
            gate1.TrySetResult();
            gate2.TrySetResult();
            factory.CreateOverride = null;
            settings.Update(s =>
            {
                s.Agents.DefaultPermission = prevDefaultPerm;
                s.Agents.ProfileOf("claude").Permission = prevClaudeProfilePerm;
            });
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            foreach (var s in servers) await s.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Devin_auth_required_during_startup_permission_routes_to_auth_state_not_error()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-devin-perm-auth-").FullName;
        var wire = new DevinV1WireSession.Server(
            rejectThoughtLevelWrite: false,
            initialThoughtLevel: "low",
            initialMode: "accept-edits",
            includeAllDevinModes: true,
            emitStartupModeUpdatesBeforeNewResponse: true,
            rejectModeWrite: true,
            modeWriteErrorCode: -32000);
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new DevinV1WireSession(plan, callbacks, wire);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "devin-perm-auth");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions
        {
            Surface = AgentSurface.Gui,
            Permission = PermissionModes.Full,
            Prompt = "must wait for auth",
        });
        Assert.NotNull(item);
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => wire.ModeWriteObserved.Task.IsCompleted && vm.State is AgentGuiState.Disconnected or AgentGuiState.Error,
                "Devin session did not settle after auth-required startup permission error.");

            Assert.True(vm.IsAuthRequired);
            Assert.Equal(AgentGuiState.Disconnected, vm.State);
            Assert.DoesNotContain(wire.Calls, c => c.Method == "session/prompt");
        }
        finally
        {
            factory.CreateOverride = null;
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await wire.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Devin_transport_close_during_implicit_startup_permission_does_not_transition_to_ready()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-devin-perm-close-").FullName;
        var settings = AppHost.Get<ISettingsStore>();
        var prevDefaultPerm = settings.Current.Agents.DefaultPermission;
        var prevDevinProfilePerm = settings.Current.Agents.ProfileOf("devin").Permission;
        settings.Update(s =>
        {
            s.Agents.DefaultPermission = PermissionModes.Full;
            s.Agents.ProfileOf("devin").Permission = null;
        });

        var wire = new DevinV1WireSession.Server(
            rejectThoughtLevelWrite: false,
            initialThoughtLevel: "low",
            initialMode: "accept-edits",
            includeAllDevinModes: true,
            emitStartupModeUpdatesBeforeNewResponse: true,
            closeTransportOnModeWrite: true);
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new DevinV1WireSession(plan, callbacks, wire);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "devin-perm-close");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions
        {
            Surface = AgentSurface.Gui,
        });
        Assert.NotNull(item);
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => wire.ModeWriteObserved.Task.IsCompleted && vm.State != AgentGuiState.Connecting,
                "Devin session did not leave Connecting after transport close during startup permission.");

            for (var i = 0; i < 15; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }

            Assert.NotEqual(AgentGuiState.Ready, vm.State);
            Assert.False(vm.CanSend);
        }
        finally
        {
            factory.CreateOverride = null;
            settings.Update(s =>
            {
                s.Agents.DefaultPermission = prevDefaultPerm;
                s.Agents.ProfileOf("devin").Permission = prevDevinProfilePerm;
            });
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await wire.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Devin_bot_per_turn_permission_override_rejection_aborts_turn_before_prompt_with_single_write()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-devin-bot-override-").FullName;
        var settings = AppHost.Get<ISettingsStore>();
        var prevDefaultPerm = settings.Current.Agents.DefaultPermission;
        var prevDevinProfilePerm = settings.Current.Agents.ProfileOf("devin").Permission;
        settings.Update(s =>
        {
            s.Agents.DefaultPermission = PermissionModes.Full;
            s.Agents.ProfileOf("devin").Permission = null;
        });

        var wire = new DevinV1WireSession.Server(
            rejectThoughtLevelWrite: false,
            initialThoughtLevel: "low",
            initialMode: "accept-edits",
            includeAllDevinModes: true,
            emitStartupModeUpdatesBeforeNewResponse: true,
            rejectModePredicate: value => !string.Equals(value, "bypass", StringComparison.OrdinalIgnoreCase));
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new DevinV1WireSession(plan, callbacks, wire);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "devin-bot-override");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions
        {
            Surface = AgentSurface.Gui,
        });
        Assert.NotNull(item);
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var turnFinished = new TaskCompletionSource<(bool Cancelled, string? Error)>(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.TurnFinished += (_, opId, _, cancelled, error) =>
        {
            if (opId == "op-bot-override-1")
            {
                turnFinished.TrySetResult((cancelled, error));
            }
        };
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => vm.State == AgentGuiState.Ready && vm.Composer.SelectedPermissionId == PermissionModes.Full,
                "Devin tab did not reach Ready in Full permission mode.");

            var delivered = await vm.DeliverPromptAsync(
                "guest turn that must not run in bypass",
                opId: "op-bot-override-1",
                permissionOverride: PermissionModes.Default);
            Assert.True(delivered);

            await WaitUntilAsync(() => turnFinished.Task.IsCompleted, "Bot override turn did not finish.");
            var (cancelled, error) = await turnFinished.Task;

            Assert.False(cancelled);
            Assert.False(string.IsNullOrWhiteSpace(error));
            Assert.DoesNotContain(wire.Calls, c => c.Method == "session/prompt");
            var askWrites = wire.Calls.Where(c => c.Method == "session/set_config_option" && c.ConfigId == "mode" && c.Value == "ask").ToList();
            Assert.Single(askWrites);
            Assert.True(vm.HasErrorBanner);
            Assert.Equal(PermissionModes.Full, vm.Composer.SelectedPermissionId);
        }
        finally
        {
            factory.CreateOverride = null;
            settings.Update(s =>
            {
                s.Agents.DefaultPermission = prevDefaultPerm;
                s.Agents.ProfileOf("devin").Permission = prevDevinProfilePerm;
            });
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await wire.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Devin_bot_per_turn_permission_override_succeeds_and_failed_restore_pauses_queue()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-devin-bot-restore-fail-").FullName;
        var settings = AppHost.Get<ISettingsStore>();
        var prevDefaultPerm = settings.Current.Agents.DefaultPermission;
        var prevDevinProfilePerm = settings.Current.Agents.ProfileOf("devin").Permission;
        settings.Update(s =>
        {
            s.Agents.DefaultPermission = PermissionModes.Full;
            s.Agents.ProfileOf("devin").Permission = null;
        });

        var firstPromptGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wire = new DevinV1WireSession.Server(
            rejectThoughtLevelWrite: false,
            initialThoughtLevel: "low",
            initialMode: "accept-edits",
            includeAllDevinModes: true,
            emitStartupModeUpdatesBeforeNewResponse: true,
            rejectModeByAttempt: (value, attempt) => attempt == 3 && string.Equals(value, "bypass", StringComparison.OrdinalIgnoreCase),
            firstPromptGate: firstPromptGate);
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new DevinV1WireSession(plan, callbacks, wire);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "devin-bot-restore-fail");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions
        {
            Surface = AgentSurface.Gui,
        });
        Assert.NotNull(item);
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => vm.State == AgentGuiState.Ready && vm.Composer.SelectedPermissionId == PermissionModes.Full,
                "Devin tab did not reach Ready in Full permission mode.");

            Assert.True(await vm.DeliverPromptAsync("guest turn", opId: "op-bot-ok-1", permissionOverride: PermissionModes.Default));
            await WaitUntilAsync(() => wire.FirstPromptObserved.Task.IsCompleted, "First bot turn did not send session/prompt.");

            Assert.True(await vm.DeliverPromptAsync("queued follow-up must wait when restore fails", opId: "op-bot-queued-2"));
            Assert.Single(vm.QueuedPrompts);

            firstPromptGate.TrySetResult();
            await WaitUntilAsync(
                () => vm.HasErrorBanner && !vm.IsTurnActive && vm.State == AgentGuiState.Ready,
                "First bot turn did not settle after failed permission restore.");

            for (var i = 0; i < 10; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }

            Assert.True(vm.IsQueuePaused);
            Assert.Single(vm.QueuedPrompts);
            Assert.Equal(1, wire.Calls.Count(c => c.Method == "session/prompt"));
            Assert.Equal(PermissionModes.Default, vm.Composer.SelectedPermissionId);

            await vm.SendQueuedPromptNowAsync(vm.QueuedPrompts[0]);
            Assert.True(await vm.DeliverCollabPromptAsync(
                new CollabDeliveryRequest("internal wakeup after failed restore", ThreadId: "t-wake-blocked", ExpectReply: false, IsInternalWakeup: true)));
            for (var i = 0; i < 10; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }

            Assert.Equal(1, wire.Calls.Count(c => c.Method == "session/prompt"));
            Assert.Single(vm.QueuedPrompts);
            Assert.Equal(1, vm.PendingInternalCollabCount);
        }
        finally
        {
            firstPromptGate.TrySetResult();
            factory.CreateOverride = null;
            settings.Update(s =>
            {
                s.Agents.DefaultPermission = prevDefaultPerm;
                s.Agents.ProfileOf("devin").Permission = prevDevinProfilePerm;
            });
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await wire.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Devin_startup_picker_click_during_connecting_is_reconciled_after_startup_permission_succeeds()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-devin-startup-click-").FullName;
        var settings = AppHost.Get<ISettingsStore>();
        var prevDefaultPerm = settings.Current.Agents.DefaultPermission;
        var prevDevinProfilePerm = settings.Current.Agents.ProfileOf("devin").Permission;
        settings.Update(s =>
        {
            s.Agents.DefaultPermission = PermissionModes.Full;
            s.Agents.ProfileOf("devin").Permission = null;
        });

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wire = new DevinV1WireSession.Server(
            rejectThoughtLevelWrite: false,
            initialThoughtLevel: "low",
            suppressConfigOptionUpdateEvents: true,
            initialMode: "accept-edits",
            includeAllDevinModes: true,
            emitStartupModeUpdatesBeforeNewResponse: true,
            modeWriteGate: gate);
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new DevinV1WireSession(plan, callbacks, wire);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "devin-startup-click");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions
        {
            Surface = AgentSurface.Gui,
        });
        Assert.NotNull(item);
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(() => wire.ModeWriteObserved.Task.IsCompleted, "Startup mode write was not observed.");

            vm.Composer.SelectedPermissionId = PermissionModes.Plan;
            for (var i = 0; i < 6; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }
            Assert.Single(wire.Calls, c => c.Method == "session/set_config_option" && c.ConfigId == "mode");

            gate.TrySetResult();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready, "Devin tab did not reach Ready.");

            Assert.Equal(PermissionModes.Full, vm.Composer.SelectedPermissionId);
        }
        finally
        {
            gate.TrySetResult();
            factory.CreateOverride = null;
            settings.Update(s =>
            {
                s.Agents.DefaultPermission = prevDefaultPerm;
                s.Agents.ProfileOf("devin").Permission = prevDevinProfilePerm;
            });
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await wire.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Devin_startup_interactive_wait_card_does_not_allow_send_now_before_ready()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-devin-startup-wait-").FullName;
        var settings = AppHost.Get<ISettingsStore>();
        var prevDefaultPerm = settings.Current.Agents.DefaultPermission;
        var prevDevinProfilePerm = settings.Current.Agents.ProfileOf("devin").Permission;
        settings.Update(s =>
        {
            s.Agents.DefaultPermission = PermissionModes.Full;
            s.Agents.ProfileOf("devin").Permission = null;
        });

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wire = new DevinV1WireSession.Server(
            rejectThoughtLevelWrite: false,
            initialThoughtLevel: "low",
            initialMode: "accept-edits",
            includeAllDevinModes: true,
            emitStartupModeUpdatesBeforeNewResponse: true,
            modeWriteGate: gate);
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new DevinV1WireSession(plan, callbacks, wire);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "devin-startup-wait");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions
        {
            Surface = AgentSurface.Gui,
        });
        Assert.NotNull(item);
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(() => wire.ModeWriteObserved.Task.IsCompleted, "Startup mode write was not observed.");

            Assert.True(await vm.DeliverCollabPromptAsync(
                new CollabDeliveryRequest("queued while startup waiting", ThreadId: "t-wait-1", ExpectReply: false)));
            Assert.Single(vm.QueuedPrompts);

            await wire.SendFormElicitationRequestAsync("elic-startup-1");
            await WaitUntilAsync(
                () => vm.State == AgentGuiState.Waiting && vm.Timeline.OfType<QuestionCardItem>().Any(q => !q.IsResolved),
                "Startup elicitation card did not appear.");

            await vm.SendQueuedPromptNowAsync(vm.QueuedPrompts[0]);
            for (var i = 0; i < 8; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }
            Assert.DoesNotContain(wire.Calls, c => c.Method == "session/prompt");
            Assert.Single(vm.QueuedPrompts);

            var card = Assert.Single(vm.Timeline.OfType<QuestionCardItem>());
            card.CancelCommand.Execute(null);
            await WaitUntilAsync(() => card.IsResolved, "Startup elicitation card did not dismiss.");
            Assert.Equal(AgentGuiState.Connecting, vm.State);
            Assert.DoesNotContain(wire.Calls, c => c.Method == "session/prompt");

            gate.TrySetResult();
            await WaitUntilAsync(
                () => vm.State == AgentGuiState.Ready && wire.Calls.Any(c => c.Method == "session/prompt"),
                "Queued prompt did not run after startup gate released.");
        }
        finally
        {
            gate.TrySetResult();
            factory.CreateOverride = null;
            settings.Update(s =>
            {
                s.Agents.DefaultPermission = prevDefaultPerm;
                s.Agents.ProfileOf("devin").Permission = prevDevinProfilePerm;
            });
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await wire.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Devin_startup_interactive_card_open_past_mode_write_survives_ready_handoff_and_transitions_on_dismiss()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-devin-wait-past-ready-").FullName;
        var settings = AppHost.Get<ISettingsStore>();
        var prevDefaultPerm = settings.Current.Agents.DefaultPermission;
        var prevDevinProfilePerm = settings.Current.Agents.ProfileOf("devin").Permission;
        settings.Update(s =>
        {
            s.Agents.DefaultPermission = PermissionModes.Full;
            s.Agents.ProfileOf("devin").Permission = null;
        });

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wire = new DevinV1WireSession.Server(
            rejectThoughtLevelWrite: false,
            initialThoughtLevel: "low",
            initialMode: "accept-edits",
            includeAllDevinModes: true,
            emitStartupModeUpdatesBeforeNewResponse: true,
            modeWriteGate: gate);
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new DevinV1WireSession(plan, callbacks, wire);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "devin-wait-past-ready");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions
        {
            Surface = AgentSurface.Gui,
        });
        Assert.NotNull(item);
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(() => wire.ModeWriteObserved.Task.IsCompleted, "Startup mode write was not observed.");

            await wire.SendFormElicitationRequestAsync("elic-open-past-ready");
            await WaitUntilAsync(
                () => vm.State == AgentGuiState.Waiting && vm.Timeline.OfType<QuestionCardItem>().Any(q => !q.IsResolved),
                "Startup elicitation card did not appear.");

            Assert.True(await vm.DeliverCollabPromptAsync(
                new CollabDeliveryRequest("queued while startup card open", ThreadId: "t-wait-open-1", ExpectReply: false)));
            Assert.Single(vm.QueuedPrompts);

            gate.TrySetResult();
            for (var i = 0; i < 15; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }

            Assert.Equal(AgentGuiState.Waiting, vm.State);
            Assert.Equal(PermissionModes.Full, vm.Composer.SelectedPermissionId);
            Assert.DoesNotContain(wire.Calls, c => c.Method == "session/prompt");

            var card = Assert.Single(vm.Timeline.OfType<QuestionCardItem>());
            card.CancelCommand.Execute(null);
            await WaitUntilAsync(
                () => card.IsResolved && vm.State == AgentGuiState.Ready && wire.Calls.Any(c => c.Method == "session/prompt"),
                "Session did not transition cleanly to Ready and resume queued work after dismissing startup card.");
            Assert.Equal(PermissionModes.Full, vm.Composer.SelectedPermissionId);
        }
        finally
        {
            gate.TrySetResult();
            factory.CreateOverride = null;
            settings.Update(s =>
            {
                s.Agents.DefaultPermission = prevDefaultPerm;
                s.Agents.ProfileOf("devin").Permission = prevDevinProfilePerm;
            });
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await wire.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Devin_late_startup_picker_click_during_preferences_is_reconciled_before_ready()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-devin-late-click-").FullName;
        var settings = AppHost.Get<ISettingsStore>();
        var prevDefaultPerm = settings.Current.Agents.DefaultPermission;
        var prevDevinProfilePerm = settings.Current.Agents.ProfileOf("devin").Permission;
        settings.Update(s =>
        {
            s.Agents.DefaultPermission = PermissionModes.Full;
            s.Agents.ProfileOf("devin").Permission = null;
        });

        var effortGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wire = new DevinV1WireSession.Server(
            rejectThoughtLevelWrite: false,
            initialThoughtLevel: "low",
            suppressConfigOptionUpdateEvents: true,
            initialMode: "accept-edits",
            includeAllDevinModes: true,
            emitStartupModeUpdatesBeforeNewResponse: true,
            effortWriteGate: effortGate);
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new DevinV1WireSession(plan, callbacks, wire);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "devin-late-click");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions
        {
            Surface = AgentSurface.Gui,
            Effort = "xhigh",
        });
        Assert.NotNull(item);
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(() => wire.EffortWriteObserved.Task.IsCompleted, "Startup effort preference write was not observed.");

            Assert.Equal(AgentGuiState.Connecting, vm.State);
            vm.Composer.SelectedPermissionId = PermissionModes.Plan;
            for (var i = 0; i < 6; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }
            Assert.Single(wire.Calls, c => c.Method == "session/set_config_option" && c.ConfigId == "mode");

            effortGate.TrySetResult();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready, "Devin tab did not reach Ready.");

            Assert.Equal(PermissionModes.Full, vm.Composer.SelectedPermissionId);
        }
        finally
        {
            effortGate.TrySetResult();
            factory.CreateOverride = null;
            settings.Update(s =>
            {
                s.Agents.DefaultPermission = prevDefaultPerm;
                s.Agents.ProfileOf("devin").Permission = prevDevinProfilePerm;
            });
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await wire.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Devin_permission_change_while_disconnected_persists_and_applies_on_reconnect()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-devin-disconn-perm-").FullName;
        var settings = AppHost.Get<ISettingsStore>();
        var prevDefaultPerm = settings.Current.Agents.DefaultPermission;
        var prevDevinProfilePerm = settings.Current.Agents.ProfileOf("devin").Permission;
        settings.Update(s =>
        {
            s.Agents.DefaultPermission = PermissionModes.Full;
            s.Agents.ProfileOf("devin").Permission = null;
        });

        var wire1 = new DevinV1WireSession.Server(
            rejectThoughtLevelWrite: false,
            initialThoughtLevel: "low",
            initialMode: "accept-edits",
            includeAllDevinModes: true);
        var wire2 = new DevinV1WireSession.Server(
            rejectThoughtLevelWrite: false,
            initialThoughtLevel: "low",
            initialMode: "accept-edits",
            includeAllDevinModes: true);
        var attempt = 0;
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) =>
            new DevinV1WireSession(plan, callbacks, Interlocked.Increment(ref attempt) == 1 ? wire1 : wire2);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "devin-disconn-perm");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions { Surface = AgentSurface.Gui })!;
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => vm.State == AgentGuiState.Ready && vm.Composer.SelectedPermissionId == PermissionModes.Full,
                "Devin tab did not reach Ready in Full mode.");

            wire1.CloseTransportNow();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Disconnected, "Devin tab did not transition to Disconnected.");

            vm.Composer.SelectedPermissionId = PermissionModes.Plan;
            for (var i = 0; i < 6; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }
            Assert.Equal(PermissionModes.Plan, vm.Composer.SelectedPermissionId);

            await vm.ReconnectAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready, "Reconnected Devin tab did not reach Ready.");

            Assert.Equal(PermissionModes.Plan, vm.Composer.SelectedPermissionId);
            Assert.Contains(wire2.Calls, c => c.Method == "session/set_config_option" && c.ConfigId == "mode" && c.Value == "plan");
        }
        finally
        {
            factory.CreateOverride = null;
            settings.Update(s =>
            {
                s.Agents.DefaultPermission = prevDefaultPerm;
                s.Agents.ProfileOf("devin").Permission = prevDevinProfilePerm;
            });
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await wire1.DisposeAsync();
            await wire2.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task ClientApproval_permission_change_during_connecting_does_not_snap_back()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-client-approval-connecting-").FullName;
        var settings = AppHost.Get<ISettingsStore>();
        var prevDefaultPerm = settings.Current.Agents.DefaultPermission;
        var prevOpenCodePerm = settings.Current.Agents.ProfileOf("opencode").Permission;
        settings.Update(s =>
        {
            s.Agents.DefaultPermission = PermissionModes.Default;
            s.Agents.ProfileOf("opencode").Permission = null;
        });

        var startObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new FakeAcpSession(plan, new AcpDialectRegistry().Resolve(plan.DialectId), callbacks)
        {
            StartAsyncHandler = async (_, _, ct) =>
            {
                startObserved.TrySetResult();
                await startGate.Task.WaitAsync(ct);
                return new AcpSessionStartResult { SessionId = "opencode-sess-1", Kind = "new" };
            },
        };
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "opencode", Path = "/usr/local/bin/opencode" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "opencode-connecting-perm");
        var item = AppHost.Get<IItemOpener>().OpenAgent("opencode", new AgentLaunchOptions { Surface = AgentSurface.Gui })!;
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(() => startObserved.Task.IsCompleted, "OpenCode session did not enter StartAsync.");
            Assert.Equal(AgentGuiState.Connecting, vm.State);

            vm.Composer.SelectedPermissionId = PermissionModes.Full;
            for (var i = 0; i < 6; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }
            Assert.Equal(PermissionModes.Full, vm.Composer.SelectedPermissionId);

            startGate.TrySetResult();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready, "OpenCode tab did not reach Ready.");
            Assert.Equal(PermissionModes.Full, vm.Composer.SelectedPermissionId);
        }
        finally
        {
            startGate.TrySetResult();
            factory.CreateOverride = null;
            settings.Update(s =>
            {
                s.Agents.DefaultPermission = prevDefaultPerm;
                s.Agents.ProfileOf("opencode").Permission = prevOpenCodePerm;
            });
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Devin_restore_blocked_hides_resume_preserves_fifo_and_requires_confirmed_mode_before_unblocking()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-devin-restore-blocked-").FullName;
        var settings = AppHost.Get<ISettingsStore>();
        var prevDefaultPerm = settings.Current.Agents.DefaultPermission;
        var prevDevinProfilePerm = settings.Current.Agents.ProfileOf("devin").Permission;
        settings.Update(s =>
        {
            s.Agents.DefaultPermission = PermissionModes.Full;
            s.Agents.ProfileOf("devin").Permission = null;
        });

        var firstPromptGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Attempt 1: startup bypass (accept)
        // Attempt 2: bot override ask (accept)
        // Attempt 3: bot restore bypass (reject -> triggers _permissionRestoreBlocked + IsQueuePaused)
        // Attempt 4: user clicks AcceptEdits (server silently keeps "ask" -> must NOT unblock!)
        // Attempt 5: user clicks Full (server accepts "bypass" -> unblocks!)
        var wire = new DevinV1WireSession.Server(
            rejectThoughtLevelWrite: false,
            initialThoughtLevel: "low",
            initialMode: "accept-edits",
            includeAllDevinModes: true,
            rejectModeByAttempt: (value, attempt) => attempt == 3 && string.Equals(value, "bypass", StringComparison.OrdinalIgnoreCase),
            silentKeepCurrentModeByAttempt: (value, attempt) => attempt == 4 && string.Equals(value, "accept-edits", StringComparison.OrdinalIgnoreCase),
            firstPromptGate: firstPromptGate);
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new DevinV1WireSession(plan, callbacks, wire);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "devin-restore-blocked");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions { Surface = AgentSurface.Gui })!;
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => vm.State == AgentGuiState.Ready && vm.Composer.SelectedPermissionId == PermissionModes.Full,
                "Devin tab did not reach Ready in Full mode.");

            var delivered1 = await vm.DeliverPromptAsync("bot turn", opId: "op-bot-1", permissionOverride: PermissionModes.Default);
            Assert.True(delivered1);
            await WaitUntilAsync(() => wire.FirstPromptObserved.Task.IsCompleted, "First prompt did not start.");

            // Queue first follow-up while turn is active.
            vm.InputText = "first-queued";
            await vm.SendPromptAsync();
            Assert.Single(vm.QueuedPrompts);

            firstPromptGate.TrySetResult();
            await WaitUntilAsync(
                () => vm.State == AgentGuiState.Ready && vm.IsQueuePaused && vm.HasErrorBanner,
                "Failed restore did not pause queue with error banner.");

            // 1. ShowResumeQueueButton must stay false while restore-blocked, and ResumeQueueAsync must not clear IsQueuePaused.
            Assert.False(vm.ShowResumeQueueButton);
            await vm.ResumeQueueAsync();
            Assert.True(vm.IsQueuePaused);

            // 2. Subsequent prompts from DeliverPromptAsync, SendPromptAsync, and SendExternalPromptAsync must append FIFO.
            Assert.True(await vm.DeliverPromptAsync("second-deliver"));
            vm.InputText = "third-send";
            await vm.SendPromptAsync();
            Assert.True(await vm.SendExternalPromptAsync("fourth-external", []));
            Assert.Equal(
                ["first-queued", "second-deliver", "third-send", "fourth-external"],
                vm.QueuedPrompts.Select(q => q.Text).ToArray());

            // 3. Server silently keeping "ask" on user's AcceptEdits click must NOT clear _permissionRestoreBlocked.
            vm.Composer.SelectedPermissionId = PermissionModes.AcceptEdits;
            await WaitUntilAsync(
                () => wire.Calls.Count(c => c.Method == "session/set_config_option" && c.ConfigId == "mode") >= 4,
                "4th mode write (AcceptEdits) was not observed.");
            for (var i = 0; i < 6; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }
            Assert.False(vm.ShowResumeQueueButton);
            Assert.Equal(PermissionModes.Default, vm.Composer.SelectedPermissionId);

            // 4. Confirmed mode switch to Full clears _permissionRestoreBlocked and enables ResumeQueueButton.
            vm.Composer.SelectedPermissionId = PermissionModes.Full;
            await WaitUntilAsync(
                () => vm.ShowResumeQueueButton && vm.Composer.SelectedPermissionId == PermissionModes.Full,
                "Confirmed Full permission write did not unblock ShowResumeQueueButton.");

            await vm.ResumeQueueAsync();
            await WaitUntilAsync(
                () => vm.State == AgentGuiState.Ready && !vm.HasQueuedPrompts && wire.Calls.Count(c => c.Method == "session/prompt") == 5,
                "Queued prompts did not drain after unblocking and resuming.");
            Assert.Equal(
                ["bot turn", "first-queued", "second-deliver", "third-send", "fourth-external"],
                vm.Timeline.OfType<UserTurnItem>().Select(t => t.PromptText).ToArray());
        }
        finally
        {
            firstPromptGate.TrySetResult();
            factory.CreateOverride = null;
            settings.Update(s =>
            {
                s.Agents.DefaultPermission = prevDefaultPerm;
                s.Agents.ProfileOf("devin").Permission = prevDevinProfilePerm;
            });
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await wire.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Devin_transport_disconnect_during_bot_permission_override_preserves_configured_permission_without_blocking()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-devin-override-disconnect-").FullName;
        var settings = AppHost.Get<ISettingsStore>();
        var prevDefaultPerm = settings.Current.Agents.DefaultPermission;
        var prevDevinProfilePerm = settings.Current.Agents.ProfileOf("devin").Permission;
        settings.Update(s =>
        {
            s.Agents.DefaultPermission = PermissionModes.Full;
            s.Agents.ProfileOf("devin").Permission = null;
        });

        var firstPromptGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wire = new DevinV1WireSession.Server(
            rejectThoughtLevelWrite: false,
            initialThoughtLevel: "low",
            initialMode: "accept-edits",
            includeAllDevinModes: true,
            firstPromptGate: firstPromptGate);
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new DevinV1WireSession(plan, callbacks, wire);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "devin-override-disconnect");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions { Surface = AgentSurface.Gui })!;
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var turnFinished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.TurnFinished += (_, opId, _, _, _) =>
        {
            if (opId == "op-bot-disconn") turnFinished.TrySetResult(true);
        };
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => vm.State == AgentGuiState.Ready && vm.Composer.SelectedPermissionId == PermissionModes.Full,
                "Devin tab did not reach Ready in Full mode.");

            Assert.True(await vm.DeliverPromptAsync("bot turn interrupted by transport drop", opId: "op-bot-disconn", permissionOverride: PermissionModes.Default));
            await WaitUntilAsync(() => wire.FirstPromptObserved.Task.IsCompleted, "Bot prompt did not start.");

            wire.CloseTransportNow();
            await WaitUntilAsync(() => turnFinished.Task.IsCompleted && vm.State == AgentGuiState.Disconnected, "Bot turn did not settle on disconnect.");
            for (var i = 0; i < 6; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }

            Assert.Equal(PermissionModes.Full, vm.Composer.SelectedPermissionId);
            Assert.False(vm.IsQueuePaused);
            // Only the startup "bypass" and override "ask" writes should have been sent — never a restore write to a dead connection.
            Assert.Equal(2, wire.Calls.Count(c => c.Method == "session/set_config_option" && c.ConfigId == "mode"));
        }
        finally
        {
            firstPromptGate.TrySetResult();
            factory.CreateOverride = null;
            settings.Update(s =>
            {
                s.Agents.DefaultPermission = prevDefaultPerm;
                s.Agents.ProfileOf("devin").Permission = prevDevinProfilePerm;
            });
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await wire.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Devin_session_disconnect_during_permission_override_write_aborts_cleanly_and_releases_override_lock()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-devin-override-write-drop-").FullName;
        var settings = AppHost.Get<ISettingsStore>();
        var prevDefaultPerm = settings.Current.Agents.DefaultPermission;
        var prevDevinProfilePerm = settings.Current.Agents.ProfileOf("devin").Permission;
        settings.Update(s =>
        {
            s.Agents.DefaultPermission = PermissionModes.Full;
            s.Agents.ProfileOf("devin").Permission = null;
        });

        var overrideGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wire = new DevinV1WireSession.Server(
            rejectThoughtLevelWrite: false,
            initialThoughtLevel: "low",
            initialMode: "accept-edits",
            includeAllDevinModes: true,
            modeWriteGate: overrideGate,
            gateOnlyModeWriteAttempt: 2);
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new DevinV1WireSession(plan, callbacks, wire);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "devin-override-write-drop");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions { Surface = AgentSurface.Gui })!;
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var turnFinished = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.TurnFinished += (_, opId, _, _, err) =>
        {
            if (opId == "op-override-drop") turnFinished.TrySetResult(err);
        };
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => vm.State == AgentGuiState.Ready && vm.Composer.SelectedPermissionId == PermissionModes.Full,
                "Devin tab did not reach Ready in Full mode.");

            Assert.True(await vm.DeliverPromptAsync("must abort on stale session", opId: "op-override-drop", permissionOverride: PermissionModes.Default));
            await WaitUntilAsync(() => wire.SecondModeWriteObserved.Task.IsCompleted, "Bot override mode write was not observed.");

            wire.CloseTransportNow();
            overrideGate.TrySetResult();
            await WaitUntilAsync(() => turnFinished.Task.IsCompleted && vm.State == AgentGuiState.Disconnected, "Turn did not abort after disconnect during override write.");

            Assert.Empty(vm.Timeline);
            Assert.NotEqual(AgentGuiState.Working, vm.State);
            vm.Composer.SelectedPermissionId = PermissionModes.Plan;
            for (var i = 0; i < 6; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }
            Assert.Equal(PermissionModes.Plan, vm.Composer.SelectedPermissionId);
        }
        finally
        {
            overrideGate.TrySetResult();
            factory.CreateOverride = null;
            settings.Update(s =>
            {
                s.Agents.DefaultPermission = prevDefaultPerm;
                s.Agents.ProfileOf("devin").Permission = prevDevinProfilePerm;
            });
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await wire.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Devin_startup_waiting_gates_send_now_and_external_immediate_without_cancelling_session()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-devin-waiting-sendnow-").FullName;
        var settings = AppHost.Get<ISettingsStore>();
        var prevDefaultPerm = settings.Current.Agents.DefaultPermission;
        var prevDevinProfilePerm = settings.Current.Agents.ProfileOf("devin").Permission;
        settings.Update(s =>
        {
            s.Agents.DefaultPermission = PermissionModes.Full;
            s.Agents.ProfileOf("devin").Permission = null;
        });

        var modeWriteGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wire = new DevinV1WireSession.Server(
            rejectThoughtLevelWrite: false,
            initialThoughtLevel: "low",
            initialMode: "accept-edits",
            includeAllDevinModes: true,
            modeWriteGate: modeWriteGate);
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new DevinV1WireSession(plan, callbacks, wire);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "devin-waiting-sendnow");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions { Surface = AgentSurface.Gui })!;
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(() => wire.ModeWriteObserved.Task.IsCompleted, "Startup mode write was not observed.");
            await wire.SendFormElicitationRequestAsync("elic-startup-wait");
            await WaitUntilAsync(() => vm.State == AgentGuiState.Waiting, "Tab did not enter Waiting during startup.");

            vm.InputText = "draft-send-now";
            Assert.False(vm.CanSendNow);
            await vm.SendPromptNowAsync();
            Assert.True(await vm.SendExternalPromptAsync("external-immediate", [], immediate: true));

            for (var i = 0; i < 6; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }

            Assert.DoesNotContain(wire.Calls, c => c.Method == "session/cancel");
            Assert.Contains(vm.QueuedPrompts, q => q.Text == "external-immediate");
        }
        finally
        {
            modeWriteGate.TrySetResult();
            factory.CreateOverride = null;
            settings.Update(s =>
            {
                s.Agents.DefaultPermission = prevDefaultPerm;
                s.Agents.ProfileOf("devin").Permission = prevDevinProfilePerm;
            });
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await wire.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Auth_required_during_prompt_clears_ready_generation_and_preserves_permission_selection()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-devin-prompt-auth-").FullName;
        var settings = AppHost.Get<ISettingsStore>();
        var prevDefaultPerm = settings.Current.Agents.DefaultPermission;
        var prevDevinProfilePerm = settings.Current.Agents.ProfileOf("devin").Permission;
        settings.Update(s =>
        {
            s.Agents.DefaultPermission = PermissionModes.Full;
            s.Agents.ProfileOf("devin").Permission = null;
        });

        var wire = new DevinV1WireSession.Server(
            rejectThoughtLevelWrite: false,
            initialThoughtLevel: "low",
            initialMode: "accept-edits",
            includeAllDevinModes: true,
            throwAuthRequiredOnPrompt: true);
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new DevinV1WireSession(plan, callbacks, wire);
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "devin-prompt-auth");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions { Surface = AgentSurface.Gui })!;
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => vm.State == AgentGuiState.Ready && vm.Composer.SelectedPermissionId == PermissionModes.Full,
                "Devin tab did not reach Ready in Full mode.");

            vm.InputText = "trigger auth expiry";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Disconnected && vm.IsAuthRequired, "Tab did not transition to Disconnected/IsAuthRequired.");

            var modeWritesBefore = wire.Calls.Count(c => c.Method == "session/set_config_option" && c.ConfigId == "mode");
            vm.Composer.SelectedPermissionId = PermissionModes.Plan;
            for (var i = 0; i < 6; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }

            // Must preserve Plan without snapping back AND without sending an RPC to the auth-expired session.
            Assert.Equal(PermissionModes.Plan, vm.Composer.SelectedPermissionId);
            Assert.Equal(modeWritesBefore, wire.Calls.Count(c => c.Method == "session/set_config_option" && c.ConfigId == "mode"));
        }
        finally
        {
            factory.CreateOverride = null;
            settings.Update(s =>
            {
                s.Agents.DefaultPermission = prevDefaultPerm;
                s.Agents.ProfileOf("devin").Permission = prevDevinProfilePerm;
            });
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await wire.DisposeAsync();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Bot_permission_override_aborts_before_timeline_when_session_closes_before_write_returns()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-override-postwrite-stale-").FullName;
        var settings = AppHost.Get<ISettingsStore>();
        var prevDefaultPerm = settings.Current.Agents.DefaultPermission;
        var prevDevinProfilePerm = settings.Current.Agents.ProfileOf("devin").Permission;
        settings.Update(s =>
        {
            s.Agents.DefaultPermission = PermissionModes.Full;
            s.Agents.ProfileOf("devin").Permission = null;
        });

        FakeAcpSession? createdSession = null;
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) =>
        {
            var fake = new FakeAcpSession(plan, new AcpDialectRegistry().Resolve(plan.DialectId), callbacks)
            {
                Modes = new AcpSessionModeState
                {
                    CurrentModeId = "accept-edits",
                    AvailableModes =
                    [
                        new AcpSessionMode { Id = "ask", Name = "Ask" },
                        new AcpSessionMode { Id = "accept-edits", Name = "Code" },
                        new AcpSessionMode { Id = "plan", Name = "Plan" },
                        new AcpSessionMode { Id = "smart", Name = "Smart" },
                        new AcpSessionMode { Id = "bypass", Name = "Bypass" },
                    ],
                },
            };
            fake.SetModeHandler = (sess, val, _) =>
            {
                if (val == "ask")
                {
                    // Session dies right as the override RPC completes (no exception thrown by RPC itself).
                    sess.IsConnected = false;
                    sess.Emit(new AcpClosedEvent(new IOException("transport lost mid-override")));
                }
                return Task.CompletedTask;
            };
            createdSession = fake;
            return fake;
        };
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "override-postwrite-stale");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions { Surface = AgentSurface.Gui })!;
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var turnFinished = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.TurnFinished += (_, opId, _, _, err) =>
        {
            if (opId == "op-postwrite-stale") turnFinished.TrySetResult(err);
        };
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => vm.State == AgentGuiState.Ready && vm.Composer.SelectedPermissionId == PermissionModes.Full,
                "Devin fake tab did not reach Ready in Full mode.");

            Assert.True(await vm.DeliverPromptAsync("must not enter timeline", opId: "op-postwrite-stale", permissionOverride: PermissionModes.Default));
            await WaitUntilAsync(() => turnFinished.Task.IsCompleted && vm.State == AgentGuiState.Disconnected, "Turn did not abort when session closed during override write.");

            Assert.Empty(vm.Timeline);
            Assert.NotNull(createdSession);
            Assert.Empty(createdSession!.SentPrompts);
            Assert.Equal(PermissionModes.Full, vm.Composer.SelectedPermissionId);
        }
        finally
        {
            factory.CreateOverride = null;
            settings.Update(s =>
            {
                s.Agents.DefaultPermission = prevDefaultPerm;
                s.Agents.ProfileOf("devin").Permission = prevDevinProfilePerm;
            });
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Failed_bot_override_after_pre_response_mode_notification_and_disconnect_restores_previous_permission()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-f1-prenotif-drop-").FullName;
        var settings = AppHost.Get<ISettingsStore>();
        var prevDefaultPerm = settings.Current.Agents.DefaultPermission;
        var prevDevinProfilePerm = settings.Current.Agents.ProfileOf("devin").Permission;
        settings.Update(s =>
        {
            s.Agents.DefaultPermission = PermissionModes.Default;
            s.Agents.ProfileOf("devin").Permission = null;
        });

        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) =>
        {
            var fake = new FakeAcpSession(plan, new AcpDialectRegistry().Resolve(plan.DialectId), callbacks)
            {
                Modes = new AcpSessionModeState
                {
                    CurrentModeId = "ask",
                    AvailableModes =
                    [
                        new AcpSessionMode { Id = "ask", Name = "Ask" },
                        new AcpSessionMode { Id = "bypass", Name = "Bypass" },
                    ],
                },
            };
            fake.SetModeHandler = (sess, val, _) =>
            {
                if (val == "bypass")
                {
                    // Agent emits pre-response mode=bypass notification then drops transport before ack.
                    sess.Modes!.CurrentModeId = "bypass";
                    sess.Emit(new AcpModesUpdatedEvent(sess.Modes));
                    sess.IsConnected = false;
                    sess.Emit(new AcpClosedEvent(new IOException("transport dropped mid-override")));
                    return Task.FromException(new AcpConnectionClosedException("transport dropped mid-override"));
                }
                return Task.CompletedTask;
            };
            return fake;
        };
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "f1-prenotif-drop");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions { Surface = AgentSurface.Gui })!;
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var turnFinished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.TurnFinished += (_, opId, _, _, _) =>
        {
            if (opId == "op-f1") turnFinished.TrySetResult(true);
        };
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => vm.State == AgentGuiState.Ready && vm.Composer.SelectedPermissionId == PermissionModes.Default,
                "Tab did not reach Ready in Default mode.");

            Assert.True(await vm.DeliverPromptAsync("elevated bot turn", opId: "op-f1", permissionOverride: PermissionModes.Full));
            await WaitUntilAsync(() => turnFinished.Task.IsCompleted && vm.State == AgentGuiState.Disconnected, "Turn did not fail on disconnect.");
            for (var i = 0; i < 6; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }

            // Must preserve Default, NOT stay pinned to the temporary Full override!
            Assert.Equal(PermissionModes.Default, vm.Composer.SelectedPermissionId);
        }
        finally
        {
            factory.CreateOverride = null;
            settings.Update(s =>
            {
                s.Agents.DefaultPermission = prevDefaultPerm;
                s.Agents.ProfileOf("devin").Permission = prevDevinProfilePerm;
            });
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Restore_blocked_recovery_requires_reported_mode_and_ignores_superseded_picker_write()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-f2-f3-recovery-").FullName;
        var settings = AppHost.Get<ISettingsStore>();
        var prevDefaultPerm = settings.Current.Agents.DefaultPermission;
        var prevDevinProfilePerm = settings.Current.Agents.ProfileOf("devin").Permission;
        settings.Update(s =>
        {
            s.Agents.DefaultPermission = PermissionModes.Default;
            s.Agents.ProfileOf("devin").Permission = null;
        });

        var promptObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var promptGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstWriteGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstWriteObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondWriteGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondWriteObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var modeAttempt = 0;
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) =>
        {
            var fake = new FakeAcpSession(plan, new AcpDialectRegistry().Resolve(plan.DialectId), callbacks)
            {
                Modes = new AcpSessionModeState
                {
                    CurrentModeId = "ask",
                    AvailableModes =
                    [
                        new AcpSessionMode { Id = "ask", Name = "Ask" },
                        new AcpSessionMode { Id = "accept-edits", Name = "Code" },
                        new AcpSessionMode { Id = "plan", Name = "Plan" },
                        new AcpSessionMode { Id = "bypass", Name = "Bypass" },
                    ],
                },
                PromptHandler = async (_, _, _, _) =>
                {
                    promptObserved.TrySetResult();
                    await promptGate.Task.ConfigureAwait(false);
                    return new AcpPromptResult { StopReason = "end_turn" };
                },
            };
            fake.SetModeHandler = async (sess, val, _) =>
            {
                var n = Interlocked.Increment(ref modeAttempt);
                // 1: startup ask (ok)
                // 2: bot override bypass (ok)
                // 3: bot restore ask (reject -> _permissionRestoreBlocked = true)
                if (n == 3)
                {
                    throw new InvalidOperationException("restore rejected");
                }
                // 4: user clicks AcceptEdits -> provider omits mode reporting (Modes = null) while staying blocked (F2)
                if (n == 4)
                {
                    sess.Modes = null;
                    return;
                }
                // 5: user clicks Full -> gated, then superseded by user clicking Plan (6) (F3)
                if (n == 5)
                {
                    sess.Modes = new AcpSessionModeState
                    {
                        CurrentModeId = "bypass",
                        AvailableModes =
                        [
                            new AcpSessionMode { Id = "ask", Name = "Ask" },
                            new AcpSessionMode { Id = "accept-edits", Name = "Code" },
                            new AcpSessionMode { Id = "plan", Name = "Plan" },
                            new AcpSessionMode { Id = "bypass", Name = "Bypass" },
                        ],
                    };
                    firstWriteObserved.TrySetResult();
                    await firstWriteGate.Task.ConfigureAwait(false);
                    return;
                }
                if (n == 6)
                {
                    secondWriteObserved.TrySetResult();
                    await secondWriteGate.Task.ConfigureAwait(false);
                }
            };
            return fake;
        };
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "f2-f3-recovery");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions { Surface = AgentSurface.Gui })!;
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => vm.State == AgentGuiState.Ready && vm.Composer.SelectedPermissionId == PermissionModes.Default,
                "Tab did not reach Ready in Default mode.");

            Assert.True(await vm.DeliverPromptAsync("elevated bot turn", opId: "op-f2", permissionOverride: PermissionModes.Full));
            await WaitUntilAsync(() => promptObserved.Task.IsCompleted, "Bot prompt did not start.");
            vm.InputText = "queued-after-block";
            await vm.SendPromptAsync();
            Assert.Single(vm.QueuedPrompts);
            promptGate.TrySetResult();

            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.IsQueuePaused && vm.HasErrorBanner, "Failed restore did not block queue.");
            Assert.False(vm.ShowResumeQueueButton);

            // F2: provider omits reported mode (null) -> must stay blocked!
            vm.Composer.SelectedPermissionId = PermissionModes.AcceptEdits;
            await WaitUntilAsync(() => Volatile.Read(ref modeAttempt) >= 4, "Attempt 4 did not run.");
            for (var i = 0; i < 6; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }
            Assert.False(vm.ShowResumeQueueButton);

            // F3: user clicks Full (5), then immediately clicks Plan (6) while Full is in flight.
            vm.Composer.SelectedPermissionId = PermissionModes.Full;
            await WaitUntilAsync(() => firstWriteObserved.Task.IsCompleted, "Attempt 5 (Full) did not start.");
            vm.Composer.SelectedPermissionId = PermissionModes.Plan;
            firstWriteGate.TrySetResult();
            await WaitUntilAsync(() => secondWriteObserved.Task.IsCompleted, "Attempt 6 (Plan) did not start.");
            for (var i = 0; i < 6; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }
            // Superseded Full completion must NOT have unblocked ShowResumeQueueButton while Plan is still pending!
            Assert.False(vm.ShowResumeQueueButton);

            // Once Plan (the latest write) completes and confirms, ShowResumeQueueButton becomes true!
            secondWriteGate.TrySetResult();
            await WaitUntilAsync(() => vm.ShowResumeQueueButton, "Latest confirmed Plan write did not unblock ShowResumeQueueButton.");
        }
        finally
        {
            promptGate.TrySetResult();
            firstWriteGate.TrySetResult();
            secondWriteGate.TrySetResult();
            factory.CreateOverride = null;
            settings.Update(s =>
            {
                s.Agents.DefaultPermission = prevDefaultPerm;
                s.Agents.ProfileOf("devin").Permission = prevDevinProfilePerm;
            });
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Ordinary_send_during_pending_bot_override_restore_preserves_fifo_queue_order()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-f4-restore-fifo-").FullName;
        var settings = AppHost.Get<ISettingsStore>();
        var prevDefaultPerm = settings.Current.Agents.DefaultPermission;
        var prevDevinProfilePerm = settings.Current.Agents.ProfileOf("devin").Permission;
        settings.Update(s =>
        {
            s.Agents.DefaultPermission = PermissionModes.Full;
            s.Agents.ProfileOf("devin").Permission = null;
        });

        var restoreObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restoreGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var promptGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var promptObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var modeAttempt = 0;
        var promptAttempt = 0;
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) =>
        {
            var fake = new FakeAcpSession(plan, new AcpDialectRegistry().Resolve(plan.DialectId), callbacks)
            {
                Modes = new AcpSessionModeState
                {
                    CurrentModeId = "accept-edits",
                    AvailableModes =
                    [
                        new AcpSessionMode { Id = "ask", Name = "Ask" },
                        new AcpSessionMode { Id = "accept-edits", Name = "Code" },
                        new AcpSessionMode { Id = "bypass", Name = "Bypass" },
                    ],
                },
            };
            fake.SetModeHandler = async (_, _, _) =>
            {
                var n = Interlocked.Increment(ref modeAttempt);
                if (n == 3)
                {
                    restoreObserved.TrySetResult();
                    await restoreGate.Task.ConfigureAwait(false);
                }
            };
            fake.PromptHandler = async (_, _, _, _) =>
            {
                if (Interlocked.Increment(ref promptAttempt) == 1)
                {
                    promptObserved.TrySetResult();
                    await promptGate.Task.ConfigureAwait(false);
                }
                return new AcpPromptResult { StopReason = "end_turn" };
            };
            return fake;
        };
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "f4-restore-fifo");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions { Surface = AgentSurface.Gui })!;
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => vm.State == AgentGuiState.Ready && vm.Composer.SelectedPermissionId == PermissionModes.Full,
                "Tab did not reach Ready in Full mode.");

            Assert.True(await vm.DeliverPromptAsync("bot-turn", opId: "op-f4", permissionOverride: PermissionModes.Default));
            await WaitUntilAsync(() => promptObserved.Task.IsCompleted, "Bot prompt did not start.");

            // Queue follow-up #1 while bot turn is active.
            vm.InputText = "older-follow-up";
            await vm.SendPromptAsync();
            Assert.Single(vm.QueuedPrompts);

            // Finish prompt so outer finally enters the restore RPC (3rd mode write).
            promptGate.TrySetResult();
            await WaitUntilAsync(() => restoreObserved.Task.IsCompleted, "Restore RPC did not start.");

            // Send follow-up #2 while restore RPC is pending — must append AFTER "older-follow-up", not jump ahead!
            vm.InputText = "newer-during-restore";
            var send2Task = vm.SendPromptAsync();
            for (var i = 0; i < 6; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }
            Assert.Equal(["older-follow-up", "newer-during-restore"], vm.QueuedPrompts.Select(q => q.Text).ToArray());

            restoreGate.TrySetResult();
            await send2Task;
            await WaitUntilAsync(
                () => vm.State == AgentGuiState.Ready && !vm.HasQueuedPrompts && Volatile.Read(ref promptAttempt) == 3,
                "Queued prompts did not drain after restore.");
            Assert.Equal(
                ["bot-turn", "older-follow-up", "newer-during-restore"],
                vm.Timeline.OfType<UserTurnItem>().Select(t => t.PromptText).ToArray());
        }
        finally
        {
            promptGate.TrySetResult();
            restoreGate.TrySetResult();
            factory.CreateOverride = null;
            settings.Update(s =>
            {
                s.Agents.DefaultPermission = prevDefaultPerm;
                s.Agents.ProfileOf("devin").Permission = prevDevinProfilePerm;
            });
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Auth_required_during_bot_override_skips_restore_rpc_and_keeps_disconnected_permission_change()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-f5-auth-override-").FullName;
        var settings = AppHost.Get<ISettingsStore>();
        var prevDefaultPerm = settings.Current.Agents.DefaultPermission;
        var prevDevinProfilePerm = settings.Current.Agents.ProfileOf("devin").Permission;
        settings.Update(s =>
        {
            s.Agents.DefaultPermission = PermissionModes.Full;
            s.Agents.ProfileOf("devin").Permission = null;
        });

        FakeAcpSession? fakeSession = null;
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) =>
        {
            var fake = new FakeAcpSession(plan, new AcpDialectRegistry().Resolve(plan.DialectId), callbacks)
            {
                Modes = new AcpSessionModeState
                {
                    CurrentModeId = "accept-edits",
                    AvailableModes =
                    [
                        new AcpSessionMode { Id = "ask", Name = "Ask" },
                        new AcpSessionMode { Id = "accept-edits", Name = "Code" },
                        new AcpSessionMode { Id = "plan", Name = "Plan" },
                        new AcpSessionMode { Id = "bypass", Name = "Bypass" },
                    ],
                },
                PromptHandler = (_, _, _, _) => Task.FromException<AcpPromptResult>(new AcpAuthRequiredException("authentication required", [])),
            };
            fakeSession = fake;
            return fake;
        };
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "f5-auth-override");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions { Surface = AgentSurface.Gui })!;
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var turnFinished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.TurnFinished += (_, opId, _, _, _) =>
        {
            if (opId == "op-f5") turnFinished.TrySetResult(true);
        };
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => vm.State == AgentGuiState.Ready && vm.Composer.SelectedPermissionId == PermissionModes.Full,
                "Tab did not reach Ready in Full mode.");

            Assert.True(await vm.DeliverPromptAsync("auth expired override turn", opId: "op-f5", permissionOverride: PermissionModes.Default));
            await WaitUntilAsync(() => turnFinished.Task.IsCompleted && vm.State == AgentGuiState.Disconnected && vm.IsAuthRequired, "Turn did not enter AuthRequired/Disconnected.");
            for (var i = 0; i < 6; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }

            // Must skip restore RPC on the auth-expired session (only startup "bypass" + override "ask" = 2 calls).
            Assert.NotNull(fakeSession);
            Assert.Equal(2, fakeSession!.SetModes.Count);
            Assert.Equal(PermissionModes.Full, vm.Composer.SelectedPermissionId);

            // And user changing permission while AuthRequired/Disconnected must persist!
            vm.Composer.SelectedPermissionId = PermissionModes.Plan;
            for (var i = 0; i < 6; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }
            Assert.Equal(PermissionModes.Plan, vm.Composer.SelectedPermissionId);
        }
        finally
        {
            factory.CreateOverride = null;
            settings.Update(s =>
            {
                s.Agents.DefaultPermission = prevDefaultPerm;
                s.Agents.ProfileOf("devin").Permission = prevDevinProfilePerm;
            });
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task External_immediate_send_now_still_interrupts_active_bot_override_turn()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-r2-mobile-sendnow-").FullName;
        var settings = AppHost.Get<ISettingsStore>();
        var prevDefaultPerm = settings.Current.Agents.DefaultPermission;
        var prevDevinProfilePerm = settings.Current.Agents.ProfileOf("devin").Permission;
        settings.Update(s =>
        {
            s.Agents.DefaultPermission = PermissionModes.Full;
            s.Agents.ProfileOf("devin").Permission = null;
        });

        var promptStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var promptCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeAcpSession? fakeSession = null;
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) =>
        {
            var fake = new FakeAcpSession(plan, new AcpDialectRegistry().Resolve(plan.DialectId), callbacks)
            {
                Modes = new AcpSessionModeState
                {
                    CurrentModeId = "accept-edits",
                    AvailableModes =
                    [
                        new AcpSessionMode { Id = "ask", Name = "Ask" },
                        new AcpSessionMode { Id = "accept-edits", Name = "Code" },
                        new AcpSessionMode { Id = "bypass", Name = "Bypass" },
                    ],
                },
                CancelHandler = _ =>
                {
                    promptCancelled.TrySetResult();
                    return Task.CompletedTask;
                },
                PromptHandler = async (_, text, _, ct) =>
                {
                    if (text == "long-bot-turn")
                    {
                        promptStarted.TrySetResult();
                        await Task.WhenAny(promptCancelled.Task, Task.Delay(5000, ct)).ConfigureAwait(false);
                        return new AcpPromptResult { StopReason = "cancelled" };
                    }
                    return new AcpPromptResult { StopReason = "end_turn" };
                },
            };
            fakeSession = fake;
            return fake;
        };
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "r2-mobile-sendnow");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions { Surface = AgentSurface.Gui })!;
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => vm.State == AgentGuiState.Ready && vm.Composer.SelectedPermissionId == PermissionModes.Full,
                "Tab did not reach Ready in Full mode.");

            Assert.True(await vm.DeliverPromptAsync("long-bot-turn", opId: "op-r2-1", permissionOverride: PermissionModes.Default));
            await WaitUntilAsync(() => promptStarted.Task.IsCompleted && vm.State == AgentGuiState.Working, "Bot override turn did not reach Working.");

            Assert.True(await vm.SendExternalPromptAsync("mobile-urgent-interrupt", [], immediate: true));
            await WaitUntilAsync(() => promptCancelled.Task.IsCompleted, "Mobile immediate Send Now did not interrupt active bot override turn.", timeoutMs: 2500);
            Assert.NotNull(fakeSession);
            Assert.True(fakeSession!.CancelCount >= 1);
        }
        finally
        {
            promptCancelled.TrySetResult();
            factory.CreateOverride = null;
            settings.Update(s =>
            {
                s.Agents.DefaultPermission = prevDefaultPerm;
                s.Agents.ProfileOf("devin").Permission = prevDevinProfilePerm;
            });
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Auth_required_turn_finished_subscriber_permission_choice_is_not_overwritten_by_override_cleanup()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-r2-f5-subscriber-").FullName;
        var settings = AppHost.Get<ISettingsStore>();
        var prevDefaultPerm = settings.Current.Agents.DefaultPermission;
        var prevDevinProfilePerm = settings.Current.Agents.ProfileOf("devin").Permission;
        settings.Update(s =>
        {
            s.Agents.DefaultPermission = PermissionModes.Full;
            s.Agents.ProfileOf("devin").Permission = null;
        });

        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.CreateOverride = (plan, callbacks) => new FakeAcpSession(plan, new AcpDialectRegistry().Resolve(plan.DialectId), callbacks)
        {
            Modes = new AcpSessionModeState
            {
                CurrentModeId = "accept-edits",
                AvailableModes =
                [
                    new AcpSessionMode { Id = "ask", Name = "Ask" },
                    new AcpSessionMode { Id = "accept-edits", Name = "Code" },
                    new AcpSessionMode { Id = "plan", Name = "Plan" },
                    new AcpSessionMode { Id = "bypass", Name = "Bypass" },
                ],
            },
            PromptHandler = (_, _, _, _) => Task.FromException<AcpPromptResult>(new AcpAuthRequiredException("authentication required", [])),
        };
        AppHost.Get<IAgentScanner>().Current.Installations.Add(new AgentInstallation { AgentId = "devin", Path = "/usr/local/bin/devin" });

        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "r2-f5-subscriber");
        var item = AppHost.Get<IItemOpener>().OpenAgent("devin", new AgentLaunchOptions { Surface = AgentSurface.Gui })!;
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var turnFinished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.TurnFinished += (_, opId, _, _, _) =>
        {
            if (opId == "op-r2-f5")
            {
                // Synchronous subscriber picks Plan right after AuthRequired transitions State to Disconnected.
                vm.Composer.SelectedPermissionId = PermissionModes.Plan;
                turnFinished.TrySetResult(true);
            }
        };
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(
                () => vm.State == AgentGuiState.Ready && vm.Composer.SelectedPermissionId == PermissionModes.Full,
                "Tab did not reach Ready in Full mode.");

            Assert.True(await vm.DeliverPromptAsync("auth expired override turn", opId: "op-r2-f5", permissionOverride: PermissionModes.Default));
            await WaitUntilAsync(() => turnFinished.Task.IsCompleted && vm.State == AgentGuiState.Disconnected, "Turn did not enter Disconnected.");
            for (var i = 0; i < 6; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }

            // Subscriber's Plan selection must NOT be overwritten back to Full by outer finally cleanup!
            Assert.Equal(PermissionModes.Plan, vm.Composer.SelectedPermissionId);
        }
        finally
        {
            factory.CreateOverride = null;
            settings.Update(s =>
            {
                s.Agents.DefaultPermission = prevDefaultPerm;
                s.Agents.ProfileOf("devin").Permission = prevDevinProfilePerm;
            });
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    private sealed class LegacyModeWireSession : IAcpSession
    {
        private readonly AcpSessionRuntime _runtime;
        private readonly List<Action<AcpRuntimeEvent>> _capturedSubscribers = [];
        private Action<AcpRuntimeEvent>? _eventReceived;

        public LegacyModeWireSession(AcpLaunchPlan plan, AcpSessionCallbacks callbacks, Server server)
        {
            var clientToAgentServer = new AnonymousPipeServerStream(PipeDirection.In);
            var clientToAgentClient = new AnonymousPipeClientStream(PipeDirection.Out, clientToAgentServer.ClientSafePipeHandle);
            var agentToClientServer = new AnonymousPipeServerStream(PipeDirection.Out);
            var agentToClientClient = new AnonymousPipeClientStream(PipeDirection.In, agentToClientServer.ClientSafePipeHandle);
            server.Attach(clientToAgentServer, agentToClientServer);
            _runtime = new AcpSessionRuntime(
                agentToClientClient,
                clientToAgentClient,
                new AcpSessionRuntimeOptions
                {
                    Dialect = new AcpDialectRegistry().Resolve(plan.DialectId),
                    PermissionStrategy = plan.PermissionStrategy,
                    OnPermissionRequest = callbacks.OnPermissionRequest,
                    OnQuestionRequest = callbacks.OnQuestionRequest,
                    OnFormElicitationRequest = callbacks.OnFormElicitationRequest,
                    OnUrlElicitationRequest = callbacks.OnUrlElicitationRequest,
                });
            _runtime.EventReceived += evt => _eventReceived?.Invoke(evt);
        }

        public event Action<AcpRuntimeEvent>? EventReceived
        {
            add
            {
                if (value is not null)
                {
                    _capturedSubscribers.Add(value);
                    _eventReceived += value;
                }
            }
            remove => _eventReceived -= value;
        }

        public void DispatchLateEventToAbandonedSubscribers(AcpRuntimeEvent evt)
        {
            foreach (var handler in _capturedSubscribers)
            {
                handler(evt);
            }
        }

        public bool IsConnected => !_runtime.IsClosed;
        public string? SessionId => _runtime.SessionId;
        public AcpInitializeResult? Initialized => _runtime.Initialized;
        public AcpSessionModeState? Modes => _runtime.Modes;
        public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => _runtime.ConfigOptions;
        public AcpSessionModelState? Models => _runtime.Models;
        public IReadOnlyList<AcpAvailableCommand> AvailableCommands => _runtime.AvailableCommands;
        public IAcpDialect Dialect => _runtime.Dialect;
        public string SourceLabel => "legacy-mode-wire";
        public string GetStderrSnapshot() => "";
        public Task<AcpSessionStartResult> StartAsync(string workingDirectory, IReadOnlyList<string>? additionalDirectories = null, string? resumeSessionId = null, CancellationToken cancellationToken = default) =>
            _runtime.StartSessionAsync(workingDirectory, additionalDirectories, resumeSessionId, cancellationToken);
        public Task<AcpPromptResult> PromptAsync(string text, IReadOnlyList<AcpPromptAttachment>? attachments = null, CancellationToken cancellationToken = default) =>
            _runtime.PromptAsync(text, attachments, cancellationToken);
        public Task CancelAsync() => _runtime.CancelAsync();
        public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => _runtime.SetModeAsync(modeId, cancellationToken);
        public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) => _runtime.SetModelAsync(modelId, cancellationToken);
        public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) => _runtime.SetConfigOptionAsync(configId, value, cancellationToken);
        public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) => _runtime.SetBooleanConfigOptionAsync(configId, value, cancellationToken);
        public async ValueTask DisposeAsync() => await _runtime.DisposeAsync();

        public sealed record Call(string Method, string? ModeId);

        public sealed class Server : IAsyncDisposable
        {
            private readonly TaskCompletionSource? _modeWriteGate;
            private readonly object _gate = new();
            private readonly SemaphoreSlim _writeGate = new(1, 1);
            private readonly List<Call> _calls = [];
            private string _mode;
            private AnonymousPipeServerStream? _input;
            private AnonymousPipeServerStream? _output;
            private StreamWriter? _writer;
            private Task? _task;

            public Server(string initialMode, TaskCompletionSource? modeWriteGate = null)
            {
                _mode = initialMode;
                _modeWriteGate = modeWriteGate;
            }

            public TaskCompletionSource ModeWriteObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public IReadOnlyList<Call> Calls
            {
                get { lock (_gate) return _calls.ToArray(); }
            }

            public void Attach(AnonymousPipeServerStream input, AnonymousPipeServerStream output)
            {
                _input = input;
                _output = output;
                _task = Task.Run(() => RunAsync(input, output));
            }

            private async Task SendAsync(JsonObject payload)
            {
                await _writeGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (_writer is not null)
                    {
                        await _writer.WriteLineAsync(payload.ToJsonString()).ConfigureAwait(false);
                    }
                }
                finally
                {
                    _writeGate.Release();
                }
            }

            private async Task RunAsync(AnonymousPipeServerStream input, AnonymousPipeServerStream output)
            {
                try
                {
                    using var reader = new StreamReader(input, Encoding.UTF8);
                    await using var writer = new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true };
                    _writer = writer;
                    while (await reader.ReadLineAsync() is { } line)
                    {
                        using var doc = JsonDocument.Parse(line);
                        var root = doc.RootElement;
                        if (!root.TryGetProperty("method", out var methodEl) || methodEl.GetString() is not { } method) continue;
                        if (!root.TryGetProperty("id", out var idEl))
                        {
                            lock (_gate) _calls.Add(new Call(method, null));
                            continue;
                        }
                        var id = idEl.GetInt32();
                        string? modeId = null;
                        if (method == "session/set_mode")
                        {
                            modeId = root.GetProperty("params").GetProperty("modeId").GetString();
                        }
                        lock (_gate) _calls.Add(new Call(method, modeId));

                        JsonObject response;
                        if (method == "initialize")
                        {
                            response = new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = id,
                                ["result"] = new JsonObject
                                {
                                    ["protocolVersion"] = 1,
                                    ["agentInfo"] = new JsonObject { ["name"] = "claude-wire", ["version"] = "1.0" },
                                    ["agentCapabilities"] = new JsonObject(),
                                },
                            };
                        }
                        else if (method == "session/new")
                        {
                            await SendAsync(new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["method"] = "session/update",
                                ["params"] = new JsonObject
                                {
                                    ["sessionId"] = "claude-wire-session",
                                    ["update"] = new JsonObject
                                    {
                                        ["sessionUpdate"] = "current_mode_update",
                                        ["currentModeId"] = _mode,
                                    },
                                },
                            }).ConfigureAwait(false);
                            response = new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = id,
                                ["result"] = new JsonObject
                                {
                                    ["sessionId"] = "claude-wire-session",
                                    ["modes"] = new JsonObject
                                    {
                                        ["currentModeId"] = _mode,
                                        ["availableModes"] = new JsonArray(
                                            new JsonObject { ["id"] = "default", ["name"] = "Default" },
                                            new JsonObject { ["id"] = "acceptEdits", ["name"] = "Accept edits" },
                                            new JsonObject { ["id"] = "plan", ["name"] = "Plan" },
                                            new JsonObject { ["id"] = "auto", ["name"] = "Auto" },
                                            new JsonObject { ["id"] = "bypassPermissions", ["name"] = "Full access" }),
                                    },
                                },
                            };
                        }
                        else if (method == "session/set_mode")
                        {
                            if (modeId is not null) _mode = modeId;
                            ModeWriteObserved.TrySetResult();
                            response = new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = id,
                                ["result"] = new JsonObject(),
                            };
                            if (_modeWriteGate is not null)
                            {
                                var deferred = response;
                                _ = Task.Run(async () =>
                                {
                                    try
                                    {
                                        await _modeWriteGate.Task.ConfigureAwait(false);
                                        await SendAsync(deferred).ConfigureAwait(false);
                                    }
                                    catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
                                    {
                                    }
                                });
                                continue;
                            }
                        }
                        else if (method == "session/prompt")
                        {
                            response = new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = id,
                                ["result"] = new JsonObject { ["stopReason"] = "end_turn" },
                            };
                        }
                        else
                        {
                            response = new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = id,
                                ["error"] = new JsonObject { ["code"] = -32601, ["message"] = $"Method not found: {method}" },
                            };
                        }

                        await SendAsync(response).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
                {
                }
                finally
                {
                    _writer = null;
                }
            }

            public async ValueTask DisposeAsync()
            {
                _modeWriteGate?.TrySetResult();
                try { _input?.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
                try { _output?.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
                if (_task is not null)
                {
                    try { await _task.WaitAsync(TimeSpan.FromSeconds(2)); } catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { }
                }
            }
        }
    }
}
