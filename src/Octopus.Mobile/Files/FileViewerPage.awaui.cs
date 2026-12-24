using AwA.Arc.Video;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Common.Ui;

namespace Octopus.Mobile.Files;

/// <summary>Shows and edits a single text, Markdown, image, or video file on the host.</summary>
public partial class FileViewerPage
{
    private readonly Ref<Element> _editor = new();
    private IVideoPlayer? _player;
    private bool _isVideoFullScreen;
    private bool _closed;
    private int? _caretToSet;
    private IReadOnlyList<FileLine>? _measured;
    private double _codeWidth;

    /// <summary>One player for the small and the full-screen view, so that switching goes on where it was.</summary>
    private IVideoPlayer Player
    {
        get
        {
            if (_player is not null) return _player;
            _player = ArcVideo.CreatePlayer();
            _player.DurationChanged += OnPlayerChanged;
            return _player;
        }
    }

    internal bool IsVideoFullScreen => _isVideoFullScreen;

    protected override void OnOpened()
    {
        Vm.StorageProvider = () => Root?.Platform.Files;
        Vm.HandleBackBeforeClose = LeaveFullScreen;
        Vm.ToastRequested += OnToastRequested;
        Vm.CopyTextRequested += OnCopyTextRequested;
        Vm.InsertSnippetRequested += OnInsertSnippetRequested;
        MobileHost.Backgrounded += OnBackgrounded;
        Vm.LoadAsync().SafeFireAndForget("FILES");
    }

    public override void OnCovered() => _player?.Pause();

    protected override void Close()
    {
        _closed = true;
        MobileHost.Backgrounded -= OnBackgrounded;
        Vm.ToastRequested -= OnToastRequested;
        Vm.CopyTextRequested -= OnCopyTextRequested;
        Vm.InsertSnippetRequested -= OnInsertSnippetRequested;
        Vm.StorageProvider = null;
        Vm.HandleBackBeforeClose = null;
        if (_player is null) return;
        _player.DurationChanged -= OnPlayerChanged;
        _player.Dispose();
        _player = null;
    }

    private bool LeaveFullScreen()
    {
        if (!_isVideoFullScreen) return false;
        SetFullScreen(false);
        return true;
    }

    private void SetFullScreen(bool on)
    {
        _isVideoFullScreen = on;
        Refresh();
    }

    private void OnPlayerChanged(object? sender, EventArgs e) => UiDispatcher.Post(UpdateVideoInfo);

    private void UpdateVideoInfo()
    {
        if (_closed || _player is not { } player) return;
        Vm.UpdateVideoInfo(player.NaturalSize.Width, player.NaturalSize.Height, player.Duration);
        // The picture's shape is known now; the stage fits itself to it with the next layout.
        Refresh();
    }

    private void OnBackgrounded() => UiDispatcher.Post(() => _player?.Pause());

    private void OnToastRequested(string message) => Toasts.Show(message);

    private void OnCopyTextRequested(string text) => this.CopyTextAsync(text).SafeFireAndForget("CLIPBOARD");

    private void OnInsertSnippetRequested(string snippet)
    {
        var current = Vm.EditorText ?? "";
        var caret = Math.Clamp((_editor.Current as InputElement)?.SelectionEnd ?? current.Length, 0, current.Length);
        // Between a pair of brackets, where typing goes on.
        var advance = snippet is "{}" or "[]" or "()" ? 1 : snippet.Length;
        _caretToSet = caret + advance;
        Vm.EditorText = current.Insert(caret, snippet);
        Refresh();
    }

    private double CodeWidth()
    {
        if (Vm.IsWrapped) return 0;
        if (ReferenceEquals(_measured, Vm.Lines)) return _codeWidth;
        _measured = Vm.Lines;
        return _codeWidth = CodeText.WidthOf(_measured.Select(line => line.Text), Vm.NumberWidth);
    }

    private Div CodeRow(object? item)
    {
        var line = (FileLine)item!;
        return new Div
        {
            Class = "g codeRow",
            Children =
            [
                CodeText.Column(line.Number, "codeNum", "grid-column: 1; grid-row: 1; " + Css("width", Vm.NumberWidth)),
                CodeText.Column(line.Text, Vm.IsWrapped ? "codeText wrap-text" : "codeText", "grid-column: 2; grid-row: 1;"),
            ],
        };
    }

    /// <summary>After a build: the field has the new text by now, and its caret at the end of it.</summary>
    private Action? PlaceCaret()
    {
        if (_caretToSet is not { } caret || _editor.Current is not InputElement input) return null;
        _caretToSet = null;
        caret = Math.Min(caret, input.Value?.Length ?? 0);
        input.Focus();
        input.SetSelectionRange(caret, caret);
        return null;
    }
}
