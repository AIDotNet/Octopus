using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Octopus.App.Activity;
using Octopus.App.AwAUI.Platform;
using Octopus.Plugins.Runtime;
using Octopus.Storage;

namespace Octopus.App.AwAUI.Plugins.Live;

/// <summary>
/// Implements <see cref="IPluginApiModule"/> for all AwAUI workbench host modules:
/// <c>ui</c>, <c>views</c>, <c>statusBar</c>, <c>indicators</c>, <c>panels</c>, <c>sidebar</c>,
/// <c>themes</c>, <c>overlays</c>, <c>textEditor</c>, <c>document</c>, <c>webview</c>,
/// <c>decorations</c>, <c>slots</c>, <c>context</c>, <c>sessions</c>, <c>clipboard</c>,
/// <c>notifications</c>, <c>workspace</c>, <c>settings</c>, <c>layout</c>, <c>shell</c>, and <c>app</c>.
/// </summary>
public sealed class AwPluginWorkbenchApiModule : IPluginApiModule, IDisposable
{
    public const int MaxTrackedToastsPerPlugin = 12;

    private readonly ISettingsStore _settings;
    private readonly IPluginProjectContext _projects;
    private readonly ISessionTelemetryService? _telemetry;
    private readonly AwPlatformServices? _platformServices;
    private readonly AwPluginSurfaceHub _surfaces;
    private readonly AwPluginStatusBarHost _statusBar;
    private readonly AwPluginPanelsHost _panels;
    private readonly AwPluginViewsHost _views;
    private readonly AwPluginSidebarHost _sidebar;
    private readonly AwPluginSlotsHost _slots;
    private readonly AwPluginThemesHost _themes;
    private readonly AwPluginOverlaysHost _overlays;
    private readonly AwPluginTextEditorHost _textEditors;
    private readonly AwPluginCustomEditorHost _customEditors;
    private readonly AwPluginWebviewBridge _webviews;
    private readonly AwPluginContextStore _context;

    private readonly Lock _toastGate = new();
    private readonly List<AwPluginToastRecord> _toasts = [];
    private readonly List<AwPluginNotificationRecord> _notifications = [];
    private readonly ConcurrentDictionary<(string PluginId, string InstanceId), AwPluginDialogRecord> _dialogs = new();
    private readonly ConcurrentDictionary<(string PluginId, string ProgressId), AwPluginProgressRecord> _progress = new();
    private readonly ConcurrentDictionary<(string PluginId, string ItemId), AwPluginItemDecoration> _itemDecorations = new();
    private readonly ConcurrentDictionary<(string PluginId, string ProjectId), int> _projectBadges = new();
    private readonly ConcurrentDictionary<PluginHost, byte> _telemetryListeners = new();
    private readonly ConcurrentDictionary<PluginHost, byte> _layoutListeners = new();
    private readonly Lock _clipboardGate = new();
    private string _fallbackClipboard = string.Empty;
    private volatile JsonObject _appState = new();
    private volatile JsonObject? _activeWorkspaceItem;
    private bool _telemetryWired;
    private bool _disposed;

    public AwPluginWorkbenchApiModule(
        ISettingsStore settings,
        IPluginProjectContext projects,
        ISessionTelemetryService? telemetry,
        AwPlatformServices? platformServices,
        AwPluginSurfaceHub surfaces,
        AwPluginStatusBarHost statusBar,
        AwPluginPanelsHost panels,
        AwPluginViewsHost views,
        AwPluginSidebarHost sidebar,
        AwPluginSlotsHost slots,
        AwPluginThemesHost themes,
        AwPluginOverlaysHost overlays,
        AwPluginTextEditorHost textEditors,
        AwPluginCustomEditorHost customEditors,
        AwPluginWebviewBridge webviews,
        AwPluginContextStore context)
    {
        _settings = settings;
        _projects = projects;
        _telemetry = telemetry;
        _platformServices = platformServices;
        _surfaces = surfaces;
        _statusBar = statusBar;
        _panels = panels;
        _views = views;
        _sidebar = sidebar;
        _slots = slots;
        _themes = themes;
        _overlays = overlays;
        _textEditors = textEditors;
        _customEditors = customEditors;
        _webviews = webviews;
        _context = context;

        _appState = new JsonObject
        {
            ["focused"] = true,
            ["visible"] = true,
            ["idleSeconds"] = 0,
            ["appearance"] = _themes.CurrentThemeJson()["appearance"]?.DeepClone() ?? "light",
            ["language"] = AwPluginLiveHelpers.LanguageOf(_settings),
        };
    }

    public event EventHandler<AwPluginToastRecord>? ToastShown;

    public event EventHandler<AwPluginNotificationRecord>? NotificationShown;

    public event EventHandler<AwPluginDialogRecord>? DialogOpened;

    public event EventHandler? DecorationsChanged;

    public Func<string, bool>? ConfirmHandler { get; set; }

    public Func<string, string?>? PromptHandler { get; set; }

    public Func<IReadOnlyList<string>, string?>? PickHandler { get; set; }

    public IReadOnlyList<AwPluginToastRecord> Toasts
    {
        get { lock (_toastGate) return _toasts.ToArray(); }
    }

    public IReadOnlyList<AwPluginNotificationRecord> Notifications
    {
        get { lock (_toastGate) return _notifications.ToArray(); }
    }

    public IReadOnlyList<AwPluginDialogRecord> OpenDialogs => _dialogs.Values.ToArray();

    public IReadOnlyList<AwPluginProgressRecord> ActiveProgress => _progress.Values.ToArray();

    public IReadOnlyList<AwPluginItemDecoration> ItemDecorations => _itemDecorations.Values.ToArray();

    public IReadOnlyDictionary<(string PluginId, string ProjectId), int> ProjectBadges =>
        new Dictionary<(string PluginId, string ProjectId), int>(_projectBadges);

    public string FallbackClipboardText
    {
        get { lock (_clipboardGate) return _fallbackClipboard; }
    }

    public void SetAppState(JsonObject state) => _appState = (JsonObject)state.DeepClone();

    public void SetActiveWorkspaceItem(JsonObject? item) => _activeWorkspaceItem = item?.DeepClone() as JsonObject;

    /// <summary>Creates an <see cref="AwPluginToastBody"/> component for a recorded plugin toast.</summary>
    public AwPluginToastBody CreateToastBody(AwPluginToastRecord toast, PluginHost? host = null, Action? onDismiss = null)
    {
        ArgumentNullException.ThrowIfNull(toast);
        var primaryAction = toast.Actions.FirstOrDefault();
        return new AwPluginToastBody
        {
            PluginId = toast.PluginId,
            Title = toast.Message,
            Tone = toast.Tone,
            ActionLabel = primaryAction?.Label,
            OnAction = primaryAction is not null
                ? () => InvokeToastAction(toast.PluginId, primaryAction, host)
                : null,
            OnDismiss = onDismiss ?? (() => DismissToast(toast.PluginId, toast.Id)),
        };
    }

    public void DismissToast(string pluginId, string toastId)
    {
        lock (_toastGate)
        {
            _toasts.RemoveAll(t =>
                string.Equals(t.PluginId, pluginId, StringComparison.Ordinal)
                && string.Equals(t.Id, toastId, StringComparison.Ordinal));
        }
    }

    public void Register(PluginApiRouter router)
    {
        // Declarative view & webview updates
        router.Notify("view.update", call => _surfaces.PostTree(call.Plugin.Id, call.RequiredString("instanceId"), AwPluginLiveHelpers.CloneProperty(call, "tree")));
        router.Notify("view.chrome", call =>
        {
            if (call.Args is JsonObject change)
            {
                _surfaces.PostChrome(call.Plugin.Id, call.RequiredString("instanceId"), (JsonObject)change.DeepClone());
            }
        });
        router.Notify("view.error", call => _surfaces.PostError(call.Plugin.Id, call.RequiredString("instanceId"), call.String("message") ?? string.Empty));
        router.Notify("view.saveState", call => _surfaces.PostSaveState(call.Plugin.Id, call.RequiredString("instanceId"), AwPluginLiveHelpers.CloneProperty(call, "state")));
        router.Notify("webview.postMessage", call => _webviews.PostMessageFromPlugin(call.Plugin.Id, call.RequiredString("instanceId"), AwPluginLiveHelpers.CloneProperty(call, "message")));

        // UI primitives (toasts, dialogs, pickers, progress)
        router.Notify("ui.toast", HandleToast);
        router.Request("ui.confirm", (call, _) =>
        {
            var message = call.String("message") ?? call.String("title") ?? string.Empty;
            var accepted = ConfirmHandler?.Invoke(message) ?? false;
            return Task.FromResult(PluginReply.Of(accepted));
        });
        router.Request("ui.prompt", (call, _) =>
        {
            var title = call.String("title") ?? call.String("prompt") ?? string.Empty;
            var value = PromptHandler?.Invoke(title);
            return Task.FromResult(value is null ? PluginReply.Of((JsonNode?)null) : PluginReply.Of(value));
        });
        router.Request("ui.pick", (call, _) =>
        {
            var ids = new List<string>();
            if (call["items"] is JsonArray arr)
            {
                foreach (var entry in arr)
                {
                    if (entry is JsonObject obj && AwPluginLiveHelpers.Str(obj, "id") is { Length: > 0 } id)
                    {
                        ids.Add(id);
                    }
                }
            }

            var chosen = PickHandler?.Invoke(ids);
            return Task.FromResult(chosen is null ? PluginReply.Of((JsonNode?)null) : PluginReply.Of(chosen));
        });
        router.Request("ui.pickFile", async (call, ct) =>
        {
            var picked = await _surfaces.PickPathAsync(folder: false, call.String("title")).ConfigureAwait(false);
            return picked is null ? PluginReply.Of((JsonNode?)null) : PluginReply.Of(picked);
        });
        router.Request("ui.pickFolder", async (call, ct) =>
        {
            var picked = await _surfaces.PickPathAsync(folder: true, call.String("title")).ConfigureAwait(false);
            return picked is null ? PluginReply.Of((JsonNode?)null) : PluginReply.Of(picked);
        });
        router.Request("ui.pickSaveLocation", async (call, ct) =>
        {
            var picked = await _surfaces.PickPathAsync(folder: false, call.String("title")).ConfigureAwait(false);
            return picked is null ? PluginReply.Of((JsonNode?)null) : PluginReply.Of(picked);
        });
        router.Request("ui.dialog.open", (call, _) =>
        {
            var instanceId = call.RequiredString("instanceId");
            var record = new AwPluginDialogRecord(
                call.Plugin.Id,
                instanceId,
                call.String("title") ?? call.Plugin.Manifest.Name,
                call.String("size") ?? "md",
                AwPluginLiveHelpers.CloneProperty(call, "tree"),
                _surfaces.CreateEventSink(call.Plugin, instanceId));
            _dialogs[(call.Plugin.Id, instanceId)] = record;
            DialogOpened?.Invoke(this, record);
            return Task.FromResult(PluginReply.Of((JsonNode?)null));
        });
        router.Notify("ui.dialog.close", call => _dialogs.TryRemove((call.Plugin.Id, call.RequiredString("instanceId")), out _));
        router.Notify("ui.progress.start", call =>
        {
            var id = call.RequiredString("id");
            _progress[(call.Plugin.Id, id)] = new AwPluginProgressRecord(
                call.Plugin.Id,
                id,
                call.String("title") ?? string.Empty,
                call.Bool("cancellable"),
                null,
                null);
        });
        router.Notify("ui.progress.report", call =>
        {
            var id = call.RequiredString("id");
            if (_progress.TryGetValue((call.Plugin.Id, id), out var existing))
            {
                _progress[(call.Plugin.Id, id)] = existing with
                {
                    Value = AwPluginLiveHelpers.Num(call.Args as JsonObject, "value"),
                    Message = call.String("message") ?? existing.Message,
                };
            }
        });
        router.Notify("ui.progress.end", call => _progress.TryRemove((call.Plugin.Id, call.RequiredString("id")), out _));

        // Clipboard, notifications, shell
        router.Request("clipboard.readText", ReadClipboardAsync);
        router.Request("clipboard.writeText", WriteClipboardAsync);
        router.Request("notifications.show", (call, _) =>
        {
            call.Plugin.Grants.Require("notifications");
            HandleNotification(call);
            return Task.FromResult(PluginReply.Empty);
        });
        router.Request("notifications.dismiss", (call, _) =>
        {
            call.Plugin.Grants.Require("notifications");
            var id = call.RequiredString("id");
            lock (_toastGate)
            {
                _notifications.RemoveAll(n =>
                    string.Equals(n.PluginId, call.Plugin.Id, StringComparison.Ordinal)
                    && string.Equals(n.Id, id, StringComparison.Ordinal));
            }

            return Task.FromResult(PluginReply.Empty);
        });
        router.Request("shell.open", (call, _) =>
        {
            var target = call.RequiredString("target");
            if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                throw PluginApiException.Invalid("shell.open accepts only http/https URLs.");
            }

            var allowedHosts = call.Plugin.Grants.Details("shell.open");
            if (!allowedHosts.Any(h => string.Equals(h, uri.Host, StringComparison.OrdinalIgnoreCase)))
            {
                throw PluginApiException.Denied("shell.open", canRequest: false, uri.Host);
            }

            return Task.FromResult(PluginReply.Empty);
        });

        // Workspace & app snapshots
        router.Sync("app.state", _ => _appState.ToJsonString());
        router.Sync("workspace.activeItem", _ => _activeWorkspaceItem?.ToJsonString() ?? "null");
        router.Request("workspace.items", (call, _) =>
        {
            call.Plugin.Grants.Require("workspace");
            var arr = new JsonArray();
            var targetId = call.String("projectId") ?? _projects.Current?.Id;
            var project = targetId is null
                ? _projects.Current
                : _projects.All.FirstOrDefault(p => string.Equals(p.Id, targetId, StringComparison.Ordinal));
            if (project?.Items is not null)
            {
                foreach (var item in project.Items)
                {
                    arr.Add((JsonNode)new JsonObject
                    {
                        ["id"] = item.Id,
                        ["kind"] = item.Kind,
                        ["title"] = item.Title,
                        ["active"] = item.IsActive,
                        ["agentId"] = item.AgentId,
                    });
                }
            }

            return Task.FromResult(PluginReply.Of(arr));
        });
        router.Request("workspace.openView", async (call, ct) =>
        {
            call.Plugin.Grants.Require("workspace");
            var viewId = call.RequiredString("viewId");
            var surface = await _views.OpenViewAsync(viewId, AwPluginLiveHelpers.CloneProperty(call, "state"), call.String("title"), ct).ConfigureAwait(false);
            return PluginReply.Of(surface.InstanceId);
        });
        router.Request("workspace.openFile", (call, _) =>
        {
            call.Plugin.Grants.Require("workspace");
            return Task.FromResult(PluginReply.Of(call.RequiredString("path")));
        });
        router.Request("workspace.activate", (call, _) =>
        {
            call.Plugin.Grants.Require("workspace");
            _projects.ActivateItem(call.RequiredString("itemId"));
            return Task.FromResult(PluginReply.Empty);
        });
        router.Request("workspace.close", (call, _) =>
        {
            call.Plugin.Grants.Require("workspace");
            return Task.FromResult(PluginReply.Empty);
        });
        router.Sync("settings.get", call =>
        {
            call.Plugin.Grants.Require("settings");
            var key = call.RequiredString("key");
            var value = key switch
            {
                "appearance.theme" => JsonValue.Create(_settings.Current.Appearance.Theme),
                "appearance.language" => JsonValue.Create(AwPluginLiveHelpers.LanguageOf(_settings)),
                "appearance.density" => JsonValue.Create(_settings.Current.Appearance.Density),
                _ => null,
            };
            return value?.ToJsonString() ?? "null";
        });
        router.Sync("layout.current", _ => new JsonObject
        {
            ["showActivityBar"] = true,
            ["showRightPanel"] = true,
            ["showStatusBar"] = true,
        }.ToJsonString());
        router.Request("layout.applyPreset", (call, _) => Task.FromResult(PluginReply.Of(new JsonObject { ["presetId"] = call.RequiredString("presetId") })));
        router.Request("layout.setPrimarySidebarExpanded", (call, _) => Task.FromResult(PluginReply.Of(new JsonObject { ["expanded"] = call.Bool("expanded", true) })));

        // Status bar & indicators
        router.Notify("statusBar.create", call => _statusBar.CreateStatusBarItem(call.Plugin, call.RequiredString("id")));
        router.Notify("statusBar.update", call =>
        {
            if (AwPluginLiveHelpers.CloneProperty(call, "state") is JsonObject state)
            {
                _statusBar.UpdateStatusBarItem(call.Plugin, call.RequiredString("id"), state);
            }
        });
        router.Notify("statusBar.remove", call => _statusBar.RemoveStatusBarItem(call.Plugin, call.RequiredString("id")));

        router.Notify("indicators.create", call => _statusBar.CreateIndicator(call.Plugin, call.RequiredString("id")));
        router.Notify("indicators.update", call =>
        {
            if (AwPluginLiveHelpers.CloneProperty(call, "state") is JsonObject state)
            {
                _statusBar.UpdateIndicator(call.Plugin, call.RequiredString("id"), state);
            }
        });
        router.Notify("indicators.remove", call => _statusBar.RemoveIndicator(call.Plugin, call.RequiredString("id")));

        // Panels & sidebar
        router.Notify("panels.badge", call =>
            _panels.SetBadge(call.Plugin, call.RequiredString("panelId"), call.String("text"), call.String("color"), call.String("tooltip")));
        router.Request("panels.open", (call, _) =>
        {
            var panelId = call.RequiredString("panelId");
            if (!_panels.RequestOpen(panelId))
            {
                throw new PluginApiException("NotFound", $"Panel \"{panelId}\" is not registered by an enabled plugin.");
            }

            return Task.FromResult(PluginReply.Empty);
        });
        router.Notify("sidebar.refresh", call => _sidebar.NotifySectionRefresh(call.RequiredString("sectionId")));

        // Themes & visual overlays
        router.Sync("theme.current", _ => _themes.CurrentThemeJson().ToJsonString());
        router.Notify("theme.register", call =>
        {
            if (!call.Plugin.Grants.Has("theme"))
            {
                call.Plugin.Write(PluginLogLevel.Warn, "theme.register needs the \"theme\" permission.");
                return;
            }

            _themes.Register(call.Plugin.Id, call.RequiredString("id"), AwPluginLiveHelpers.CloneProperty(call, "definition"), call.String("label"));
        });
        router.Notify("theme.unregister", call => _themes.Unregister(call.Plugin.Id, call.RequiredString("id")));
        router.Notify("theme.override", call =>
        {
            if (!call.Plugin.Grants.Has("theme"))
            {
                call.Plugin.Write(PluginLogLevel.Warn, "theme.setOverrides needs the \"theme\" permission.");
                return;
            }

            _themes.SetOverride(call.Plugin.Id, call.RequiredString("key"), AwPluginLiveHelpers.CloneProperty(call, "definition"));
        });
        router.Notify("theme.override.remove", call => _themes.RemoveOverride(call.Plugin.Id, call.RequiredString("key")));

        router.Notify("overlays.set", call =>
        {
            if (!call.Plugin.Grants.Has("theme"))
            {
                call.Plugin.Write(PluginLogLevel.Warn, "overlays.register needs the \"theme\" permission.");
                return;
            }

            var id = call.RequiredString("id");
            if (!_overlays.Set(call.Plugin.Id, id, AwPluginLiveHelpers.CloneProperty(call, "spec")))
            {
                call.Plugin.Write(PluginLogLevel.Warn, $"overlays.register(\"{id}\"): invalid spec or per-plugin overlay limit exceeded.");
            }
        });
        router.Notify("overlays.remove", call => _overlays.Remove(call.Plugin.Id, call.RequiredString("id")));

        // Built-in code editor & custom editor documents
        router.Sync("textEditor.active", call => _textEditors.ReadActiveSync(call.Plugin));
        router.Request("textEditor.list", (call, _) => Task.FromResult(PluginReply.Of(_textEditors.ListEditors(call.Plugin))));
        router.Request("textEditor.getText", (call, _) => Task.FromResult(PluginReply.Of(_textEditors.GetText(call.Plugin, call.RequiredString("editorId")))));
        router.Request("textEditor.getLines", (call, _) => Task.FromResult(PluginReply.Of(
            _textEditors.GetLines(
                call.Plugin,
                call.RequiredString("editorId"),
                (int)(call.Long("startLine") ?? 0),
                (int)(call.Long("endLine") ?? 0)))));
        router.Request("textEditor.revealLine", (call, _) =>
        {
            var col = call.Long("column") is { } c ? (int?)c : null;
            _textEditors.RevealLine(call.Plugin, call.RequiredString("editorId"), (int)(call.Long("line") ?? 1), col);
            return Task.FromResult(PluginReply.Empty);
        });
        router.Request("textEditor.setSelections", (call, _) =>
        {
            _textEditors.SetSelections(call.Plugin, call.RequiredString("editorId"), call["selections"] as JsonArray);
            return Task.FromResult(PluginReply.Empty);
        });
        router.Request("textEditor.applyEdits", (call, _) =>
        {
            var expectedVersion = call.Long("expectedVersion") is { } v ? (int?)v : null;
            var result = _textEditors.ApplyEdits(call.Plugin, call.RequiredString("editorId"), call["edits"] as JsonArray, expectedVersion);
            return Task.FromResult(PluginReply.Of(result));
        });
        router.Request("textEditor.runAction", (call, _) => Task.FromResult(PluginReply.Of(false)));
        router.Notify("textEditor.decorationType.create", call =>
            _textEditors.CreateDecorationType(call.Plugin, call.RequiredString("id"), call["options"] as JsonObject));
        router.Notify("textEditor.decorationType.dispose", call =>
            _textEditors.DisposeDecorationType(call.Plugin, call.RequiredString("id")));
        router.Notify("textEditor.decorations.set", call =>
            _textEditors.SetDecorations(call.Plugin, call.RequiredString("editorId"), call.RequiredString("typeId"), call["entries"] as JsonArray));
        router.Notify("textEditor.decorations.clear", call =>
            _textEditors.ClearDecorations(call.Plugin, call.String("editorId")));
        router.Notify("textEditor.viewZone.set", call =>
        {
            var height = AwPluginLiveHelpers.Num(call.Args as JsonObject, "heightInLines");
            _textEditors.SetViewZone(
                call.Plugin,
                call.RequiredString("editorId"),
                call.RequiredString("zoneId"),
                call.RequiredString("instanceId"),
                (int)(call.Long("afterLine") ?? 0),
                height,
                AwPluginLiveHelpers.CloneProperty(call, "tree"));
        });
        router.Notify("textEditor.viewZone.remove", call =>
            _textEditors.RemoveViewZone(call.Plugin, call.RequiredString("editorId"), call.RequiredString("zoneId")));
        router.Notify("textEditor.willSave.register", call =>
            _textEditors.RegisterWillSave(call.Plugin, call.RequiredString("id"), call.RequiredString("key")));
        router.Notify("textEditor.willSave.unregister", call =>
            _textEditors.UnregisterWillSave(call.Plugin, call.RequiredString("id")));

        router.Request("document.readText", async (call, ct) =>
        {
            var text = await _customEditors.ReadTextAsync(call.Plugin, call.RequiredString("instanceId"), ct).ConfigureAwait(false);
            return text.Length > 0 ? PluginReply.OfText(text) : PluginReply.Of(string.Empty);
        });
        router.Request("document.readBytes", async (call, ct) =>
        {
            var offset = call.Long("offset");
            var length = call.Long("length") is { } l ? (int?)Math.Min(l, int.MaxValue) : null;
            var b64 = await _customEditors.ReadBytesBase64Async(call.Plugin, call.RequiredString("instanceId"), offset, length, ct).ConfigureAwait(false);
            return b64.Length > 0 ? PluginReply.OfText(b64) : PluginReply.Of(string.Empty);
        });
        router.Request("document.writeText", async (call, ct) =>
        {
            await _customEditors.WriteTextAsync(call.Plugin, call.RequiredString("instanceId"), call.Text, ct).ConfigureAwait(false);
            return PluginReply.Empty;
        });
        router.Request("document.writeBytes", async (call, ct) =>
        {
            await _customEditors.WriteBytesBase64Async(call.Plugin, call.RequiredString("instanceId"), call.Text, ct).ConfigureAwait(false);
            return PluginReply.Empty;
        });

        // Slots, decorations, context keys, and live session telemetry
        router.Notify("slots.register", call => _slots.Register(call.Plugin, call.RequiredString("id")));
        router.Notify("slots.unregister", call => _slots.Unregister(call.Plugin, call.RequiredString("id")));
        router.Notify("slots.refresh", call => _slots.Refresh(call.Plugin, call.String("id")));

        router.Notify("decorations.files.register", _ => { });
        router.Notify("decorations.files.unregister", _ => { });
        router.Notify("decorations.files.refresh", _ => { });
        router.Notify("decorations.item", call =>
        {
            var itemId = call.RequiredString("itemId");
            if (call["decoration"] is JsonObject dec)
            {
                _itemDecorations[(call.Plugin.Id, itemId)] = new AwPluginItemDecoration(
                    call.Plugin.Id,
                    itemId,
                    AwPluginLiveHelpers.Str(dec, "badge"),
                    AwPluginLiveHelpers.Str(dec, "color"),
                    AwPluginLiveHelpers.Str(dec, "tooltip"));
            }
            else
            {
                _itemDecorations.TryRemove((call.Plugin.Id, itemId), out _);
            }

            DecorationsChanged?.Invoke(this, EventArgs.Empty);
        });
        router.Notify("decorations.project", call =>
        {
            var projectId = call.RequiredString("projectId");
            if (call.Long("count") is { } count && count > 0)
            {
                _projectBadges[(call.Plugin.Id, projectId)] = (int)Math.Min(count, 999);
            }
            else
            {
                _projectBadges.TryRemove((call.Plugin.Id, projectId), out _);
            }

            DecorationsChanged?.Invoke(this, EventArgs.Empty);
        });

        router.Sync("context.get", call => _context.Get(call.RequiredString("key"))?.ToJsonString() ?? "null");
        router.Notify("context.set", call => _context.SetPluginKey(call.Plugin, call.RequiredString("key"), AwPluginLiveHelpers.CloneProperty(call, "value")));

        router.Sync("sessions.activeTelemetry", _ => _telemetry?.Active?.ToJson().ToJsonString() ?? "null");
        router.Sync("sessions.active", call =>
        {
            call.Plugin.Grants.Require("agents.sessions.read");
            return "null";
        });
        router.Request("sessions.list", (call, _) =>
        {
            call.Plugin.Grants.Require("agents.sessions.read");
            return Task.FromResult(PluginReply.Of(new JsonArray()));
        });
        router.Request("sessions.appendDraft", (call, _) =>
        {
            call.Plugin.Grants.Require("agents.sessions.draft");
            return Task.FromResult(PluginReply.Of(new JsonObject { ["appended"] = true }));
        });
    }

    public void Subscribed(PluginHost plugin, PluginSubscription subscription)
    {
        if (subscription.Event == "sessions.telemetry")
        {
            _telemetryListeners[plugin] = 0;
            WireTelemetry();
        }
        else if (subscription.Event == "layout.changed")
        {
            _layoutListeners[plugin] = 0;
        }

        _context.Subscribed(plugin, subscription);
        _textEditors.Subscribed(plugin, subscription);
    }

    public void Unsubscribed(PluginHost plugin, PluginSubscription subscription)
    {
        if (subscription.Event == "sessions.telemetry")
        {
            _telemetryListeners.TryRemove(plugin, out _);
        }
        else if (subscription.Event == "layout.changed")
        {
            _layoutListeners.TryRemove(plugin, out _);
        }

        _context.Unsubscribed(plugin, subscription);
        _textEditors.Unsubscribed(plugin, subscription);
    }

    public void Reset(PluginHost plugin)
    {
        _telemetryListeners.TryRemove(plugin, out _);
        _layoutListeners.TryRemove(plugin, out _);
        _surfaces.DetachPlugin(plugin.Id);
        _statusBar.RemoveAll(plugin);
        _panels.RemoveBadgesFor(plugin);
        _views.RemovePluginViews(plugin.Id);
        _slots.RemoveAll(plugin);
        _themes.Forget(plugin.Id);
        _overlays.RemoveAll(plugin.Id);
        _textEditors.Reset(plugin);
        _customEditors.RemoveAll(plugin);
        _webviews.RemoveAll(plugin.Id);
        _context.RemoveAll(plugin);

        foreach (var key in _dialogs.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
        {
            _dialogs.TryRemove(key, out _);
        }

        foreach (var key in _progress.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
        {
            _progress.TryRemove(key, out _);
        }

        var decChanged = false;
        foreach (var key in _itemDecorations.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
        {
            decChanged |= _itemDecorations.TryRemove(key, out _);
        }

        foreach (var key in _projectBadges.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
        {
            decChanged |= _projectBadges.TryRemove(key, out _);
        }

        if (decChanged)
        {
            DecorationsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_telemetryWired && _telemetry is not null)
        {
            _telemetry.Changed -= OnTelemetryChanged;
            _telemetryWired = false;
        }

        _telemetryListeners.Clear();
        _layoutListeners.Clear();
    }

    private void WireTelemetry()
    {
        if (_telemetryWired || _telemetry is null)
        {
            return;
        }

        _telemetryWired = true;
        _telemetry.Changed += OnTelemetryChanged;
    }

    private void OnTelemetryChanged(object? sender, SessionTelemetrySnapshot? snapshot)
    {
        var payload = snapshot?.ToJson();
        foreach (var target in _telemetryListeners.Keys)
        {
            if (target.State == PluginHostState.Running)
            {
                target.Emit("sessions.telemetry", payload?.DeepClone());
            }
        }
    }

    private async Task<PluginReply> ReadClipboardAsync(PluginCall call, CancellationToken cancellationToken)
    {
        call.Plugin.Grants.Require("clipboard.read");
        if (_platformServices?.Clipboard.IsSupported == true)
        {
            var text = await _platformServices.Clipboard.GetTextAsync(cancellationToken).ConfigureAwait(false);
            return text is null ? PluginReply.Of((JsonNode?)null) : PluginReply.Of(text);
        }

        lock (_clipboardGate)
        {
            return PluginReply.Of(_fallbackClipboard);
        }
    }

    private async Task<PluginReply> WriteClipboardAsync(PluginCall call, CancellationToken cancellationToken)
    {
        call.Plugin.Grants.Require("clipboard.write");
        var text = call.Text.Length > 0 ? call.Text : call.String("text") ?? string.Empty;
        lock (_clipboardGate)
        {
            _fallbackClipboard = text;
        }

        if (_platformServices?.Clipboard.IsSupported == true)
        {
            await _platformServices.Clipboard.SetTextAsync(text, cancellationToken).ConfigureAwait(false);
        }

        return PluginReply.Empty;
    }

    private void HandleToast(PluginCall call)
    {
        var message = call.String("message") ?? string.Empty;
        var tone = AwPluginLiveHelpers.ParseToastTone(call.String("kind"));
        var persistent = call.Bool("persistent");
        var duration = AwPluginLiveHelpers.Num(call.Args as JsonObject, "durationMs");
        var id = call.String("id") ?? $"toast:{Guid.NewGuid():N}";
        var actions = new List<AwPluginToastAction>();
        if (call["actions"] is JsonArray rawActions)
        {
            foreach (var entry in rawActions)
            {
                if (entry is JsonObject obj && AwPluginLiveHelpers.Str(obj, "label") is { Length: > 0 } label)
                {
                    actions.Add(new AwPluginToastAction(
                        label,
                        AwPluginLiveHelpers.Str(obj, "command"),
                        AwPluginLiveHelpers.Str(obj, "handler")));
                }
            }
        }

        var record = new AwPluginToastRecord(
            id,
            call.Plugin.Id,
            message,
            tone,
            persistent,
            duration,
            actions,
            DateTimeOffset.UtcNow);

        lock (_toastGate)
        {
            _toasts.RemoveAll(t =>
                string.Equals(t.PluginId, record.PluginId, StringComparison.Ordinal)
                && string.Equals(t.Id, record.Id, StringComparison.Ordinal));
            _toasts.Add(record);
            while (_toasts.Count(t => string.Equals(t.PluginId, record.PluginId, StringComparison.Ordinal)) > MaxTrackedToastsPerPlugin)
            {
                var idx = _toasts.FindIndex(t => string.Equals(t.PluginId, record.PluginId, StringComparison.Ordinal));
                if (idx < 0)
                {
                    break;
                }

                _toasts.RemoveAt(idx);
            }
        }

        ToastShown?.Invoke(this, record);
    }

    private void HandleNotification(PluginCall call)
    {
        var id = call.String("id") ?? $"notif:{Guid.NewGuid():N}";
        var record = new AwPluginNotificationRecord(
            id,
            call.Plugin.Id,
            call.String("title") ?? call.Plugin.Manifest.Name,
            call.String("body") ?? string.Empty,
            AwPluginLiveHelpers.ParseToastTone(call.String("kind")),
            AwPluginLiveHelpers.Num(call.Args as JsonObject, "duration"),
            call.String("handler"),
            DateTimeOffset.UtcNow);

        lock (_toastGate)
        {
            _notifications.RemoveAll(n =>
                string.Equals(n.PluginId, record.PluginId, StringComparison.Ordinal)
                && string.Equals(n.Id, record.Id, StringComparison.Ordinal));
            _notifications.Add(record);
        }

        NotificationShown?.Invoke(this, record);
    }

    private void InvokeToastAction(string pluginId, AwPluginToastAction action, PluginHost? host)
    {
        if (!string.IsNullOrWhiteSpace(action.CommandId))
        {
            _ = _surfaces.ExecuteCommandQuietlyAsync(host, action.CommandId, new JsonArray());
        }
        else if (!string.IsNullOrWhiteSpace(action.HandlerId) && host is not null)
        {
            _ = _surfaces.InvokeQuietlyAsync(host, action.HandlerId, new JsonArray());
        }
        else
        {
            _ = pluginId;
        }
    }
}
