using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Localization;
using ArcButton = AwA.Arc.Button;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Explorer;

/// <summary>
/// 1:1 Avalonia <c>TunnelsTabView</c>: SSH tunnels panel displaying port-forwarding specs, live state dot,
/// start/stop switch/button controls, and localhost preview links.
/// </summary>
public sealed class AwTunnelsPanelView : Component
{
    public IReadOnlyList<AwTunnelRow> Tunnels { get; set; } = [];

    public Action<AwTunnelRow>? OnToggleTunnel { get; set; }

    public Action<string>? OnOpenPreviewUrl { get; set; }

    public Action? OnAddTunnel { get; set; }

    public Action<AwTunnelRow>? OnDeleteTunnel { get; set; }

    protected override void OnMount()
    {
        AwExplorerStyles.EnsureRegistered();
    }

    protected override Node Build()
    {
        AwExplorerStyles.EnsureRegistered();
        var rows = new NodeList();
        foreach (var row in Tunnels)
        {
            var captured = row;
            var actions = new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; gap: 4px; flex-shrink: 0;",
                Children =
                {
                    new ArcButton
                    {
                        Variant = row.IsRunning ? ButtonVariant.Danger : ButtonVariant.Primary,
                        Size = ControlSize.Small,
                        OnClick = _ => OnToggleTunnel?.Invoke(captured),
                        Rest = new AttributeDictionary { ["data-slot"] = "tunnel-toggle-btn" },
                        Children = new NodeList { new Icon { Document = row.IsRunning ? ArcIcons.Square : ArcIcons.Play, Size = "12px" } },
                    },
                },
            };

            if (row.IsRunning && row.LocalPreviewUrl is { } previewUrl)
            {
                actions.Children.Add(new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => OnOpenPreviewUrl?.Invoke(previewUrl),
                    Rest = new AttributeDictionary { ["data-slot"] = "tunnel-preview-btn" },
                    Children = new NodeList { new Icon { Document = ArcIcons.Globe, Size = "12px" } },
                });
            }

            if (OnDeleteTunnel is not null)
            {
                actions.Children.Add(new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => OnDeleteTunnel?.Invoke(captured),
                    Children = new NodeList { new Icon { Document = ArcIcons.Trash2, Size = "12px" } },
                });
            }

            rows.Add(new Div
            {
                Key = row.Spec.Id,
                Class = "octopus-collab-card",
                Attributes = { ["data-slot"] = "tunnel-row-card" },
                Children =
                {
                    new Div
                    {
                        Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between; gap: 6px;",
                        Children =
                        {
                            new Div
                            {
                                Style = "display: flex; flex-direction: row; align-items: center; gap: 6px; min-width: 0; flex: 1;",
                                Children =
                                {
                                    new Div { Class = row.IsRunning ? "octopus-tunnel-dot running" : "octopus-tunnel-dot" },
                                    new Span
                                    {
                                        Class = "octopus-tree-name",
                                        Style = "font-weight: 500;",
                                        Children = { new Text(string.IsNullOrWhiteSpace(row.Spec.Name) ? row.Spec.Id : row.Spec.Name) },
                                    },
                                },
                            },
                            actions,
                        },
                    },
                    new Span
                    {
                        Class = "octopus-explorer-hint",
                        Style = "font-family: var(--arc-font-mono); padding-left: 14px;",
                        Children = { new Text(row.MappingLabel) },
                    },
                },
            });
        }

        var addTip = AppLangResources.Get(AppLangResourceKind.TunnelsNew);

        return new Div
        {
            Attributes = { ["data-slot"] = "tunnels-panel-view" },
            Style = "display: flex; flex-direction: column; width: 100%; height: 100%; min-height: 0;",
            Children =
            {
                new Div
                {
                    Class = "octopus-explorer-header",
                    Children =
                    {
                        new Span
                        {
                            Class = "octopus-explorer-project-title",
                            Children = { new Text(AppLangResources.Get(AppLangResourceKind.ExplorerTabTunnels)) },
                        },
                        new Div
                        {
                            Class = "octopus-explorer-icon-btn",
                            Attributes = { ["title"] = addTip, ["aria-label"] = addTip },
                            OnClick = _ => OnAddTunnel?.Invoke(),
                            Children = [new Icon { Document = ArcIcons.Plus, Size = "14px" }],
                        },
                    },
                },
                new ScrollArea
                {
                    Orientation = ScrollOrientation.Vertical,
                    ShowFadeMask = false,
                    Class = "flex-1 min-h-0",
                    Children = new NodeList
                    {
                        rows.Count == 0
                            ? new Div
                            {
                                Class = "octopus-ex-empty-wrap",
                                Children =
                                {
                                    new Div
                                    {
                                        Class = "octopus-ex-empty-icon",
                                        Children = { new Icon { Document = AwExplorerIcons.Waypoints, Size = "18px" } },
                                    },
                                    new Span
                                    {
                                        Class = "octopus-ex-empty-title",
                                        Children = { new Text(AppLangResources.Get(AppLangResourceKind.TunnelsEmptyTitle)) },
                                    },
                                    new ArcButton
                                    {
                                        Variant = ButtonVariant.Secondary,
                                        Size = ControlSize.Small,
                                        OnClick = _ => OnAddTunnel?.Invoke(),
                                        Children = new NodeList { new Text(addTip) },
                                    },
                                },
                            }
                            : new Div
                            {
                                Style = "display: flex; flex-direction: column; gap: 6px; padding: 6px 8px;",
                                Children = rows,
                            },
                    },
                },
            },
        };
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwTunnelsPanelView)other;
        Tunnels = o.Tunnels;
        OnToggleTunnel = o.OnToggleTunnel;
        OnOpenPreviewUrl = o.OnOpenPreviewUrl;
        OnAddTunnel = o.OnAddTunnel;
        OnDeleteTunnel = o.OnDeleteTunnel;
    }
}
