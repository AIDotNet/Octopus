using AwAUI.UI;

namespace Octopus.Mobile.Files;

/// <summary>Rows of code, and how wide they are: a list that only builds what is on screen cannot measure the rest.</summary>
internal static class CodeText
{
    /// <summary>One character of the 12 px code font; wide scripts take two.</summary>
    private const double CharacterWidth = 7.3;

    /// <summary>The numbers, the gaps between the columns and the margins of a row.</summary>
    private const double RowExtras = 60;

    /// <summary>The width the longest line needs next to a column of <paramref name="numberWidth"/>.</summary>
    public static double WidthOf(IEnumerable<string> lines, double numberWidth)
    {
        var longest = 0;
        foreach (var line in lines) longest = Math.Max(longest, ColumnsOf(line));
        return longest * CharacterWidth + numberWidth + RowExtras;
    }

    internal static int ColumnsOf(string line)
    {
        var columns = 0;
        foreach (var character in line)
        {
            columns += character == '\t' ? 8 : character >= '\u1100' ? 2 : 1;
        }
        return columns;
    }

    public static Text Column(string text, string kind, string style = "") => new(text) { Class = $"t {kind}", Style = style };
}
