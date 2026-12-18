using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Microsoft.Extensions.DependencyInjection;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.Bots;
using Octopus.App.Common;
using Octopus.App.Common.Abstractions;
using Octopus.App.Plugins.Rendering;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Runtime.Modules;
using Octopus.Runtime.Activity;
using Octopus.Sandbox;
using Octopus.Storage;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;

namespace Octopus.App.Plugins;

/// <summary>
/// The parts of the plugin API that need the app's window: views (design/plugins/05-界面能力.md, 06-标签与渲染.md),
/// dialogs, toasts, progress, pickers, the workspace, the clipboard, notifications, opening links, indicators and
/// the read-only app state. Requests arrive on the plugin's thread and are run on the UI thread.
/// </summary>
public sealed class WorkbenchModule(IServiceProvider services) : IPluginApiModule
{
    private const int MaxPersistentToastsPerPlugin = 3;
    private const int MaxTrackedToastsPerPlugin = 12;
    private const double MinToastDurationMs = 500;
    private const double MaxToastDurationMs = 86_400_000;

    private readonly ConcurrentDictionary<(string Plugin, string Id), string> _progress = new();
    private readonly ConcurrentDictionary<(string Plugin, string Id), Dialog> _dialogs = new();
    private readonly object _pluginToastsGate = new();
    private readonly Dictionary<string, List<(string ToastId, bool Persistent)>> _pluginToasts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<PluginHost, byte> _layoutListeners = new();
    private readonly ConcurrentDictionary<PluginHost, byte> _telemetryListeners = new();
    private readonly ConcurrentDictionary<PluginHost, byte> _lifecycleEventListeners = new();
    private readonly ConcurrentDictionary<(string Event, PluginHost Plugin), byte> _sessionEventListeners = new();
    private readonly SemaphoreSlim _agentLaunchGate = new(1, 1);
    private int _layoutWired;
    private int _telemetryWired;
    private int _lifecycleEventsWired;
    private int _sessionEventsWired;
    private volatile JsonObject _appState = new();

    public IAgentLifecycleEventService? LifecycleEvents { get; set; }

    private PluginWorkbench Workbench => services.GetRequiredService<PluginWorkbench>();
    private IProjectService Projects => services.GetRequiredService<IProjectService>();
    private PluginIndicators Indicators => services.GetRequiredService<PluginIndicators>();
    private PluginStatusBar StatusBar => services.GetRequiredService<PluginStatusBar>();
    private PluginPanels Panels => services.GetRequiredService<PluginPanels>();
    private PluginThemes Themes => services.GetRequiredService<PluginThemes>();
    private PluginOverlays? Overlays => services.GetService<PluginOverlays>();
    private PluginComposerService? ComposerService => services.GetService<PluginComposerService>();
    private PluginTimelineService? TimelineService => services.GetService<PluginTimelineService>();
    private PluginTextEditorService? TextEditorService => services.GetService<PluginTextEditorService>();
    private PluginDecorationsService? DecorationsService => services.GetService<PluginDecorationsService>();
    private PluginWebviewAssetServer? Webviews => services.GetService<PluginWebviewAssetServer>();
    private PluginSlotsService? SlotsService => services.GetService<PluginSlotsService>();
    private PluginCustomEditorService? CustomEditors => services.GetService<PluginCustomEditorService>();
    private PluginTerminalService? TerminalsService => services.GetService<PluginTerminalService>();
    private PluginContextService? ContextService => services.GetService<PluginContextService>();
    private PluginMcpServer? PluginMcp => services.GetService<PluginMcpServer>();
    private PluginAgentBridge? PluginAgents => services.GetService<PluginAgentBridge>();
    private WorkbenchLayoutService? Layout => services.GetService<WorkbenchLayoutService>();
    private IBotService? Bots => services.GetService<IBotService>();
    private PluginProjectAdminService? ProjectAdmin => services.GetService<PluginProjectAdminService>();
    private ISessionTelemetryService? Telemetry => services.GetService<ISessionTelemetryService>();

    private TopLevel Window => services.GetRequiredService<IWindowAccessor>().Window
        ?? throw new PluginApiException("Unavailable", "The main window is not open.");

    public void Register(PluginApiRouter router)
    {
        // views
        router.Notify("view.update", call => Workbench.PostTree(call.Plugin.Id, call.RequiredString("instanceId"), Take(call, "tree")));
        router.Notify("view.chrome", call =>
        {
            if (call.Args is JsonObject change) Workbench.Post(call.Plugin.Id, call.RequiredString("instanceId"), s => s.Chrome(change));
        });
        router.Notify("view.error", call => Workbench.Post(call.Plugin.Id, call.RequiredString("instanceId"), s => s.Error(call.String("message") ?? "")));
        router.Notify("view.saveState", call => Workbench.Post(call.Plugin.Id, call.RequiredString("instanceId"), s => s.SaveState(Take(call, "state"))));
        router.Notify("webview.postMessage", call => Webviews?.PostMessage(call.Plugin.Id, call.RequiredString("instanceId"), Take(call, "message")));

        // ui
        router.Notify("ui.toast", Toast);
        router.Request("ui.confirm", (call, _) => OnUi(() => ConfirmAsync(call)));
        router.Request("ui.prompt", (call, _) => OnUi(() => PromptAsync(call)));
        router.Request("ui.pick", (call, _) => OnUi(() => PickAsync(call)));
        router.Request("ui.pickFile", (call, _) => OnUi(() => PickStorageAsync(call, folder: false, save: false)));
        router.Request("ui.pickFolder", (call, _) => OnUi(() => PickStorageAsync(call, folder: true, save: false)));
        router.Request("ui.pickSaveLocation", (call, _) => OnUi(() => PickStorageAsync(call, folder: false, save: true)));
        router.Request("fs.requestAccess", (call, _) => OnUi(() => RequestAccessAsync(call)));
        router.Request("ui.dialog.open", (call, _) => OnUi(() => ShowDialogAsync(call)));
        router.Notify("ui.dialog.close", call => UiDispatcher.Current.Post(() =>
        {
            if (_dialogs.TryRemove((call.Plugin.Id, call.RequiredString("instanceId")), out var dialog)) dialog.Close(null);
        }));
        router.Notify("ui.progress.start", ProgressStart);
        router.Notify("ui.progress.report", ProgressReport);
        router.Notify("ui.progress.end", ProgressEnd);

        // workspace
        router.Request("workspace.items", (call, _) => OnUi(() => Task.FromResult(WorkspaceItems(call))));
        router.Sync("workspace.activeItem", _ => (_appState["activeItem"]?.ToJsonString()) ?? "null");
        router.Request("workspace.openView", (call, _) => OnUi(() => Task.FromResult(OpenView(call))));
        router.Request("workspace.openFile", (call, _) => OnUi(() => Task.FromResult(OpenFile(call))));
        router.Request("workspace.activate", (call, _) => OnUi(() => Task.FromResult(Activate(call))));
        router.Request("workspace.close", (call, _) => OnUi(() => CloseAsync(call)));

        // clipboard, notifications, links
        router.Request("clipboard.readText", (call, _) =>
        {
            call.Plugin.Grants.Require("clipboard.read");
            return OnUi(async () => OfNullable(await ClipboardOrThrow().TryGetTextAsync()));
        });
        router.Request("clipboard.writeText", (call, _) =>
        {
            call.Plugin.Grants.Require("clipboard.write");
            var text = call.Text.Length > 0 ? call.Text : call.String("text") ?? "";
            return OnUi(async () =>
            {
                await ClipboardOrThrow().SetTextAsync(text);
                return PluginReply.Empty;
            });
        });
        router.Request("notifications.show", (call, _) =>
        {
            call.Plugin.Grants.Require("notifications");
            return OnUi(() =>
            {
                // No system notification service yet: shown as a toast with the plugin's name (design 08 §2).
                ShowNotification(call);
                return Task.FromResult(PluginReply.Empty);
            });
        });
        router.Request("notifications.dismiss", (call, _) =>
        {
            call.Plugin.Grants.Require("notifications");
            return OnUi(() =>
            {
                DismissNotification(call);
                return Task.FromResult(PluginReply.Empty);
            });
        });
        router.Request("shell.open", (call, _) => OnUi(() => OpenExternalAsync(call)));

        // app
        router.Sync("app.state", _ => _appState.ToJsonString());
        router.Sync("theme.current", _ => new JsonObject { ["appearance"] = _appState["appearance"]?.DeepClone() ?? "light" }.ToJsonString());
        router.Sync("settings.get", call =>
        {
            call.Plugin.Grants.Require("settings");
            return SettingsValue(call.RequiredString("key"))?.ToJsonString() ?? "null";
        });

        // indicators
        router.Notify("indicators.create", call => Indicators.Create(call.Plugin, call.RequiredString("id")));
        router.Notify("indicators.update", call =>
        {
            if (Take(call, "state") is JsonObject state) Indicators.Update(call.Plugin, call.RequiredString("id"), state);
        });
        router.Notify("indicators.remove", call => Indicators.Remove(call.Plugin, call.RequiredString("id")));

        // bottom status bar items
        router.Notify("statusBar.create", call => StatusBar.Create(call.Plugin, call.RequiredString("id")));
        router.Notify("statusBar.update", call =>
        {
            if (Take(call, "state") is JsonObject state) StatusBar.Update(call.Plugin, call.RequiredString("id"), state);
        });
        router.Notify("statusBar.remove", call => StatusBar.Remove(call.Plugin, call.RequiredString("id")));

        // workbench layout
        router.Sync("layout.current", _ => Layout?.ToPluginJson().ToJsonString() ?? "null");
        router.Request("layout.applyPreset", (call, _) =>
        {
            var presetId = call.RequiredString("presetId");
            return OnUi(() =>
            {
                var applied = Layout?.ApplyPreset(presetId) ?? false;
                if (!applied)
                {
                    throw new PluginApiException("NotFound", $"Layout preset \"{presetId}\" was not found.");
                }
                return Task.FromResult(PluginReply.Of(Layout!.ToPluginJson()));
            });
        });
        router.Request("layout.setPrimarySidebarExpanded", (call, _) =>
        {
            var expanded = call.Bool("expanded", true);
            return OnUi(() =>
            {
                Layout?.SetPrimarySidebarExpanded(expanded);
                return Task.FromResult(PluginReply.Of(Layout?.ToPluginJson() ?? new JsonObject()));
            });
        });
        router.Sync("bots.state", call =>
        {
            if (!call.Plugin.Grants.Has("bots")) return "{}";
            var bots = Bots;
            return new JsonObject
            {
                ["mode"] = bots?.IsBotMode ?? false,
                ["attention"] = bots?.TotalNeedsAttentionCount() ?? 0,
                ["working"] = bots?.HasWorkingBots() ?? false,
            }.ToJsonString();
        });
        router.Request("bots.list", (call, _) => OnUi(() =>
        {
            call.Plugin.Grants.Require("bots");
            var list = new JsonArray();
            foreach (var bot in Bots?.Bots ?? [])
            {
                list.Add((JsonNode)new JsonObject
                {
                    ["id"] = bot.Id,
                    ["name"] = bot.Name,
                    ["color"] = bot.Color,
                    ["icon"] = bot.Icon,
                    ["paused"] = bot.IsPaused,
                    ["unread"] = bot.IsUnread,
                    ["current"] = string.Equals(Bots?.CurrentBot?.Id, bot.Id, StringComparison.Ordinal),
                });
            }
            return Task.FromResult(PluginReply.Of(list));
        }));
        router.Request("bots.setMode", (call, _) =>
        {
            call.Plugin.Grants.Require("bots");
            var enabled = call.Bool("enabled", true);
            return OnUi(() =>
            {
                Bots?.SetBotMode(enabled);
                return Task.FromResult(PluginReply.Empty);
            });
        });
        router.Request("bots.select", (call, _) =>
        {
            call.Plugin.Grants.Require("bots");
            var botId = call.RequiredString("botId");
            return OnUi(() =>
            {
                Bots?.SelectBot(botId);
                return Task.FromResult(PluginReply.Empty);
            });
        });
        router.Request("bots.templates", (call, _) => OnUi(() =>
        {
            var admin = ProjectAdmin ?? throw new PluginApiException("Unavailable", "Project admin service is unavailable.");
            return Task.FromResult(PluginReply.Of(admin.GetBotTemplates(call.Plugin)));
        }));
        router.Request("bots.bindProject", (call, _) => OnUi(() =>
        {
            var admin = ProjectAdmin ?? throw new PluginApiException("Unavailable", "Project admin service is unavailable.");
            return Task.FromResult(PluginReply.Of(admin.BindBotToProject(call)));
        }));
        router.Request("projects.authorizedRoots", (call, _) => OnUi(() =>
        {
            var admin = ProjectAdmin ?? throw new PluginApiException("Unavailable", "Project admin service is unavailable.");
            return Task.FromResult(PluginReply.Of(admin.GetAuthorizedRoots(call.Plugin)));
        }));
        router.Request("projects.createInAuthorizedRoot", (call, _) => OnUi(() =>
        {
            var admin = ProjectAdmin ?? throw new PluginApiException("Unavailable", "Project admin service is unavailable.");
            return Task.FromResult(PluginReply.Of(admin.CreateProjectInAuthorizedRoot(call)));
        }));
        router.Request("projects.reveal", (call, _) => OnUi(() =>
        {
            call.Plugin.Grants.Require("projects");
            var project = Projects.Projects.FirstOrDefault(p => string.Equals(p.Id, call.RequiredString("projectId"), StringComparison.Ordinal))
                ?? throw new PluginApiException("NotFound", "No such project.");
            services.GetRequiredService<IFileOpener>().Reveal(project.Path);
            return Task.FromResult(PluginReply.Empty);
        }));
        router.Request("projects.rename", (call, _) =>
        {
            call.Plugin.Grants.Require("projectAdmin");
            var id = call.RequiredString("projectId");
            var name = call.RequiredString("name").Trim();
            if (name.Length == 0) throw PluginApiException.Invalid("The name is empty.");
            return OnUi(() =>
            {
                Projects.RenameProject(id, name);
                return Task.FromResult(PluginReply.Empty);
            });
        });
        router.Request("projects.moveToGroup", (call, _) =>
        {
            call.Plugin.Grants.Require("projectAdmin");
            var id = call.RequiredString("projectId");
            var groupId = call.String("groupId");
            return OnUi(() =>
            {
                Projects.MoveProjectToGroup(id, groupId);
                return Task.FromResult(PluginReply.Empty);
            });
        });
        router.Request("projects.move", (call, _) =>
        {
            call.Plugin.Grants.Require("projectAdmin");
            var id = call.RequiredString("projectId");
            var anchor = call.RequiredString("anchorProjectId");
            var after = call.Bool("after");
            return OnUi(() =>
            {
                Projects.MoveProject(id, anchor, after);
                return Task.FromResult(PluginReply.Empty);
            });
        });
        router.Request("projects.addGroup", (call, _) =>
        {
            call.Plugin.Grants.Require("projectAdmin");
            var name = call.RequiredString("name").Trim();
            if (name.Length == 0) throw PluginApiException.Invalid("The name is empty.");
            var projectId = call.String("projectId");
            return OnUi(() =>
            {
                var group = Projects.AddGroup(name, projectId is null ? null : [projectId]);
                return Task.FromResult(PluginReply.Of(new JsonObject
                {
                    ["id"] = group.Id,
                    ["name"] = group.Name,
                    ["color"] = group.Color,
                }));
            });
        });

        // live session telemetry & session control (TPS, cache hit rate, list, prompt, cancel)
        router.Sync("sessions.activeTelemetry", _ => Telemetry?.Active?.ToJson().ToJsonString() ?? "null");
        router.Sync("sessions.active", call =>
        {
            call.Plugin.Grants.Require("agents.sessions.read");
            return OnUiSync(() => PluginAgents?.ActiveSessionJson()?.ToJsonString() ?? "null");
        });
        router.Request("sessions.list", (call, _) =>
        {
            call.Plugin.Grants.Require("agents.sessions.read");
            // SessionJson enumerates the view models' ObservableCollections, which the UI thread mutates:
            // reading them from the plugin thread intermittently throws "Collection was modified".
            return OnUi(() => Task.FromResult(PluginReply.Of(PluginAgents?.ListSessionsJson() ?? new JsonArray())));
        });
        router.Request("sessions.appendDraft", AppendSessionDraftAsync);
        router.Request("sessions.sendPrompt", (call, ct) =>
        {
            call.Plugin.Grants.Require("agents.sessions.control");
            var itemId = call.RequiredString("itemId");
            var prompt = call.RequiredString("prompt");
            return OnUi(async () =>
            {
                var delivered = PluginAgents is not null && await PluginAgents.SendPromptAsync(itemId, prompt, ct).ConfigureAwait(false);
                if (!delivered)
                {
                    throw new PluginApiException("NotFound", $"Agent session \"{itemId}\" is not active or could not accept the prompt.");
                }
                return PluginReply.Of(true);
            });
        });
        router.Request("sessions.cancel", (call, _) =>
        {
            call.Plugin.Grants.Require("agents.sessions.control");
            var itemId = call.RequiredString("itemId");
            return OnUi(async () =>
            {
                var ok = PluginAgents is not null && await PluginAgents.CancelSessionAsync(itemId).ConfigureAwait(false);
                return PluginReply.Of(ok);
            });
        });
        router.Request("sessions.readLifecycleEvents", (call, _) =>
        {
            call.Plugin.Grants.Require("agents.sessions.lifecycle");
            var cursor = call.String("cursor");
            var projectId = call.String("projectId");
            var limit = call.Long("limit") is { } rawLimit
                ? (int)Math.Clamp(rawLimit, 1, LifecycleEventStore.MaxReadLimit)
                : LifecycleEventStore.DefaultReadLimit;
            var fromStart = call.Bool("fromStart");
            var page = LifecycleEvents?.Read(cursor, projectId, limit, fromStart)
                ?? new LifecycleEventReadResult([], "", false, false, null, 0, LifecycleEventStore.DefaultRetentionDays);
            return Task.FromResult(PluginReply.Of(SerializeLifecyclePage(page)));
        });
        router.Request("sessions.lifecycleSnapshot", (call, _) =>
        {
            call.Plugin.Grants.Require("agents.sessions.lifecycle");
            var projectId = call.String("projectId");
            var (cursor, sessions) = LifecycleEvents?.GetSnapshot(projectId) ?? ("", []);
            var sessionsArr = new JsonArray();
            foreach (var snapshot in sessions)
            {
                sessionsArr.Add((JsonNode)SerializeLifecycleSnapshot(snapshot));
            }
            return Task.FromResult(PluginReply.Of(new JsonObject
            {
                ["cursor"] = cursor,
                ["sessions"] = sessionsArr,
            }));
        });

        // plugin MCP tools & servers
        router.Notify("mcp.tool.meta", call =>
        {
            if (!call.Plugin.Grants.Has("mcp.tools")) return;
            PluginMcp?.SetToolMeta(
                call.Plugin,
                call.RequiredString("id"),
                call.String("name"),
                call.String("description"),
                Take(call, "inputSchema") as JsonObject);
        });
        router.Notify("mcp.tool.remove", call => PluginMcp?.RemoveToolMeta(call.Plugin, call.RequiredString("id")));
        router.Request("mcp.servers.list", (call, _) =>
        {
            if (!call.Plugin.Grants.Has("mcp.servers") && !call.Plugin.Grants.Has("mcp.tools"))
            {
                call.Plugin.Grants.Require("mcp.tools");
            }
            return Task.FromResult(PluginReply.Of(PluginMcp?.ListConfiguredServersJson() ?? new JsonArray()));
        });

        // right panels
        router.Notify("panels.badge", call =>
        {
            Panels.SetBadge(call.Plugin, call.RequiredString("panelId"), call.String("text"), call.String("color"), call.String("tooltip"));
        });
        router.Request("panels.open", (call, _) =>
        {
            var panelId = call.RequiredString("panelId");
            if (!Panels.RequestOpen(panelId))
            {
                throw new PluginApiException("NotFound", $"Panel \"{panelId}\" is not registered by an enabled plugin.");
            }
            return Task.FromResult(PluginReply.Empty);
        });

        // themes (design/plugins/07-主题.md §6)
        router.Notify("theme.register", call =>
        {
            if (!call.Plugin.Grants.Has("theme")) { call.Plugin.Write(PluginLogLevel.Warn, "theme.register needs the \"theme\" permission."); return; }
            Themes.Register(call.Plugin.Id, call.RequiredString("id"), Take(call, "definition"), call.String("label"));
        });
        router.Notify("theme.unregister", call => Themes.Unregister(call.Plugin.Id, call.RequiredString("id")));
        router.Notify("theme.override", call =>
        {
            if (!call.Plugin.Grants.Has("theme")) { call.Plugin.Write(PluginLogLevel.Warn, "theme.setOverrides needs the \"theme\" permission."); return; }
            Themes.SetOverride(call.Plugin.Id, call.RequiredString("key"), Take(call, "definition"));
        });
        router.Notify("theme.override.remove", call => Themes.RemoveOverride(call.Plugin.Id, call.RequiredString("key")));

        // generic visual overlays (requires low-risk "theme" permission)
        router.Notify("overlays.set", call =>
        {
            if (!call.Plugin.Grants.Has("theme"))
            {
                call.Plugin.Write(PluginLogLevel.Warn, "overlays.register needs the \"theme\" permission.");
                return;
            }
            var id = call.RequiredString("id");
            if (Overlays is { } overlays && !overlays.Set(call.Plugin.Id, id, Take(call, "spec")))
            {
                call.Plugin.Write(PluginLogLevel.Warn, $"overlays.register(\"{id}\"): invalid spec or per-plugin overlay limit ({PluginOverlays.MaxOverlaysPerPlugin}) reached.");
            }
        });
        router.Notify("overlays.remove", call => Overlays?.Remove(call.Plugin.Id, call.RequiredString("id")));

        // composer slots: toolbar actions & custom slash commands
        router.Notify("composer.action.create", call => ComposerService?.CreateAction(call.Plugin, call.RequiredString("id")));
        router.Notify("composer.action.update", call =>
        {
            if (call["state"] is JsonObject state) ComposerService?.UpdateAction(call.Plugin, call.RequiredString("id"), state);
        });
        router.Notify("composer.action.remove", call => ComposerService?.RemoveAction(call.Plugin, call.RequiredString("id")));
        router.Notify("composer.slash.register", call => ComposerService?.RegisterSlashCommand(call.Plugin, call.RequiredString("id")));
        router.Notify("composer.slash.unregister", call => ComposerService?.UnregisterSlashCommand(call.Plugin, call.RequiredString("id")));
        router.Notify("composer.willSendPrompt.register", call => ComposerService?.RegisterWillSendPrompt(call.Plugin, call.RequiredString("id"), call.RequiredString("key")));
        router.Notify("composer.willSendPrompt.unregister", call => ComposerService?.UnregisterWillSendPrompt(call.Plugin, call.RequiredString("id")));
        router.Notify("agents.toolMiddleware.register", call => PluginAgents?.RegisterToolMiddleware(call.Plugin, call.RequiredString("id"), call.String("beforeKey"), call.String("afterKey")));
        router.Notify("agents.toolMiddleware.unregister", call => PluginAgents?.UnregisterToolMiddleware(call.Plugin, call.RequiredString("id")));

        // timeline slots: per-message action buttons & inline declarative cards
        router.Notify("timeline.action.register", call => TimelineService?.RegisterAction(call.Plugin, call.RequiredString("id")));
        router.Notify("timeline.action.unregister", call => TimelineService?.UnregisterAction(call.Plugin, call.RequiredString("id")));
        router.Notify("timeline.card.register", call => TimelineService?.RegisterCard(call.Plugin, call.RequiredString("id")));
        router.Notify("timeline.card.unregister", call => TimelineService?.UnregisterCard(call.Plugin, call.RequiredString("id")));
        router.Notify("timeline.card.refresh", call => TimelineService?.RefreshCards(call.Plugin, call.String("id")));

        // built-in code editor primitives (Engine >= 2.5.0)
        router.Sync("textEditor.active", call => TextEditorService?.ReadActiveSync(call.Plugin) ?? "null");
        router.Request("textEditor.list", (call, _) =>
        {
            var service = TextEditorService ?? throw PluginApiException.Unsupported("textEditor");
            return Task.FromResult(PluginReply.Of(service.ListEditors(call.Plugin)));
        });
        router.Request("textEditor.getText", async (call, _) =>
        {
            var service = TextEditorService ?? throw PluginApiException.Unsupported("textEditor");
            return PluginReply.Of(await service.GetTextAsync(call.Plugin, call.RequiredString("editorId")).ConfigureAwait(false));
        });
        router.Request("textEditor.getLines", async (call, _) =>
        {
            var service = TextEditorService ?? throw PluginApiException.Unsupported("textEditor");
            var startLine = (int)(call.Long("startLine") ?? 0);
            var endLine = (int)(call.Long("endLine") ?? 0);
            return PluginReply.Of(await service.GetLinesAsync(call.Plugin, call.RequiredString("editorId"), startLine, endLine).ConfigureAwait(false));
        });
        router.Request("textEditor.revealLine", async (call, _) =>
        {
            var service = TextEditorService ?? throw PluginApiException.Unsupported("textEditor");
            var line = (int)(call.Long("line") ?? 0);
            var col = call.Long("column") is { } c ? (int?)c : null;
            await service.RevealLineAsync(call.Plugin, call.RequiredString("editorId"), line, col, call.Bool("center", fallback: true)).ConfigureAwait(false);
            return PluginReply.Empty;
        });
        router.Request("textEditor.setSelections", async (call, _) =>
        {
            var service = TextEditorService ?? throw PluginApiException.Unsupported("textEditor");
            await service.SetSelectionsAsync(call.Plugin, call.RequiredString("editorId"), call["selections"] as JsonArray).ConfigureAwait(false);
            return PluginReply.Empty;
        });
        router.Request("textEditor.applyEdits", async (call, _) =>
        {
            var service = TextEditorService ?? throw PluginApiException.Unsupported("textEditor");
            var expectedVersion = call.Long("expectedVersion") is { } v ? (int?)v : null;
            var result = await service.ApplyEditsAsync(
                call.Plugin,
                call.RequiredString("editorId"),
                call["edits"] as JsonArray,
                expectedVersion,
                call.Bool("undoStop", fallback: true)).ConfigureAwait(false);
            return PluginReply.Of(result);
        });
        router.Request("textEditor.runAction", async (call, ct) =>
        {
            var service = TextEditorService ?? throw PluginApiException.Unsupported("textEditor");
            var ran = await service.RunActionAsync(
                call.Plugin,
                call.String("editorId"),
                call.RequiredString("actionId"),
                ct).ConfigureAwait(false);
            return PluginReply.Of(ran);
        });
        router.Request("lsp.definition", (call, ct) => QueryLspAsync(call, PluginLspQueryKind.Definition, ct));
        router.Request("lsp.typeDefinition", (call, ct) => QueryLspAsync(call, PluginLspQueryKind.TypeDefinition, ct));
        router.Request("lsp.declaration", (call, ct) => QueryLspAsync(call, PluginLspQueryKind.Declaration, ct));
        router.Request("lsp.implementation", (call, ct) => QueryLspAsync(call, PluginLspQueryKind.Implementation, ct));
        router.Request("lsp.findReferences", (call, ct) => QueryLspAsync(call, PluginLspQueryKind.References, ct));
        router.Notify("textEditor.decorationType.create", call =>
            TextEditorService?.CreateDecorationType(call.Plugin, call.RequiredString("id"), call["options"] as JsonObject));
        router.Notify("textEditor.decorationType.dispose", call =>
            TextEditorService?.DisposeDecorationType(call.Plugin, call.RequiredString("id")));
        router.Notify("textEditor.decorations.set", call =>
            TextEditorService?.SetDecorations(call.Plugin, call.RequiredString("editorId"), call.RequiredString("typeId"), call["entries"] as JsonArray));
        router.Notify("textEditor.decorations.clear", call =>
            TextEditorService?.ClearDecorations(call.Plugin, call.String("editorId")));
        router.Notify("textEditor.viewZone.set", call =>
        {
            var height = call["heightInLines"] is JsonValue hv && hv.TryGetValue<double>(out var hd) && double.IsFinite(hd) ? (double?)hd : null;
            TextEditorService?.SetViewZone(
                call.Plugin,
                call.RequiredString("editorId"),
                call.RequiredString("zoneId"),
                call.RequiredString("instanceId"),
                (int)(call.Long("afterLine") ?? 0),
                height,
                Take(call, "tree"));
        });
        router.Notify("textEditor.viewZone.remove", call =>
            TextEditorService?.RemoveViewZone(call.Plugin, call.RequiredString("editorId"), call.RequiredString("zoneId")));
        router.Notify("textEditor.willSave.register", call =>
            TextEditorService?.RegisterWillSave(call.Plugin, call.RequiredString("id"), call.RequiredString("key")));
        router.Notify("textEditor.willSave.unregister", call =>
            TextEditorService?.UnregisterWillSave(call.Plugin, call.RequiredString("id")));

        // workspace decorations: file tree badges, sidebar item badges/dots, project rail counts (Engine >= 2.5.0)
        router.Notify("decorations.files.register", call =>
            DecorationsService?.RegisterFileProvider(call.Plugin, call.RequiredString("key")));
        router.Notify("decorations.files.unregister", call =>
            DecorationsService?.UnregisterFileProvider(call.Plugin, call.RequiredString("key")));
        router.Notify("decorations.files.refresh", call =>
            DecorationsService?.RefreshFileProvider(call.Plugin, call.RequiredString("key"), call.String("directory")));
        router.Notify("decorations.item", call =>
            DecorationsService?.SetItemDecoration(call.Plugin, call.RequiredString("itemId"), call["decoration"] as JsonObject));
        router.Notify("decorations.project", call =>
            DecorationsService?.SetProjectBadge(call.Plugin, call.RequiredString("projectId"), call.Long("count") is { } c ? (int?)c : null));

        // unified workbench slots (Engine >= 2.6.0)
        router.Notify("slots.register", call => SlotsService?.Register(call.Plugin, call.RequiredString("id")));
        router.Notify("slots.unregister", call => SlotsService?.Unregister(call.Plugin, call.RequiredString("id")));
        router.Notify("slots.refresh", call => SlotsService?.Refresh(call.Plugin, call.String("id")));

        // custom file editor document I/O (Engine >= 2.6.0, scoped to the opened document instance)
        router.Request("document.readText", async (call, ct) =>
        {
            var svc = CustomEditors ?? throw PluginApiException.Unsupported("document");
            var text = await svc.ReadTextAsync(call.Plugin, call.RequiredString("instanceId"), call.String("encoding"), ct).ConfigureAwait(false);
            return text.Length > 0 ? PluginReply.OfText(text) : PluginReply.Of("");
        });
        router.Request("document.readBytes", async (call, ct) =>
        {
            var svc = CustomEditors ?? throw PluginApiException.Unsupported("document");
            var offset = call.Long("offset");
            var length = call.Long("length") is { } l ? (int?)Math.Min(l, int.MaxValue) : null;
            var b64 = await svc.ReadBytesBase64Async(call.Plugin, call.RequiredString("instanceId"), offset, length, ct).ConfigureAwait(false);
            return b64.Length > 0 ? PluginReply.OfText(b64) : PluginReply.Of("");
        });
        router.Request("document.writeText", async (call, ct) =>
        {
            var svc = CustomEditors ?? throw PluginApiException.Unsupported("document");
            await svc.WriteTextAsync(call.Plugin, call.RequiredString("instanceId"), call.Text, ct).ConfigureAwait(false);
            return PluginReply.Empty;
        });
        router.Request("document.writeBytes", async (call, ct) =>
        {
            var svc = CustomEditors ?? throw PluginApiException.Unsupported("document");
            await svc.WriteBytesBase64Async(call.Plugin, call.RequiredString("instanceId"), call.Text, ct).ConfigureAwait(false);
            return PluginReply.Empty;
        });

        // live terminal host integration (Engine >= 2.6.0)
        router.Request("terminals.list", (call, _) =>
        {
            var svc = TerminalsService ?? throw PluginApiException.Unsupported("terminals");
            return Task.FromResult(PluginReply.Of(svc.List(call.Plugin)));
        });
        router.Request("terminals.screenText", (call, _) =>
        {
            var svc = TerminalsService ?? throw PluginApiException.Unsupported("terminals");
            var lines = call.Long("lines") is { } l ? (int?)Math.Clamp(l, 1, PluginTerminalService.MaxScreenTextLines) : null;
            var screen = svc.GetScreenText(call.Plugin, call.RequiredString("itemId"), lines);
            return Task.FromResult(screen.Length > 0 ? PluginReply.OfText(screen) : PluginReply.Of(""));
        });
        router.Request("terminals.sendText", (call, _) =>
        {
            var svc = TerminalsService ?? throw PluginApiException.Unsupported("terminals");
            var text = call.Text.Length > 0 ? call.Text : call.String("text") ?? "";
            return Task.FromResult(PluginReply.Of(svc.SendText(call.Plugin, call.RequiredString("itemId"), text, call.Bool("enter"))));
        });
        router.Request("terminals.create", async (call, _) =>
        {
            var svc = TerminalsService ?? throw PluginApiException.Unsupported("terminals");
            return PluginReply.Of(await svc.CreateAsync(call.Plugin, call.Args as JsonObject).ConfigureAwait(false));
        });
        router.Notify("terminals.links.register", call =>
            TerminalsService?.RegisterLinkProvider(call.Plugin, call.RequiredString("id"), call.RequiredString("key")));
        router.Notify("terminals.links.unregister", call =>
            TerminalsService?.UnregisterLinkProvider(call.Plugin, call.RequiredString("id")));

        // reactive workbench context keys (Engine >= 2.7.0)
        router.Sync("context.get", call => ContextService?.Get(call.RequiredString("key"))?.ToJsonString() ?? "null");
        router.Notify("context.set", call => ContextService?.SetPluginKey(call.Plugin, call.RequiredString("key"), Take(call, "value")));

        // agents — serialize launches and wait for the UI frame's tab creation to settle before resolving (#289)
        router.Request("agents.launch", (call, ct) =>
        {
            call.Plugin.Grants.Require("agents.launch");
            return SerializeAgentLaunchAsync(call, LaunchAgentAsync, ct);
        });
        router.Request("agents.launchOnSurface", (call, ct) =>
        {
            call.Plugin.Grants.Require("agents.launch");
            return SerializeAgentLaunchAsync(call, call2 => Task.FromResult(LaunchAgentOnSurface(call2)), ct);
        });
    }

    public void Subscribed(PluginHost plugin, PluginSubscription subscription)
    {
        if (subscription.Event == "layout.changed")
        {
            _layoutListeners[plugin] = 0;
            if (Interlocked.CompareExchange(ref _layoutWired, 1, 0) == 0 && Layout is { } layout)
            {
                layout.Changed += (_, _) =>
                {
                    var snapshot = layout.ToPluginJson();
                    foreach (var target in _layoutListeners.Keys) target.Emit("layout.changed", snapshot.DeepClone());
                };
            }
        }
        else if (subscription.Event == "sessions.telemetry")
        {
            _telemetryListeners[plugin] = 0;
            if (Interlocked.CompareExchange(ref _telemetryWired, 1, 0) == 0 && Telemetry is { } telemetry)
            {
                telemetry.Changed += (_, snapshot) =>
                {
                    var payload = snapshot?.ToJson();
                    foreach (var target in _telemetryListeners.Keys) target.Emit("sessions.telemetry", payload?.DeepClone());
                };
            }
        }
        else if (subscription.Event == "sessions.lifecycle")
        {
            if (!plugin.Grants.Has("agents.sessions.lifecycle"))
            {
                plugin.Write(PluginLogLevel.Warn, "sessions.lifecycle: requires \"agents.sessions.lifecycle\" permission.");
                return;
            }
            _lifecycleEventListeners[plugin] = 0;
            if (LifecycleEvents is { } lifecycle && Interlocked.CompareExchange(ref _lifecycleEventsWired, 1, 0) == 0)
            {
                lifecycle.EventRecorded += OnLifecycleEventRecorded;
            }
        }
        else if (subscription.Event is "sessions.started" or "sessions.ended" or "sessions.stateChanged" or "sessions.turnStarted" or "sessions.turnFinished" or "sessions.toolCalled")
        {
            if (!plugin.Grants.Has("agents.sessions.read"))
            {
                plugin.Write(PluginLogLevel.Warn, $"{subscription.Event}: requires \"agents.sessions.read\" permission.");
                return;
            }
            _sessionEventListeners[(subscription.Event, plugin)] = 0;
            if (Interlocked.CompareExchange(ref _sessionEventsWired, 1, 0) == 0 && PluginAgents is { } agents)
            {
                void Broadcast(string evt, JsonObject payload)
                {
                    foreach (var (e, target) in _sessionEventListeners.Keys)
                    {
                        if (e == evt && target.Grants.Has("agents.sessions.read"))
                        {
                            target.Emit(evt, payload.DeepClone());
                        }
                    }
                }
                agents.SessionStarted += (_, p) => Broadcast("sessions.started", p);
                agents.SessionEnded += (_, p) => Broadcast("sessions.ended", p);
                agents.SessionStateChanged += (_, p) => Broadcast("sessions.stateChanged", p);
                agents.TurnStarted += (_, p) => Broadcast("sessions.turnStarted", p);
                agents.TurnFinished += (_, p) => Broadcast("sessions.turnFinished", p);
                agents.ToolCalled += (_, p) => Broadcast("sessions.toolCalled", p);
            }
        }
        else if (subscription.Event.StartsWith("textEditor.", StringComparison.Ordinal))
        {
            TextEditorService?.Subscribed(plugin, subscription);
        }
        else if (subscription.Event.StartsWith("terminals.", StringComparison.Ordinal))
        {
            TerminalsService?.Subscribed(plugin, subscription);
        }
        else if (subscription.Event == "context.changed")
        {
            ContextService?.Subscribed(plugin, subscription);
        }
    }

    public void Unsubscribed(PluginHost plugin, PluginSubscription subscription)
    {
        if (subscription.Event == "sessions.lifecycle")
        {
            _lifecycleEventListeners.TryRemove(plugin, out _);
        }
        else if (subscription.Event is "sessions.started" or "sessions.ended" or "sessions.stateChanged" or "sessions.turnStarted" or "sessions.turnFinished" or "sessions.toolCalled")
        {
            _sessionEventListeners.TryRemove((subscription.Event, plugin), out _);
        }
        else if (subscription.Event.StartsWith("textEditor.", StringComparison.Ordinal))
        {
            TextEditorService?.Unsubscribed(plugin, subscription);
        }
        else if (subscription.Event.StartsWith("terminals.", StringComparison.Ordinal))
        {
            TerminalsService?.Unsubscribed(plugin, subscription);
        }
        else if (subscription.Event == "context.changed")
        {
            ContextService?.Unsubscribed(plugin, subscription);
        }
    }

    public void Reset(PluginHost plugin)
    {
        _layoutListeners.TryRemove(plugin, out _);
        _telemetryListeners.TryRemove(plugin, out _);
        _lifecycleEventListeners.TryRemove(plugin, out _);
        foreach (var key in _sessionEventListeners.Keys.Where(k => ReferenceEquals(k.Plugin, plugin)).ToList())
        {
            _sessionEventListeners.TryRemove(key, out _);
        }
        PluginMcp?.RemoveAll(plugin);
        Indicators.RemoveAll(plugin);
        StatusBar.RemoveAll(plugin);
        Panels.RemoveBadgesFor(plugin);
        Themes.Forget(plugin.Id);
        Overlays?.RemoveAll(plugin.Id);
        ComposerService?.RemoveAll(plugin);
        PluginAgents?.RemoveAll(plugin);
        TimelineService?.RemoveAll(plugin);
        TextEditorService?.RemoveAll(plugin);
        DecorationsService?.RemoveAll(plugin);
        Webviews?.RemoveAll(plugin);
        SlotsService?.RemoveAll(plugin);
        CustomEditors?.RemoveAll(plugin);
        TerminalsService?.RemoveAll(plugin);
        ContextService?.RemoveAll(plugin);
        foreach (var key in _progress.Keys.Where(k => k.Plugin == plugin.Id).ToList())
        {
            if (_progress.TryRemove(key, out var toast)) UiDispatcher.Current.Post(() => DismissToast(toast));
        }
        foreach (var key in _dialogs.Keys.Where(k => k.Plugin == plugin.Id).ToList())
        {
            if (_dialogs.TryRemove(key, out var dialog)) UiDispatcher.Current.Post(() => dialog.Close(null));
        }
        List<string>? toastsToDismiss = null;
        lock (_pluginToastsGate)
        {
            if (_pluginToasts.Remove(plugin.Id, out var entries) && entries.Count > 0)
            {
                toastsToDismiss = entries.Select(e => e.ToastId).ToList();
            }
        }
        if (toastsToDismiss is not null)
        {
            UiDispatcher.Current.Post(() =>
            {
                foreach (var toastId in toastsToDismiss) DismissToast(toastId);
            });
        }
    }

    /// <summary>Kept up to date by the app on the UI thread, read by plugins on theirs.</summary>
    public void SetAppState(JsonObject state) => _appState = state;

    // ---------------------------------------------------------------- helpers

    private static JsonNode? Take(PluginCall call, string name)
    {
        if (call.Args is JsonObject o && o.TryGetPropertyValue(name, out var value))
        {
            o.Remove(name);
            return value;
        }
        return null;
    }

    private static Task<PluginReply> OnUi(Func<Task<PluginReply>> action) => UiDispatcher.Current.InvokeAsync(action);

    /// <summary>
    /// Runs a synchronous snapshot read on the UI thread and waits for it. Only safe because the caller is always
    /// the plugin's own thread, never the UI thread: the UI thread never blocks on a plugin, so this cannot deadlock.
    /// </summary>
    private static string OnUiSync(Func<string> action) =>
        UiDispatcher.Current.CheckAccess()
            ? action()
            : UiDispatcher.Current.InvokeAsync(action).GetAwaiter().GetResult();

    private static PluginReply OfNullable(string? value) => PluginReply.Of(value is null ? null : JsonValue.Create(value));

    private IClipboard ClipboardOrThrow() => Window.Clipboard ?? throw PluginApiException.Unsupported("The clipboard");

    // ---------------------------------------------------------------- toasts and progress

    private void Toast(PluginCall call)
    {
        var message = call.String("message") ?? "";
        var kind = ToastKindOf(call.String("kind"));
        var action = ToastActionOf(call);
        // persistent toasts stay until the user activates/closes them (or the plugin resets);
        // durationMs is an explicit positive timeout clamped to safe bounds.
        var persistent = call.Bool("persistent");
        var rawDurationMs = CallDurationMs(call, "durationMs");
        var duration = ResolveToastDuration(persistent, rawDurationMs);
        var id = ResolveToastId(call.Plugin.Id, call.String("id"));
        var plugin = call.Plugin;
        UiDispatcher.Current.Post(() => TrackShownToast(plugin, ShowToast(plugin, message, null, kind, action, duration, id), persistent, id));
    }

    private void ShowNotification(PluginCall call)
    {
        var plugin = call.Plugin;
        var action = ToastActionOf(call);
        if (action is null && call.String("handler") is { } handler)
        {
            action = new ToastAction(PluginText.Get("打开", "Open"), () => _ = PluginWorkbench.InvokeQuietlyAsync(plugin, handler, []));
        }
        var rawDurationMs = CallDurationMs(call, "duration");
        var duration = ResolveNotificationDuration(rawDurationMs);
        var persistent = duration == Timeout.InfiniteTimeSpan;
        var id = ResolveToastId(plugin.Id, call.String("id"));
        var shownId = ShowToast(
            plugin,
            call.String("title") ?? PluginWorkbench.NameOf(plugin),
            call.String("body"),
            ToastKindOf(call.String("kind")),
            action,
            duration,
            id);
        TrackShownToast(plugin, shownId, persistent, id);
    }

    private void DismissNotification(PluginCall call)
    {
        var id = ResolveToastId(call.Plugin.Id, call.String("id")) ?? throw PluginApiException.Invalid("\"id\" is required.");
        UntrackPluginToast(call.Plugin.Id, id);
        DismissToast(id);
    }

    private static double? CallDurationMs(PluginCall call, string name) =>
        call[name] is JsonValue value && value.TryGetValue<double>(out var parsed) ? parsed : null;

    private static ToastKind ToastKindOf(string? kind) => kind switch
    {
        "success" => ToastKind.Success,
        "warning" => ToastKind.Warning,
        "error" or "danger" => ToastKind.Error,
        _ => ToastKind.Info,
    };

    private ToastAction? ToastActionOf(PluginCall call)
    {
        if (call["actions"] is not JsonArray { Count: > 0 } actions || actions[0] is not JsonObject first) return null;
        var label = first["label"]?.GetValue<string>() ?? "OK";
        var command = first["command"]?.GetValue<string>();
        var handler = first["handler"]?.GetValue<string>();
        var actionPlugin = call.Plugin;
        return new ToastAction(label, () =>
        {
            if (handler is not null) _ = PluginWorkbench.InvokeQuietlyAsync(actionPlugin, handler, []);
            else if (command is not null) Workbench.ExecuteCommand(actionPlugin, command, []);
        });
    }

    private void TrackShownToast(PluginHost plugin, string? shownId, bool persistent, string? requestedId)
    {
        if (shownId is null || (!persistent && requestedId is null)) return;
        var evicted = TrackPluginToast(plugin.Id, shownId, persistent);
        if (evicted is not null)
        {
            foreach (var oldId in evicted) DismissToast(oldId);
        }
    }

    internal static TimeSpan? ResolveToastDuration(bool persistent, double? rawDurationMs)
    {
        if (persistent) return Timeout.InfiniteTimeSpan;
        if (rawDurationMs is not { } ms || !double.IsFinite(ms) || ms <= 0) return null;
        return TimeSpan.FromMilliseconds(Math.Clamp(ms, MinToastDurationMs, MaxToastDurationMs));
    }

    internal static TimeSpan? ResolveNotificationDuration(double? rawDurationMs)
    {
        if (rawDurationMs is not { } ms || !double.IsFinite(ms) || ms < 0) return null;
        if (ms == 0) return Timeout.InfiniteTimeSpan;
        return TimeSpan.FromMilliseconds(Math.Clamp(ms, MinToastDurationMs, MaxToastDurationMs));
    }

    internal static string? ResolveToastId(string pluginId, string? rawId)
    {
        var trimmed = rawId?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : $"plugin-toast:{pluginId}:{trimmed}";
    }

    private List<string>? TrackPluginToast(string pluginId, string toastId, bool persistent)
    {
        List<string>? evicted = null;
        lock (_pluginToastsGate)
        {
            if (!_pluginToasts.TryGetValue(pluginId, out var entries))
            {
                entries = [];
                _pluginToasts[pluginId] = entries;
            }
            entries.RemoveAll(e => string.Equals(e.ToastId, toastId, StringComparison.Ordinal));
            entries.Add((toastId, persistent));

            if (persistent)
            {
                while (entries.Count(e => e.Persistent) > MaxPersistentToastsPerPlugin)
                {
                    var idx = entries.FindIndex(e => e.Persistent);
                    if (idx < 0) break;
                    (evicted ??= []).Add(entries[idx].ToastId);
                    entries.RemoveAt(idx);
                }
            }
            while (entries.Count > MaxTrackedToastsPerPlugin)
            {
                (evicted ??= []).Add(entries[0].ToastId);
                entries.RemoveAt(0);
            }
        }
        return evicted;
    }

    private void UntrackPluginToast(string pluginId, string toastId)
    {
        lock (_pluginToastsGate)
        {
            if (!_pluginToasts.TryGetValue(pluginId, out var entries)) return;
            entries.RemoveAll(e => string.Equals(e.ToastId, toastId, StringComparison.Ordinal));
            if (entries.Count == 0) _pluginToasts.Remove(pluginId);
        }
    }

    private string? ShowToast(PluginHost plugin, string title, string? description, ToastKind kind, ToastAction? action, TimeSpan? duration = null, string? id = null)
    {
        if (services.GetRequiredService<IWindowAccessor>().Window is not { } window) return null;
        // The plugin's name goes under the message: a toast must always say who sent it (design 05 §6).
        var source = PluginWorkbench.NameOf(plugin);
        var formatted = PluginToastBody.FormatToast(title, description, source);
        if (formatted.IsLong)
        {
            // A long message would grow the toast past the bottom of the screen (Arc measures it at infinite height):
            // show a preview with a way into the full text, which opens in a scrollable dialog (#322).
            var pluginAction = action;
            var viewAll = new ToastAction(
                PluginText.Get("查看全部", "View all"),
                toastId => _ = ShowLongToastBodyAsync(plugin, formatted.DialogTitle, formatted.DialogBody, pluginAction, toastId));
            return TKCode.Arc.Toast.Show(
                window,
                formatted.ToastTitle,
                kind,
                formatted.ToastDescription,
                viewAll,
                duration ?? TimeSpan.FromSeconds(12),
                id!);
        }
        return TKCode.Arc.Toast.Show(window, formatted.ToastTitle, kind, formatted.ToastDescription, action!, duration, id!);
    }

    /// <summary>Shows the full body of a notification that did not fit its toast, and runs the plugin's action if the person chose it.</summary>
    private async Task ShowLongToastBodyAsync(PluginHost plugin, string title, string body, ToastAction? pluginAction, string toastId)
    {
        try
        {
            var dialogs = services.GetRequiredService<IDialogService>();
            if (await dialogs.ShowLongTextAsync(title, body, pluginAction?.Label))
            {
                pluginAction?.Invoke(toastId);
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // The notification is already delivered as a toast preview; a dialog that cannot open must not crash the plugin call.
            plugin.Write(PluginLogLevel.Warn, $"Failed to open full notification dialog: {e.Message}");
        }
    }

    private void DismissToast(string id)
    {
        if (services.GetRequiredService<IWindowAccessor>().Window is { } window) TKCode.Arc.Toast.Dismiss(window, id);
    }

    private void ProgressStart(PluginCall call)
    {
        var id = call.RequiredString("id");
        var plugin = call.Plugin;
        var title = call.String("title") ?? PluginWorkbench.NameOf(plugin);
        var cancel = call.Bool("cancellable")
            ? new ToastAction(PluginText.Get("取消", "Cancel"), () => plugin.Emit("ui.progress.cancel", null, a => a?["id"]?.GetValue<string>() == id))
            : null;
        var toastId = $"plugin-progress:{plugin.Id}:{id}";
        _progress[(plugin.Id, id)] = toastId;
        UiDispatcher.Current.Post(() => ShowToast(plugin, title, null, ToastKind.Loading, cancel, TimeSpan.FromDays(1), toastId));
    }

    private void ProgressReport(PluginCall call)
    {
        if (!_progress.TryGetValue((call.Plugin.Id, call.RequiredString("id")), out var toastId)) return;
        var value = call["value"] is JsonValue v && v.TryGetValue<double>(out var d) ? d : (double?)null;
        var message = call.String("message");
        var text = (value, message) switch
        {
            ({ } p, { } m) => $"{m} · {Math.Clamp(p, 0, 1):P0}",
            ({ } p, null) => $"{Math.Clamp(p, 0, 1):P0}",
            (null, { } m) => m,
            _ => null,
        };
        if (text is null) return;
        UiDispatcher.Current.Post(() =>
        {
            if (services.GetRequiredService<IWindowAccessor>().Window is { } window)
            {
                TKCode.Arc.Toast.Update(window, toastId, new ToastUpdate { Description = $"{text}\n{PluginWorkbench.NameOf(call.Plugin)}" });
            }
        });
    }

    private void ProgressEnd(PluginCall call)
    {
        if (_progress.TryRemove((call.Plugin.Id, call.RequiredString("id")), out var toastId)) UiDispatcher.Current.Post(() => DismissToast(toastId));
    }

    // ---------------------------------------------------------------- dialogs

    private async Task<PluginReply> ConfirmAsync(PluginCall call)
    {
        var title = call.String("title") ?? call.String("message") ?? "";
        var description = call.String("description") ?? call.String("detail") ?? (call.String("title") is null ? null : call.String("message")) ?? "";
        var confirm = call.String("confirmLabel") ?? call.String("confirmText") ?? PluginText.Get("确定", "OK");
        var cancel = call.String("cancelLabel") ?? call.String("cancelText") ?? PluginText.Get("取消", "Cancel");
        var danger = call.Bool("danger") || call.Bool("isDanger");
        var accepted = await Dialog.ConfirmAsync(Window, title, Signed(description, call.Plugin), confirm, cancel, danger);
        return PluginReply.Of(accepted);
    }

    /// <summary>Dialog descriptions name the plugin, so a plugin cannot pass for Octopus itself.</summary>
    private static string Signed(string description, PluginHost plugin) =>
        description.Length == 0 ? $"— {PluginWorkbench.NameOf(plugin)}" : $"{description}\n\n— {PluginWorkbench.NameOf(plugin)}";

    private async Task<PluginReply> PromptAsync(PluginCall call)
    {
        FieldTextBox field = call.Bool("password") ? new PasswordField() : new Input();
        field.Text = call.String("value") ?? "";
        field.Placeholder = call.String("placeholder");
        field.Label = call.String("label");
        field.IsLabelVisible = call.String("label") is not null;
        field.MinWidth = 360;
        var ok = new DialogAction(call.String("confirmLabel") ?? PluginText.Get("确定", "OK"), true, ButtonVariant.Primary);
        var cancel = new DialogAction(PluginText.Get("取消", "Cancel"), false, ButtonVariant.Secondary);
        field.AttachedToVisualTree += (_, _) => UiDispatcher.Current.Post(() => field.Focus(), UiDispatchPriority.Input);
        var dialog = new Dialog
        {
            Title = call.String("title") ?? "",
            Description = Signed(call.String("description") ?? "", call.Plugin),
            Content = field,
        };
        dialog.Actions = Dialog.BuildActions([cancel, ok]);
        field.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) dialog.Close(true);
        };
        var result = await dialog.ShowAsync(Window);
        return result is true ? PluginReply.Of(field.Text ?? "") : PluginReply.Of((JsonNode?)null);
    }

    private sealed record PickRow(string Id, string Label, string? Description);

    private async Task<PluginReply> PickAsync(PluginCall call)
    {
        var rows = (call["items"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(i => new PickRow(i["id"]?.ToString() ?? "", i["label"]?.ToString() ?? i["id"]?.ToString() ?? "", i["description"]?.ToString()))
            .Take(5000).ToList();
        var search = new SearchField { Placeholder = call.String("placeholder") ?? PluginText.Get("搜索", "Search") };
        var list = new ListBox
        {
            Height = 320,
            MinWidth = 420,
            ItemsSource = rows,
            ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<PickRow>((row, _) => row is null ? new Panel() : new StackPanel
            {
                Spacing = 1,
                Margin = new Thickness(2, 3),
                Children =
                {
                    new TextBlock { Text = row.Label },
                    new TextBlock { Text = row.Description, IsVisible = row.Description is not null, FontSize = 11, Opacity = 0.7 },
                },
            }, supportsRecycling: true),
        };
        list.Classes.Add("plugin-list");
        var dialog = new Dialog
        {
            Title = call.String("title") ?? "",
            Description = Signed("", call.Plugin),
            Content = new StackPanel { Spacing = 8, Children = { search, list } },
        };
        dialog.Actions = Dialog.BuildActions([new DialogAction(PluginText.Get("取消", "Cancel"), null, ButtonVariant.Secondary)]);
        search.TextChanged += (_, _) =>
        {
            var q = search.Text?.Trim() ?? "";
            list.ItemsSource = q.Length == 0 ? rows : rows.Where(r => r.Label.Contains(q, StringComparison.OrdinalIgnoreCase) || (r.Description?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)).ToList();
            list.SelectedIndex = 0;
        };
        search.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && list.SelectedItem is PickRow row) dialog.Close(row.Id);
            else if (e.Key == Key.Down) list.SelectedIndex = Math.Min(list.SelectedIndex + 1, list.ItemCount - 1);
            else if (e.Key == Key.Up) list.SelectedIndex = Math.Max(list.SelectedIndex - 1, 0);
        };
        list.DoubleTapped += (_, _) =>
        {
            if (list.SelectedItem is PickRow row) dialog.Close(row.Id);
        };
        search.AttachedToVisualTree += (_, _) => UiDispatcher.Current.Post(() => search.Focus(), UiDispatchPriority.Input);
        var result = await dialog.ShowAsync(Window);
        return PluginReply.Of(result as string is { } id ? JsonValue.Create(id) : null);
    }

    /// <summary>
    /// The system pickers. What the user picks is something they chose to hand over: the path becomes readable (and
    /// for a save location writable) by the plugin from then on (design/plugins/04-权限与文件系统.md §3.5).
    /// </summary>
    private async Task<PluginReply> PickStorageAsync(PluginCall call, bool folder, bool save)
    {
        var storage = Window.StorageProvider;
        var title = call.String("title");
        string? path;
        if (save)
        {
            var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions { Title = title, SuggestedFileName = call.String("defaultName") });
            path = file?.TryGetLocalPath();
        }
        else if (folder)
        {
            var picked = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
            path = picked.FirstOrDefault()?.TryGetLocalPath();
        }
        else
        {
            var filters = (call["filters"] as JsonArray ?? []).OfType<JsonObject>()
                .Select(f => new FilePickerFileType(f["name"]?.ToString() ?? "") { Patterns = (f["extensions"] as JsonArray ?? []).Select(e => "*." + e?.ToString().TrimStart('.')).ToList() })
                .ToList();
            var picked = await storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title, AllowMultiple = false, FileTypeFilter = filters.Count > 0 ? filters : null });
            path = picked.FirstOrDefault()?.TryGetLocalPath();
        }
        if (path is null) return PluginReply.Of((JsonNode?)null);
        services.GetService<IPickedPathGrants>()?.Grant(call.Plugin, path, folder, writable: save);
        return PluginReply.Of(path);
    }

    /// <summary>
    /// <c>fs.requestAccess</c>: the plugin says why it wants a file or folder; the person is told (with the plugin's
    /// name and whether it would also write), then picks one, or not. The pick is the grant, as for the pickers.
    /// </summary>
    private async Task<PluginReply> RequestAccessAsync(PluginCall call)
    {
        var folder = call.RequiredString("kind") switch
        {
            "folder" => true,
            "file" => false,
            _ => throw PluginApiException.Invalid("\"kind\" is \"file\" or \"folder\"."),
        };
        var writable = call.String("access") switch
        {
            null or "read" => false,
            "readwrite" => true,
            _ => throw PluginApiException.Invalid("\"access\" is \"read\" or \"readwrite\"."),
        };
        var reason = call.RequiredString("reason");
        var name = PluginWorkbench.NameOf(call.Plugin);
        var title = folder
            ? PluginText.Get($"{name} 想访问一个文件夹", $"{name} asks for a folder")
            : PluginText.Get($"{name} 想访问一个文件", $"{name} asks for a file");
        var what = writable
            ? PluginText.Get("它将可以读取和修改你选的内容。", "It will be able to read and change what you pick.")
            : PluginText.Get("它将可以读取你选的内容。", "It will be able to read what you pick.");
        var accepted = await Dialog.ConfirmAsync(Window, title, Signed($"{reason}\n\n{what}", call.Plugin),
            PluginText.Get("选择…", "Choose…"), PluginText.Get("取消", "Cancel"), writable);
        if (!accepted) return PluginReply.Of((JsonNode?)null);

        var storage = Window.StorageProvider;
        var path = folder
            ? (await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false })).FirstOrDefault()?.TryGetLocalPath()
            : (await storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title, AllowMultiple = false })).FirstOrDefault()?.TryGetLocalPath();
        if (path is null) return PluginReply.Of((JsonNode?)null);
        services.GetService<IPickedPathGrants>()?.Grant(call.Plugin, path, folder, writable);
        return PluginReply.Of(new JsonObject
        {
            ["kind"] = "picked",
            ["root"] = path,
            ["access"] = writable ? "readwrite" : "read",
        });
    }

    internal const double DialogMinWidth = 320d;
    internal const double DialogMaxWidth = 1600d;
    internal const double DialogMinHeight = 240d;
    internal const double DialogMaxHeight = 1600d;
    internal const double DialogDefaultMaxHeight = 640d;

    internal readonly record struct DialogSizing(
        ControlSize Size,
        DialogSurfaceTokenKind WidthToken,
        double? PanelWidth,
        double? Height,
        double MaxHeight);

    internal static DialogSizing ResolveDialogSizing(
        string? sizeName,
        double? requestedWidth,
        double? requestedHeight,
        double? requestedMaxHeight)
    {
        var size = sizeName switch
        {
            "sm" => ControlSize.Small,
            "lg" => ControlSize.Large,
            _ => ControlSize.Medium,
        };
        var widthToken = size switch
        {
            ControlSize.Small => DialogSurfaceTokenKind.PanelWidthSM,
            ControlSize.Large => DialogSurfaceTokenKind.PanelWidthLG,
            _ => DialogSurfaceTokenKind.PanelWidthMD,
        };

        double? panelWidth = requestedWidth is { } w && double.IsFinite(w) && w > 0
            ? Math.Clamp(w, DialogMinWidth, DialogMaxWidth)
            : null;
        double? height = requestedHeight is { } h && double.IsFinite(h) && h > 0
            ? Math.Clamp(h, DialogMinHeight, DialogMaxHeight)
            : null;
        var hasMaxHeight = requestedMaxHeight is { } mh && double.IsFinite(mh) && mh > 0;
        var maxHeight = hasMaxHeight
            ? Math.Clamp(requestedMaxHeight!.Value, DialogMinHeight, DialogMaxHeight)
            : height is { } explicitHeight
                ? Math.Max(DialogDefaultMaxHeight, explicitHeight)
                : DialogDefaultMaxHeight;

        if (height is { } resolvedHeight && resolvedHeight > maxHeight)
        {
            height = maxHeight;
        }

        return new DialogSizing(size, widthToken, panelWidth, height, maxHeight);
    }

    internal static double? TryReadPositiveDouble(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<JsonElement>(out var el))
        {
            return el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var parsed) && double.IsFinite(parsed) && parsed > 0
                ? parsed
                : null;
        }
        if (value.TryGetValue<double>(out var d)) return double.IsFinite(d) && d > 0 ? d : null;
        if (value.TryGetValue<long>(out var l)) return l > 0 ? l : null;
        if (value.TryGetValue<int>(out var i)) return i > 0 ? i : null;
        if (value.TryGetValue<float>(out var f)) return float.IsFinite(f) && f > 0 ? f : null;
        if (value.TryGetValue<decimal>(out var m)) return m > 0 ? (double)m : null;
        return null;
    }

    private async Task<PluginReply> ShowDialogAsync(PluginCall call)
    {
        var plugin = call.Plugin;
        var instanceId = call.RequiredString("instanceId");
        var renderer = new UiRenderer(Workbench.SinkFor(plugin, instanceId), plugin.Package.Directory, () => plugin.Grants.Has("net") ? plugin.Grants.Details("net") : []);
        var sizing = ResolveDialogSizing(
            call.String("size"),
            TryReadPositiveDouble(call["width"]),
            TryReadPositiveDouble(call["height"]),
            TryReadPositiveDouble(call["maxHeight"]));

        // The dialog's own panel sets the width (its size token); a plugin requesting width overrides that token,
        // while height sets an explicit content height and maxHeight caps flexible content growth.
        var host = new Border
        {
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            MaxHeight = sizing.MaxHeight,
        };
        if (sizing.Height is { } explicitHeight)
        {
            host.Height = explicitHeight;
        }
        var surface = new DialogSurface(renderer, host);
        surface.Update(Take(call, "tree"));
        var dialog = new Dialog
        {
            Title = call.String("title") ?? "",
            Description = Signed("", plugin),
            Content = host,
            Size = sizing.Size,
        };
        if (sizing.PanelWidth is { } panelWidth)
        {
            dialog.Resources[DialogSurfaceTokens.Key(sizing.WidthToken)] = panelWidth;
        }
        _dialogs[(plugin.Id, instanceId)] = dialog;
        Workbench.Attach(plugin.Id, instanceId, surface);
        try
        {
            await dialog.ShowAsync(Window);
        }
        finally
        {
            _dialogs.TryRemove((plugin.Id, instanceId), out _);
            Workbench.Detach(plugin.Id, instanceId, surface);
        }
        return PluginReply.Of((JsonNode?)null);
    }

    private sealed class DialogSurface(UiRenderer renderer, Border host) : IPluginSurface
    {
        private Control? _rendered;

        public void Update(JsonNode? tree)
        {
            _rendered = renderer.Render(tree, _rendered);
            if (!ReferenceEquals(host.Child, _rendered)) host.Child = _rendered;
        }
    }

    // ---------------------------------------------------------------- workspace

    private static JsonObject Describe(ProjectItem item, Project project) => new()
    {
        ["id"] = item.Id,
        ["projectId"] = project.Id,
        ["kind"] = item.Kind.ToString().ToLowerInvariant(),
        ["title"] = item.DisplayTitle,
        ["agentId"] = item.AgentId,
        ["viewId"] = item.ViewId,
        ["path"] = item.FilePath,
        ["active"] = project.ActiveItemId == item.Id,
    };

    public static JsonObject? DescribeActive(Project? project) =>
        project?.Items.FirstOrDefault(i => i.Id == project.ActiveItemId) is { } item ? Describe(item, project) : null;

    private PluginReply WorkspaceItems(PluginCall call)
    {
        call.Plugin.Grants.Require("projects");
        var id = call.String("projectId");
        var project = id is null ? Projects.Current : Projects.Projects.FirstOrDefault(p => p.Id == id);
        var list = new JsonArray();
        foreach (var item in project?.Items ?? []) list.Add((JsonNode)Describe(item, project!));
        return PluginReply.Of(list);
    }

    private PluginReply OpenView(PluginCall call)
    {
        var viewId = call.RequiredString("viewId");
        var view = call.Plugin.Manifest.Contributes.Views.FirstOrDefault(v => v.Id == viewId)
            ?? throw PluginApiException.Invalid($"\"{viewId}\" is not a view of {call.Plugin.Id}.");
        var item = Workbench.OpenView(call.Plugin, view, call["state"]?.DeepClone(), call.String("title"));
        return OfNullable(item?.Id);
    }

    private PluginReply OpenFile(PluginCall call)
    {
        call.Plugin.Grants.Require("workspace");
        var path = call.RequiredString("path");
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path)) throw new PluginApiException("NotFound", $"{path} does not exist.") { Path = path };
        var line = call.Long("line") is { } l and >= 1 ? (int?)Math.Min(l, int.MaxValue) : null;
        var column = call.Long("column") is { } c and >= 1 ? (int?)Math.Min(c, int.MaxValue) : null;
        var length = call.Long("length") is { } len and >= 1 ? (int?)Math.Min(len, int.MaxValue) : null;
        var opener = services.GetRequiredService<IItemOpener>();
        var item = line is not null
            ? opener.OpenFile(path, line, column, length)
            : opener.OpenFile(path);
        return OfNullable(item?.Id);
    }

    private PluginReply Activate(PluginCall call)
    {
        call.Plugin.Grants.Require("workspace");
        var item = Projects.FindItem(call.RequiredString("itemId")) ?? throw new PluginApiException("NotFound", "No such tab.");
        Projects.ActivateItem(item.Id);
        return PluginReply.Empty;
    }

    /// <summary>A plugin closes only its own view tabs: a terminal or an agent is the user's to end.</summary>
    private async Task<PluginReply> CloseAsync(PluginCall call)
    {
        var item = Projects.FindItem(call.RequiredString("itemId")) ?? throw new PluginApiException("NotFound", "No such tab.");
        if (item.Kind != ProjectItemKind.Plugin || !call.Plugin.Manifest.Contributes.Views.Any(v => v.Id == item.ViewId))
        {
            throw PluginApiException.Denied("workspace", canRequest: false);
        }
        await services.GetRequiredService<Workspace.IWorkspaceCommands>().CloseItemAsync(item.Id);
        return PluginReply.Empty;
    }

    private async Task<PluginReply> SerializeAgentLaunchAsync(
        PluginCall call,
        Func<PluginCall, Task<PluginReply>> launch,
        CancellationToken ct)
    {
        await _agentLaunchGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var reply = await OnUi(() => launch(call)).ConfigureAwait(false);
            // Let the UI thread flush the newly added tab's view creation before resolving the plugin promise.
            var flushed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            UiDispatcher.Current.Post(() => flushed.TrySetResult(), UiDispatchPriority.Loaded);
            await flushed.Task.ConfigureAwait(false);
            return reply;
        }
        finally
        {
            _agentLaunchGate.Release();
        }
    }

    private async Task<PluginReply> LaunchAgentAsync(PluginCall call)
    {
        var agentId = call.RequiredString("agentId");
        var project = Projects.Current;
        var workingDirectory = PluginWorkingDirectoryPolicy.ResolveAgentLaunchWorkingDirectory(
            project,
            call.String("workingDirectory"));
        var options = new AgentLaunchOptions
        {
            Model = call.String("model"),
            Effort = call.String("effort"),
            Prompt = call.String("prompt"),
        };
        // A project on another computer starts the agent there and has no local item to return, which used to
        // surface as "the agent is not available or no project is open" after the run had already started.
        // Create the item and wait for it; the mirrored item is the id the plugin gets back.
        if (project is { } remote && ProjectLocation.IsOnRemoteHost(remote)
            && services.GetService<RemoteProjects>() is { } remoteProjects)
        {
            ProjectItem? created;
            try
            {
                created = await remoteProjects.CreateItemAsync(remote, agentId, options).ConfigureAwait(false);
            }
            catch (Octopus.Remote.Protocol.RemoteException ex)
            {
                throw new PluginApiException("Unavailable", ex.Message);
            }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException)
            {
                throw new PluginApiException("Unavailable", ex.Message);
            }
            if (created is null)
            {
                throw new PluginApiException("NotFound", "The agent could not be started on that computer.");
            }
            return PluginReply.Of(created.Id);
        }
        var item = services.GetRequiredService<IItemOpener>().OpenAgent(agentId, options, workingDirectory: workingDirectory)
            ?? throw new PluginApiException("NotFound", "The agent is not available or no project is open.");
        return PluginReply.Of(item.Id);
    }

    private static AgentSurface RequiredSurface(PluginCall call) => call.String("surface") switch
    {
        "gui" => AgentSurface.Gui,
        "terminal" => AgentSurface.Terminal,
        null => throw PluginApiException.Invalid("\"surface\" is required and must be \"gui\" or \"terminal\"."),
        _ => throw PluginApiException.Invalid("\"surface\" must be \"gui\" or \"terminal\"."),
    };

    private ProjectWorkspace? ActiveLaunchWorkspace(Project project)
    {
        if (project.ActiveItemId is { } activeId
            && project.Items.FirstOrDefault(i => i.Id == activeId)?.WorkspaceId is { Length: > 0 } workspaceId)
        {
            return Projects.FindWorkspace(project, workspaceId);
        }
        return null;
    }

    private ProjectWorkspace? ResolveLaunchWorkspace(Project project, string? workingDirectory)
    {
        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            var comparer = services.GetService<PathComparer>() ?? new PathComparer(!OperatingSystem.IsLinux());
            return project.Workspaces.FirstOrDefault(w => !w.IsOnOtherDevice() && comparer.Equals(w.Path, workingDirectory));
        }
        return ActiveLaunchWorkspace(project);
    }

    private PluginReply LaunchAgentOnSurface(PluginCall call)
    {
        var agentId = call.RequiredString("agentId");
        var surface = RequiredSurface(call);
        var project = Projects.Current
            ?? throw new PluginApiException("NotFound", "No project is open.");
        if (!ProjectLocation.IsOnThisComputer(project))
        {
            throw new PluginApiException("Unsupported", "Explicit agent surface launches are supported only in projects on this computer.");
        }
        var workingDirectory = PluginWorkingDirectoryPolicy.ResolveAgentLaunchWorkingDirectory(
            project,
            call.String("workingDirectory"));
        var definition = services.GetRequiredService<IAgentCatalog>().Find(agentId)
            ?? throw new PluginApiException("NotFound", $"The agent \"{agentId}\" is not available.");
        var workspace = ResolveLaunchWorkspace(project, workingDirectory);
        var sandboxes = services.GetService<ISandboxManager>();
        var sandboxed = sandboxes?.IsSandboxed(project, workspace) == true;
        var acpAvailable = !sandboxed || sandboxes!.SupportsAcpStdio(project, workspace);
        var resolved = AgentSurfaceResolver.Resolve(definition, services.GetRequiredService<ISettingsStore>().Current.Agents, surface, acpAvailable);
        if (resolved != surface)
        {
            throw new PluginApiException("Unsupported", $"The \"{surface.ToString().ToLowerInvariant()}\" surface is not supported for {agentId} here.");
        }

        var options = new AgentLaunchOptions
        {
            Model = call.String("model"),
            Effort = call.String("effort"),
            Prompt = call.String("prompt"),
            Surface = surface,
        };
        var item = services.GetRequiredService<IItemOpener>().OpenAgent(agentId, options, workingDirectory: workingDirectory)
            ?? throw new PluginApiException("NotFound", "The agent is not available or no project is open.");
        return PluginReply.Of(item.Id);
    }

    // ---------------------------------------------------------------- session drafts

    private async Task<PluginReply> AppendSessionDraftAsync(PluginCall call, CancellationToken ct)
    {
        call.Plugin.Grants.Require("agents.sessions.draft");

        var itemId = call.String("itemId");
        var targetPolicy = call.String("targetPolicy") ?? "active";
        if (targetPolicy is not ("active" or "mostRecent"))
        {
            throw PluginApiException.Invalid($"\"targetPolicy\" must be \"active\" or \"mostRecent\", not \"{targetPolicy}\".");
        }
        var focus = call.Bool("focus");
        var text = SessionDraftValidator.ValidateDraftText(call.String("text"));
        var attachments = await ParseDraftAttachmentsAsync(call, ct).ConfigureAwait(false);

        if (string.IsNullOrEmpty(text) && attachments.Count == 0)
        {
            throw PluginApiException.Invalid("sessions.appendDraft requires non-empty \"text\" or at least one attachment.");
        }

        return await OnUi(() =>
        {
            if (PluginAgents is null)
            {
                throw new PluginApiException("Unavailable", "Agent session bridge is not available.");
            }
            var result = PluginAgents.AppendDraft(itemId, targetPolicy, text, attachments, focus);
            return Task.FromResult(PluginReply.Of(result));
        }).ConfigureAwait(false);
    }

    private async Task<List<AcpPromptAttachment>> ParseDraftAttachmentsAsync(PluginCall call, CancellationToken ct)
    {
        var result = new List<AcpPromptAttachment>();
        var rawAttachments = call["attachments"];
        if (rawAttachments is null) return result;
        if (rawAttachments is not JsonArray array)
        {
            throw PluginApiException.Invalid("\"attachments\" must be an array.");
        }
        if (array.Count > SessionDraftValidator.MaxAttachmentsPerCall)
        {
            throw new PluginApiException("LimitExceeded", $"At most {SessionDraftValidator.MaxAttachmentsPerCall} attachments can be appended per call.");
        }

        foreach (var node in array)
        {
            if (node is not JsonObject obj)
            {
                throw PluginApiException.Invalid("Each draft attachment must be an object.");
            }
            var kind = JsonString(obj, "kind");
            switch (kind)
            {
                case "image":
                    result.Add(await ParseDraftImageAsync(call.Plugin, obj, ct).ConfigureAwait(false));
                    break;
                case "context":
                    result.Add(SessionDraftValidator.ValidateContextAttachment(
                        JsonString(obj, "label"),
                        JsonString(obj, "text"),
                        JsonString(obj, "source"),
                        JsonString(obj, "mimeType"),
                        JsonString(obj, "badge")));
                    break;
                default:
                    throw PluginApiException.Invalid($"Unsupported attachment kind \"{kind}\"; use \"image\" or \"context\".");
            }
        }
        return result;
    }

    private async Task<AcpPromptAttachment> ParseDraftImageAsync(PluginHost plugin, JsonObject obj, CancellationToken ct)
    {
        var rawPath = JsonString(obj, "path");
        var rawBase64 = JsonString(obj, "base64");
        if (!string.IsNullOrWhiteSpace(rawPath) && !string.IsNullOrWhiteSpace(rawBase64))
        {
            throw PluginApiException.Invalid("Image attachment cannot specify both \"path\" and \"bytes\"/\"base64\".");
        }

        byte[] bytes;
        if (!string.IsNullOrWhiteSpace(rawPath))
        {
            bytes = await ReadPluginImageFileAsync(plugin, rawPath, ct).ConfigureAwait(false);
        }
        else if (!string.IsNullOrWhiteSpace(rawBase64))
        {
            var estimatedBytes = (long)(rawBase64.Length / 4) * 3;
            if (estimatedBytes > SessionDraftValidator.MaxImageBytes + 3)
            {
                throw new PluginApiException("TooLarge", $"Image attachment exceeds the {SessionDraftValidator.MaxImageBytes} byte limit.");
            }
            try
            {
                bytes = Convert.FromBase64String(rawBase64);
            }
            catch (FormatException)
            {
                throw PluginApiException.Invalid("Image attachment \"base64\" is not valid Base64.");
            }
        }
        else
        {
            throw PluginApiException.Invalid("Image attachment requires either \"path\" or \"bytes\"/\"base64\".");
        }

        string? contextText = null;
        string? contextSource = null;
        string? contextBadge = null;
        if (obj["context"] is { } contextNode)
        {
            if (contextNode is not JsonObject ctxObj)
            {
                throw PluginApiException.Invalid("Image attachment \"context\" must be an object.");
            }
            contextText = JsonString(ctxObj, "text");
            contextSource = JsonString(ctxObj, "source");
            contextBadge = JsonString(ctxObj, "badge");
        }

        return SessionDraftValidator.ValidateImageAttachment(
            bytes,
            JsonString(obj, "mimeType"),
            JsonString(obj, "label"),
            contextText,
            contextSource,
            contextBadge);
    }

    private async Task<byte[]> ReadPluginImageFileAsync(PluginHost plugin, string rawPath, CancellationToken ct)
    {
        string resolvedPath;
        if (services.GetService<FsModule>() is { } fs)
        {
            resolvedPath = fs.ResolveReadablePath(plugin, rawPath, "sessions.appendDraft");
        }
        else
        {
            resolvedPath = ResolvePluginDataFileFallback(plugin, rawPath);
        }

        if (!File.Exists(resolvedPath))
        {
            throw new PluginApiException("NotFound", $"Image file \"{rawPath}\" does not exist.") { Path = rawPath };
        }

        var info = new FileInfo(resolvedPath);
        if (info.Length > SessionDraftValidator.MaxImageBytes)
        {
            throw new PluginApiException("TooLarge", $"Image file ({info.Length} bytes) exceeds the {SessionDraftValidator.MaxImageBytes} byte limit.") { Path = rawPath };
        }

        await using var stream = new FileStream(resolvedPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var buffer = new MemoryStream((int)Math.Min(info.Length, SessionDraftValidator.MaxImageBytes));
        var chunk = new byte[Math.Min(65536, SessionDraftValidator.MaxImageBytes)];
        var total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > SessionDraftValidator.MaxImageBytes)
            {
                throw new PluginApiException("TooLarge", $"Image file exceeds the {SessionDraftValidator.MaxImageBytes} byte limit.") { Path = rawPath };
            }
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static string ResolvePluginDataFileFallback(PluginHost plugin, string rawPath)
    {
        if (!Path.IsPathFullyQualified(rawPath))
        {
            throw PluginApiException.Invalid("Attachment \"path\" must be an absolute path.");
        }
        var dataRoot = Path.GetFullPath(Path.Combine(plugin.DataDirectory, "files"));
        var normalized = Path.GetFullPath(rawPath);
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var rootWithSep = dataRoot.EndsWith(Path.DirectorySeparatorChar) ? dataRoot : dataRoot + Path.DirectorySeparatorChar;
        if (!normalized.StartsWith(rootWithSep, comparison))
        {
            throw PluginApiException.Denied("fs", canRequest: true, path: rawPath);
        }
        if (File.Exists(normalized))
        {
            var finalTarget = new FileInfo(normalized).ResolveLinkTarget(returnFinalTarget: true)?.FullName;
            if (finalTarget is not null && !Path.GetFullPath(finalTarget).StartsWith(rootWithSep, comparison))
            {
                throw PluginApiException.Denied("fs", canRequest: false, path: rawPath);
            }
        }
        return normalized;
    }

    private static string? JsonString(JsonObject obj, string key) =>
        obj.TryGetPropertyValue(key, out var node) && node is JsonValue value && value.TryGetValue<string>(out var s) ? s : null;

    // ---------------------------------------------------------------- lifecycle events

    private void OnLifecycleEventRecorded(AgentLifecycleEvent ev)
    {
        if (_lifecycleEventListeners.IsEmpty) return;
        var payload = SerializeLifecycleEvent(ev);
        foreach (var target in _lifecycleEventListeners.Keys)
        {
            if (target.Grants.Has("agents.sessions.lifecycle"))
            {
                target.Emit("sessions.lifecycle", payload.DeepClone());
            }
        }
    }

    private static JsonObject SerializeLifecycleEvent(AgentLifecycleEvent ev)
    {
        var obj = new JsonObject
        {
            ["schemaVersion"] = ev.SchemaVersion,
            ["sequence"] = ev.Sequence,
            ["cursor"] = ev.Cursor,
            ["eventId"] = ev.EventId,
            ["occurredAt"] = ev.OccurredAt.ToUniversalTime().ToString("O"),
            ["projectId"] = ev.ProjectId,
            ["sessionId"] = ev.SessionId,
            ["agentId"] = ev.AgentId,
            ["surface"] = ev.Surface,
            ["kind"] = ev.Kind,
        };
        if (ev.TurnId is not null) obj["turnId"] = ev.TurnId;
        if (ev.WaitReason is not null) obj["waitReason"] = ev.WaitReason;
        if (ev.FailureKind is not null) obj["failureKind"] = ev.FailureKind;
        return obj;
    }

    private static JsonObject SerializeLifecycleSnapshot(LifecycleSessionSnapshot snapshot)
    {
        var obj = new JsonObject
        {
            ["projectId"] = snapshot.ProjectId,
            ["sessionId"] = snapshot.SessionId,
            ["agentId"] = snapshot.AgentId,
            ["surface"] = snapshot.Surface,
            ["state"] = snapshot.State,
            ["updatedAt"] = snapshot.UpdatedAt.ToUniversalTime().ToString("O"),
        };
        if (snapshot.TurnId is not null) obj["turnId"] = snapshot.TurnId;
        if (snapshot.WaitReason is not null) obj["waitReason"] = snapshot.WaitReason;
        return obj;
    }

    private static JsonObject SerializeLifecyclePage(LifecycleEventReadResult page)
    {
        var events = new JsonArray();
        foreach (var ev in page.Events)
        {
            events.Add((JsonNode)SerializeLifecycleEvent(ev));
        }

        var obj = new JsonObject
        {
            ["events"] = events,
            ["nextCursor"] = page.NextCursor,
            ["hasMore"] = page.HasMore,
            ["cursorExpired"] = page.CursorExpired,
            ["latestSequence"] = page.LatestSequence,
            ["retentionDays"] = page.RetentionDays,
        };
        if (page.OldestCursor is not null)
        {
            obj["oldestCursor"] = page.OldestCursor;
        }
        if (page.Reconciliation is not null)
        {
            var reconciliation = new JsonArray();
            foreach (var snapshot in page.Reconciliation)
            {
                reconciliation.Add((JsonNode)SerializeLifecycleSnapshot(snapshot));
            }
            obj["reconciliation"] = reconciliation;
        }
        return obj;
    }

    // ---------------------------------------------------------------- links

    /// <summary>https links to the hosts the manifest lists under <c>shell.open</c>, or any https link when it lists "https".</summary>
    private async Task<PluginReply> OpenExternalAsync(PluginCall call)
    {
        var grants = call.Plugin.Grants;
        grants.Require("shell.open");
        var text = call.String("target") ?? call.RequiredString("url");
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) || url.Scheme is not ("https" or "http" or "mailto"))
        {
            throw PluginApiException.Invalid("Only http, https and mailto links can be opened.");
        }
        var allowed = grants.Details("shell.open");
        var ok = allowed.Contains(url.Scheme, StringComparer.OrdinalIgnoreCase) || (url.Scheme != "mailto" && NetModule.HostAllowed(url.Host, allowed));
        if (!ok) throw PluginApiException.Denied($"shell.open:{url.Host}", canRequest: false);
        var launched = await Window.Launcher.LaunchUriAsync(url);
        return PluginReply.Of(launched);
    }

    // ---------------------------------------------------------------- settings

    private async Task<PluginReply> QueryLspAsync(PluginCall call, PluginLspQueryKind kind, CancellationToken cancellationToken)
    {
        var service = TextEditorService ?? throw PluginApiException.Unsupported("lsp");
        var line = call.Long("line") is { } l ? (int?)Math.Clamp(l, int.MinValue, int.MaxValue) : null;
        var column = call.Long("column") is { } c ? (int?)Math.Clamp(c, int.MinValue, int.MaxValue) : null;
        var includeDeclaration = call.Bool("includeDeclaration");
        var result = await service.FindLspLocationsAsync(
            call.Plugin,
            kind,
            call.String("editorId"),
            line,
            column,
            includeDeclaration,
            cancellationToken).ConfigureAwait(false);
        return PluginReply.Of(result);
    }

    /// <summary>The few settings a plugin may read (design 09 §settings): appearance and language, nothing personal.</summary>
    private JsonNode? SettingsValue(string key)
    {
        var settings = services.GetRequiredService<ISettingsStore>().Current;
        return key switch
        {
            "appearance.theme" => settings.Appearance.Theme,
            "appearance.language" => PluginText.Language,
            "terminal.fontFamily" => settings.Terminal.FontFamily,
            "terminal.fontSize" => settings.Terminal.FontSize,
            _ => throw PluginApiException.Invalid($"\"{key}\" is not a setting plugins can read."),
        };
    }
}

/// <summary>Turns a path the user picked for a plugin into a grant (implemented with the file access policy).</summary>
public interface IPickedPathGrants
{
    void Grant(PluginHost plugin, string path, bool folder, bool writable);
}
