using System.Collections;
using AwAUI.Controls;
using AwAUI.UI;

namespace Octopus.Mobile.Common.Ui;

/// <summary>
/// A list that scrolls itself and only builds the rows on screen. Rows are as high as their content; they are built
/// again with the view that owns the list, so what they show may come from anywhere in it.
/// </summary>
public sealed partial class MVirtualList : Component
{
    public IEnumerable? Items { get; set; }

    /// <summary>Builds one row.</summary>
    public Func<object?, Node>? Row { get; set; }

    /// <summary>What most rows are high; only the length of the scroll bar depends on it until they were on screen.</summary>
    public double RowHeight { get; set; } = 48;

    /// <summary>The width of the longest row when rows are wider than the list, which scrolls sideways then; else 0.</summary>
    public double ContentWidth { get; set; }

    public string? Class { get; set; }
    public string? Style { get; set; }
    public string? Name { get; set; }
    public ScrollController? Scroll { get; set; }

    protected override bool PropsEqual(Component other) => false;

    protected override Node Build()
    {
        // The repeater keeps the rows it has while its template is the same one, also when what they show changed.
        var row = Row;
        var list = new ItemsRepeater
        {
            ItemsSource = Items as IList ?? Items?.Cast<object?>().ToList(),
            ItemTemplate = item => row?.Invoke(item) ?? new Div(),
            ItemHeight = null,
            EstimatedItemHeight = RowHeight,
            Overscan = 6,
            ScrollController = Scroll,
            Class = $"m-virtual {Class}",
            Style = $"max-height: none; {(ContentWidth > 0 ? FormattableString.Invariant($"min-width: 100%; width: {ContentWidth:0}px;") : "")} {Style}",
            Attributes = new() { ["data-name"] = Name ?? "" },
        };
        return ContentWidth > 0 ? new Div { Class = "m-virtual-wide", Children = [list] } : list;
    }
}
