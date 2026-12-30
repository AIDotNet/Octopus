using System.Text.Json.Nodes;
using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Localization;
using Octopus.App.Plugins.Live;
using ArcButton = AwA.Arc.Button;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Plugins;

/// <summary>
/// Hosts a plugin-contributed declarative UI panel inside the Explorer or workspace using
/// <see cref="AwPluginUiRenderer"/> (zero reflection).
/// </summary>
public sealed class AwPluginPanelHost : Component
{
    private AwPluginLiveSurface? _subscribedSurface;

    public string PanelId { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public JsonNode? Tree { get; set; }

    public IAwPluginUiEventSink? EventSink { get; set; }

    public AwPluginLiveSurface? Surface { get; set; }

    public bool IsLoading { get; set; }

    public bool ShowHeader { get; set; } = true;

    public string? ErrorMessage { get; set; }

    public Action? OnRefresh { get; set; }

    /// <summary>Triggers a re-render on the UI thread when properties or the backing live surface change.</summary>
    public void NotifyUpdated()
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

    /// <summary>Binds this host to a live plugin surface and schedules a re-render if mounted.</summary>
    internal void BindSurface(AwPluginLiveSurface? surface)
    {
        Surface = surface;
        SyncSurfaceSubscription();
        if (surface is not null)
        {
            SyncFromSurface(surface);
        }

        NotifyUpdated();
    }

    protected override void OnMount()
    {
        base.OnMount();
        SyncSurfaceSubscription();
        if (Surface is { } surface)
        {
            SyncFromSurface(surface);
        }
    }

    protected override void OnUnmount()
    {
        UnsubscribeSurface();
        base.OnUnmount();
    }

    protected override Node Build()
    {
        var effectivePanelId = PanelId;
        var effectiveTitle = Title;
        var effectiveTree = Tree;
        var effectiveEventSink = EventSink;
        var effectiveIsLoading = IsLoading;
        var effectiveErrorMessage = ErrorMessage;
        var effectiveOnRefresh = OnRefresh;

        if (Surface is { } surface)
        {
            if (string.IsNullOrWhiteSpace(effectivePanelId))
            {
                effectivePanelId = surface.ViewId;
            }

            if (!string.IsNullOrWhiteSpace(surface.Title))
            {
                effectiveTitle = surface.Title;
            }

            effectiveTree = surface.Tree ?? effectiveTree;
            effectiveEventSink = surface.EventSink;
            effectiveIsLoading = surface.IsLoading;
            effectiveErrorMessage = surface.ErrorMessage;
            effectiveOnRefresh ??= () => _ = surface.RefreshAsync();
        }

        Node body;
        if (!string.IsNullOrWhiteSpace(effectiveErrorMessage))
        {
            body = new Alert
            {
                Tone = AlertTone.Danger,
                Title = "Plugin panel error",
                Description = effectiveErrorMessage,
            };
        }
        else if (effectiveIsLoading)
        {
            body = new Div
            {
                Style = "display: flex; align-items: center; justify-content: center; padding: 24px;",
                Children = { new ProgressRing { Indeterminate = true, Size = 24f } },
            };
        }
        else if (effectiveEventSink is not null && effectiveTree is not null)
        {
            var renderer = new AwPluginUiRenderer(effectiveEventSink);
            body = renderer.Render(effectiveTree);
        }
        else
        {
            body = new EmptyState
            {
                Icon = ArcIcons.Package,
                Title = effectiveTitle,
                Description = "Waiting for plugin view output.",
            };
        }

        var root = new Div
        {
            Attributes =
            {
                ["data-slot"] = "plugin-panel-host",
                ["data-panel-id"] = effectivePanelId,
            },
            Style = "display: flex; flex-direction: column; width: 100%; height: 100%; padding: 8px; gap: 8px;",
        };

        if (ShowHeader && (!string.IsNullOrWhiteSpace(effectiveTitle) || effectiveOnRefresh is not null))
        {
            var header = new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between; gap: 6px;",
                Children =
                {
                    new Span
                    {
                        Style = "font-size: var(--arc-type-sm); font-weight: 600;",
                        Children = { new Text(effectiveTitle) },
                    },
                },
            };

            if (effectiveOnRefresh is not null)
            {
                header.Children.Add(new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    Rest = new AttributeDictionary { ["title"] = AppLangResources.Get(AppLangResourceKind.ExplorerRefresh) },
                    OnClick = _ => effectiveOnRefresh.Invoke(),
                    Children = new NodeList { new Icon { Document = ArcIcons.RefreshCw, Size = "12px" } },
                });
            }

            root.Children.Add(header);
        }

        root.Children.Add(new ScrollArea
        {
            Orientation = ScrollOrientation.Vertical,
            ShowFadeMask = false,
            Class = "flex-1",
            Children = new NodeList { body },
        });

        return root;
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwPluginPanelHost)other;
        PanelId = o.PanelId;
        Title = o.Title;
        Tree = o.Tree;
        EventSink = o.EventSink;
        Surface = o.Surface;
        IsLoading = o.IsLoading;
        ShowHeader = o.ShowHeader;
        ErrorMessage = o.ErrorMessage;
        OnRefresh = o.OnRefresh;
        SyncSurfaceSubscription();
    }

    private void SyncSurfaceSubscription()
    {
        if (ReferenceEquals(_subscribedSurface, Surface))
        {
            return;
        }

        UnsubscribeSurface();
        if (IsMounted && Surface is { } next)
        {
            _subscribedSurface = next;
            next.Updated += OnSurfaceUpdated;
        }
    }

    private void UnsubscribeSurface()
    {
        if (_subscribedSurface is { } prev)
        {
            prev.Updated -= OnSurfaceUpdated;
            _subscribedSurface = null;
        }
    }

    private void OnSurfaceUpdated(object? sender, EventArgs e)
    {
        if (sender is not AwPluginLiveSurface surface || !ReferenceEquals(surface, Surface))
        {
            return;
        }

        SyncFromSurface(surface);
        NotifyUpdated();
    }

    private void SyncFromSurface(AwPluginLiveSurface surface)
    {
        PanelId = surface.ViewId;
        Title = surface.Title;
        Tree = surface.Tree;
        EventSink = surface.EventSink;
        IsLoading = surface.IsLoading;
        ErrorMessage = surface.ErrorMessage;
        OnRefresh ??= () => _ = surface.RefreshAsync();
    }

    private void InvalidateIfMounted()
    {
        if (IsMounted)
        {
            Invalidate();
        }
    }
}
