using Avalonia.Controls;
using Avalonia.Input.Platform;
using Octopus.Mobile.Shell;
using Page = TKCode.Arc.Mobile.Page;

namespace Octopus.Mobile.Files;

/// <summary>Shows and edits a single text, Markdown, or image file on the host.</summary>
public partial class FileViewerPage : Page, IClosablePage
{
    private readonly FileViewerViewModel _viewModel;

    public FileViewerPage(FileViewerViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        viewModel.TopLevelProvider = () => TopLevel.GetTopLevel(this);
        viewModel.ToastRequested += OnToastRequested;
        viewModel.CopyTextRequested += OnCopyTextRequested;
        viewModel.InsertSnippetRequested += OnInsertSnippetRequested;
        _ = viewModel.LoadAsync();
    }

    private void OnToastRequested(string message) => ViewerToast.Show(message);

    private async void OnCopyTextRequested(string text)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null)
            {
                await clipboard.SetTextAsync(text);
            }
        }
        catch
        {
            // Clipboard unavailable on headless or restricted platforms.
        }
    }

    private void OnInsertSnippetRequested(string snippet)
    {
        var current = _viewModel.EditorText ?? "";
        var caret = Math.Clamp(FileEditorBox.CaretIndex, 0, current.Length);
        var updated = current.Insert(caret, snippet);
        _viewModel.EditorText = updated;
        // Place caret inside paired delimiters like {}, [], () for effortless mobile coding.
        var advance = snippet is "{}" or "[]" or "()" ? 1 : snippet.Length;
        FileEditorBox.CaretIndex = Math.Min(updated.Length, caret + advance);
        FileEditorBox.Focus();
    }

    public void OnClosed()
    {
        _viewModel.ToastRequested -= OnToastRequested;
        _viewModel.CopyTextRequested -= OnCopyTextRequested;
        _viewModel.InsertSnippetRequested -= OnInsertSnippetRequested;
        _viewModel.TopLevelProvider = null;
        _viewModel.Dispose();
    }
}
