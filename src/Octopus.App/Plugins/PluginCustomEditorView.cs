using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Octopus.App.Common.Abstractions;
using Octopus.App.Files;
using Octopus.App.Plugins.Rendering;
using Octopus.Core.Plugins;
using Octopus.Plugins.Runtime;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.Plugins;

/// <summary>
/// <see cref="FileViewerModel"/> backed by a plugin custom editor (<c>contributes.editors</c> + <c>editors.register</c>).
/// Bridges file watcher updates, relocation, save shortcuts, and dirty-state tracking to the plugin's <c>view.*</c>
/// and <c>document.*</c> lifecycle.
/// </summary>
public sealed class PluginCustomEditorModel : FileViewerModel
{
    private readonly PluginOpenDocument _document;
    private bool _dirty;
    private bool _canSave;

    public PluginCustomEditorModel(
        FileViewerContext context,
        PluginHost host,
        EditorContribution contribution,
        PluginCustomEditorService service,
        PluginWorkbench workbench) : base(context)
    {
        Host = host;
        Contribution = contribution;
        Service = service;
        Workbench = workbench;
        InstanceId = $"editor:{Guid.NewGuid():N}";
        _document = new PluginOpenDocument(host, InstanceId, contribution, context.Path);
        Service.RegisterDocument(_document);
    }

    public PluginHost Host { get; }
    public EditorContribution Contribution { get; }
    public PluginCustomEditorService Service { get; }
    public PluginWorkbench Workbench { get; }
    public string InstanceId { get; }

    public override bool HasUnsavedChanges => _dirty;
    public override bool CanSave => _canSave && Contribution.Access == FileAccessKind.ReadWrite;

    internal void SetChromeDirty(bool dirty)
    {
        if (_dirty == dirty) return;
        _dirty = dirty;
        OnPropertyChanged(nameof(HasUnsavedChanges));
    }

    internal void SetCanSave(bool canSave)
    {
        if (_canSave == canSave) return;
        _canSave = canSave;
        OnPropertyChanged(nameof(CanSave));
    }

    public override Task LoadAsync() => Task.CompletedTask;

    public override Task OnFileChangedAsync()
    {
        if (!Disposed)
        {
            Service.NotifyDiskChanged(Host.Id, InstanceId);
        }
        return Task.CompletedTask;
    }

    public override void Relocate(FileLocation location, string? projectRoot = null)
    {
        base.Relocate(location, projectRoot);
        if (!Disposed)
        {
            Service.NotifyRenamed(Host.Id, InstanceId, location.Path);
        }
    }

    public override async Task<bool> SaveAsync()
    {
        if (!CanSave || Host.State != PluginHostState.Running) return false;
        var res = await PluginWorkbench.InvokeQuietlyAsync(Host, "view.save", new JsonArray(JsonValue.Create(InstanceId)), TimeSpan.FromSeconds(10));
        return res is not null;
    }

    public override void Dispose()
    {
        if (Disposed) return;
        base.Dispose();
        Service.UnregisterDocument(Host.Id, InstanceId);
    }
}

/// <summary>
/// Hosts a plugin custom file editor (both declarative <c>ui.*</c> and sandboxed <c>renderer: "webview"</c>)
/// inside a standard <see cref="FileTabView"/> with the shared <see cref="FileHeaderBar"/>.
/// </summary>
public sealed class PluginCustomEditorView : UserControl, IFileViewerView, IPluginSurface
{
    private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(10);

    private readonly FileHeaderBar _header = new();
    private readonly Border _bodyHost = new();
    private PluginCustomEditorModel? _model;
    private PluginHost? _plugin;
    private UiRenderer? _renderer;
    private Control? _rendered;
    private PluginWebviewHostControl? _webviewHost;
    private bool _opening;
    private bool _open;
    private bool _visible;

    public PluginCustomEditorView()
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        Grid.SetRow(_header, 0);
        Grid.SetRow(_bodyHost, 1);
        grid.Children.Add(_header);
        grid.Children.Add(_bodyHost);
        Content = grid;
    }

    public void FocusViewer()
    {
        if (_rendered is { } content) UiDispatcher.Current.Post(() => content.Focus(), UiDispatchPriority.Input);
        else Focus();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        ReleaseCurrent();
        _model = DataContext as PluginCustomEditorModel;
        if (_model is { } model)
        {
            _header.Folder = model.Location.Folder;
            _header.FileName = model.Location.Label;
            _header.CopyText = model.Path;
            _header.RevealPath = model.Path;
            if (_visible) _ = OpenAsync(model);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _visible = true;
        _webviewHost?.SetHostVisible(true);
        if (_model is { } model && !_open && !_opening)
        {
            _ = OpenAsync(model);
        }
        else if (_open && _plugin is { } plugin && _model is { } openModel)
        {
            _ = PluginWorkbench.InvokeQuietlyAsync(plugin, "view.visibility", new JsonArray(JsonValue.Create(openModel.InstanceId), JsonValue.Create(true)));
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _visible = false;
        _webviewHost?.SetHostVisible(false);
        if (_open && _plugin is { } plugin && _model is { } model)
        {
            _ = PluginWorkbench.InvokeQuietlyAsync(plugin, "view.visibility", new JsonArray(JsonValue.Create(model.InstanceId), JsonValue.Create(false)));
        }
    }

    private async Task OpenAsync(PluginCustomEditorModel model)
    {
        if (_opening || _open) return;
        _opening = true;
        ShowLoading();
        try
        {
            var fileName = Path.GetFileName(model.Path);
            _ = model.Workbench.Manager.FireAsync($"onFile:{fileName}");
            var plugin = await model.Workbench.Manager.EnsureActiveAsync(model.Host.Id, waitForActivation: true);
            if (!ReferenceEquals(_model, model)) return;
            if (plugin is null)
            {
                ShowError(PluginText.Get("编辑器插件未运行。", "The custom editor plugin is not running."), model.Host.LastError);
                return;
            }
            if (!plugin.Providers.Contains(("editor", model.Contribution.Id)))
            {
                ShowError(
                    PluginText.Get("插件未注册该文件编辑器。", "The plugin did not register this file editor."),
                    $"octopus.editors.register('{model.Contribution.Id}', …) was not called in activate().");
                return;
            }

            PluginWebviewHostControl? pendingWebview = null;
            if (model.Contribution.Renderer == ViewRendererKind.Webview)
            {
                if (model.Workbench.Webviews is null || string.IsNullOrWhiteSpace(model.Contribution.Entry))
                {
                    ShowError(PluginText.Get("WebView 渲染器不可用。", "The WebView renderer is unavailable."), model.Contribution.Entry);
                    return;
                }
                try
                {
                    var session = model.Workbench.Webviews.CreateSession(plugin, model.InstanceId, model.Contribution.Entry);
                    pendingWebview = new PluginWebviewHostControl(session);
                    pendingWebview.SetHostVisible(_visible);
                }
                catch (PluginApiException ex)
                {
                    ShowError(PluginText.Get("无法打开 WebView 编辑器。", "Unable to open WebView editor."), ex.Message);
                    return;
                }
            }

            _plugin = plugin;
            _renderer = new UiRenderer(
                model.Workbench.SinkFor(plugin, model.InstanceId),
                plugin.Package.Directory,
                () => plugin.Grants.Has("net") ? plugin.Grants.Details("net") : []);
            model.Workbench.Attach(plugin.Id, model.InstanceId, this);

            var fileInfo = new FileInfo(model.Path);
            var context = new JsonObject
            {
                ["instanceId"] = model.InstanceId,
                ["visible"] = _visible,
                ["size"] = new JsonObject
                {
                    ["class"] = Bounds.Width switch { 0 => "regular", < 480 => "compact", < 1100 => "regular", _ => "wide" },
                    ["width"] = Math.Round(Bounds.Width),
                    ["height"] = Math.Round(Bounds.Height),
                },
                ["document"] = new JsonObject
                {
                    ["path"] = model.Path,
                    ["name"] = fileName,
                    ["size"] = fileInfo.Exists ? fileInfo.Length : 0L,
                    ["isBinary"] = PluginCustomEditorService.DetectBinary(model.Path),
                },
            };
            if (pendingWebview is not null)
            {
                context["webview"] = new JsonObject
                {
                    ["baseUrl"] = pendingWebview.Session.BaseUri.AbsoluteUri,
                    ["supported"] = pendingWebview.IsNativeWebView,
                };
            }

            try
            {
                var json = await plugin.InvokeAsync(
                    "view.open",
                    new JsonArray(JsonValue.Create("editor"), JsonValue.Create(model.Contribution.Id), context),
                    OpenTimeout);

                if (!ReferenceEquals(_model, model)) return;
                var result = JsonNode.Parse(json) as JsonObject;
                model.SetCanSave(result?["canSave"] is JsonValue cs && cs.TryGetValue<bool>(out var canSave) && canSave);
                _open = true;

                if (pendingWebview is not null)
                {
                    _webviewHost?.Dispose();
                    _webviewHost = pendingWebview;
                    pendingWebview = null;
                    if (_webviewHost.IsNativeWebView)
                    {
                        UiRenderer.DisposeTree(_rendered);
                        _rendered = null;
                        _bodyHost.Child = _webviewHost;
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
            }
            finally
            {
                pendingWebview?.Dispose();
            }
        }
        catch (Exception ex) when (ex is PluginInvokeException or TimeoutException or JsonException)
        {
            ShowError(PluginText.Get("自定义编辑器打开失败。", "Custom editor failed to open."), ex.Message);
        }
        finally
        {
            _opening = false;
        }
    }

    public void Update(JsonNode? tree)
    {
        if (_open) Render(tree);
    }

    public void Chrome(JsonObject change)
    {
        if (_model is null) return;
        if (change["dirty"] is JsonValue d && d.TryGetValue<bool>(out var dirty))
        {
            _model.SetChromeDirty(dirty);
        }
    }

    public void Error(string message) => _plugin?.Write(PluginLogLevel.Error, $"{_model?.InstanceId} render: {message}");

    private void Render(JsonNode? tree)
    {
        if (_webviewHost is { IsNativeWebView: true }) return;
        if (_renderer is null) return;
        var previous = _rendered;
        _rendered = _renderer.Render(tree, previous);
        if (_webviewHost is not null)
        {
            _webviewHost.SetFallbackContent(_rendered);
            if (!ReferenceEquals(_bodyHost.Child, _webviewHost)) _bodyHost.Child = _webviewHost;
            return;
        }
        if (!ReferenceEquals(_bodyHost.Child, _rendered)) _bodyHost.Child = _rendered;
    }

    private void ShowLoading()
    {
        UiRenderer.DisposeTree(_rendered);
        _rendered = null;
        _bodyHost.Child = new Skeleton { IsLoading = true, Lines = 5, Margin = new Thickness(24) };
    }

    private void ShowError(string title, string? detail)
    {
        UiRenderer.DisposeTree(_rendered);
        _rendered = null;
        _bodyHost.Child = new EmptyState
        {
            Title = title,
            Description = detail ?? "",
            Icon = new LucideIcon { Kind = LucideIconKind.TriangleAlert, Size = 24 },
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(16),
        };
    }

    private void ReleaseCurrent()
    {
        if (_open && _plugin is { } plugin && _model is { } model)
        {
            model.Workbench.Detach(plugin.Id, model.InstanceId, this);
            if (plugin.State == PluginHostState.Running)
            {
                _ = PluginWorkbench.InvokeQuietlyAsync(plugin, "view.close", new JsonArray(JsonValue.Create(model.InstanceId)));
            }
        }
        _open = false;
        _plugin = null;
        _renderer = null;
        _webviewHost?.Dispose();
        _webviewHost = null;
        UiRenderer.DisposeTree(_rendered);
        _rendered = null;
        _bodyHost.Child = null;
    }
}
