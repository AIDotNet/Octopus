using AwA.Arc.Terminal;
using Xunit;

namespace Octopus.Terminal.AwAUI.Tests;

public sealed class TerminalReflowTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    public void WidthRoundTrip_PreservesActiveAndHistoricalRows(int extraLines)
    {
        using var core = TerminalCore.Create(new TerminalCoreOptions(new TerminalSize(40, 6)));
        var vt = core.Backend;
        var line = new string('A', 30) + "END";
        vt.Feed(line + "\r\n" + string.Concat(Enumerable.Repeat("x\r\n", extraLines)));
        core.Resize(new TerminalSize(20, 6));
        vt.Scroll(ViewportScroll.Top);
        var narrow = vt.CaptureFrame();
        Assert.Equal(line, narrow.Rows[0].GetPlainText() + narrow.Rows[1].GetPlainText());
        Assert.True(narrow.Rows[0].Flags.HasFlag(RowFlags.SoftWrapped));
        Assert.True(narrow.Rows[1].Flags.HasFlag(RowFlags.WrapContinuation));
        core.Resize(new TerminalSize(40, 6));
        var restored = vt.CaptureFrame();
        Assert.Equal(line, restored.Rows[0].GetPlainText());
        Assert.Equal(extraLines == 0 ? "" : "x", restored.Rows[1].GetPlainText());
    }

    [Fact]
    public void Widen_JoinsOnlySoftWrapsAndPreservesCursor()
    {
        using var core = TerminalCore.Create(new TerminalCoreOptions(new TerminalSize(20, 6)));
        var vt = core.Backend;
        var line = new string('A', 30) + "END";
        vt.Feed("first\r\n" + line);
        core.Resize(new TerminalSize(40, 6));
        var frame = vt.CaptureFrame();
        Assert.Equal("first", frame.Rows[0].GetPlainText());
        Assert.Equal(line, frame.Rows[1].GetPlainText());
        Assert.Equal(1, frame.Cursor.Row);
        Assert.Equal(line.Length, frame.Cursor.Column);
        vt.Feed("!");
        Assert.Equal(line + "!", vt.CaptureFrame().Rows[1].GetPlainText());
    }

    [Fact]
    public void Reflow_KeepsWideGlyphsGraphemesAndLinksTogether()
    {
        using var core = TerminalCore.Create(new TerminalCoreOptions(new TerminalSize(16, 6)));
        var vt = core.Backend;
        vt.Feed("abc\x1b[31m\x1b]8;;https://example.org\u0007中e\u0301\x1b]8;;\u0007\x1b[0m!");
        core.Resize(new TerminalSize(4, 6));
        var narrow = vt.CaptureFrame();
        Assert.Equal("abc", narrow.Rows[0].GetPlainText());
        Assert.Equal("中e\u0301!", narrow.Rows[1].GetPlainText());
        Assert.Equal(CellWidth.SpacerTail, TCell.Width(narrow.Rows[1].Cells[1]));
        Assert.True(TCell.Hyperlink(narrow.Rows[1].Cells[0]));
        core.Resize(new TerminalSize(16, 6));
        var restored = vt.CaptureFrame();
        Assert.Equal("abc中e\u0301!", restored.Rows[0].GetPlainText());
        Assert.Equal(7, restored.Cursor.Column);
        var style = restored.Rows[0].Styles[TCell.StyleIndex(restored.Rows[0].Cells[3])];
        Assert.Equal(TerminalColor.Palette(1), style.Foreground);
        Assert.Equal("https://example.org", restored.Links[style.HyperlinkId - 1]);
    }

    [Fact]
    public void Reflow_RespectsHistoryCapAndKeepsRightMarginPending()
    {
        using var vt = new ArcTerminal.ManagedVtBackend(12, 2, 2);
        vt.Feed("abcdefghijkl\r\nmnopqrstuvwx");
        vt.Resize(4, 2);
        Assert.Equal(4, vt.CaptureFrame().Scrollbar.TotalRows);
        vt.Feed("y");
        Assert.Equal("y", vt.CaptureFrame().Rows[1].GetPlainText());
    }

    [Fact]
    public void Reflow_TracksSelectionAndRebuildsSearchResults()
    {
        using var core = TerminalCore.Create(new TerminalCoreOptions(new TerminalSize(16, 6)));
        core.Write("abcd1234abcd"u8);
        var vt = core.Backend;
        vt.Select(SelectionRequest.Range(new ViewportPoint(2, 0), new ViewportPoint(9, 0)));
        vt.Search("abcd");
        core.Resize(new TerminalSize(4, 6));
        Assert.Equal("cd1234ab", vt.GetSelectedText());
        Assert.Equal(2, vt.CaptureFrame().Search?.TotalMatches);
        core.Resize(new TerminalSize(16, 6));
        Assert.Equal("cd1234ab", vt.GetSelectedText());
    }

    [Fact]
    public void ResizeInAlternateScreen_ReflowsHiddenPrimaryBuffer()
    {
        using var core = TerminalCore.Create(new TerminalCoreOptions(new TerminalSize(16, 6)));
        core.Write("abcdefghijkl\u001b[?1049hALT"u8);
        core.Resize(new TerminalSize(4, 6));
        core.Write("\u001b[?1049l"u8);
        core.Resize(new TerminalSize(16, 6));
        Assert.Equal("abcdefghijkl", core.Backend.CaptureFrame().Rows[0].GetPlainText());
    }
}
