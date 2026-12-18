using AwA.Arc;
using AwAUI.UI;
using ArcButton = AwA.Arc.Button;
using Component = AwAUI.UI.Component;

namespace Octopus.App.AwAUI.Plugins;

public enum AwPluginStatusBarAlignment
{
    Left,
    Right,
}

public sealed record AwPluginStatusBarItem(
    string Id,
    string PluginId,
    string Text,
    string? IconName = null,
    string? Tooltip = null,
    string? CommandId = null,
    AwPluginStatusBarAlignment Alignment = AwPluginStatusBarAlignment.Right,
    int Priority = 0,
    BadgeVariant Tone = BadgeVariant.Default);

/// <summary>Renders plugin-contributed status bar pills grouped into left and right trays.</summary>
public sealed class AwPluginStatusBar : Component
{
    public IReadOnlyList<AwPluginStatusBarItem> Items { get; set; } = [];

    public Action<AwPluginStatusBarItem>? OnItemClicked { get; set; }

    protected override Node Build()
    {
        var left = new NodeList();
        var right = new NodeList();

        foreach (var item in Items.OrderByDescending(static i => i.Priority))
        {
            var pill = BuildItemNode(item);
            if (item.Alignment == AwPluginStatusBarAlignment.Left)
            {
                left.Add(pill);
            }
            else
            {
                right.Add(pill);
            }
        }

        return new Div
        {
            Attributes = { ["data-slot"] = "plugin-status-bar" },
            Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between; "
                + "min-height: 24px; padding: 0 8px; gap: 8px; background-color: var(--arc-surface-muted); "
                + "border-top: 1px solid var(--arc-border-subtle);",
            Children =
            {
                new Div
                {
                    Attributes = { ["data-slot"] = "plugin-status-bar-left" },
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 6px;",
                    Children = left,
                },
                new Div
                {
                    Attributes = { ["data-slot"] = "plugin-status-bar-right" },
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 6px;",
                    Children = right,
                },
            },
        };
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwPluginStatusBar)other;
        Items = o.Items;
        OnItemClicked = o.OnItemClicked;
    }

    private Node BuildItemNode(AwPluginStatusBarItem item)
    {
        var captured = item;
        var children = new NodeList();
        if (!string.IsNullOrWhiteSpace(item.IconName))
        {
            children.Add(new Icon { Document = AwPluginIconCatalog.Resolve(item.IconName), Size = "12px" });
        }

        children.Add(new Span
        {
            Style = children.Count > 0 ? "margin-left: 4px; font-size: var(--arc-type-xs);" : "font-size: var(--arc-type-xs);",
            Children = { new Text(item.Text) },
        });

        Node button = new Div
        {
            Key = item.Id,
            Attributes =
            {
                ["data-slot"] = "plugin-status-bar-item",
                ["data-item-id"] = item.Id,
                ["data-plugin-id"] = item.PluginId,
            },
            Children =
            {
                new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => OnItemClicked?.Invoke(captured),
                    Children = children,
                },
            },
        };

        if (!string.IsNullOrWhiteSpace(item.Tooltip))
        {
            return new Tooltip
            {
                Key = $"tip-{item.Id}",
                Content = item.Tooltip!,
                Children = new NodeList { button },
            };
        }

        return button;
    }
}
