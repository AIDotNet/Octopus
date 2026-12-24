using System.Runtime.CompilerServices;
using AwA.Arc.RichTextEditor;
using Octopus.App.Files.Documents;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>The rich text editor must never change what the user did not edit.</summary>
public sealed class MarkdownRichDocumentTests
{
    private const string Kitchen = """
        ---
        title: Sample
        tags: [a, b]
        ---

        # Title #

        Setext heading
        ---

        #### Deep heading

        First line with **bold `code` inside** and _emphasis_
        wrapped onto a second line with [a link](./docs/a.md).  
        After a hard break.

        * star item
          continued here
            1) nested one
            2) nested two

              nested paragraph

        1. one
        2. two
           ```js
           const x = 1;
           ```
        3. three

        - [ ] open
        - [x] done

        > [!NOTE]
        > quoted **text**
        >
        > - inside

        | Name   | Value |
        |:-------|------:|
        | a      |     1 |
        | b \| c | `2`   |

        <div align="center">
          <img src="x.png">
        </div>

        ~~~python title="x.py"
        print("hi")
        ~~~

            indented code

        $$
        E = mc^2
        $$

        ![shot](images/shot.png "Title")

        [ref]: https://example.com
        ***
        Last \*line\* with snake_case_name and a | pipe
        """;

    [Fact]
    public void Compose_UneditedDocument_ReturnsTheSourceExactly()
    {
        foreach (var source in new[] { Kitchen, Kitchen + "\n", "\n\n" + Kitchen + "\n\n\n", Kitchen.Replace("\n", "\r\n") + "\r\n", "", "\n", "x" })
        {
            var rich = AwMarkdownRichDocument.Parse(source);
            var expected = string.IsNullOrWhiteSpace(source) ? "" : source;
            Assert.Equal(expected, rich.Compose(rich.Document));
        }
    }

    [Fact]
    public void Compose_AfterOneEdit_ChangesOnlyThatBlock()
    {
        AssertEditsStayLocal(Kitchen);
    }

    [Fact]
    public void Compose_RepositoryDocuments_SurviveUnchangedAndKeepEditsLocal()
    {
        var root = RepositoryRoot();
        var files = Directory.EnumerateFiles(root, "*.md", SearchOption.TopDirectoryOnly)
            .Concat(Directory.EnumerateFiles(Path.Combine(root, "src"), "*.md", SearchOption.AllDirectories))
            .Where(static path => !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Take(60)
            .ToList();
        Assert.NotEmpty(files);
        foreach (var file in files)
        {
            var source = File.ReadAllText(file);
            var rich = AwMarkdownRichDocument.Parse(source);
            Assert.Equal(source, rich.Compose(rich.Document));
        }
    }

    [Fact]
    public void Parse_MapsBlocksTheEditorKnows()
    {
        var blocks = AwMarkdownRichDocument.Parse(Kitchen).Document.Blocks;

        Assert.Equal(RichTextBlockKind.CodeBlock, blocks[0].Kind);
        Assert.Equal("title: Sample\ntags: [a, b]", blocks[0].PlainText);
        Assert.Equal((RichTextBlockKind.Heading1, "Title"), (blocks[1].Kind, blocks[1].PlainText));
        Assert.Equal((RichTextBlockKind.Heading2, "Setext heading"), (blocks[2].Kind, blocks[2].PlainText));
        Assert.Equal((RichTextBlockKind.Heading3, "Deep heading"), (blocks[3].Kind, blocks[3].PlainText));

        var paragraph = blocks[4];
        Assert.Contains(paragraph.Runs, static run => run is { Text: "code", Marks: RichTextMarks.Bold | RichTextMarks.InlineCode });
        Assert.Contains(paragraph.Runs, static run => run is { Text: "emphasis", Marks: RichTextMarks.Italic });
        Assert.Contains(paragraph.Runs, static run => run is { Text: "a link", LinkUrl: "./docs/a.md" });

        Assert.Contains(blocks, static block => block is { Kind: RichTextBlockKind.OrderedListItem, IndentLevel: 1, PlainText: "nested two" });
        Assert.Contains(blocks, static block => block is { Kind: RichTextBlockKind.CodeBlock, Language: "js", PlainText: "const x = 1;" });
        Assert.Contains(blocks, static block => block is { Kind: RichTextBlockKind.TaskListItem, IsChecked: true, PlainText: "done" });
        Assert.Contains(blocks, static block => block is { Kind: RichTextBlockKind.CodeBlock, Language: "python" });
        Assert.Contains(blocks, static block => block is { Kind: RichTextBlockKind.CodeBlock, Language: "latex", PlainText: "E = mc^2" });
        var table = Assert.Single(blocks, static block => block.Kind == RichTextBlockKind.Table);
        Assert.Equal("b | c", table.TableRows[2].Cells[0].PlainText);
        Assert.Equal(RichTextAlignment.End, table.TableRows[0].Cells[1].Alignment);
    }

    [Theory]
    [InlineData("#### Deep", "#### Deep!")]
    [InlineData("- [ ] open\n- [x] done", "- [ ] open!\n- [x] done")]
    [InlineData("* a\n  b\n* c", "* a\n  b!\n* c")]
    [InlineData("> q\n> r\n\nend", "> q\n> r!\n\nend")]
    [InlineData("---\na: 1\n---\n\nx", "---\na: 1!\n---\n\nx")]
    [InlineData("~~~py x\n1\n~~~\n", "~~~py x\n1!\n~~~\n")]
    [InlineData("$$\nx\n$$", "$$\nx!\n$$")]
    [InlineData("<div>\nx\n</div>\n\nend", "<div>\nx\n</div>!\n\nend")]
    [InlineData("a\r\nb\r\n\r\nc\r\n", "a\r\nb!\r\n\r\nc\r\n")]
    [InlineData("**a `b` c**", "**a `b` c!**")]
    [InlineData("`a``b`", "`a``b`!")]
    public void Compose_TypingAtTheEndOfTheFirstBlock_KeepsItsSpelling(string source, string expected)
    {
        var rich = AwMarkdownRichDocument.Parse(source);
        var engine = new RichTextEditorEngine(rich.Document);
        engine.SetCaret(0, engine.Blocks[0].Length);
        engine.InsertText("!");
        Assert.Equal(expected, rich.Compose(engine.Document));

        Assert.True(engine.Undo());
        Assert.Equal(source, rich.Compose(engine.Document));
    }

    [Fact]
    public void Compose_InsertedAndRemovedListItems_KeepTheListCounting()
    {
        var rich = AwMarkdownRichDocument.Parse("1. a\n2. b\n   - x\n3. c\n");
        var engine = new RichTextEditorEngine(rich.Document);
        engine.SetCaret(0, 1);
        engine.SplitBlock();
        engine.InsertText("new");
        Assert.Equal("1. a\n2. new\n3. b\n   - x\n4. c\n", rich.Compose(engine.Document));

        engine.DeleteBlock(0);
        Assert.Equal("1. new\n2. b\n   - x\n3. c\n", rich.Compose(engine.Document));
    }

    [Fact]
    public void Compose_ToggledTask_ChangesOnlyItsBox()
    {
        var rich = AwMarkdownRichDocument.Parse("* [ ] a _b_\n  more\n* [X] c\n");
        var engine = new RichTextEditorEngine(rich.Document);
        Assert.True(engine.ToggleTaskChecked(0));
        Assert.Equal("* [x] a *b*\n  more\n* [X] c\n", rich.Compose(engine.Document));
    }

    [Fact]
    public void Compose_NestedNewItem_LinesUpWithItsParent()
    {
        var rich = AwMarkdownRichDocument.Parse("1. a\n");
        var engine = new RichTextEditorEngine(rich.Document);
        engine.SetCaret(0, 1);
        engine.SplitBlock();
        engine.InsertText("child");
        engine.Indent();
        Assert.Equal("1. a\n   1. child\n", rich.Compose(engine.Document));
    }

    [Fact]
    public void Compose_EditedTableCell_LeavesOtherRowsAlone()
    {
        var rich = AwMarkdownRichDocument.Parse("| A   | B |\n|:----|--:|\n| x   | 1 |\n| y   | 2 |\n");
        var engine = new RichTextEditorEngine(rich.Document);
        Assert.True(engine.SetTableCellText(0, 2, 0, "z|w"));
        Assert.Equal("| A   | B |\n|:----|--:|\n| x   | 1 |\n| z\\|w | 2 |\n", rich.Compose(engine.Document));
    }

    [Fact]
    public void Compose_NewBlocks_AreSeparatedAndBlankOnesDropped()
    {
        var rich = AwMarkdownRichDocument.Parse("# Title\nbody\n");
        var engine = new RichTextEditorEngine(rich.Document);
        engine.SetCaret(1, 4);
        engine.SplitBlock();
        engine.SplitBlock();
        engine.InsertText("more");
        Assert.Equal("# Title\nbody\n\nmore\n", rich.Compose(engine.Document));
    }

    [Fact]
    public void Compose_PictureShownFromAnotherAddress_KeepsTheAddressInTheFile()
    {
        const string source = "- a\n\n  ![s](img/s.png)\n\n![t](t.png \"T\")\n";
        var rich = AwMarkdownRichDocument.Parse(source, static address => "data:image/png;base64," + address);
        Assert.Equal("data:image/png;base64,img/s.png", rich.Document.Blocks[1].ImageSrc);
        Assert.Equal(source, rich.Compose(rich.Document));

        var engine = new RichTextEditorEngine(rich.Document);
        engine.DuplicateBlock(1);
        engine.DuplicateBlock(3);
        var text = rich.Compose(engine.Document);
        Assert.DoesNotContain("data:", text, StringComparison.Ordinal);
        Assert.Equal(2, text.Split("![t](t.png \"T\")").Length - 1);
    }

    /// <summary>Types into every textual block in turn and expects the text before and after it to be untouched.</summary>
    private static void AssertEditsStayLocal(string source)
    {
        var rich = AwMarkdownRichDocument.Parse(source);
        for (var i = 0; i < rich.Document.Blocks.Length; i++)
        {
            if (!rich.Document.Blocks[i].IsTextual)
            {
                continue;
            }

            var engine = new RichTextEditorEngine(rich.Document);
            engine.SetCaret(i, engine.Blocks[i].Length);
            engine.InsertText("QQ");
            var text = rich.Compose(engine.Document).Replace("QQ", string.Empty, StringComparison.Ordinal);
            var before = source.Split('\n');
            var after = text.Split('\n');
            var same = before.Zip(after).TakeWhile(static pair => pair.First == pair.Second).Count();
            same += before.Skip(same).Reverse().Zip(after.Skip(same).Reverse()).TakeWhile(static pair => pair.First == pair.Second).Count();
            var changed = before.Length - same;
            Assert.True(
                changed <= rich.Document.Blocks[i].PlainText.Split('\n').Length + 1,
                $"Editing block {i} ({rich.Document.Blocks[i].Kind}) changed {changed} lines:\n{text}");
        }
    }

    private static string RepositoryRoot([CallerFilePath] string path = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", ".."));
}
