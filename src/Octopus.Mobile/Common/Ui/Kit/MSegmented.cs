using System.Globalization;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Button = AwAUI.UI.Button;

namespace Octopus.Mobile.Common.Ui;

/// <summary>A few choices side by side with an indicator that glides to the chosen one.</summary>
public sealed partial class MSegmented : Component
{
    public IReadOnlyList<string>? Items { get; set; }
    public int SelectedIndex { get; set; }
    public Action<int>? SelectedIndexChanged { get; set; }
    public bool Disabled { get; set; }
    public string? Class { get; set; }
    public string? Style { get; set; }
    public string? Name { get; set; }

    protected override Node Build()
    {
        var items = Items ?? [];
        var parts = new NodeList();
        if (items.Count > 0 && SelectedIndex >= 0 && SelectedIndex < items.Count)
        {
            var width = (100.0 / items.Count).ToString("0.####", CultureInfo.InvariantCulture);
            parts.Add(new Div
            {
                Class = "m-seg-glider",
                Style = $"width: {width}%; transform: translateX({(SelectedIndex * 100).ToString(CultureInfo.InvariantCulture)}%);",
            });
        }
        for (var i = 0; i < items.Count; i++)
        {
            var index = i;
            var item = new Button
            {
                Disabled = Disabled,
                Role = Role.Radio,
                Children = [new Text(items[i])],
                OnPointerDown = KitParts.PreserveFocusOnPointerDown,
                OnClick = e =>
                {
                    KitParts.CommitActiveComposition(e);
                    if (index == SelectedIndex) return;
                    Haptics.Trigger(HapticKind.Selection);
                    SelectedIndexChanged?.Invoke(index);
                },
            }.With(i == SelectedIndex ? "tap m-seg-item selected" : "tap m-seg-item");
            item.Attributes["aria-checked"] = i == SelectedIndex ? "true" : "false";
            parts.Add(item);
        }
        return new Div { Children = [new Div { Class = "m-seg-row", Children = parts }] }.With("m-seg", Class, Name, Style);
    }
}
