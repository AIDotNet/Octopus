using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Localization;
using Octopus.App.Plugins.Live;
using Octopus.Plugins.Runtime;
using ArcButton = AwA.Arc.Button;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Plugins;

/// <summary>
/// Renders plugin-contributed collapsible sidebar sections (<c>contributes.sidebarSections</c>) inside the
/// primary sidebar. Supports both declarative <c>open(ctx)</c> surfaces and <c>getItems</c>/<c>onActivate</c>
/// list providers.
/// </summary>
public sealed class AwPluginSidebarSectionsView : Component
{
    private sealed class SectionEntryState
    {
        public bool Collapsed { get; set; }

        public bool Loading { get; set; }

        public bool Loaded { get; set; }

        public string? Error { get; set; }

        public AwPluginLiveSurface? Surface { get; set; }

        public IReadOnlyList<AwPluginSidebarSectionItemEntry> Items { get; set; } = [];
    }

    private readonly Dictionary<string, SectionEntryState> _entries = new(StringComparer.Ordinal);
    private AwPluginRuntimeHost? _subscribedHost;

    public AwPluginRuntimeHost? PluginHost { get; set; }

    protected override void OnMount()
    {
        base.OnMount();
        SyncSubscription();
        EnsureVisibleSectionsLoaded();
    }

    protected override void OnUnmount()
    {
        UnsubscribeHost();
        DisposeAllSurfaces();
        base.OnUnmount();
    }

    protected override bool PropsEqual(Component other) =>
        other is AwPluginSidebarSectionsView next && ReferenceEquals(PluginHost, next.PluginHost);

    protected override void AdoptProps(Component other)
    {
        var next = (AwPluginSidebarSectionsView)other;
        if (!ReferenceEquals(PluginHost, next.PluginHost))
        {
            PluginHost = next.PluginHost;
            SyncSubscription();
            EnsureVisibleSectionsLoaded();
        }
    }

    protected override Node Build()
    {
        var host = PluginHost;
        var sections = host?.Sidebar.GetVisibleSections() ?? [];
        if (host is null || sections.Count == 0)
        {
            return new Div
            {
                Attributes = { ["data-slot"] = "plugin-sidebar-sections-empty" },
                Style = "display: none;",
            };
        }

        PruneRemovedSections(sections);
        EnsureVisibleSectionsLoaded();

        var container = new Div
        {
            Attributes = { ["data-slot"] = "plugin-sidebar-sections" },
            Style = "display: flex; flex-direction: column; flex-shrink: 0; max-height: 42%; overflow-y: auto; border-top: 1px solid var(--arc-border-subtle); padding: 6px 8px 8px; gap: 6px;",
        };

        for (var i = 0; i < sections.Count; i++)
        {
            var sec = sections[i];
            var entry = GetOrCreateEntry(sec.Id);
            container.Children.Add(BuildSectionCard(sec, entry));
        }

        return container;
    }

    private Node BuildSectionCard(AwPluginSidebarSectionDescriptor sec, SectionEntryState entry)
    {
        var sectionId = sec.Id;
        var card = new Div
        {
            Attributes =
            {
                ["data-slot"] = "plugin-sidebar-section",
                ["data-section-id"] = sectionId,
            },
            Style = "display: flex; flex-direction: column; gap: 4px; min-width: 0;",
        };

        var header = new Div
        {
            Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between; gap: 4px; padding: 2px 4px; border-radius: 6px;",
        };

        var toggle = new Div
        {
            Style = "display: flex; flex-direction: row; align-items: center; gap: 6px; flex: 1; min-width: 0; cursor: pointer;",
            OnClick = evt =>
            {
                _ = evt;
                entry.Collapsed = !entry.Collapsed;
                if (!entry.Collapsed && !entry.Loaded && !entry.Loading)
                {
                    _ = LoadSectionAsync(sectionId, forceReload: false);
                }

                NotifyUpdated();
            },
            Children =
            {
                new Icon
                {
                    Document = entry.Collapsed ? ArcIcons.ChevronRight : ArcIcons.ChevronDown,
                    Size = "12px",
                },
                new Span
                {
                    Style = "font-size: var(--arc-type-xs); font-weight: 600; color: var(--arc-text-secondary); overflow: hidden; text-overflow: ellipsis; white-space: nowrap;",
                    Children = { new Text(sec.DisplayTitle) },
                },
            },
        };

        header.Children.Add(toggle);
        header.Children.Add(new ArcButton
        {
            Variant = ButtonVariant.Ghost,
            Size = ControlSize.Small,
            Rest = new AttributeDictionary { ["title"] = AppLangResources.Get(AppLangResourceKind.ExplorerRefresh) },
            OnClick = evt =>
            {
                _ = evt;
                _ = LoadSectionAsync(sectionId, forceReload: true);
            },
            Children = new NodeList { new Icon { Document = ArcIcons.RefreshCw, Size = "11px" } },
        });
        card.Children.Add(header);

        if (entry.Collapsed)
        {
            return card;
        }

        if (!string.IsNullOrWhiteSpace(entry.Error))
        {
            card.Children.Add(new Div
            {
                Style = "display: flex; flex-direction: column; gap: 4px; padding: 4px 6px;",
                Children =
                {
                    new Span
                    {
                        Style = "font-size: var(--arc-type-xs); color: var(--arc-danger);",
                        Children = { new Text(entry.Error) },
                    },
                    new ArcButton
                    {
                        Variant = ButtonVariant.Secondary,
                        Size = ControlSize.Small,
                        OnClick = evt =>
            {
                _ = evt;
                _ = LoadSectionAsync(sectionId, forceReload: true);
            },
                        Children = new NodeList { new Text("Retry") },
                    },
                },
            });
        }
        else if (entry.Loading && entry.Surface is null && entry.Items.Count == 0)
        {
            card.Children.Add(new Div
            {
                Style = "display: flex; align-items: center; justify-content: center; padding: 10px;",
                Children = { new ProgressRing { Indeterminate = true, Size = 16f } },
            });
        }
        else if (entry.Surface is { Tree: not null } surface)
        {
            var renderer = new AwPluginUiRenderer(surface.EventSink);
            card.Children.Add(new Div
            {
                Style = "display: flex; flex-direction: column; padding: 2px 4px; min-width: 0;",
                Children = { renderer.Render(surface.Tree) },
            });
        }
        else if (entry.Items.Count > 0)
        {
            var list = new Div
            {
                Style = "display: flex; flex-direction: column; gap: 2px; padding: 2px 4px;",
            };

            for (var i = 0; i < entry.Items.Count; i++)
            {
                var item = entry.Items[i];
                var capturedId = item.Id;
                var row = new Div
                {
                    Attributes =
                    {
                        ["data-slot"] = "plugin-sidebar-section-item",
                        ["data-item-id"] = capturedId,
                    },
                    Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between; gap: 6px; padding: 4px 6px; border-radius: 6px; cursor: pointer;",
                    OnClick = evt =>
                    {
                        _ = evt;
                        _ = ActivateSectionItemSafelyAsync(sectionId, capturedId);
                    },
                    Children =
                    {
                        new Span
                        {
                            Style = "font-size: var(--arc-type-xs); color: var(--arc-text-primary); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; flex: 1; min-width: 0;",
                            Children = { new Text(item.Label) },
                        },
                    },
                };

                if (!string.IsNullOrWhiteSpace(item.Badge))
                {
                    row.Children.Add(new Span
                    {
                        Style = "font-size: 10px; color: var(--arc-text-muted); flex-shrink: 0;",
                        Children = { new Text(item.Badge) },
                    });
                }

                list.Children.Add(row);
            }

            card.Children.Add(list);
        }

        return card;
    }

    private SectionEntryState GetOrCreateEntry(string sectionId)
    {
        if (!_entries.TryGetValue(sectionId, out var entry))
        {
            entry = new SectionEntryState();
            _entries[sectionId] = entry;
        }

        return entry;
    }

    private void PruneRemovedSections(IReadOnlyList<AwPluginSidebarSectionDescriptor> activeSections)
    {
        var activeIds = new HashSet<string>(activeSections.Select(static s => s.Id), StringComparer.Ordinal);
        foreach (var id in _entries.Keys.Where(k => !activeIds.Contains(k)).ToList())
        {
            if (_entries.Remove(id, out var removed) && removed.Surface is { } surface)
            {
                surface.Updated -= OnSurfaceUpdated;
                _ = DisposeSurfaceQuietlyAsync(surface);
            }
        }
    }

    private void EnsureVisibleSectionsLoaded()
    {
        var host = PluginHost;
        if (host is null)
        {
            return;
        }

        var sections = host.Sidebar.GetVisibleSections();
        for (var i = 0; i < sections.Count; i++)
        {
            var sec = sections[i];
            var entry = GetOrCreateEntry(sec.Id);
            if (!entry.Collapsed && !entry.Loaded && !entry.Loading)
            {
                _ = LoadSectionAsync(sec.Id, forceReload: false);
            }
        }
    }

    private async Task LoadSectionAsync(string sectionId, bool forceReload)
    {
        var host = PluginHost;
        if (host is null)
        {
            return;
        }

        var entry = GetOrCreateEntry(sectionId);
        if (entry.Loading)
        {
            return;
        }

        if (!forceReload && entry.Loaded)
        {
            return;
        }

        if (forceReload && entry.Surface is { } existingSurface)
        {
            try
            {
                await existingSurface.RefreshAsync().ConfigureAwait(false);
                NotifyUpdated();
                return;
            }
            catch (Exception e) when (e is PluginApiException or PluginInvokeException or TimeoutException or OperationCanceledException)
            {
            }
        }

        entry.Loading = true;
        entry.Error = null;
        NotifyUpdated();

        try
        {
            var content = await host.Sidebar.OpenOrLoadSectionAsync(sectionId).ConfigureAwait(false);
            if (entry.Surface is { } oldSurface)
            {
                oldSurface.Updated -= OnSurfaceUpdated;
                await oldSurface.DisposeAsync().ConfigureAwait(false);
                entry.Surface = null;
            }

            if (content.Surface is { } newSurface)
            {
                newSurface.Updated += OnSurfaceUpdated;
                entry.Surface = newSurface;
                entry.Items = [];
            }
            else
            {
                entry.Items = content.Items;
            }

            entry.Loaded = true;
            entry.Error = null;
        }
        catch (Exception e) when (e is PluginApiException or PluginInvokeException or TimeoutException or OperationCanceledException or System.Text.Json.JsonException)
        {
            entry.Error = e.Message;
            entry.Loaded = true;
        }
        finally
        {
            entry.Loading = false;
            NotifyUpdated();
        }
    }

    private async Task ActivateSectionItemSafelyAsync(string sectionId, string itemId)
    {
        var host = PluginHost;
        if (host is null)
        {
            return;
        }

        try
        {
            await host.Sidebar.ActivateSectionItemAsync(sectionId, itemId).ConfigureAwait(false);
        }
        catch (Exception e) when (e is PluginApiException or PluginInvokeException or TimeoutException or OperationCanceledException)
        {
        }
    }

    private void SyncSubscription()
    {
        if (ReferenceEquals(_subscribedHost, PluginHost))
        {
            return;
        }

        UnsubscribeHost();
        _subscribedHost = PluginHost;
        if (_subscribedHost is not null)
        {
            _subscribedHost.Sidebar.Changed += OnSidebarChanged;
            _subscribedHost.Sidebar.SectionRefreshRequested += OnSectionRefreshRequested;
        }
    }

    private void UnsubscribeHost()
    {
        if (_subscribedHost is null)
        {
            return;
        }

        _subscribedHost.Sidebar.Changed -= OnSidebarChanged;
        _subscribedHost.Sidebar.SectionRefreshRequested -= OnSectionRefreshRequested;
        _subscribedHost = null;
    }

    private void DisposeAllSurfaces()
    {
        foreach (var entry in _entries.Values)
        {
            if (entry.Surface is { } surface)
            {
                surface.Updated -= OnSurfaceUpdated;
                _ = DisposeSurfaceQuietlyAsync(surface);
                entry.Surface = null;
            }
        }

        _entries.Clear();
    }

    private static async Task DisposeSurfaceQuietlyAsync(AwPluginLiveSurface surface)
    {
        try
        {
            await surface.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (e is ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private void OnSidebarChanged(object? sender, EventArgs e) => NotifyUpdated();

    private void OnSectionRefreshRequested(object? sender, string sectionId) =>
        _ = LoadSectionAsync(sectionId, forceReload: true);

    private void OnSurfaceUpdated(object? sender, EventArgs e) => NotifyUpdated();

    private void NotifyUpdated()
    {
        if (!IsMounted)
        {
            return;
        }

        if (Root?.Host?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.Post(InvalidateIfMounted);
            return;
        }

        Invalidate();
    }

    private void InvalidateIfMounted()
    {
        if (IsMounted)
        {
            Invalidate();
        }
    }
}
