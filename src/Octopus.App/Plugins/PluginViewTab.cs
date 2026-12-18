using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Octopus.App.Common.Abstractions;
using Octopus.App.Plugins.Rendering;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Plugins;
using Octopus.Core.Projects;
using Octopus.Plugins.Runtime;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.Plugins;

/// <summary>
/// A tab whose content a plugin renders (design/plugins/06-标签与渲染.md §3). It opens the view when first shown,
/// shows loading, error and "unavailable" states of its own, keeps the plugin's state on close, and opens the view
/// again when the plugin comes back after a crash.
/// </summary>
public sealed class PluginViewTab : UserControl, ITabContent, IPluginSurface
{
    private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(10);

    private readonly Project _project;
    private readonly ProjectItem _item;
    private readonly PluginWorkbench _workbench;
    private readonly IProjectService _projects;
    private readonly Border _host = new();
    private PluginHost? _plugin;
    private int _activationVersion;
    private Task _closingView = Task.CompletedTask;
    private UiRenderer? _renderer;
    private Control? _rendered;
    private PluginWebviewHostControl? _webviewHost;
    private bool _waitingForProvider;
    private bool _opening;
    private bool _open;
    private bool _closed;
    private bool _visible;

    public PluginViewTab(Project project, ProjectItem item, PluginWorkbench workbench, IProjectService projects)
    {
        _project = project;
        _item = item;
        _workbench = workbench;
        _projects = projects;
        Content = _host;
        _workbench.Manager.HostChanged += OnHostChanged;
        _workbench.Manager.RegistrationsChanged += OnRegistrationsChanged;
    }

    /// <summary><c>tab:&lt;item id&gt;</c>: the instance id the plugin knows this tab by.</summary>
    public string InstanceId => $"tab:{_item.Id}";

    public bool IsDirty { get; private set; }

    /// <summary>The plugin marked the tab dirty or clean, or changed its badge.</summary>
    public event EventHandler? ChromeChanged;

    public string? Badge { get; private set; }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        SetVisible(true);
        _ = OpenAsync();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        SetVisible(false);
    }

    private void SetVisible(bool visible)
    {
        if (_visible == visible) return;
        _visible = visible;
        _webviewHost?.SetHostVisible(visible);
        if (_open && _plugin is { } plugin)
        {
            _ = PluginWorkbench.InvokeQuietlyAsync(plugin, "view.visibility", new JsonArray(JsonValue.Create(InstanceId), JsonValue.Create(visible)));
        }
    }

    // ---------------------------------------------------------------- opening

    private async Task OpenAsync()
    {
        if (_closed || _open || _opening) return;
        _opening = true;
        try
        {
            await _closingView;
            if (_closed) return;
            do
            {
                var resolution = _workbench.FindView(_item.ViewId);
                _plugin = resolution?.Host;
                _activationVersion = _plugin?.ActivationVersion ?? 0;
                _waitingForProvider = false;
                if (resolution is not var (owner, view))
                {
                    ShowUnavailable(
                        PluginText.Get("提供这个视图的插件没有安装或已停用。", "The plugin that provides this view is not installed or is disabled."),
                        _item.ViewId);
                    return;
                }

                ShowLoading();
                await OpenViewAsync(owner, view);
            }
            // Host or registration changes may have arrived while the attempt was in flight.
            while (!_open && ShouldReopen());
        }
        finally
        {
            _opening = false;
        }
    }

    private async Task OpenViewAsync(PluginHost owner, ViewContribution view)
    {
        var viewId = view.Id;
        var plugin = await _workbench.Manager.EnsureActiveAsync(owner.Id, waitForActivation: true);
        if (_closed || !IsCurrentOwner(owner)) return;
        if (plugin is null)
        {
            if (owner.State != PluginHostState.Crashed)
                ShowError(PluginText.Get($"插件 {PluginWorkbench.NameOf(owner)} 没有运行。", $"The plugin {PluginWorkbench.NameOf(owner)} is not running."), owner.LastError);
            return;
        }
        if (!ReferenceEquals(plugin, owner)) return;

        var activation = _activationVersion = plugin.ActivationVersion;
        var providerRegistration = plugin.GetProviderRegistrationVersion("view", viewId);
        if (providerRegistration is null)
        {
            ShowWaitingForProvider(viewId);
            return;
        }

        PluginWebviewHostControl? pendingWebview = null;
        if (view.Renderer == ViewRendererKind.Webview)
        {
            if (_workbench.Webviews is null || string.IsNullOrWhiteSpace(view.Entry))
            {
                ShowError(PluginText.Get("WebView 渲染器不可用。", "The WebView renderer is unavailable."), view.Entry);
                return;
            }
            try
            {
                var session = _workbench.Webviews.CreateSession(plugin, InstanceId, view.Entry);
                pendingWebview = new PluginWebviewHostControl(session);
                pendingWebview.SetHostVisible(_visible);
            }
            catch (PluginApiException e)
            {
                ShowError(PluginText.Get("无法打开 WebView 视图。", "Unable to open WebView."), e.Message);
                return;
            }
        }

        var context = new JsonObject
        {
            ["instanceId"] = InstanceId,
            ["project"] = new JsonObject
            {
                ["id"] = _project.Id,
                ["name"] = _project.Name,
                ["path"] = _project.Path,
                ["deviceKey"] = DeviceKeys.Of(_project),
                ["locationKind"] = _project.RemoteHost is { Length: > 0 } ? "remote" : _project.SshHost is { Length: > 0 } ? "ssh" : "local",
                ["sshHost"] = _project.SshHost,
                ["remoteHost"] = _project.RemoteHost,
            },
            ["state"] = _item.PluginViewState is { } saved && saved.PluginId == plugin.Id
                ? PluginWorkbench.ParseState(saved.Json)
                : null,
            ["visible"] = _visible,
            ["size"] = SizeOf(Bounds.Size),
        };
        if (pendingWebview is not null)
        {
            context["webview"] = new JsonObject
            {
                ["baseUrl"] = pendingWebview.Session.BaseUri.AbsoluteUri,
                ["supported"] = pendingWebview.IsNativeWebView,
            };
        }
        _renderer = new UiRenderer(_workbench.SinkFor(plugin, InstanceId), plugin.Package.Directory, () => plugin.Grants.Has("net") ? plugin.Grants.Details("net") : []);
        _workbench.Attach(plugin.Id, InstanceId, this);
        Exception? failure = null;
        try
        {
            var json = await plugin.InvokeAsync("view.open", new JsonArray(JsonValue.Create("view"), JsonValue.Create(viewId), context), OpenTimeout);
            if (!_closed && IsCurrentOwner(plugin) && IsRunningActivation(plugin, activation))
            {
                var result = JsonNode.Parse(json) as JsonObject;
                if (pendingWebview is not null)
                {
                    DisposeWebview();
                    _webviewHost = pendingWebview;
                    pendingWebview = null;
                    if (_webviewHost.IsNativeWebView)
                    {
                        UiRenderer.DisposeTree(_rendered);
                        _rendered = null;
                        _host.Child = _webviewHost;
                    }
                    else
                    {
                        Render(result?["tree"]);
                    }
                }
                else
                {
                    Render(result?["tree"]);
                }
                _open = true;
            }
        }
        catch (Exception e) when (e is PluginInvokeException or TimeoutException or JsonException)
        {
            failure = e;
            _waitingForProvider = e is PluginInvokeException { Code: "NotFound" }
                && plugin.GetProviderRegistrationVersion("view", viewId) != providerRegistration;
        }
        finally
        {
            pendingWebview?.Dispose();
            if (!_open)
            {
                _workbench.Detach(plugin.Id, InstanceId, this);
                _renderer = null;
                DisposeWebview();
                if (IsRunningActivation(plugin, activation)) await CloseViewAsync(plugin);
            }
        }

        if (_closed || _open || !IsCurrentOwner(plugin) || plugin.ActivationVersion != activation) return;
        if (plugin.State is PluginHostState.Stopped or PluginHostState.Failed)
        {
            ShowStopped(plugin);
        }
        else if (failure is not null && plugin.State == PluginHostState.Running)
        {
            if (_waitingForProvider)
            {
                ShowWaitingForProvider(viewId);
                return;
            }
            var message = failure switch
            {
                TimeoutException => PluginText.Get("视图打开超时。", "The view took too long to open."),
                JsonException => PluginText.Get("视图返回的内容无法读取。", "The view returned something that cannot be read."),
                _ => PluginText.Get("视图打开失败。", "The view failed to open."),
            };
            ShowError(message, failure.Message);
        }
    }

    private void ShowWaitingForProvider(string viewId)
    {
        _waitingForProvider = true;
        ShowError(
            PluginText.Get("插件没有为这个视图注册实现。", "The plugin did not register this view."),
            $"octopus.views.register('{viewId}', …) is not currently registered.");
    }

    private bool IsCurrentOwner(PluginHost plugin) => ReferenceEquals(_workbench.FindView(_item.ViewId)?.Host, plugin);

    private static bool IsRunningActivation(PluginHost plugin, int activation) =>
        plugin.State == PluginHostState.Running && plugin.ActivationVersion == activation;

    private Task<string?> CloseViewAsync(PluginHost plugin) =>
        PluginWorkbench.InvokeQuietlyAsync(plugin, "view.close", new JsonArray(JsonValue.Create(InstanceId)), TimeSpan.FromSeconds(2));

    private static JsonObject SizeOf(Size size) => new()
    {
        ["class"] = size.Width switch { 0 => "regular", < 480 => "compact", < 1100 => "regular", _ => "wide" },
        ["width"] = Math.Round(size.Width),
        ["height"] = Math.Round(size.Height),
    };

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        var before = SizeOf(e.PreviousSize)["class"]!.GetValue<string>();
        var after = SizeOf(e.NewSize)["class"]!.GetValue<string>();
        // Only a change of size class is sent: a plugin re-rendering on every pixel of a drag would be wasted work.
        if (_open && _plugin is { } plugin && before != after)
        {
            plugin.Emit("view.resize", SizeOf(e.NewSize), args => args?["instanceId"]?.GetValue<string>() == InstanceId);
        }
    }

    // ---------------------------------------------------------------- IPluginSurface

    public void Update(JsonNode? tree)
    {
        if (_open) Render(tree);
    }

    private void Render(JsonNode? tree)
    {
        if (_webviewHost is { IsNativeWebView: true }) return;
        if (_renderer is null) return;
        var previous = _rendered;
        _rendered = _renderer.Render(tree, previous);
        if (_webviewHost is not null)
        {
            _webviewHost.SetFallbackContent(_rendered);
            if (!ReferenceEquals(_host.Child, _webviewHost)) _host.Child = _webviewHost;
            return;
        }
        if (!ReferenceEquals(_host.Child, _rendered)) _host.Child = _rendered;
    }

    private void DisposeWebview()
    {
        if (_webviewHost is null) return;
        _webviewHost.Dispose();
        _webviewHost = null;
    }

    public void Chrome(JsonObject change)
    {
        if (_closed || (_opening && _plugin is { } plugin && !IsCurrentOwner(plugin))) return;
        if (change["title"] is JsonValue t && t.TryGetValue<string>(out var title)) _projects.SetItemTitle(_item.Id, title);
        if (change.ContainsKey("badge")) Badge = change["badge"] is JsonValue b && b.TryGetValue<string>(out var badge) ? badge : change["badge"]?.ToJsonString();
        if (change["dirty"] is JsonValue d && d.TryGetValue<bool>(out var dirty)) IsDirty = dirty;
        ChromeChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Error(string message) => _plugin?.Write(PluginLogLevel.Error, $"{InstanceId} render: {message}");

    public void SaveState(JsonNode? state)
    {
        // Workbench routes this notification through the sending package's attached surface.
        if (!_closed && _plugin is { } plugin && IsCurrentOwner(plugin)) StoreState(plugin, state);
    }

    private void StoreState(PluginHost plugin, JsonNode? state) =>
        _projects.SetItemViewState(_item.Id, plugin.Id, PluginWorkbench.StateText(state));

    // ---------------------------------------------------------------- plugin state changes

    private static bool CanOpen(PluginHostState state) => state is PluginHostState.Inactive or PluginHostState.Activating or PluginHostState.Running;

    private bool ShouldReopen()
    {
        if (_closed || !_visible) return false;
        if (_workbench.FindView(_item.ViewId) is not var (owner, view)) return _plugin is not null;
        return !ReferenceEquals(owner, _plugin) || (CanOpen(owner.State)
            && (owner.ActivationVersion != _activationVersion || (_waitingForProvider && owner.GetProviderRegistrationVersion("view", view.Id) is not null)));
    }

    private void OnHostChanged(object? sender, PluginHost host)
    {
        UiDispatcher.Current.Post(() =>
        {
            if (_closed) return;
            var owner = _workbench.FindView(_item.ViewId)?.Host;
            if (!ReferenceEquals(owner, host) && !ReferenceEquals(_plugin, host)) return;
            if (_open && _plugin is { } plugin && (!ReferenceEquals(owner, plugin) || !IsRunningActivation(plugin, _activationVersion)))
            {
                _open = false;
                _workbench.Detach(plugin.Id, InstanceId, this);
                _renderer = null;
                DisposeWebview();
                if (IsRunningActivation(plugin, _activationVersion)) _closingView = CloseViewAsync(plugin);
                ShowLoading();
            }
            if (_open || _opening) return;
            if (ShouldReopen())
            {
                _ = OpenAsync();
            }
            else if (ReferenceEquals(owner, host) && host.State is (PluginHostState.Stopped or PluginHostState.Failed) && _host.Child is Skeleton)
            {
                ShowStopped(host);
            }
        });
    }

    private void OnRegistrationsChanged(object? sender, PluginHost host)
    {
        UiDispatcher.Current.Post(() =>
        {
            if (_closed || !_visible || !_waitingForProvider || _open || _opening || !ReferenceEquals(_plugin, host)) return;
            if (_workbench.FindView(_item.ViewId) is var (owner, view) && ReferenceEquals(owner, host)
                && CanOpen(host.State) && host.GetProviderRegistrationVersion("view", view.Id) is not null)
            {
                _ = OpenAsync();
            }
        });
    }

    // ---------------------------------------------------------------- states

    private void ShowLoading()
    {
        UiRenderer.DisposeTree(_rendered);
        _rendered = null;
        _host.Child = new Skeleton { IsLoading = true, Lines = 4, Margin = new Thickness(24) };
    }

    private void ShowUnavailable(string message, string? detail)
    {
        UiRenderer.DisposeTree(_rendered);
        _rendered = null;
        _host.Child = new EmptyState
        {
            Title = PluginText.Get("视图不可用", "View unavailable"),
            Description = detail is null ? message : $"{message}\n{detail}",
            Icon = new LucideIcon { Kind = LucideIconKind.Puzzle, Size = 28 },
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    private void ShowError(string message, string? detail)
    {
        UiRenderer.DisposeTree(_rendered);
        _rendered = null;
        var retry = new TKCode.Arc.Button { Content = PluginText.Get("重试", "Retry"), Variant = ButtonVariant.Secondary, Size = ControlSize.Small };
        retry.Click += async (_, _) =>
        {
            if (_closed || _opening || _open) return;
            if (_workbench.FindView(_item.ViewId) is var (owner, _) && owner.State is PluginHostState.Stopped or PluginHostState.Failed)
            {
                await _workbench.Manager.ReloadAsync(owner.Id);
            }
            await OpenAsync();
        };
        _host.Child = new StackPanel
        {
            Margin = new Thickness(24),
            Spacing = 12,
            MaxWidth = 640,
            HorizontalAlignment = HorizontalAlignment.Left,
            Children =
            {
                new Alert { Title = message, Tone = AlertTone.Danger, Content = detail is null ? null : new SelectableTextBlock { Text = detail, TextWrapping = Avalonia.Media.TextWrapping.Wrap } },
                retry,
            },
        };
    }

    private void ShowStopped(PluginHost plugin) =>
        ShowError(PluginText.Get("插件已停止。", "The plugin stopped."), plugin.LastError);

    // ---------------------------------------------------------------- ITabContent

    public Task<bool> HasRunningChildAsync() => Task.FromResult(false);

    public Task<bool> HasUnsavedChangesAsync() => Task.FromResult(IsDirty);

    public async Task CloseAsync()
    {
        if (_closed) return;
        _closed = true;
        _workbench.Manager.HostChanged -= OnHostChanged;
        _workbench.Manager.RegistrationsChanged -= OnRegistrationsChanged;
        await _closingView;
        await ReleaseViewAsync();
        DisposeWebview();
        UiRenderer.DisposeTree(_rendered);
        _rendered = null;
        _renderer = null;
        _host.Child = null;
    }

    /// <summary>"Restart" on a plugin tab opens the view again (its state is kept).</summary>
    public async Task RestartAsync()
    {
        if (_closed || _opening) return;
        _opening = true;
        try
        {
            await ReleaseViewAsync();
        }
        finally
        {
            _opening = false;
        }
        await OpenAsync();
    }

    private async Task ReleaseViewAsync()
    {
        DisposeWebview();
        if (_plugin is not { } plugin) return;
        _workbench.Detach(plugin.Id, InstanceId, this);
        if (!_open) return;
        _open = false;
        if (!IsRunningActivation(plugin, _activationVersion)) return;
        var state = await PluginWorkbench.InvokeQuietlyAsync(plugin, "view.getState", new JsonArray(JsonValue.Create(InstanceId)), TimeSpan.FromSeconds(2));
        if (state is not null && state != "null") StoreState(plugin, PluginWorkbench.ParseState(state));
        if (IsRunningActivation(plugin, _activationVersion)) await CloseViewAsync(plugin);
    }

    public void FocusContent()
    {
        if (_rendered is { } content) UiDispatcher.Current.Post(() => content.Focus(), UiDispatchPriority.Input);
    }
}
