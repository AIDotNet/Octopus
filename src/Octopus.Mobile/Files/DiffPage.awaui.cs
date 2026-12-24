using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Common.Ui;

namespace Octopus.Mobile.Files;

/// <summary>The difference of one changed file.</summary>
public partial class DiffPage
{
    private IReadOnlyList<DiffLineRow>? _measured;
    private double _codeWidth;

    protected override void OnOpened() => Vm.LoadAsync().SafeFireAndForget("CHANGES");

    private double CodeWidth()
    {
        if (Vm.IsWrapped) return 0;
        if (ReferenceEquals(_measured, Vm.Lines)) return _codeWidth;
        _measured = Vm.Lines;
        return _codeWidth = CodeText.WidthOf(_measured.Select(line => line.Text), Vm.NumberWidth);
    }

    private Tap LineRow(object? item)
    {
        var line = (DiffLineRow)item!;
        var columns = new NodeList();
        if (!line.IsHunk)
        {
            columns.Add(CodeText.Column(line.Number, "codeNum", "grid-column: 1; grid-row: 1; " + Css("width", Vm.NumberWidth)));
            columns.Add(CodeText.Column(line.Marker, "diffMarker", "grid-column: 2; grid-row: 1;"));
        }
        columns.Add(CodeText.Column(line.Text, Vm.IsWrapped ? "codeText wrap-text" : "codeText", "grid-column: 3; grid-row: 1;"));

        var kind = line.IsAdded ? "added" : line.IsRemoved ? "removed" : line.IsHunk ? "hunk" : line.IsNote ? "note" : "";
        return new Tap
        {
            Class = ReferenceEquals(line, Vm.SelectedLine) ? "lbi selected" : "lbi",
            OnClick = _ => Vm.SelectedLine = line,
            Children = [new Div { Class = $"p diffLine {kind}", Children = [new Div { Class = "g codeRow diff", Children = columns }] }],
        };
    }
}
