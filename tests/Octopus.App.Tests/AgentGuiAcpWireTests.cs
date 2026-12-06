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
using Octopus.Agents;
using Octopus.App.AgentGui;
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
            private readonly bool _emitStartupModeUpdatesBeforeNewResponse;
            private readonly object _gate = new();
            private readonly SemaphoreSlim _writeGate = new(1, 1);
            private readonly List<Call> _calls = [];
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
                bool emitStartupModeUpdatesBeforeNewResponse = false)
            {
                _rejectThoughtLevelWrite = rejectThoughtLevelWrite;
                _deferEffortConfig = deferEffortConfig;
                _suppressConfigOptionUpdateEvents = suppressConfigOptionUpdateEvents;
                _emitStartupModeUpdatesBeforeNewResponse = emitStartupModeUpdatesBeforeNewResponse;
                _mode = initialMode;
                _thoughtLevel = initialThoughtLevel;
            }

            public bool SuppressConfigOptionUpdateEvents => _suppressConfigOptionUpdateEvents;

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
                _task = Task.Run(RunAsync);
            }

            private JsonArray ConfigOptions(bool includeEffort = true)
            {
                var config = new JsonArray
                {
                    Select("mode", "mode", _mode, new JsonArray(
                        new JsonObject { ["value"] = "accept-edits", ["name"] = "Code" },
                        new JsonObject { ["value"] = "smart", ["name"] = "Smart" },
                        new JsonObject { ["value"] = "ask", ["name"] = "Ask" },
                        new JsonObject { ["value"] = "plan", ["name"] = "Plan" },
                        new JsonObject { ["value"] = "bypass", ["name"] = "Bypass Permissions" })),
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

            private JsonObject ModesObject() => new()
            {
                ["currentModeId"] = _mode,
                ["availableModes"] = new JsonArray(
                    new JsonObject { ["id"] = "accept-edits", ["name"] = "Code" },
                    new JsonObject { ["id"] = "smart", ["name"] = "Smart" },
                    new JsonObject { ["id"] = "ask", ["name"] = "Ask" },
                    new JsonObject { ["id"] = "plan", ["name"] = "Plan" },
                    new JsonObject { ["id"] = "bypass", ["name"] = "Bypass Permissions" }),
            };

            private async Task WriteJsonAsync(JsonObject payload)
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

            public async Task SendModeUpdateAsync(string modeId)
            {
                _mode = modeId;
                await WriteJsonAsync(new JsonObject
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
                await WriteJsonAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["method"] = "session/update",
                    ["params"] = new JsonObject
                    {
                        ["sessionId"] = "devin-wire-session",
                        ["update"] = new JsonObject
                        {
                            ["sessionUpdate"] = "current_mode_update",
                            ["currentModeId"] = modeId,
                        },
                    },
                }).ConfigureAwait(false);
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

            private async Task RunAsync()
            {
                try
                {
                    using var reader = new StreamReader(_input!, Encoding.UTF8);
                    await using var writer = new StreamWriter(_output!, new UTF8Encoding(false)) { AutoFlush = true };
                    _writer = writer;
                    while (await reader.ReadLineAsync() is { } line)
                    {
                        using var doc = JsonDocument.Parse(line);
                        var root = doc.RootElement;
                        if (!root.TryGetProperty("method", out var methodEl)) continue;
                        var method = methodEl.GetString()!;
                        var id = root.GetProperty("id").GetInt32();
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
                                await SendModeUpdateAsync(_mode);
                                await Task.Delay(60);
                            }
                            response = Result(id, new JsonObject
                            {
                                ["sessionId"] = "devin-wire-session",
                                ["modes"] = ModesObject(),
                                ["configOptions"] = ConfigOptions(includeEffort: !_deferEffortConfig),
                            });
                        }
                        else if (method == "session/set_config_option")
                        {
                            if (configId == "thought_level" && _rejectThoughtLevelWrite)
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
                                if (configId == "mode" && value is not null) _mode = value;
                                if (configId == "thought_level" && value is not null) _thoughtLevel = value;
                                response = Result(id, new JsonObject { ["configOptions"] = ConfigOptions() });
                            }
                        }
                        else if (method == "session/prompt")
                        {
                            response = Result(id, new JsonObject { ["stopReason"] = "end_turn" });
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

                        await WriteJsonAsync(response);
                    }
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
                {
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
}
