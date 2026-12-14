using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Octopus.App.Composition;
using Octopus.App.Plugins.Rendering;
using Octopus.App.Services;
using Octopus.Plugins.Runtime;

namespace Octopus.App.Plugins;

/// <summary>
/// Declarative XAML mount point (<c>&lt;plugins:PluginSlot SlotId="file.header.actions" /&gt;</c>) for plugin
/// fragments registered via <c>contributes.slots</c> + <c>octopus.slots.register</c>.
/// Zero-cost when empty: stays collapsed (<c>IsVisible = false</c>) and allocates no child controls or JS calls.
/// </summary>
public sealed class PluginSlot : UserControl
{
    public static readonly StyledProperty<string> SlotIdProperty =
        AvaloniaProperty.Register<PluginSlot, string>(nameof(SlotId), "");

    public static readonly StyledProperty<Orientation> OrientationProperty =
        AvaloniaProperty.Register<PluginSlot, Orientation>(nameof(Orientation), Orientation.Horizontal);

    public static readonly StyledProperty<double> SpacingProperty =
        AvaloniaProperty.Register<PluginSlot, double>(nameof(Spacing), 4.0);

    public static readonly StyledProperty<string?> FilePathProperty =
        AvaloniaProperty.Register<PluginSlot, string?>(nameof(FilePath));

    public static readonly StyledProperty<string?> ItemIdProperty =
        AvaloniaProperty.Register<PluginSlot, string?>(nameof(ItemId));

    private static readonly TimeSpan RenderTimeout = TimeSpan.FromSeconds(4);
    private static long s_nextInstance;

    private readonly List<SlotFragment> _fragments = [];
    private StackPanel? _panel;
    private PluginSlotsService? _slots;
    private PluginWorkbench? _workbench;
    private IProjectService? _projects;
    private bool _attached;
    private int _renderEpoch;

    public PluginSlot()
    {
        IsVisible = false;
    }

    public string SlotId { get => GetValue(SlotIdProperty); set => SetValue(SlotIdProperty, value); }
    public Orientation Orientation { get => GetValue(OrientationProperty); set => SetValue(OrientationProperty, value); }
    public double Spacing { get => GetValue(SpacingProperty); set => SetValue(SpacingProperty, value); }
    public string? FilePath { get => GetValue(FilePathProperty); set => SetValue(FilePathProperty, value); }
    public string? ItemId { get => GetValue(ItemIdProperty); set => SetValue(ItemIdProperty, value); }

    /// <summary>Optional explicit service injection (primarily for headless tests).</summary>
    internal void ConfigureServices(PluginSlotsService slots, PluginWorkbench workbench, IProjectService? projects = null)
    {
        DetachServiceEvents();
        _slots = slots;
        _workbench = workbench;
        _projects = projects;
        if (_attached)
        {
            _slots.Changed += OnSlotsChanged;
            _ = RefreshAsync();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        EnsureServices();
        if (_slots is not null)
        {
            _slots.Changed -= OnSlotsChanged;
            _slots.Changed += OnSlotsChanged;
        }
        _ = RefreshAsync();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _attached = false;
        DetachServiceEvents();
        ClearFragments();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == OrientationProperty && _panel is not null)
        {
            _panel.Orientation = Orientation;
        }
        else if (change.Property == SpacingProperty && _panel is not null)
        {
            _panel.Spacing = Spacing;
        }
        else if (_attached && (change.Property == SlotIdProperty || change.Property == FilePathProperty || change.Property == ItemIdProperty))
        {
            _ = RefreshAsync();
        }
    }

    private void EnsureServices()
    {
        _slots ??= AppHost.Services.GetService(typeof(PluginSlotsService)) as PluginSlotsService;
        _workbench ??= AppHost.Services.GetService(typeof(PluginWorkbench)) as PluginWorkbench;
        _projects ??= AppHost.Services.GetService(typeof(IProjectService)) as IProjectService;
    }

    private void DetachServiceEvents() => _slots?.Changed -= OnSlotsChanged;

    private void OnSlotsChanged(object? sender, string? slotName)
    {
        if (!_attached) return;
        if (slotName is not null && !string.Equals(slotName, SlotId, StringComparison.Ordinal)) return;
        _ = RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        var epoch = ++_renderEpoch;
        var slotId = SlotId;
        if (!_attached || _slots is null || _workbench is null || string.IsNullOrWhiteSpace(slotId))
        {
            ClearFragments();
            return;
        }

        // Fast zero-allocation exit when no plugin contributes to this slot.
        if (!_slots.HasAny(slotId))
        {
            ClearFragments();
            return;
        }

        var entries = _slots.EntriesFor(slotId);
        // Trigger lazy onSlot:<slotId> activation once if any targeting plugin is still inactive.
        if (entries.Any(e => e.Host.State == PluginHostState.Inactive))
        {
            _ = _workbench.Manager.FireAsync($"onSlot:{slotId}");
            foreach (var entry in entries)
            {
                if (entry.Host.State == PluginHostState.Inactive)
                {
                    await _workbench.Manager.EnsureActiveAsync(entry.Host.Id);
                }
            }
            if (epoch != _renderEpoch || !_attached) return;
            entries = _slots.EntriesFor(slotId);
        }

        var registered = entries.Where(e => e.IsRegistered && e.Host.State == PluginHostState.Running).ToList();
        if (registered.Count == 0)
        {
            ClearFragments();
            return;
        }

        ClearFragments();
        var panel = _panel ??= new StackPanel
        {
            Orientation = Orientation,
            Spacing = Spacing,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (!ReferenceEquals(Content, panel)) Content = panel;

        var currentProject = _projects?.Current;
        var ctxTemplate = new JsonObject
        {
            ["slot"] = slotId,
            ["projectId"] = currentProject?.Id,
            ["projectPath"] = currentProject?.Path,
            ["filePath"] = FilePath,
            ["itemId"] = ItemId,
        };

        var anyVisible = false;
        foreach (var entry in registered)
        {
            if (epoch != _renderEpoch || !_attached) return;
            var instanceId = $"slot:{entry.Contribution.Id}:{Interlocked.Increment(ref s_nextInstance)}";
            var renderer = new UiRenderer(
                _workbench.SinkFor(entry.Host, instanceId),
                entry.Host.Package.Directory,
                () => entry.Host.Grants.Has("net") ? entry.Host.Grants.Details("net") : []);
            var fragment = new SlotFragment(entry.Host, entry.Contribution.Id, instanceId, _workbench, renderer);
            _workbench.Attach(entry.Host.Id, instanceId, fragment);

            var json = await PluginWorkbench.InvokeQuietlyAsync(
                entry.Host,
                $"slot.render:{entry.Contribution.Id}",
                new JsonArray(JsonValue.Create(instanceId), ctxTemplate.DeepClone()),
                RenderTimeout);

            if (epoch != _renderEpoch || !_attached)
            {
                fragment.Dispose();
                return;
            }

            if (string.IsNullOrWhiteSpace(json) || json == "null")
            {
                fragment.Dispose();
                continue;
            }

            try
            {
                var parsed = JsonNode.Parse(json) as JsonObject;
                var tree = parsed?["tree"];
                if (tree is null)
                {
                    fragment.Dispose();
                    continue;
                }
                fragment.Update(tree);
                _fragments.Add(fragment);
                panel.Children.Add(fragment.HostBorder);
                anyVisible = true;
            }
            catch (JsonException)
            {
                fragment.Dispose();
            }
        }

        IsVisible = anyVisible;
    }

    private void ClearFragments()
    {
        if (_fragments.Count > 0)
        {
            foreach (var f in _fragments) f.Dispose();
            _fragments.Clear();
        }
        _panel?.Children.Clear();
        IsVisible = false;
    }

    private sealed class SlotFragment(
        PluginHost plugin,
        string contributionId,
        string instanceId,
        PluginWorkbench workbench,
        UiRenderer renderer) : IPluginSurface, IDisposable
    {
        private Control? _rendered;
        private bool _disposed;

        public Border HostBorder { get; } = new();

        public void Update(JsonNode? tree)
        {
            if (_disposed) return;
            var previous = _rendered;
            _rendered = renderer.Render(tree, previous);
            if (!ReferenceEquals(HostBorder.Child, _rendered)) HostBorder.Child = _rendered;
        }

        public void Error(string message) => plugin.Write(PluginLogLevel.Error, $"{instanceId} render: {message}");

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            workbench.Detach(plugin.Id, instanceId, this);
            if (plugin.State == PluginHostState.Running)
            {
                _ = PluginWorkbench.InvokeQuietlyAsync(plugin, $"slot.dispose:{contributionId}", new JsonArray(JsonValue.Create(instanceId)));
            }
            UiRenderer.DisposeTree(_rendered);
            _rendered = null;
            HostBorder.Child = null;
        }
    }
}
