using Octopus.App.Plugins.Live;
using Octopus.Core.Plugins;
using Octopus.Storage;

namespace Octopus.App.Sidebar;

/// <summary>Per-window order backed by desktop preferences. Disabled plugin views keep their saved position.</summary>
internal sealed class NavigationOrder
{
    public const string Projects = "projects";
    public const string Fleet = "fleet";
    public const string Bots = "bots";
    public const string Marketplace = "marketplace";
    public const string Calendar = "calendar";
    public const string SwitchToSingle = "single-sidebar";
    public const string PluginPrefix = "view:";

    private static readonly string[] Required = [Projects, Fleet, Bots, Marketplace];
    private readonly ISettingsStore? _settings;
    private readonly List<string> _items = [];

    public NavigationOrder(ISettingsStore? settings)
    {
        _settings = settings;
        foreach (var id in settings?.Current.Layout.NavigationItems ?? [])
        {
            if (IsPageId(id) && !_items.Contains(id))
            {
                _items.Add(id);
            }
        }

        foreach (var id in Required)
        {
            if (!_items.Contains(id))
            {
                _items.Add(id);
            }
        }
    }

    public IReadOnlyList<string> Items => _items;

    public event EventHandler? Changed;

    public bool IsDefault => _items.SequenceEqual(Required);

    public static bool IsRequired(string id) => Required.Contains(id);

    // Only global views with a native page renderer belong here. Project tabs, panels and commands keep their own launchers.
    public static bool IsPluginPage(ViewContribution contribution) =>
        contribution is { Launcher: true, Singleton: ViewSingleton.App, Renderer: ViewRendererKind.Ui };

    public static string PluginPageId(AwPluginViewDescriptor view) => PluginPrefix + view.PluginId + "/" + view.Id;

    private static bool IsPageId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        if (id == Calendar || IsRequired(id)) return true;
        if (!id.StartsWith(PluginPrefix, StringComparison.Ordinal)) return false;
        var separator = id.IndexOf('/', PluginPrefix.Length);
        return separator > PluginPrefix.Length && separator < id.Length - 1;
    }

    public static string CurrentPage(AwSidebarState state) => state switch
    {
        { IsFleetActive: true } => Fleet,
        { IsPluginMarketplaceActive: true } => Marketplace,
        { IsBotMode: true } => Bots,
        _ => Projects,
    };

    public bool IsPinned(string id) => _items.Contains(id);

    public void Unpin(string id)
    {
        if (!IsRequired(id) && _items.Remove(id))
        {
            Save();
        }
    }

    // The target is a stable id, so hiding a plugin or filtering the picker cannot shift the insertion point.
    public void PlaceBefore(string id, string? before)
    {
        if (!IsPageId(id) || id == before) return;

        var next = before is null ? _items.Count : _items.IndexOf(before);
        if (next < 0) return;

        var previous = _items.IndexOf(id);
        if (previous >= 0)
        {
            if (previous < next) next--;
            if (previous == next) return;
            _items.RemoveAt(previous);
        }

        _items.Insert(next, id);
        Save();
    }

    public void Reset()
    {
        _items.Clear();
        _items.AddRange(Required);
        Save();
    }

    private void Save()
    {
        _settings?.UpdateQuiet(s => s.Layout.NavigationItems = IsDefault ? [] : [.. _items]);
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
