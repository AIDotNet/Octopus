using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.AgentGui;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Debug;
using Octopus.App.Files.Lsp;
using Octopus.App.Plugins;
using Octopus.App.Preview;
using Octopus.App.Services;
using Octopus.Plugins.Runtime.Modules;
using TKCode.Arc;
using TKCode.Arc.Editor;

namespace Octopus.App.Files.Code;

/// <summary>
/// The code viewer: hosts Arc's Monaco-based <see cref="CodeEditor"/> when <c>Experiments.CodeEditor</c> is enabled
/// (with optional local LSP attachment and cross-file <see cref="CodeEditorActionHost"/> navigation), or falls back to
/// the lightweight read-only <see cref="CodeSurface"/> when turned off.
/// </summary>
public partial class CodeViewerView : UserControl, IFileViewerView, IPluginTextEditorHost
{
    /// <summary>Hide the minimap below this width so the source code keeps room in narrow splits.</summary>
    private const double MinimapMinWidth = 520;

    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    private CodeViewerModel? _model;
    private int _loadedId;
    private IDisposable? _lspAttachment;
    private CancellationTokenSource? _lspCts;
    private CodeEditorInterop.GutterColumnHandle? _breakpointGutter;
    private CodeEditorInterop.GutterColumnHandle? _pluginBeforeGutter;
    private CodeEditorInterop.GutterColumnHandle? _pluginAfterGutter;
    private CodeEditorInterop.PluginViewZoneHost? _pluginViewZones;
    private CodeEditorInterop.GhostTextHost? _ghostTextHost;
    private DiffEditor? _inlineAiDiff;
    private readonly DispatcherTimer _pluginContentDebounceTimer;
    private IBreakpointStore? _breakpointStore;
    private IDebugSessionManager? _debugSessions;
    private ScrollBar? _verticalScrollBar;
    private string? _pausedLineDecorationId;
    private int? _pausedLine;
    private string? _registeredPluginEditorId;
    private volatile PluginTextEditorBufferSnapshot? _cachedPluginBuffer;
    private string? _lastGutterHoverTip;

    private bool _didLayoutSubscribed;

    public CodeViewerView()
    {
        InitializeComponent();
        CodeEditorActionHostFactory.Attach(Editor, () => _model);
        AttachEditorContextMenu();
        DebugOverlay.Attach(Editor);
        PluginOverlay.Attach(Editor);
        EnsureEditorHandles();
        InlineAiDiffSlot.Realized += OnInlineAiDiffRealized;
        _pluginContentDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _pluginContentDebounceTimer.Tick += OnPluginContentDebounceTick;
        CodeEditorInterop.SubscribeDidLayoutChange(Editor, OnEditorLayoutChanged);
        _didLayoutSubscribed = true;
        Editor.TextChanged += OnEditorTextChanged;
        Editor.SizeChanged += OnEditorSizeChanged;
        Editor.LinkOpening += OnLinkOpening;
        Editor.GotFocus += OnEditorGotFocus;
        Editor.LostFocus += OnEditorLostFocus;
        Editor.AddHandler(PointerPressedEvent, OnEditorPointerPressed, RoutingStrategies.Tunnel);
        Editor.AddHandler(PointerMovedEvent, OnEditorPointerMoved, RoutingStrategies.Bubble, handledEventsToo: true);
        Editor.AddHandler(KeyUpEvent, (_, _) => RefreshCursorStatus(), RoutingStrategies.Bubble, handledEventsToo: true);
        Editor.AddHandler(PointerReleasedEvent, (_, _) => RefreshCursorStatus(), RoutingStrategies.Bubble, handledEventsToo: true);
        GoToLineInputBox.AddHandler(KeyDownEvent, OnGoToLineKeyDown, RoutingStrategies.Tunnel);
        InlineAiPromptBox.AddHandler(KeyDownEvent, OnInlineAiPromptKeyDown, RoutingStrategies.Tunnel);
        EditorChatInputBox.AddHandler(KeyDownEvent, OnEditorChatInputKeyDown, RoutingStrategies.Tunnel);
        InlineAiAnswerMarkdown.Services = MarkdownImageCacheService.TryCurrent?.DefaultServices ?? AgentMarkdownLinks.DefaultServices;
        AddHandler(KeyDownEvent, OnViewerTunnelKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnViewerKeyDown, RoutingStrategies.Bubble);
    }

    public CodeEditor EditorControl => Editor;
    public CodeSurface FallbackSurface =>
        FallbackSlot.Content as CodeSurface
        ?? FallbackSlot.Realize() as CodeSurface
        ?? throw new InvalidOperationException("Fallback surface could not be realized.");
    public DiffEditor InlineAiDiffControl =>
        EnsureInlineAiDiff()
        ?? throw new InvalidOperationException("Inline AI diff editor could not be realized.");
    public DebugEditorGutterOverlay DebugOverlayControl => DebugOverlay;
    public PluginEditorGutterOverlay PluginOverlayControl => PluginOverlay;
    internal CodeEditorInterop.GutterColumnHandle? BreakpointGutterColumn => _breakpointGutter;
    internal string? PausedLineDecorationId => _pausedLineDecorationId;

    private void EnsureEditorHandles()
    {
        _breakpointGutter ??= CodeEditorInterop.RegisterBreakpointGutterColumn(Editor, isVisible: false);
        _pluginBeforeGutter ??= CodeEditorInterop.RegisterGutterColumn(
            Editor,
            CodeEditorInterop.PluginBeforeGutterColumnId,
            CodeEditorInterop.PluginBeforeGutterColumnOrder,
            CodeEditorInterop.PluginBeforeGutterColumnWidth,
            isVisible: false);
        _pluginAfterGutter ??= CodeEditorInterop.RegisterGutterColumn(
            Editor,
            CodeEditorInterop.PluginAfterGutterColumnId,
            CodeEditorInterop.PluginAfterGutterColumnOrder,
            CodeEditorInterop.PluginAfterGutterColumnWidth,
            isVisible: false);
        _pluginViewZones ??= CodeEditorInterop.CreatePluginViewZoneHost(Editor);
        _ghostTextHost ??= CodeEditorInterop.CreateGhostTextHost(Editor);
    }

    private void DisposeEditorHandles()
    {
        if (_ghostTextHost is { } ghost)
        {
            _ghostTextHost = null;
            ghost.Dispose();
        }
        if (_pluginViewZones is { } zones)
        {
            _pluginViewZones = null;
            zones.Dispose();
        }
        if (_breakpointGutter is { } bp)
        {
            _breakpointGutter = null;
            bp.Dispose();
        }
        if (_pluginBeforeGutter is { } before)
        {
            _pluginBeforeGutter = null;
            before.Dispose();
        }
        if (_pluginAfterGutter is { } after)
        {
            _pluginAfterGutter = null;
            after.Dispose();
        }
    }

    private void OnInlineAiDiffRealized(object? sender, EventArgs e)
    {
        _inlineAiDiff = InlineAiDiffSlot.Content?.FindControl<DiffEditor>("InlineAiDiff");
        if (_inlineAiDiff is not null)
        {
            ApplyFontToInlineAiDiff(_model?.MonoFontFamily);
            if (_model is { ShowInlineAiDiffOverlay: true })
            {
                _inlineAiDiff.OriginalText = _model.InlineAiOriginalText;
                _inlineAiDiff.ModifiedText = _model.InlineAiProposedText;
            }
        }
    }

    private DiffEditor? EnsureInlineAiDiff()
    {
        if (_inlineAiDiff is not null) return _inlineAiDiff;
        var content = InlineAiDiffSlot.Realize();
        _inlineAiDiff = content?.FindControl<DiffEditor>("InlineAiDiff");
        if (_inlineAiDiff is not null)
        {
            ApplyFontToInlineAiDiff(_model?.MonoFontFamily);
        }
        return _inlineAiDiff;
    }

    public bool OpenFind() => RunEditorAction(CodeEditorInterop.ActionStartFind);
    public bool OpenReplace() => RunEditorAction(CodeEditorInterop.ActionStartFindReplace);
    public bool AddNextSelectionMatch() => RunEditorAction(CodeEditorInterop.ActionAddSelectionToNextFindMatch);
    public bool SelectAllOccurrences() => RunEditorAction(CodeEditorInterop.ActionSelectAllOccurrences);
    public bool InsertCursorAbove() => RunEditorAction(CodeEditorInterop.ActionInsertCursorAbove);
    public bool InsertCursorBelow() => RunEditorAction(CodeEditorInterop.ActionInsertCursorBelow);

    public void GoToLine(int line, int? column = null, int? length = null)
    {
        if (_model is not { ShowCodeEditor: true } model || line < 1) return;
        var clampedLine = model.LineCount > 0 ? Math.Clamp(line, 1, model.LineCount) : line;
        var applyColumn = clampedLine == line && column is >= 1;
        var targetCol = applyColumn ? column!.Value : 1;
        CodeEditorInterop.GoToLine(Editor, clampedLine);
        if (applyColumn)
        {
            var endColumn = length is { } len and >= 1 ? targetCol + len : targetCol;
            var selection = new TextSelection(clampedLine, targetCol, clampedLine, endColumn);
            CodeEditorInterop.SetSelection(Editor, selection, "goToLine");
        }
        RevealTarget(clampedLine, applyColumn ? targetCol : null);
        // When a newly opened file tab jumps before its first layout pass or visual-tree attachment,
        // the viewport height may still be 0 and Focus() may no-op. Re-center and focus once loaded.
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_model, model) || !model.ShowCodeEditor) return;
            var current = CodeEditorInterop.GetSelection(Editor);
            if (current is { } sel && sel.PositionLineNumber == clampedLine)
            {
                RevealTarget(clampedLine, applyColumn ? targetCol : null);
                if (!Editor.IsKeyboardFocusWithin)
                {
                    Editor.Focus();
                }
            }
        }, DispatcherPriority.Loaded);
        RefreshCursorStatus();
        Editor.Focus();
    }

    private void RevealTarget(int line, int? column)
    {
        if (column is { } col and >= 1)
        {
            Editor.RevealPositionInCenter(new TextPosition(line, col));
        }
        else
        {
            Editor.RevealLineInCenter(line);
        }
    }

    private bool RunEditorAction(string actionId)
    {
        if (_model is not { ShowCodeEditor: true }) return false;
        Editor.Focus();
        var ran = CodeEditorInterop.RunAction(Editor, actionId);
        if (ran) RefreshCursorStatus();
        return ran;
    }

    public void FocusViewer()
    {
        if (_model?.ShowCodeEditor == true)
        {
            Editor.Focus();
        }
        else if (_model?.ShowReadOnlyFallback == true)
        {
            (FallbackSlot.Content as CodeSurface ?? FallbackSlot.Realize() as CodeSurface)?.CodeView.Focus();
        }
        else
        {
            Focus();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!_didLayoutSubscribed)
        {
            CodeEditorInterop.SubscribeDidLayoutChange(Editor, OnEditorLayoutChanged);
            _didLayoutSubscribed = true;
        }
        SyncLanguageServer();
        SyncDebuggerState();
        SyncPluginEditorRegistration();
    }

    protected override void OnUnloaded(RoutedEventArgs e)
    {
        base.OnUnloaded(e);
        if (_didLayoutSubscribed)
        {
            CodeEditorInterop.UnsubscribeDidLayoutChange(Editor, OnEditorLayoutChanged);
            _didLayoutSubscribed = false;
        }
        // Keep LSP and plugin editor registration alive across transient dock tab switches so semantic tokens,
        // diagnostics, and git-gutter decorations never flicker or re-diff on return; OnDataContextChanged detaches
        // and disposes cleanly when the tab is closed or switched to another file.
        _ghostTextHost?.Clear();
        if (_inlineAiDiff is not null)
        {
            _inlineAiDiff.OriginalText = "";
            _inlineAiDiff.ModifiedText = "";
        }
        DetachDebuggerServices();
        DetachVerticalScrollBar();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        DetachPluginEditorRegistration();
        DetachLanguageServer();
        DetachDebuggerServices();
        if (_model is not null)
        {
            _model.PropertyChanged -= OnModelPropertyChanged;
            _model.FindRequested -= OnFindRequested;
            _model.ReplaceRequested -= OnReplaceRequested;
            _model.GoToLineOpened -= OnGoToLineOpened;
            _model.GoToLineRequested -= GoToLine;
            _model.InlineAiOpened -= OnInlineAiOpened;
            _model.InlineAiClosed -= OnInlineAiClosed;
            _model.InlineAiDiffUpdated -= OnInlineAiDiffUpdated;
            _model.InlineCompletionGhostChanged -= OnInlineCompletionGhostChanged;
            _model.EditorChatOpened -= OnEditorChatOpened;
            _model.EditorChatMessageAppended -= OnEditorChatMessageAppended;
            _model.PreviewHtmlRequested -= OnPreviewHtmlRequested;
            _model.DocumentSaved -= OnModelDocumentSaved;
            _ghostTextHost?.Clear();
            _model.DetachEditorReaders();
            _model.ReadSelection = null;
            _model.ApplyEditorEdit = null;
            _model.CopyTextAsync = null;
        }
        _loadedId = 0;
        _model = DataContext as CodeViewerModel;
        if (_model is null)
        {
            DetachVerticalScrollBar();
            Editor.Text = "";
            Editor.ClearValue(FontFamilyProperty);
            if (_inlineAiDiff is not null)
            {
                _inlineAiDiff.OriginalText = "";
                _inlineAiDiff.ModifiedText = "";
                _inlineAiDiff.ClearValue(FontFamilyProperty);
            }
            SyncDebuggerState();
            DisposeEditorHandles();
            return;
        }
        EnsureEditorHandles();
        ApplyFont(_model.MonoFontFamily);
        _model.AttachEditorReaders(
            () => Editor.Text ?? "",
            () => CodeEditorInterop.GetModelDisplayLineCount(Editor),
            () => CodeEditorInterop.GetModelAlternativeVersionId(Editor),
            (startLine, endLine) => CodeEditorInterop.GetModelLinesInRange(Editor, startLine, endLine));
        _model.ReadSelection = () => CodeEditorInterop.GetSelection(Editor);
        _model.ApplyEditorEdit = ApplyInlineAiEdit;
        _model.CopyTextAsync = CopyTextToClipboardAsync;
        _model.PropertyChanged += OnModelPropertyChanged;
        _model.FindRequested += OnFindRequested;
        _model.ReplaceRequested += OnReplaceRequested;
        _model.GoToLineOpened += OnGoToLineOpened;
        _model.GoToLineRequested += GoToLine;
        _model.InlineAiOpened += OnInlineAiOpened;
        _model.InlineAiClosed += OnInlineAiClosed;
        _model.InlineAiDiffUpdated += OnInlineAiDiffUpdated;
        _model.InlineCompletionGhostChanged += OnInlineCompletionGhostChanged;
        _model.EditorChatOpened += OnEditorChatOpened;
        _model.EditorChatMessageAppended += OnEditorChatMessageAppended;
        _model.PreviewHtmlRequested += OnPreviewHtmlRequested;
        _model.DocumentSaved += OnModelDocumentSaved;
        LoadEditorIfNeeded();
        if (_model.ShowCodeEditor && _model.LoadId > 0 && _model.TryConsumePendingNavigation(out var navLine, out var navCol, out var navLength))
        {
            GoToLine(navLine, navCol, navLength);
        }
        SyncLanguageServer();
        SyncDebuggerState();
        SyncPluginEditorRegistration();
    }

    private void ApplyFont(string? family)
    {
        if (!string.IsNullOrWhiteSpace(family))
        {
            Editor.FontFamily = new FontFamily(family);
        }
        else
        {
            Editor.ClearValue(FontFamilyProperty);
        }
        ApplyFontToInlineAiDiff(family);
    }

    private void ApplyFontToInlineAiDiff(string? family)
    {
        if (_inlineAiDiff is null) return;
        if (!string.IsNullOrWhiteSpace(family))
        {
            _inlineAiDiff.FontFamily = new FontFamily(family);
        }
        else
        {
            _inlineAiDiff.ClearValue(FontFamilyProperty);
        }
    }

    private void OnEditorSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        var show = e.NewSize.Width >= MinimapMinWidth;
        if (Editor.ShowMinimap != show) Editor.ShowMinimap = show;
        AttachVerticalScrollBarIfNeeded();
        DebugOverlay.InvalidateVisual();
        PluginOverlay.InvalidateVisual();
    }

    private void OnEditorLayoutChanged(Size _)
    {
        AttachVerticalScrollBarIfNeeded();
        DebugOverlay.InvalidateVisual();
        PluginOverlay.InvalidateVisual();
    }

    private void OnEditorTextChanged(object? sender, EventArgs e)
    {
        _model?.EditorChanged();
        _model?.NotifyEditorEditedForCompletion();
        DebugOverlay.InvalidateVisual();
        PluginOverlay.InvalidateVisual();
        if (_registeredPluginEditorId is not null)
        {
            // Debounce buffer capture & plugin event emission (200ms) so fast typing allocates zero snapshots per keystroke.
            _pluginContentDebounceTimer.Stop();
            _pluginContentDebounceTimer.Start();
        }
    }

    private void OnEditorGotFocus(object? sender, FocusChangedEventArgs e)
    {
        if (_registeredPluginEditorId is { } id)
        {
            TryGetPluginEditorService()?.NotifyEditorActivated(id);
        }
    }

    private void OnEditorLostFocus(object? sender, RoutedEventArgs e)
    {
        _model?.DismissInlineCompletion();
    }

    private void OnInlineCompletionGhostChanged(int line, int column, string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            _ghostTextHost?.Clear();
        }
        else
        {
            _ghostTextHost?.Show(line, column, text);
        }
    }

    private void OnEditorChatOpened()
    {
        Dispatcher.UIThread.Post(() => EditorChatInputBox.Focus(), DispatcherPriority.Input);
    }

    private void OnEditorChatMessageAppended()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (EditorChatScroll.FindDescendantOfType<ScrollViewer>() is { } sv)
            {
                sv.Offset = new Vector(sv.Offset.X, sv.Extent.Height);
            }
        }, DispatcherPriority.Background);
    }

    private void OnEditorChatInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (_model is null) return;
        if (e.Key == Key.Escape)
        {
            if (_model.IsEditorChatStreaming)
            {
                _model.CancelEditorChatStreamCommand.Execute(null);
            }
            else
            {
                Editor.Focus();
            }
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Enter)
        {
            var mode = _model.EditorChatSendShortcutMode;
            var action = ComposerSendShortcut.ClassifyEnter(e.Key, e.KeyModifiers, mode, supportsSendNow: false);
            if (action == ComposerEnterAction.Send)
            {
                var liveText = EditorChatInputBox.Text;
                if (!string.IsNullOrEmpty(liveText))
                {
                    _model.EditorChatInput = liveText;
                }
                if (_model.CanSubmitEditorChat)
                {
                    e.Handled = true;
                    _model.SendEditorChatCommand.Execute(null);
                }
                else if (mode == Octopus.Core.Settings.ComposerSendShortcuts.ModEnter)
                {
                    e.Handled = true;
                }
            }
        }
    }

    private void OnFindRequested() => OpenFind();
    private void OnReplaceRequested() => OpenReplace();

    private void OnPreviewHtmlRequested()
    {
        if (_model is not { ShowHtmlPreview: true, Path.Length: > 0 })
        {
            return;
        }
        if (AppHost.Services.GetService(typeof(IItemOpener)) is IItemOpener opener)
        {
            opener.OpenWebPreview(_model.Path, splitRight: true);
        }
    }

    private void OnGoToLineOpened()
    {
        Dispatcher.UIThread.Post(() => GoToLineInputBox.Focus(), DispatcherPriority.Input);
    }

    private void OnInlineAiOpened()
    {
        Dispatcher.UIThread.Post(() => InlineAiPromptBox.Focus(), DispatcherPriority.Input);
    }

    private void OnInlineAiClosed()
    {
        if (_inlineAiDiff is not null)
        {
            _inlineAiDiff.OriginalText = "";
            _inlineAiDiff.ModifiedText = "";
        }
        Editor.Focus();
    }

    private void OnInlineAiDiffUpdated()
    {
        if (_model is null) return;
        if (EnsureInlineAiDiff() is { } diff)
        {
            diff.OriginalText = _model.InlineAiOriginalText;
            diff.ModifiedText = _model.InlineAiProposedText;
        }
    }

    private bool ApplyInlineAiEdit(TextRange range, string replacementText)
    {
        if (_model is not { ShowCodeEditor: true, IsEditing: true }) return false;
        Editor.PushUndoStop();
        var applied = CodeEditorInterop.ExecuteSingleEdit(
            Editor,
            "inline-ai",
            range,
            replacementText);
        Editor.PushUndoStop();
        if (applied)
        {
            RefreshCursorStatus();
            Editor.Focus();
        }
        return applied;
    }

    private async Task CopyTextToClipboardAsync(string text)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
        }
    }

    private void OnInlineAiPromptKeyDown(object? sender, KeyEventArgs e)
    {
        if (_model is null) return;
        var primary = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;

        if (e.Key == Key.Enter && e.KeyModifiers == primary && _model.CanAcceptInlineAi)
        {
            _model.AcceptInlineAiCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None)
        {
            var liveText = InlineAiPromptBox.Text;
            if (!string.IsNullOrEmpty(liveText))
            {
                _model.InlineAiPrompt = liveText;
            }
            if (_model.CanSubmitInlineAi)
            {
                _model.SubmitInlineAiCommand.Execute(null);
            }
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            _model.DiscardInlineAiCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnViewerTunnelKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || _model is not { ShowCodeEditor: true }) return;
        var primary = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        var mods = e.KeyModifiers;

        if (e.Key == Key.K && mods == primary && _model.IsEditing)
        {
            _model.OpenInlineAiCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.L && mods == (primary | KeyModifiers.Shift) && _model.ShowEditorChatButton)
        {
            _model.ToggleEditorChatCommand.Execute(null);
            e.Handled = true;
            return;
        }

        // Inline Tab ghost-text completion bindings (only when editor owns focus and no completion/find widget conflicts).
        if (_model.HasInlineCompletion
            && Editor.IsKeyboardFocusWithin
            && !CodeEditorInterop.HasInlineCompletionWidgetConflict(Editor))
        {
            if (e.Key == Key.Tab && mods == KeyModifiers.None)
            {
                if (_model.AcceptInlineCompletion())
                {
                    e.Handled = true;
                    return;
                }
            }
            else if (e.Key == Key.Escape && mods == KeyModifiers.None)
            {
                if (_model.DismissInlineCompletion())
                {
                    e.Handled = true;
                    return;
                }
            }
            else if (e.Key == Key.OemCloseBrackets && mods == KeyModifiers.Alt)
            {
                if (_model.CycleInlineCompletionCandidate(+1))
                {
                    e.Handled = true;
                    return;
                }
            }
            else if (e.Key == Key.OemOpenBrackets && mods == KeyModifiers.Alt)
            {
                if (_model.CycleInlineCompletionCandidate(-1))
                {
                    e.Handled = true;
                    return;
                }
            }
            else if (e.Key == Key.Right && mods == primary)
            {
                if (_model.AcceptInlineCompletionWord())
                {
                    e.Handled = true;
                    return;
                }
            }
        }

        if (_model.IsInlineAiOpen)
        {
            if (e.Key == Key.Enter && mods == primary && _model.CanAcceptInlineAi)
            {
                _model.AcceptInlineAiCommand.Execute(null);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Escape)
            {
                _model.DiscardInlineAiCommand.Execute(null);
                e.Handled = true;
            }
        }
    }

    private void OnGoToLineKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            if (_model is not null)
            {
                var liveText = GoToLineInputBox.Text;
                if (!string.IsNullOrEmpty(liveText))
                {
                    _model.GoToLineInput = liveText;
                }
                _model.SubmitGoToLineCommand.Execute(null);
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _model?.CloseGoToLineCommand.Execute(null);
            Editor.Focus();
            e.Handled = true;
        }
    }

    public void RefreshCursorStatus()
    {
        if (_model is null || !_model.ShowCodeEditor) return;
        var selections = CodeEditorInterop.GetSelections(Editor);
        if (selections.Count == 0)
        {
            if (CodeEditorInterop.GetSelection(Editor) is { } sel)
            {
                _model.UpdateCursorStatus(sel.PositionLineNumber, sel.PositionColumn, 1);
            }
            return;
        }
        var primary = selections[0];
        _model.UpdateCursorStatus(primary.PositionLineNumber, primary.PositionColumn, selections.Count);
        var collapsed = selections.Count == 1
            && primary.SelectionStartLineNumber == primary.PositionLineNumber
            && primary.SelectionStartColumn == primary.PositionColumn;
        _model.NotifyCursorOrFocusChangedForCompletion(primary.PositionLineNumber, primary.PositionColumn, collapsed);
        if (_model.IsEditorChatOpen)
        {
            _model.RefreshEditorChatContextSummary();
        }
        if (_registeredPluginEditorId is { } editorId)
        {
            TryGetPluginEditorService()?.NotifyEditorSelectionChanged(editorId, BuildPluginMetadata(_model, selections));
        }
    }

    private void OnViewerKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || _model is not { ShowCodeEditor: true }) return;
        var primary = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        var mods = e.KeyModifiers;

        if (e.Key == Key.K && mods == primary && _model.IsEditing)
        {
            _model.OpenInlineAiCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.L && mods == (primary | KeyModifiers.Shift) && _model.ShowEditorChatButton)
        {
            _model.ToggleEditorChatCommand.Execute(null);
            e.Handled = true;
            return;
        }

        // Inline Tab ghost-text completion bindings (only when editor owns focus and no completion/find widget conflicts).
        if (_model.HasInlineCompletion
            && Editor.IsKeyboardFocusWithin
            && !CodeEditorInterop.HasInlineCompletionWidgetConflict(Editor))
        {
            if (e.Key == Key.Tab && mods == KeyModifiers.None)
            {
                if (_model.AcceptInlineCompletion())
                {
                    e.Handled = true;
                    return;
                }
            }
            else if (e.Key == Key.Escape && mods == KeyModifiers.None)
            {
                if (_model.DismissInlineCompletion())
                {
                    e.Handled = true;
                    return;
                }
            }
            else if (e.Key == Key.OemCloseBrackets && mods == KeyModifiers.Alt)
            {
                if (_model.CycleInlineCompletionCandidate(+1))
                {
                    e.Handled = true;
                    return;
                }
            }
            else if (e.Key == Key.OemOpenBrackets && mods == KeyModifiers.Alt)
            {
                if (_model.CycleInlineCompletionCandidate(-1))
                {
                    e.Handled = true;
                    return;
                }
            }
            else if (e.Key == Key.Right && mods == primary)
            {
                if (_model.AcceptInlineCompletionWord())
                {
                    e.Handled = true;
                    return;
                }
            }
        }
        if (e.Key == Key.F && mods == primary)
        {
            e.Handled = OpenFind();
            return;
        }
        if ((OperatingSystem.IsMacOS() && e.Key == Key.F && mods == (KeyModifiers.Meta | KeyModifiers.Alt))
            || (!OperatingSystem.IsMacOS() && e.Key == Key.H && mods == KeyModifiers.Control))
        {
            e.Handled = OpenReplace();
            return;
        }
        if (e.Key == Key.G && mods == KeyModifiers.Control)
        {
            _model.OpenGoToLineCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (OperatingSystem.IsMacOS() && e.Key == Key.G && mods == KeyModifiers.Meta
            && !CodeEditorInterop.IsFindWidgetRevealed(Editor))
        {
            _model.OpenGoToLineCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.D && mods == primary)
        {
            e.Handled = AddNextSelectionMatch();
            return;
        }
        if (e.Key == Key.L && mods == (primary | KeyModifiers.Shift))
        {
            e.Handled = SelectAllOccurrences();
            return;
        }
        if (mods == (KeyModifiers.Alt | KeyModifiers.Shift) && e.Key == Key.Up)
        {
            e.Handled = InsertCursorAbove();
            return;
        }
        if (mods == (KeyModifiers.Alt | KeyModifiers.Shift) && e.Key == Key.Down)
        {
            e.Handled = InsertCursorBelow();
        }
    }

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(CodeViewerModel.LoadId):
                LoadEditorIfNeeded();
                SyncLanguageServer();
                SyncDebuggerState();
                break;
            case nameof(CodeViewerModel.UseLanguageServer):
            case nameof(CodeViewerModel.UseCodeEditor):
            case nameof(CodeViewerModel.UseDebugger):
                SyncLanguageServer();
                SyncDebuggerState();
                break;
        }
    }

    private void LoadEditorIfNeeded()
    {
        if (_model is not { ShowCodeEditor: true } model || model.LoadId == _loadedId || model.LoadId == 0) return;
        var reloading = _loadedId > 0;
        _loadedId = model.LoadId;

        double? savedVertical = null;
        double? savedHorizontal = null;
        if (reloading)
        {
            savedVertical = FindScrollBar(Orientation.Vertical)?.Value;
            savedHorizontal = FindScrollBar(Orientation.Horizontal)?.Value;
        }

        model.BeginEditorLoad();
        // Set LanguageId BEFORE Text so Monaco tokenizes immediately under the real grammar instead of flashing plaintext.
        if (!string.Equals(Editor.LanguageId, model.EditorLanguageId, StringComparison.Ordinal))
        {
            Editor.LanguageId = model.EditorLanguageId;
        }
        if (!string.Equals(Editor.Text, model.EditorText, StringComparison.Ordinal))
        {
            Editor.Text = model.EditorText;
        }
        _pausedLineDecorationId = null;
        model.EditorLoaded(Editor.Text ?? "");
        RefreshCursorStatus();

        if (model.TryConsumePendingNavigation(out var pendingLine, out var pendingCol, out var pendingLength))
        {
            GoToLine(pendingLine, pendingCol, pendingLength);
        }
        else if (reloading)
        {
            RestoreViewport(savedVertical, savedHorizontal);
        }
        AttachVerticalScrollBarIfNeeded();
        SyncDebuggerState();
        SyncPluginEditorRegistration(isContentSync: true, notifyContentChanged: reloading);
    }

    private void RestoreViewport(double? vertical, double? horizontal)
    {
        void ApplyScroll()
        {
            if (vertical is { } v && FindScrollBar(Orientation.Vertical) is { } vBar)
            {
                vBar.Value = Math.Clamp(v, vBar.Minimum, vBar.Maximum);
            }
            if (horizontal is { } h && FindScrollBar(Orientation.Horizontal) is { } hBar)
            {
                hBar.Value = Math.Clamp(h, hBar.Minimum, hBar.Maximum);
            }
        }

        ApplyScroll();
        Dispatcher.UIThread.Post(ApplyScroll, DispatcherPriority.Loaded);
    }

    private void SyncLanguageServer()
    {
        if (_model is not { ShowCodeEditor: true, UseLanguageServer: true, LoadId: > 0 } model
            || string.IsNullOrWhiteSpace(model.Path))
        {
            DetachLanguageServer();
            return;
        }
        if (_lspAttachment is not null || _lspCts is not null) return;
        if (AppHost.Services.GetService(typeof(ILanguageServerManager)) is not ILanguageServerManager manager) return;

        var cts = new CancellationTokenSource();
        _lspCts = cts;
        _ = AttachLanguageServerAsync(manager, model, cts);
    }

    private async Task AttachLanguageServerAsync(ILanguageServerManager manager, CodeViewerModel model, CancellationTokenSource cts)
    {
        try
        {
            RemoteLspTarget? remoteTarget = null;
            if (model.RemoteCopy is { RemotePath: { Length: > 0 } remotePath } remoteCopy)
            {
                var projects = AppHost.Services.GetService(typeof(IProjectService)) as IProjectService;
                var currentProject = projects?.Current;
                if (!string.IsNullOrWhiteSpace(remoteCopy.MachineId))
                {
                    var kind = currentProject is not null && string.Equals(currentProject.SshHost, remoteCopy.MachineId, StringComparison.Ordinal)
                        ? "ssh"
                        : "host";
                    remoteTarget = new RemoteLspTarget(kind, remoteCopy.MachineId, remotePath, currentProject?.Path ?? model.ProjectRoot);
                }
                else if (!string.IsNullOrWhiteSpace(currentProject?.SshHost))
                {
                    remoteTarget = new RemoteLspTarget("ssh", currentProject.SshHost, remotePath, currentProject.Path);
                }
                else if (!string.IsNullOrWhiteSpace(currentProject?.RemoteHost))
                {
                    remoteTarget = new RemoteLspTarget("host", currentProject.RemoteHost, remotePath, currentProject.Path);
                }
            }
            var attachment = await manager.AttachAsync(Editor, model.Path, model.EditorLanguageId, model.ProjectRoot, remoteTarget, cts.Token);
            if (attachment is null) return;
            if (cts.IsCancellationRequested || !ReferenceEquals(_model, model) || !model.UseLanguageServer)
            {
                attachment.Dispose();
                return;
            }
            _lspAttachment = attachment;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
        }
        finally
        {
            if (ReferenceEquals(_lspCts, cts))
            {
                _lspCts = null;
                cts.Dispose();
            }
        }
    }

    private void DetachLanguageServer()
    {
        if (_lspCts is { } cts)
        {
            _lspCts = null;
            cts.Cancel();
            cts.Dispose();
        }
        if (_lspAttachment is { } attachment)
        {
            _lspAttachment = null;
            try { attachment.Dispose(); } catch (Exception) { }
        }
    }

    private void OnLinkOpening(object? sender, CodeEditorLinkOpeningEventArgs e)
    {
        if (e.Uri is not { IsFile: true } uri) return;
        if (_model?.RemoteCopy is { } remoteCopy)
        {
            var baseDir = Octopus.Core.Common.RemoteMarkdownImageUri.ParentDirectoryOf(remoteCopy.RemotePath) ?? _model.ProjectRoot;
            if (AgentMarkdownLinks.ResolveRemoteTarget(uri.AbsoluteUri, baseDir) is not { } remoteTarget) return;
            if (AppHost.Services.GetService(typeof(IItemOpener)) is IItemOpener remoteOpener)
            {
                e.Handled = true;
                _ = remoteOpener.OpenRemoteFileAsync(
                    remoteTarget.Path,
                    remoteTarget.Line,
                    remoteTarget.Column,
                    hostId: remoteCopy.MachineId,
                    preferWebPreviewForHtml: true);
            }
            return;
        }
        var target = AgentMarkdownLinks.ResolveTarget(uri.AbsoluteUri, _model?.ProjectRoot);
        var path = target?.Path ?? uri.LocalPath;
        if (!File.Exists(path)) return;
        if (AppHost.Services.GetService(typeof(IItemOpener)) is IItemOpener opener)
        {
            if (target?.Line is null && PreviewUrlPolicy.IsHtmlFilePath(path) && opener.OpenWebPreview(path) is not null)
            {
                e.Handled = true;
                return;
            }
            if (opener.OpenFile(path, target?.Line, target?.Column) is not null)
            {
                e.Handled = true;
            }
        }
    }

    internal ScrollBar? FindScrollBar(Orientation orientation) =>
        Editor.GetVisualDescendants().OfType<ScrollBar>().FirstOrDefault(s => s.Orientation == orientation);

    // ---- Debug gutter breakpoints & paused-line highlight ------------------------------------------------------

    private void AttachVerticalScrollBarIfNeeded()
    {
        if (_verticalScrollBar is not null && _verticalScrollBar.IsAttachedToVisualTree()) return;
        var current = FindScrollBar(Orientation.Vertical);
        if (ReferenceEquals(_verticalScrollBar, current)) return;
        DetachVerticalScrollBar();
        _verticalScrollBar = current;
        _verticalScrollBar?.ValueChanged += OnVerticalScrollChanged;
    }

    private void DetachVerticalScrollBar()
    {
        if (_verticalScrollBar is null) return;
        _verticalScrollBar.ValueChanged -= OnVerticalScrollChanged;
        _verticalScrollBar = null;
    }

    private void OnVerticalScrollChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        DebugOverlay.InvalidateVisual();
        PluginOverlay.UpdateScrollTop(e.NewValue);
    }

    private void EnsureDebuggerServicesAttached()
    {
        if (_breakpointStore is null
            && AppHost.Services.GetService(typeof(IBreakpointStore)) is IBreakpointStore store)
        {
            _breakpointStore = store;
            _breakpointStore.Changed += OnBreakpointsChanged;
        }
        if (_debugSessions is null
            && AppHost.Services.GetService(typeof(IDebugSessionManager)) is IDebugSessionManager sessions)
        {
            _debugSessions = sessions;
            _debugSessions.StateChanged += OnDebugSessionStateChanged;
        }
    }

    private void DetachDebuggerServices()
    {
        _breakpointStore?.Changed -= OnBreakpointsChanged;
        _breakpointStore = null;
        _debugSessions?.StateChanged -= OnDebugSessionStateChanged;
        _debugSessions = null;
    }

    private void OnEditorPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_model is not { ShowCodeEditor: true } model || string.IsNullOrWhiteSpace(model.Path))
        {
            return;
        }

        var props = e.GetCurrentPoint(Editor).Properties;
        var isLeft = props.IsLeftButtonPressed;
        var isRight = props.IsRightButtonPressed;

        // 1. Plugin gutter columns (after-line-numbers & before-line-numbers).
        if ((isLeft || isRight) && _registeredPluginEditorId is { } editorId)
        {
            if (_pluginAfterGutter is { IsVisible: true }
                && CodeEditorInterop.TryHitTestGutterColumn(Editor, e, CodeEditorInterop.PluginAfterGutterColumnId, out var afterLine)
                && PluginOverlay.TryFindGutterEntry(isBeforeColumn: false, afterLine, out var afterEntry)
                && afterEntry.Type.Gutter?.Clickable == true)
            {
                TryGetPluginEditorService()?.NotifyGutterClicked(editorId, afterEntry, afterLine, isRightButton: isRight);
                e.Handled = true;
                return;
            }
            if (_pluginBeforeGutter is { IsVisible: true }
                && CodeEditorInterop.TryHitTestGutterColumn(Editor, e, CodeEditorInterop.PluginBeforeGutterColumnId, out var beforeLine)
                && PluginOverlay.TryFindGutterEntry(isBeforeColumn: true, beforeLine, out var beforeEntry)
                && beforeEntry.Type.Gutter?.Clickable == true)
            {
                TryGetPluginEditorService()?.NotifyGutterClicked(editorId, beforeEntry, beforeLine, isRightButton: isRight);
                e.Handled = true;
                return;
            }
        }

        // 2. Built-in debug breakpoint gutter column.
        if (!model.UseDebugger || !isLeft)
        {
            return;
        }
        if (!CodeEditorInterop.TryHitTestBreakpointGutter(Editor, e, out var modelLine))
        {
            return;
        }
        ToggleBreakpointAtLine(modelLine);
        e.Handled = true;
    }

    private void OnEditorPointerMoved(object? sender, PointerEventArgs e)
    {
        var snap = PluginOverlay.Snapshot;
        if (!snap.HasBeforeGutter && !snap.HasAfterGutter)
        {
            if (_lastGutterHoverTip is not null)
            {
                _lastGutterHoverTip = null;
                ToolTip.SetTip(Editor, null);
            }
            return;
        }

        var view = CodeEditorInterop.GetEditorView(Editor);
        var gutterWidth = CodeEditorInterop.GetGutterWidth(Editor);
        if (view is null || e.GetPosition(view).X > gutterWidth)
        {
            if (_lastGutterHoverTip is not null)
            {
                _lastGutterHoverTip = null;
                ToolTip.SetTip(Editor, null);
            }
            return;
        }

        string? tip = null;
        if (_pluginAfterGutter is { IsVisible: true }
            && CodeEditorInterop.TryHitTestGutterColumn(Editor, e, CodeEditorInterop.PluginAfterGutterColumnId, out var afterLine)
            && PluginOverlay.TryFindGutterEntry(isBeforeColumn: false, afterLine, out var afterEntry))
        {
            tip = afterEntry.HoverText;
        }
        else if (_pluginBeforeGutter is { IsVisible: true }
            && CodeEditorInterop.TryHitTestGutterColumn(Editor, e, CodeEditorInterop.PluginBeforeGutterColumnId, out var beforeLine)
            && PluginOverlay.TryFindGutterEntry(isBeforeColumn: true, beforeLine, out var beforeEntry))
        {
            tip = beforeEntry.HoverText;
        }

        if (!string.Equals(_lastGutterHoverTip, tip, StringComparison.Ordinal))
        {
            _lastGutterHoverTip = tip;
            ToolTip.SetTip(Editor, tip);
        }
    }

    internal bool ToggleBreakpointAtLine(int modelLine)
    {
        if (_model is not { UseDebugger: true } model || string.IsNullOrWhiteSpace(model.Path) || modelLine < 1)
        {
            return false;
        }
        EnsureDebuggerServicesAttached();
        if (_breakpointStore is null) return false;
        var root = ResolveDebugProjectRoot(model);
        var added = _breakpointStore.Toggle(root, model.Path, modelLine);
        SyncDebuggerState();
        return added;
    }

    private void OnBreakpointsChanged(object? sender, BreakpointsChangedEventArgs e) =>
        UiContext.PostToUi(SyncDebuggerState);

    private void OnDebugSessionStateChanged(object? sender, DebugSessionStateChangedEventArgs e) =>
        UiContext.PostToUi(SyncDebuggerState);

    internal void SyncDebuggerState()
    {
        var enabled = _model is { ShowCodeEditor: true, UseDebugger: true }
            && !string.IsNullOrWhiteSpace(_model.Path);
        _breakpointGutter?.IsVisible = enabled;
        if (!enabled || _model is null)
        {
            _pausedLine = null;
            _pausedLineDecorationId = CodeEditorInterop.SetPausedLineDecoration(Editor, null);
            DebugOverlay.UpdateState(isEnabled: false, [], null);
            PluginOverlay.UpdateDebugColumnState(hasDebugBreakpointColumn: false);
            return;
        }

        EnsureDebuggerServicesAttached();
        var root = ResolveDebugProjectRoot(_model);
        var breakpoints = _breakpointStore?.GetForFile(root, _model.Path) ?? [];
        var pausedSnap = _debugSessions?.GetPausedSnapshotForFile(_model.Path);
        var pausedLine = pausedSnap is { Status: DebugSessionStatus.Paused, PausedLine: >= 1 }
            ? pausedSnap.PausedLine
            : null;

        if (_pausedLine != pausedLine || (pausedLine is not null && _pausedLineDecorationId is null))
        {
            _pausedLine = pausedLine;
            _pausedLineDecorationId = CodeEditorInterop.SetPausedLineDecoration(Editor, pausedLine);
        }

        DebugOverlay.UpdateState(isEnabled: true, breakpoints, pausedLine);
        PluginOverlay.UpdateDebugColumnState(hasDebugBreakpointColumn: true);
        _breakpointGutter?.Invalidate();
    }

    // ---- Plugin textEditor bridge (IPluginTextEditorHost) ------------------------------------------------------

    string IPluginTextEditorHost.EditorId => _model?.EditorInstanceId ?? _registeredPluginEditorId ?? "";

    PluginTextEditorMetadata IPluginTextEditorHost.GetMetadataSnapshot() =>
        _model is { } model ? BuildPluginMetadata(model, CodeEditorInterop.GetSelections(Editor)) : EmptyMetadata();

    PluginTextEditorBufferSnapshot? IPluginTextEditorHost.TryReadCachedBuffer() => _cachedPluginBuffer;

    Task<PluginTextEditorBufferSnapshot?> IPluginTextEditorHost.ReadBufferAsync() =>
        Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_model is not { ShowCodeEditor: true } model) return _cachedPluginBuffer;
            var text = Editor.Text ?? "";
            var snap = new PluginTextEditorBufferSnapshot(
                model.Path,
                model.ContentVersion,
                text,
                model.IsDirty,
                model.RemoteCopy is not null,
                model.RemoteCopy?.MachineId,
                model.RemoteCopy?.RemotePath);
            _cachedPluginBuffer = snap;
            return (PluginTextEditorBufferSnapshot?)snap;
        }).GetTask();

    Task IPluginTextEditorHost.RevealLineAsync(int line, int? column, bool center) =>
        Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_model is not { ShowCodeEditor: true }) return;
            if (center)
            {
                RevealTarget(line, column);
            }
            else
            {
                Editor.RevealLine(line);
            }
        }).GetTask();

    Task IPluginTextEditorHost.SetSelectionsAsync(IReadOnlyList<TextSelection> selections) =>
        Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_model is not { ShowCodeEditor: true } || selections.Count == 0) return;
            CodeEditorInterop.SetSelections(Editor, selections, "plugin");
            RefreshCursorStatus();
        }).GetTask();

    Task<(bool Applied, int Version, string? Reason)> IPluginTextEditorHost.ApplyEditsAsync(
        IReadOnlyList<PluginTextEdit> edits,
        int? expectedVersion,
        bool pushUndoStop) =>
        Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_model is not { ShowCodeEditor: true } model) return (false, 0, (string?)"unavailable");
            if (model.IsReadOnly || Editor.IsReadOnly) return (false, model.ContentVersion, "readOnly");
            if (expectedVersion is { } expected && expected != model.ContentVersion)
            {
                return (false, model.ContentVersion, "versionMismatch");
            }
            var pairs = edits.Select(e => (e.Range, e.Text)).ToList();
            var applied = CodeEditorInterop.ExecuteEdits(Editor, "plugin", pairs, pushUndoStop);
            if (!applied) return (false, model.ContentVersion, "rejected");

            var updatedText = Editor.Text ?? "";
            _cachedPluginBuffer = new PluginTextEditorBufferSnapshot(
                model.Path,
                model.ContentVersion,
                updatedText,
                model.IsDirty,
                model.RemoteCopy is not null,
                model.RemoteCopy?.MachineId,
                model.RemoteCopy?.RemotePath);
            return (true, model.ContentVersion, null);
        }).GetTask();

    void IPluginTextEditorHost.ApplyPluginDecorations(PluginEditorRenderSnapshot snapshot)
    {
        if (_pluginBeforeGutter is not null)
        {
            _pluginBeforeGutter.IsVisible = snapshot.HasBeforeGutter;
            _pluginBeforeGutter.SetCursor(snapshot.HasClickableBefore ? HandCursor : null);
        }
        if (_pluginAfterGutter is not null)
        {
            _pluginAfterGutter.IsVisible = snapshot.HasAfterGutter;
            _pluginAfterGutter.SetCursor(snapshot.HasClickableAfter ? HandCursor : null);
        }
        PluginOverlay.UpdateSnapshot(snapshot, hasDebugBreakpointColumn: _breakpointGutter?.IsVisible == true);
    }

    void IPluginTextEditorHost.SetPluginViewZone(string zoneKey, int afterLine, double heightInLines, Control control) =>
        _pluginViewZones?.SetZone(zoneKey, afterLine, heightInLines, control);

    void IPluginTextEditorHost.RemovePluginViewZone(string zoneKey) =>
        _pluginViewZones?.RemoveZone(zoneKey);

    void IPluginTextEditorHost.ClearPluginViewZones() =>
        _pluginViewZones?.ClearAll();

    Task<bool> IPluginTextEditorHost.SaveAsync() =>
        _model?.SaveAsync() ?? Task.FromResult(false);

    private void SyncPluginEditorRegistration(bool isContentSync = false, bool notifyContentChanged = false)
    {
        if (_model is not { ShowCodeEditor: true } model || string.IsNullOrWhiteSpace(model.Path))
        {
            DetachPluginEditorRegistration();
            return;
        }
        var service = TryGetPluginEditorService();
        if (service is null) return;

        if (string.Equals(_registeredPluginEditorId, model.EditorInstanceId, StringComparison.Ordinal))
        {
            if (!isContentSync && _cachedPluginBuffer is not null)
            {
                return;
            }
            var syncedText = !string.IsNullOrEmpty(Editor.Text) ? Editor.Text : (model.EditorText ?? "");
            _cachedPluginBuffer = new PluginTextEditorBufferSnapshot(
                model.Path,
                model.ContentVersion,
                syncedText,
                model.IsDirty,
                model.RemoteCopy is not null,
                model.RemoteCopy?.MachineId,
                model.RemoteCopy?.RemotePath);
            if (notifyContentChanged)
            {
                service.NotifyEditorContentChanged(model.EditorInstanceId, BuildPluginMetadata(model, CodeEditorInterop.GetSelections(Editor)));
            }
            return;
        }

        DetachPluginEditorRegistration();
        var currentText = !string.IsNullOrEmpty(Editor.Text) ? Editor.Text : (model.EditorText ?? "");
        _cachedPluginBuffer = new PluginTextEditorBufferSnapshot(
            model.Path,
            model.ContentVersion,
            currentText,
            model.IsDirty,
            model.RemoteCopy is not null,
            model.RemoteCopy?.MachineId,
            model.RemoteCopy?.RemotePath);
        _registeredPluginEditorId = model.EditorInstanceId;
        model.BeforeSaveAsync = () => TryGetPluginEditorService()?.RunWillSaveAsync(model.EditorInstanceId, "manual") ?? Task.CompletedTask;
        service.RegisterEditor(this, isActive: Editor.IsKeyboardFocusWithin);
    }

    private void DetachPluginEditorRegistration()
    {
        if (_model is { } currentModel)
        {
            currentModel.BeforeSaveAsync = null;
        }
        _pluginContentDebounceTimer.Stop();
        _cachedPluginBuffer = null;
        if (_lastGutterHoverTip is not null)
        {
            _lastGutterHoverTip = null;
            ToolTip.SetTip(Editor, null);
        }
        _pluginViewZones?.ClearAll();
        _pluginBeforeGutter?.IsVisible = false;
        _pluginAfterGutter?.IsVisible = false;
        PluginOverlay.UpdateSnapshot(PluginEditorRenderSnapshot.Empty, hasDebugBreakpointColumn: _breakpointGutter?.IsVisible == true);

        if (_registeredPluginEditorId is { } id)
        {
            _registeredPluginEditorId = null;
            TryGetPluginEditorService()?.UnregisterEditor(id);
        }
    }

    private void OnPluginContentDebounceTick(object? sender, EventArgs e)
    {
        _pluginContentDebounceTimer.Stop();
        if (_model is not { ShowCodeEditor: true } model || _registeredPluginEditorId is not { } id) return;
        var text = Editor.Text ?? "";
        _cachedPluginBuffer = new PluginTextEditorBufferSnapshot(
            model.Path,
            model.ContentVersion,
            text,
            model.IsDirty,
            model.RemoteCopy is not null,
            model.RemoteCopy?.MachineId,
            model.RemoteCopy?.RemotePath);
        TryGetPluginEditorService()?.NotifyEditorContentChanged(id, BuildPluginMetadata(model, CodeEditorInterop.GetSelections(Editor)));
    }

    private void OnModelDocumentSaved(int version)
    {
        if (_model is not { ShowCodeEditor: true } model || _registeredPluginEditorId is not { } id) return;
        _pluginContentDebounceTimer.Stop();
        _cachedPluginBuffer = new PluginTextEditorBufferSnapshot(
            model.Path,
            version,
            model.Text,
            IsDirty: false,
            model.RemoteCopy is not null,
            model.RemoteCopy?.MachineId,
            model.RemoteCopy?.RemotePath);
        TryGetPluginEditorService()?.NotifyEditorSaved(id, BuildPluginMetadata(model, CodeEditorInterop.GetSelections(Editor)));
    }

    private static PluginTextEditorMetadata BuildPluginMetadata(CodeViewerModel model, IReadOnlyList<TextSelection> selections)
    {
        string? projectId = null;
        if (!string.IsNullOrWhiteSpace(model.ProjectRoot)
            && AppHost.Services.GetService(typeof(IProjectService)) is IProjectService projects)
        {
            projectId = projects.Current?.Id;
        }
        return new PluginTextEditorMetadata(
            model.EditorInstanceId,
            projectId,
            model.Path,
            model.EditorLanguageId,
            model.ContentVersion,
            model.LineCount,
            model.IsDirty,
            model.IsReadOnly,
            model.RemoteCopy is not null,
            selections,
            model.RemoteCopy?.MachineId,
            model.RemoteCopy?.RemotePath);
    }

    private void AttachEditorContextMenu()
    {
        MenuFactory.Attach(Editor,
        [
            new(Octopus.App.Localization.AppLangResources.Get(Octopus.App.Localization.AppLangResourceKind.EditorGoToDefinition),
                new CommunityToolkit.Mvvm.Input.RelayCommand(() => RunEditorAction(CodeEditorInterop.ActionRevealDefinition))),
            new(Octopus.App.Localization.AppLangResources.Get(Octopus.App.Localization.AppLangResourceKind.EditorGoToDeclaration),
                new CommunityToolkit.Mvvm.Input.RelayCommand(() => RunEditorAction(CodeEditorInterop.ActionRevealDeclaration))),
            new(Octopus.App.Localization.AppLangResources.Get(Octopus.App.Localization.AppLangResourceKind.EditorGoToImplementation),
                new CommunityToolkit.Mvvm.Input.RelayCommand(() => RunEditorAction(CodeEditorInterop.ActionGoToImplementation))),
            new(Octopus.App.Localization.AppLangResources.Get(Octopus.App.Localization.AppLangResourceKind.EditorGoToTypeDefinition),
                new CommunityToolkit.Mvvm.Input.RelayCommand(() => RunEditorAction(CodeEditorInterop.ActionGoToTypeDefinition))),
            new(Octopus.App.Localization.AppLangResources.Get(Octopus.App.Localization.AppLangResourceKind.EditorFindReferences),
                new CommunityToolkit.Mvvm.Input.RelayCommand(() => RunEditorAction(CodeEditorInterop.ActionGoToReferences)),
                SeparatorBefore: true),
            new(Octopus.App.Localization.AppLangResources.Get(Octopus.App.Localization.AppLangResourceKind.EditorPeekDefinition),
                new CommunityToolkit.Mvvm.Input.RelayCommand(() => RunEditorAction(CodeEditorInterop.ActionPeekDefinition))),
            new(Octopus.App.Localization.AppLangResources.Get(Octopus.App.Localization.AppLangResourceKind.EditorPeekImplementation),
                new CommunityToolkit.Mvvm.Input.RelayCommand(() => RunEditorAction(CodeEditorInterop.ActionPeekImplementation))),
            new(Octopus.App.Localization.AppLangResources.Get(Octopus.App.Localization.AppLangResourceKind.EditorRenameSymbol),
                new CommunityToolkit.Mvvm.Input.RelayCommand(() => RunEditorAction(CodeEditorInterop.ActionRename)),
                SeparatorBefore: true),
            new(Octopus.App.Localization.AppLangResources.Get(Octopus.App.Localization.AppLangResourceKind.EditorQuickFix),
                new CommunityToolkit.Mvvm.Input.RelayCommand(() => RunEditorAction(CodeEditorInterop.ActionQuickFix))),
            new(Octopus.App.Localization.AppLangResources.Get(Octopus.App.Localization.AppLangResourceKind.EditorFormatDocument),
                new CommunityToolkit.Mvvm.Input.RelayCommand(() => RunEditorAction(CodeEditorInterop.ActionFormatDocument)),
                SeparatorBefore: true),
            new(Octopus.App.Localization.AppLangResources.Get(Octopus.App.Localization.AppLangResourceKind.EditorFormatSelection),
                new CommunityToolkit.Mvvm.Input.RelayCommand(() => RunEditorAction(CodeEditorInterop.ActionFormatSelection))),
        ]);
    }

    private static PluginTextEditorMetadata EmptyMetadata() =>
        new("", null, "", "", 0, 0, false, true, false, []);

    private static PluginTextEditorService? TryGetPluginEditorService() =>
        AppHost.Services.GetService(typeof(PluginTextEditorService)) as PluginTextEditorService;

    private static string ResolveDebugProjectRoot(CodeViewerModel model) =>
        !string.IsNullOrWhiteSpace(model.ProjectRoot)
            ? model.ProjectRoot
            : Path.GetDirectoryName(model.Path) ?? model.Path;
}
