using AwA.Arc;
using AwAUI.UI;
using ArcButton = AwA.Arc.Button;
using Component = AwAUI.UI.Component;

namespace Octopus.App.AwAUI.Explorer;

/// <summary>SSH tunnels panel displaying port-forwarding specs, live status, start/stop controls, and preview links.</summary>
public sealed class AwTunnelsPanelView : Component
{
    public IReadOnlyList<AwTunnelRow> Tunnels { get; set; } = [];

    public Action<AwTunnelRow>? OnToggleTunnel { get; set; }

    public Action<string>? OnOpenPreviewUrl { get; set; }

    public Action? OnAddTunnel { get; set; }

    public Action<AwTunnelRow>? OnDeleteTunnel { get; set; }

    protected override Node Build()
    {
        var rows = new NodeList();
        foreach (var row in Tunnels)
        {
            var captured = row;
            var actions = new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; gap: 4px;",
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

            rows.Add(new Card
            {
                Key = row.Spec.Id,
                Rest = new AttributeDictionary { ["data-slot"] = "tunnel-row-card" },
                Children = new NodeList
                {
                    new Div
                    {
                        Style = "display: flex; flex-direction: column; gap: 4px; padding: 8px 10px;",
                        Children =
                        {
                            new Div
                            {
                                Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between; gap: 6px;",
                                Children =
                                {
                                    new Div
                                    {
                                        Style = "display: flex; flex-direction: row; align-items: center; gap: 6px;",
                                        Children =
                                        {
                                            new Span
                                            {
                                                Style = "font-size: var(--arc-type-sm); font-weight: 600;",
                                                Children = { new Text(string.IsNullOrWhiteSpace(row.Spec.Name) ? row.Spec.Id : row.Spec.Name) },
                                            },
                                            new Badge
                                            {
                                                Variant = row.IsRunning ? BadgeVariant.Success : BadgeVariant.Outline,
                                                ShowDot = row.IsRunning,
                                                Children = new NodeList { new Text(row.StatusText) },
                                            },
                                        },
                                    },
                                    actions,
                                },
                            },
                            new Span
                            {
                                Style = "font-family: var(--arc-font-mono); font-size: var(--arc-type-xs); color: var(--arc-text-secondary);",
                                Children = { new Text(row.MappingLabel) },
                            },
                        },
                    },
                },
            });
        }

        return new Div
        {
            Attributes = { ["data-slot"] = "tunnels-panel-view" },
            Style = "display: flex; flex-direction: column; width: 100%; height: 100%; padding: 8px; gap: 8px;",
            Children =
            {
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between;",
                    Children =
                    {
                        new Span
                        {
                            Style = "font-size: var(--arc-type-sm); font-weight: 600;",
                            Children = { new Text("SSH Tunnels") },
                        },
                        new ArcButton
                        {
                            Variant = ButtonVariant.Secondary,
                            Size = ControlSize.Small,
                            OnClick = _ => OnAddTunnel?.Invoke(),
                            Children = new NodeList
                            {
                                new Icon { Document = ArcIcons.Plus, Size = "12px" },
                                new Span { Style = "margin-left: 4px;", Children = { new Text("Add") } },
                            },
                        },
                    },
                },
                new ScrollArea
                {
                    Orientation = ScrollOrientation.Vertical,
                    ShowFadeMask = false,
                    Class = "flex-1",
                    Children = new NodeList
                    {
                        rows.Count == 0
                            ? new EmptyState
                            {
                                Icon = ArcIcons.Server,
                                Title = "No SSH tunnels",
                                Description = "Forward remote ports to localhost to preview remote dev servers.",
                            }
                            : new Div
                            {
                                Style = "display: flex; flex-direction: column; gap: 6px;",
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
