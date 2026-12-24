using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.Files;
using Octopus.App.Files.Documents;
using Octopus.App.Localization;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>The Markdown file tab edits the rendered document in place through Arc's rich text editor.</summary>
public sealed class MarkdownRichEditorTests
{
    private const string Source = "---\ntitle: x\n---\n\n#### Deep\n\nfirst\nline\n\n* a\n* b\n";

    [Fact]
    public void Typing_ChangesOnlyTheEditedBlock_AndMarksTheFileUnsaved()
    {
        using var session = AwTestApp.Fresh();
        using var state = Load(Source);
        using var handle = session.MountNode(new AwFileTabView { State = state }, new Size(900, 600));
        Assert.False(state.HasUnsavedChanges);

        Focus(session, handle).Commit("Z");
        session.PumpFrames(2);

        Assert.True(state.HasUnsavedChanges);
        Assert.Equal(Source.Replace("title: x", "Ztitle: x", StringComparison.Ordinal), state.Text);
        Assert.NotNull(Find(handle, "file-unsaved-badge"));
    }

    [Fact]
    public void Typing_KeepsTheEditorAndItsCaret()
    {
        using var session = AwTestApp.Fresh();
        using var state = Load("abc\n");
        using var handle = session.MountNode(new AwFileTabView { State = state }, new Size(900, 600));

        var input = Focus(session, handle);
        foreach (var letter in new[] { "1", "2", "3" })
        {
            input.Commit(letter);
            session.PumpFrames(2);
        }

        Assert.Equal("123abc\n", state.Text);
        Assert.Same(input, Surface(handle).CustomTextInputClient);
    }

    [Fact]
    public void NewTextFromOutside_ReplacesTheDocument()
    {
        using var session = AwTestApp.Fresh();
        using var state = Load("old\n");
        using var handle = session.MountNode(new AwFileTabView { State = state }, new Size(900, 600));

        state.LoadCleanText("new text\n");
        session.PumpFrames(3);
        Focus(session, handle).Commit("a ");
        session.PumpFrames(2);

        Assert.Equal("a new text\n", state.Text);
    }

    [Fact]
    public void ViewModes_SwitchBetweenEditorPreviewAndSource_KeepingEdits()
    {
        using var session = AwTestApp.Fresh();
        using var state = Load("text\n");
        using var handle = session.MountNode(new AwFileTabView { State = state }, new Size(900, 600));
        Focus(session, handle).Commit("my ");
        session.PumpFrames(2);
        Assert.NotNull(FindBy(handle, "aria-label", AppLangResources.Get(AppLangResourceKind.FileViewPreview)));

        state.MarkdownViewMode = AwMarkdownViewMode.Preview;
        session.PumpFrames(3);
        Assert.Null(Find(handle, "markdown-editor"));
        Assert.NotNull(Find(handle, "markdown-preview"));

        state.MarkdownViewMode = AwMarkdownViewMode.Source;
        session.PumpFrames(3);
        Assert.True(state.IsCodeEditorActive);
        Assert.Null(Find(handle, "markdown-preview"));

        state.MarkdownViewMode = AwMarkdownViewMode.Rendered;
        session.PumpFrames(3);
        Assert.NotNull(Find(handle, "markdown-editor"));
        Assert.Equal("my text\n", state.Text);
    }

    [Fact]
    public void FilesThatCannotBeEdited_ShowThePreview()
    {
        using var session = AwTestApp.Fresh();
        using var readOnly = Load("text\n");
        readOnly.IsReadOnly = true;
        using (var handle = session.MountNode(new AwFileTabView { State = readOnly }, new Size(900, 600)))
        {
            Assert.Null(Find(handle, "markdown-editor"));
            Assert.NotNull(Find(handle, "markdown-preview"));
            Assert.NotNull(FindBy(handle, "aria-label", AppLangResources.Get(AppLangResourceKind.FileViewRendered)));
            Assert.Null(FindBy(handle, "aria-label", AppLangResources.Get(AppLangResourceKind.FileViewPreview)));
        }

        using var large = Load(string.Concat(Enumerable.Repeat(new string('x', 1023) + "\n", (int)(AwMarkdownRichDocument.MaxEditBytes / 1024) + 1)));
        using (var handle = session.MountNode(new AwFileTabView { State = large }, new Size(900, 600)))
        {
            Assert.Null(Find(handle, "markdown-editor"));
            Assert.NotNull(Find(handle, "markdown-too-large"));
        }
    }

    [Fact]
    public void TypingBelowTheEdge_ScrollsTheCaretIntoView()
    {
        using var session = AwTestApp.Fresh();
        using var state = Load(string.Join("\n\n", Enumerable.Range(1, 80).Select(static i => $"Paragraph {i}")) + "\n");
        using var handle = session.MountNode(new AwFileTabView { State = state }, new Size(900, 500));

        var input = Focus(session, handle);
        input.Selection = new TextInputRange(0, 0);
        var canvas = Find(handle, "arc-rte-canvas")!;
        Assert.True(canvas.ScrollController.MaxOffset.Y > 1000f);

        canvas.ScrollController.JumpTo(0.0, 1000.0);
        session.PumpFrames(2);
        Assert.Equal(1000.0, state.SavedMarkdownScrollOffsetY, 1.0);

        input.Commit("x");
        session.PumpFrames(3);
        var caret = input.GetCaretRect();
        var view = canvas.GetBoundingClientRect();
        Assert.InRange(caret.Top, view.Top, view.Bottom);
    }

    [Fact]
    public void PrimaryModifierS_SavesTheFile()
    {
        using var session = AwTestApp.Fresh();
        var path = Path.Combine(session.Paths.Root, "note.md");
        File.WriteAllText(path, "text\r\n");
        using var state = new AwFileTabState(AwFileLocation.Of(path));
        state.LoadCleanText("text\r\n");
        using var handle = session.MountNode(new AwFileTabView { State = state }, new Size(900, 600));
        Focus(session, handle).Commit("my ");
        session.PumpFrames(2);

        handle.Root.Input.DispatchKey(new RawKeyEvent(RawKeyEventType.Down, PhysicalKey.KeyS, KeyModifiers.Control, false, 0, TimeSpan.Zero));
        for (var i = 0; i < 100 && state.HasUnsavedChanges; i++)
        {
            Thread.Sleep(10);
            session.PumpFrames(1);
        }

        Assert.False(state.HasUnsavedChanges);
        Assert.Equal("my text\r\n", File.ReadAllText(path));
    }

    private static AwFileTabState Load(string text)
    {
        var state = new AwFileTabState(AwFileLocation.Of("note.md"));
        state.LoadCleanText(text);
        return state;
    }

    private static ITextInputClient Focus(AwTestSession session, AwMountedNodeHandle handle)
    {
        var surface = Surface(handle);
        surface.Focus();
        session.PumpFrames(1);
        return surface.CustomTextInputClient!;
    }

    private static Element Surface(AwMountedNodeHandle handle) => Find(handle, "arc-rte-surface")!;

    private static Element? Find(AwMountedNodeHandle handle, string slot) => FindBy(handle, "data-slot", slot);

    private static Element? FindBy(AwMountedNodeHandle handle, string attribute, string value) =>
        FindBy(handle.Root.RootElement, attribute, value);

    private static Element? FindBy(Element element, string attribute, string value)
    {
        if (string.Equals(element.GetAttribute(attribute), value, StringComparison.Ordinal))
        {
            return element;
        }

        foreach (var child in element.ElementChildren)
        {
            if (FindBy(child, attribute, value) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
