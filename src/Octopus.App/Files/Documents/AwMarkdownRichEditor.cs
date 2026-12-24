using System.ComponentModel;
using AwA.Arc.RichTextEditor;
using AwAUI.UI;
using Octopus.App.Localization;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Files.Documents;

/// <summary>
/// Edits a Markdown file as a rendered document in Arc's <see cref="RichTextEditor"/> (its docs-style setup: no toolbar,
/// formatting from the selection bubble, <c>/</c> commands and Markdown prefixes). <see cref="AwMarkdownRichDocument"/>
/// translates between the file and the editor so that only edited blocks are rewritten.
/// </summary>
public sealed class AwMarkdownRichEditor : Component
{
    /// <summary>Pictures are decoded on the UI thread and stay in memory while the document is open.</summary>
    private const long MaxImageBytes = 8L * 1024 * 1024;

    private const long MaxTotalImageBytes = 48L * 1024 * 1024;

    /// <summary>Room kept between the caret and the edge of the viewport.</summary>
    private const float CaretMargin = 24f;

    private static int s_registered;

    private readonly Ref<Element> _host = new();
    private AwFileTabState? _subscribedState;
    private AwMarkdownRichDocument? _document;
    private AwFileTabState? _documentState;
    private string? _documentText;
    private int _loadId;
    private ScrollController? _scroll;

    public AwFileTabState State { get; set; } = new(AwFileLocation.Of("untitled.md"));

    protected override void OnMount()
    {
        SubscribeState(State);
        AttachScrollAfterLayout();
    }

    protected override void OnUnmount()
    {
        DetachScroll();
        SubscribeState(null);
    }

    protected override Node Build()
    {
        EnsureRegistered();
        SubscribeState(State);
        LoadIfChanged();

        return new Div
        {
            Ref = _host,
            Class = "octo-md-rich",
            Attributes = { ["data-slot"] = "markdown-editor" },
            OnKeyDownCapture = HandleKeyDownCapture,
            Children =
            {
                new RichTextEditor
                {
                    // A new editor per load: undo must not step back past the file it was opened with.
                    Key = $"markdown-rich-editor-{_loadId}",
                    Document = _document!.Document,
                    ShowToolbar = false,
                    ShowStatusBar = false,
                    Placeholder = AppLangResources.Get(AppLangResourceKind.MdEditorPlaceholder),
                    Class = "h-full w-full rounded-none border-0 shadow-none bg-transparent",
                    OnContentChanged = HandleContentChanged,
                },
            },
        };
    }

    protected override bool PropsEqual(Component other) =>
        other is AwMarkdownRichEditor o && ReferenceEquals(State, o.State);

    protected override void AdoptProps(Component other)
    {
        State = ((AwMarkdownRichEditor)other).State;
        SubscribeState(State);
    }

    private static void EnsureRegistered()
    {
        if (Interlocked.Exchange(ref s_registered, 1) == 0)
        {
            ArcRichTextEditorControls.Register();
        }

        AwFileStyles.EnsureRegistered();
    }

    /// <summary>Reads the file's text into a new document unless it is the text the editor itself produced.</summary>
    private void LoadIfChanged()
    {
        if (_document is not null
            && ReferenceEquals(_documentState, State)
            && string.Equals(_documentText, State.Text, StringComparison.Ordinal))
        {
            return;
        }

        _document = AwMarkdownRichDocument.Parse(State.Text, CreateImageResolver(State));
        _documentState = State;
        _documentText = State.Text;
        _loadId++;
        if (IsMounted)
        {
            AttachScrollAfterLayout();
        }
    }

    private void HandleContentChanged(RichTextContentChangedEventArgs args)
    {
        if (_document is null || !ReferenceEquals(_documentState, State) || !State.IsMarkdownEditorActive)
        {
            return;
        }

        _documentText = _document.Compose(args.Document);
        State.ApplyEditorText(_documentText);
        Root?.RequestAfterLayout(RevealCaret);
    }

    private void HandleKeyDownCapture(KeyEvent e)
    {
        // Edits are followed when they arrive; only moving the caret has no event of its own.
        if (e.Key is "ArrowUp" or "ArrowDown" or "ArrowLeft" or "ArrowRight" or "Home" or "End")
        {
            Root?.RequestAfterLayout(RevealCaret);
        }
    }

    /// <summary>The editor draws only embedded pictures, so the local ones the file refers to are handed over as such.</summary>
    private static Func<string, string?>? CreateImageResolver(AwFileTabState state)
    {
        if (state.IsRemoteFile || Path.GetDirectoryName(state.Location.FilePath) is not { Length: > 0 } directory)
        {
            return null;
        }

        var budget = MaxTotalImageBytes;
        return address =>
        {
            if (AwMarkdownDocumentHelpers.ResolveLocalImagePath(directory, address) is not { } path)
            {
                return null;
            }

            try
            {
                var file = new FileInfo(path);
                if (!file.Exists || file.Length > MaxImageBytes || file.Length > budget)
                {
                    return null;
                }

                var bytes = File.ReadAllBytes(path);
                if (AwImageProbe.TryRead(bytes) is not { } info)
                {
                    return null;
                }

                budget -= bytes.Length;
                return $"data:image/{info.FormatName.ToLowerInvariant()};base64,{Convert.ToBase64String(bytes)}";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return null;
            }
        };
    }

    // ---- scrolling ----------------------------------------------------------------------------------------------

    /// <summary>The editor scrolls inside itself; its place is kept with the file so it survives tab and view switches.</summary>
    private void AttachScrollAfterLayout()
    {
        DetachScroll();
        Root?.RequestAfterLayout(() =>
        {
            if (!IsMounted || FindSlot(_host.Current, "arc-rte-canvas") is not { } canvas)
            {
                return;
            }

            DetachScroll();
            _scroll = canvas.ScrollController;
            RestoreScroll();
            _scroll.Scrolled += HandleScrolled;
        });
    }

    private void DetachScroll()
    {
        _scroll?.Scrolled -= HandleScrolled;
        _scroll = null;
    }

    private void RestoreScroll()
    {
        if (State.HasSavedMarkdownScrollPosition)
        {
            _scroll?.JumpTo(0.0, Math.Max(0.0, State.SavedMarkdownScrollOffsetY));
        }
    }

    private void HandleScrolled(ScrollEvent e)
    {
        if (State.IsHostVisible && float.IsFinite(e.Offset.Y) && e.Offset.Y >= 0f)
        {
            State.SavedMarkdownScrollOffsetY = e.Offset.Y;
            State.HasSavedMarkdownScrollPosition = true;
        }
    }

    /// <summary>Arc's editor does not follow its own caret, so typing past the edge would go on out of sight.</summary>
    private void RevealCaret()
    {
        if (!IsMounted
            || _scroll is null
            || FindSlot(_host.Current, "arc-rte-canvas") is not { } canvas
            || FindSlot(canvas, "arc-rte-surface") is not { IsFocused: true, CustomTextInputClient: { } input })
        {
            return;
        }

        var view = canvas.GetBoundingClientRect();
        var caret = input.GetCaretRect();
        var margin = Math.Min(CaretMargin, view.Height / 4f);
        if (caret.Bottom > view.Bottom - margin)
        {
            _scroll.JumpTo(0.0, _scroll.OffsetY + caret.Bottom - view.Bottom + margin);
        }
        else if (caret.Top < view.Top + margin)
        {
            _scroll.JumpTo(0.0, Math.Max(0.0, _scroll.OffsetY + caret.Top - view.Top - margin));
        }
    }

    private static Element? FindSlot(Element? element, string slot)
    {
        if (element is null || string.Equals(element.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            return element;
        }

        foreach (var child in element.ElementChildren)
        {
            if (FindSlot(child, slot) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    // ---- state --------------------------------------------------------------------------------------------------

    private void SubscribeState(AwFileTabState? target)
    {
        if (ReferenceEquals(_subscribedState, target))
        {
            return;
        }

        if (_subscribedState is not null)
        {
            _subscribedState.PropertyChanged -= HandleStateChanged;
            _subscribedState.HostVisibilityChanged -= HandleHostVisibilityChanged;
        }

        _subscribedState = target;
        if (target is not null)
        {
            target.PropertyChanged += HandleStateChanged;
            target.HostVisibilityChanged += HandleHostVisibilityChanged;
        }
    }

    private void HandleHostVisibilityChanged(object? sender, bool visible)
    {
        if (visible && IsMounted)
        {
            RestoreScroll();
            Root?.RequestAfterLayout(RestoreScroll);
        }
    }

    private void HandleStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(AwFileTabState.Text))
        {
            return;
        }

        if (Root?.Host?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.Post(ReloadIfChanged);
            return;
        }

        ReloadIfChanged();
    }

    private void ReloadIfChanged()
    {
        if (IsMounted && !string.Equals(_documentText, State.Text, StringComparison.Ordinal))
        {
            Invalidate();
        }
    }
}
