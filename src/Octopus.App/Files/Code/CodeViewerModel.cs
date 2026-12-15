using System.Security.Cryptography;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Plugins;
using Octopus.App.Preview;
using Octopus.App.Services;

namespace Octopus.App.Files.Code;

/// <summary>What the strip under the info bar says about a code file, if anything.</summary>
public enum CodeBanner
{
    None,
    /// <summary>Opened read-only because the bytes are not valid UTF-8.</summary>
    ReadOnlyNotUtf8,
    /// <summary>The owner allows this file to be viewed without editing.</summary>
    ReadOnlyRemote,
    /// <summary>The file changed on disk while there are unsaved edits.</summary>
    DiskChanged,
    /// <summary>Saving failed.</summary>
    SaveFailed,
}

/// <summary>
/// Text and source code, editable in place through Arc's Monaco-based <c>CodeEditor</c>: syntax highlighted, line
/// numbered, wrapping on request. Opening and looking never writes: a save happens only after an edit, atomically,
/// keeping the file's own BOM and line endings. Non-UTF-8 files open read-only; large and binary files show a notice.
/// </summary>
public sealed partial class CodeViewerModel : FileViewerModel
{
    public const long MaxBytes = 2 * 1024 * 1024;

    /// <summary>Below this many characters the unsaved state follows every keystroke exactly; above it, after a pause.</summary>
    private const int ExactDirtyLimit = 64_000;

    private static long s_nextEditorId;

    private int _version;
    private int _contentVersion;
    private int _dirtyVersion;
    private CodeFileText _document = CodeFileText.Empty;
    private byte[]? _diskHash;
    private long _diskLength = -1;
    private DiskReadResult? _pendingDisk;
    private string? _baseline;
    private int? _baselineAlternativeVersionId;
    private int? _precomputedLineCount;
    private Timer? _dirtyCheckTimer;
    private Func<string>? _readEditor;
    private Func<string>? _attachedViewReadEditor;
    private bool _editorLoading;
    private bool _fileIsUtf8;
    private byte[]? _rawNonUtf8Bytes;
    private bool _convertedToUtf8PendingSave;
    private (int Line, int? Column, int? Length)? _pendingNavigation;

    public CodeViewerModel(FileViewerContext context) : base(context)
    {
        Language = FileLanguages.For(context.Location.FileName);
        EditorLanguageId = FileLanguages.ForCodeEditor(context.Location.FileName);
        MonoFontFamily = context.MonoFontFamily;
        FontSize = context.FontSize;
        UseCodeEditor = context.Settings?.Current.Experiments.CodeEditor ?? true;
        UseLanguageServer = ComputeUseLanguageServer(UseCodeEditor);
        UseDebugger = ComputeUseDebugger(UseCodeEditor);
        if (context.Settings is { } settings) settings.Changed += OnSettingsChanged;
    }

    /// <summary>Stable identifier for this editor view model instance (exposed via <c>octopus.textEditor</c>).</summary>
    public string EditorInstanceId { get; } = $"ed-{Interlocked.Increment(ref s_nextEditorId)}";

    /// <summary>Monotonically increasing content version for plugin concurrency guards.</summary>
    public int ContentVersion => Volatile.Read(ref _contentVersion);

    /// <summary>The short identifier used for display metadata; plain text when unknown.</summary>
    public string Language { get; }

    /// <summary>The Monaco language id handed to <c>CodeEditor.LanguageId</c>.</summary>
    public string EditorLanguageId { get; }

    /// <summary>Owning project root folder, used as the LSP workspace root when local.</summary>
    public string? ProjectRoot => Context.ProjectRoot;

    /// <summary>Remote host metadata when this file was opened from a paired host, Cloud host, or SSH machine.</summary>
    public IRemoteFileCopy? RemoteCopy => Context.Remote;

    /// <summary>The terminal's font; null is the theme's monospace stack.</summary>
    public string? MonoFontFamily { get; }

    public double FontSize { get; }

    /// <summary>The view reads the editor's current text through this (set by the view that owns the editor).</summary>
    public Func<string>? ReadEditor
    {
        get => _readEditor;
        set => _readEditor = value;
    }

    /// <summary>Reads the editor's display line count in O(1) without copying the full document.</summary>
    public Func<int>? ReadEditorLineCount { get; set; }

    /// <summary>Reads the editor model's Monaco alternative version id in O(1) for zero-copy undo/dirty detection.</summary>
    public Func<int?>? ReadEditorAlternativeVersionId { get; set; }

    /// <summary>Reads a 1-based inclusive line window directly from the editor model without copying the entire document.</summary>
    public Func<int, int, (int LineCount, int StartLine, string[] Lines)>? ReadEditorLines { get; set; }

    internal bool CanUseFastEditorReader =>
        _attachedViewReadEditor is not null && ReferenceEquals(_readEditor, _attachedViewReadEditor);

    internal void AttachEditorReaders(
        Func<string> readEditor,
        Func<int> readLineCount,
        Func<int?> readAlternativeVersionId,
        Func<int, int, (int LineCount, int StartLine, string[] Lines)> readLines)
    {
        _attachedViewReadEditor = readEditor;
        _readEditor = readEditor;
        ReadEditorLineCount = readLineCount;
        ReadEditorAlternativeVersionId = readAlternativeVersionId;
        ReadEditorLines = readLines;
    }

    internal void DetachEditorReaders()
    {
        _attachedViewReadEditor = null;
        _readEditor = null;
        ReadEditorLineCount = null;
        ReadEditorAlternativeVersionId = null;
        ReadEditorLines = null;
    }

    /// <summary>Long lines wrap instead of scrolling sideways.</summary>
    [ObservableProperty] public partial bool WrapLines { get; set; }

    /// <summary>Controlled by <c>Experiments.CodeEditor</c>: true shows Monaco <c>CodeEditor</c>, false shows read-only <c>CodeSurface</c>.</summary>
    [ObservableProperty] public partial bool UseCodeEditor { get; private set; }

    /// <summary>Controlled by <c>Experiments.LanguageServer</c> (local files only, requires <see cref="UseCodeEditor"/>).</summary>
    [ObservableProperty] public partial bool UseLanguageServer { get; private set; }

    /// <summary>Controlled by <c>Experiments.Debugger</c> (local files only, requires <see cref="UseCodeEditor"/>).</summary>
    [ObservableProperty] public partial bool UseDebugger { get; private set; }

    /// <summary>The file's text as loaded from disk (line endings normalized to LF).</summary>
    [ObservableProperty] public partial string Text { get; private set; } = "";
    [ObservableProperty] public partial int LineCount { get; private set; }
    [ObservableProperty] public partial long FileSize { get; private set; }

    /// <summary>The editor is writable (valid UTF-8 file loaded with no fatal notice and <see cref="UseCodeEditor"/> on).</summary>
    [ObservableProperty] public partial bool IsEditing { get; private set; }

    /// <summary>Edits are held that are not saved to disk yet.</summary>
    [ObservableProperty] public partial bool IsDirty { get; private set; }

    [ObservableProperty] public partial CodeBanner Banner { get; private set; }
    [ObservableProperty] public partial string BannerText { get; private set; } = "";

    /// <summary>What the editor is to load; the view loads it whenever <see cref="LoadId"/> changes.</summary>
    [ObservableProperty] public partial string EditorText { get; private set; } = "";
    [ObservableProperty] public partial int LoadId { get; private set; }

    /// <summary>Current cursor position and multi-cursor count shown quietly in the header.</summary>
    [ObservableProperty] public partial string CursorStatusText { get; private set; } = "";

    [ObservableProperty] public partial bool IsGoToLineOpen { get; set; }
    [ObservableProperty] public partial string GoToLineInput { get; set; } = "";

    public bool HasCursorStatus => ShowCodeEditor && CursorStatusText.Length > 0;
    public bool ShowEditorTools => ShowCodeEditor;
    public bool ShowHtmlPreview => Context.Remote is null && PreviewUrlPolicy.IsHtmlFilePath(Path);
    public bool CanConvertToUtf8 => Banner == CodeBanner.ReadOnlyNotUtf8 && UseCodeEditor && !_fileIsUtf8;

    public string FindTooltip => PluginText.Get("查找 (⌘F / Ctrl+F)", "Find (⌘F / Ctrl+F)");
    public string ReplaceTooltip => PluginText.Get("替换 (⌘⌥F / Ctrl+H)", "Replace (⌘⌥F / Ctrl+H)");
    public string GoToLineTooltip => PluginText.Get("跳转到行 (Ctrl+G)", "Go to line (Ctrl+G)");
    public string GoToLinePlaceholder => PluginText.Get("输入行号，例如 42 或 42:10", "Line number, e.g. 42 or 42:10");
    public string GoToLineButtonLabel => PluginText.Get("跳转", "Go");
    public string ConvertToUtf8Label => PluginText.Get("转换为 UTF-8 并编辑", "Convert to UTF-8 & Edit");

    public event Action? FindRequested;
    public event Action? ReplaceRequested;
    public event Action? GoToLineOpened;
    public event Action<int, int?, int?>? GoToLineRequested;
    public event Action? PreviewHtmlRequested;
    public event Action<int>? DocumentSaved;

    public bool ShowCodeEditor => HasContent && UseCodeEditor;
    public bool ShowReadOnlyFallback => HasContent && !UseCodeEditor;
    public bool IsReadOnly => !IsEditing;
    public bool ShowUnsaved => IsDirty && IsEditing;
    public bool ShowSave => IsEditing && UseCodeEditor;
    public bool BannerIsInfo => Banner is CodeBanner.ReadOnlyNotUtf8 or CodeBanner.ReadOnlyRemote;
    public bool BannerIsDiskChanged => Banner == CodeBanner.DiskChanged;
    public bool BannerIsSaveFailed => Banner == CodeBanner.SaveFailed;

    public override bool HasUnsavedChanges => IsDirty && IsEditing;
    public override bool CanSave => IsEditing && UseCodeEditor;

    [RelayCommand]
    private void ToggleWrap() => WrapLines = !WrapLines;

    [RelayCommand]
    private void RequestFind() => FindRequested?.Invoke();

    [RelayCommand]
    private void RequestReplace() => ReplaceRequested?.Invoke();

    [RelayCommand]
    private void PreviewHtml()
    {
        if (ShowHtmlPreview)
        {
            PreviewHtmlRequested?.Invoke();
        }
    }

    [RelayCommand]
    private void OpenGoToLine()
    {
        if (!ShowCodeEditor) return;
        IsGoToLineOpen = true;
        GoToLineOpened?.Invoke();
    }

    [RelayCommand]
    private void CloseGoToLine()
    {
        IsGoToLineOpen = false;
        GoToLineInput = "";
    }

    [RelayCommand]
    private void SubmitGoToLine()
    {
        if (!TryParseGoToLine(GoToLineInput, out var line, out var column)) return;
        IsGoToLineOpen = false;
        GoToLineInput = "";
        GoToLineRequested?.Invoke(line, column, null);
    }

    public override void NavigateToLine(int line, int? column = null, int? length = null)
    {
        if (Disposed || line < 1) return;
        var col = column is >= 1 ? column : null;
        var len = length is >= 1 ? length : null;
        if (ShowCodeEditor && LoadId > 0 && GoToLineRequested is not null)
        {
            _pendingNavigation = null;
            GoToLineRequested.Invoke(line, col, len);
            return;
        }
        _pendingNavigation = (line, col, len);
    }

    internal bool TryConsumePendingNavigation(out int line, out int? column, out int? length)
    {
        if (_pendingNavigation is { } target)
        {
            _pendingNavigation = null;
            line = target.Line;
            column = target.Column;
            length = target.Length;
            return true;
        }
        line = 0;
        column = null;
        length = null;
        return false;
    }

    /// <summary>Converts a non-UTF-8 file in memory to UTF-8 and enables editing (writes only when the user saves).</summary>
    [RelayCommand]
    private void ConvertToUtf8()
    {
        if (!CanConvertToUtf8) return;
        var decoded = DecodeNonUtf8BestEffort(_rawNonUtf8Bytes, Text);
        _document = new CodeFileText(decoded, HasBom: false, NewLine: "\n", HasMixedNewLines: false);
        _fileIsUtf8 = true;
        _rawNonUtf8Bytes = null;
        _convertedToUtf8PendingSave = true;
        IsEditing = UseCodeEditor;
        SetBanner(CodeBanner.None, "");
        Text = decoded;
        EditorText = decoded;
        LoadId++;
        IsDirty = true;
    }

    public void UpdateCursorStatus(int line, int column, int cursorCount)
    {
        if (line <= 0 || column <= 0)
        {
            CursorStatusText = "";
            return;
        }
        CursorStatusText = cursorCount > 1
            ? PluginText.Get($"行 {line}, 列 {column} ({cursorCount} 个光标)", $"Ln {line}, Col {column} ({cursorCount} cursors)")
            : PluginText.Get($"行 {line}, 列 {column}", $"Ln {line}, Col {column}");
    }

    internal static bool TryParseGoToLine(string? input, out int line, out int? column)
    {
        line = 0;
        column = null;
        if (string.IsNullOrWhiteSpace(input)) return false;
        var parts = input.Trim().Split(':', StringSplitOptions.TrimEntries);
        if (parts.Length is < 1 or > 2) return false;
        if (!int.TryParse(parts[0], out line) || line < 1) return false;
        if (parts.Length == 2 && parts[1].Length > 0)
        {
            if (!int.TryParse(parts[1], out var col) || col < 1) return false;
            column = col;
        }
        return true;
    }

    private static string DecodeNonUtf8BestEffort(byte[]? bytes, string fallback)
    {
        if (bytes is not { Length: > 0 }) return fallback;
        string raw;
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            raw = Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }
        else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            raw = Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }
        else
        {
            raw = Encoding.Latin1.GetString(bytes);
        }
        return raw.Replace("\r\n", "\n").Replace('\r', '\n');
    }

    /// <summary>"C# · 1,204 lines · 34 KB": what the bar says quietly about the file.</summary>
    public string MetaText => CodeMeta.Describe(Language, LineCount, FileSize);

    partial void OnTextChanged(string value) => LineCount = _precomputedLineCount ?? CodeMeta.CountLines(value);
    partial void OnLineCountChanged(int value) => OnPropertyChanged(nameof(MetaText));
    partial void OnFileSizeChanged(long value) => OnPropertyChanged(nameof(MetaText));

    partial void OnCursorStatusTextChanged(string value) => OnPropertyChanged(nameof(HasCursorStatus));

    partial void OnUseCodeEditorChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowCodeEditor));
        OnPropertyChanged(nameof(ShowEditorTools));
        OnPropertyChanged(nameof(ShowInlineAiButton));
        OnPropertyChanged(nameof(ShowEditorChatButton));
        OnPropertyChanged(nameof(CanApplyEditorChatCode));
        OnPropertyChanged(nameof(IsInlineCompletionAllowed));
        OnPropertyChanged(nameof(HasCursorStatus));
        OnPropertyChanged(nameof(ShowReadOnlyFallback));
        OnPropertyChanged(nameof(ShowSave));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(CanConvertToUtf8));
    }

    protected override void NoticeChanged()
    {
        OnPropertyChanged(nameof(ShowCodeEditor));
        OnPropertyChanged(nameof(ShowEditorTools));
        OnPropertyChanged(nameof(ShowInlineAiButton));
        OnPropertyChanged(nameof(ShowEditorChatButton));
        OnPropertyChanged(nameof(CanApplyEditorChatCode));
        OnPropertyChanged(nameof(IsInlineCompletionAllowed));
        OnPropertyChanged(nameof(HasCursorStatus));
        OnPropertyChanged(nameof(ShowReadOnlyFallback));
    }

    private bool ComputeUseLanguageServer(bool codeEditorEnabled) =>
        codeEditorEnabled
        && (Context.Settings?.Current.Experiments.LanguageServer ?? false)
        && (Context.Remote is null || !string.IsNullOrWhiteSpace(Context.Remote.RemotePath))
        && !Context.IsReadOnly
        && !string.IsNullOrWhiteSpace(Path);

    private bool ComputeUseDebugger(bool codeEditorEnabled) =>
        codeEditorEnabled
        && (Context.Settings?.Current.Experiments.Debugger ?? false)
        && Context.Remote is null
        && !string.IsNullOrWhiteSpace(Path);

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        if (Disposed || Context.Settings is not { } settings) return;
        UiContext.PostToUi(() =>
        {
            if (Disposed) return;
            var wantEditor = settings.Current.Experiments.CodeEditor;
            if (wantEditor != UseCodeEditor && !HasUnsavedChanges)
            {
                UseCodeEditor = wantEditor;
                if (HasContent)
                {
                    IsEditing = wantEditor && _fileIsUtf8 && !Context.IsReadOnly;
                    if (!wantEditor)
                    {
                        SetBanner(CodeBanner.None, "");
                    }
                    else
                    {
                        if (Context.IsReadOnly) SetBanner(CodeBanner.ReadOnlyRemote, "此文件以只读方式打开。");
                        else if (_fileIsUtf8) SetBanner(CodeBanner.None, "");
                        else SetBanner(CodeBanner.ReadOnlyNotUtf8, AppLangResources.Get(AppLangResourceKind.MdReadOnlyNotUtf8));
                        EditorText = Text;
                        LoadId++;
                    }
                }
            }
            UseLanguageServer = ComputeUseLanguageServer(UseCodeEditor);
            UseDebugger = ComputeUseDebugger(UseCodeEditor);
            OnSettingsChangedForInlineCompletion();
            OnSettingsChangedForEditorChat();
        });
    }

    public override void Dispose()
    {
        Interlocked.Exchange(ref _dirtyCheckTimer, null)?.Dispose();
        DisposeInlineAi();
        if (Context.Settings is { } settings) settings.Changed -= OnSettingsChanged;
        base.Dispose();
    }

    partial void OnIsEditingChanged(bool value)
    {
        if (!value && IsInlineAiOpen) DiscardInlineAi();
        OnPropertyChanged(nameof(IsReadOnly));
        OnPropertyChanged(nameof(ShowInlineAiButton));
        OnPropertyChanged(nameof(ShowUnsaved));
        OnPropertyChanged(nameof(ShowSave));
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(CanSave));
    }

    partial void OnIsDirtyChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowUnsaved));
        OnPropertyChanged(nameof(HasUnsavedChanges));
        SaveDocumentCommand.NotifyCanExecuteChanged();
    }

    partial void OnBannerChanged(CodeBanner value)
    {
        OnPropertyChanged(nameof(BannerIsInfo));
        OnPropertyChanged(nameof(BannerIsDiskChanged));
        OnPropertyChanged(nameof(BannerIsSaveFailed));
        OnPropertyChanged(nameof(CanConvertToUtf8));
    }

    // ---- loading ------------------------------------------------------------------------------------------------

    /// <summary>Reads the file. A newer read makes an older one drop its result.</summary>
    public override async Task LoadAsync()
    {
        var version = ++_version;
        var read = await ReadFromDiskAsync();
        if (version != _version || Disposed) return;
        ApplyRead(read);
    }

    /// <summary>The file changed on disk: its own write is ignored, a change over unsaved edits waits for a decision, any other is loaded.</summary>
    public override async Task OnFileChangedAsync()
    {
        var read = await ReadFromDiskAsync();
        if (Disposed) return;
        if (read.DiskHash is { } hash && read.DiskLength == _diskLength && _diskHash is { } known
            && CryptographicOperations.FixedTimeEquals(hash, known))
        {
            return;
        }
        if (!HasUnsavedChanges)
        {
            _version++;
            ApplyRead(read);
            return;
        }
        _pendingDisk = read;
        SetBanner(CodeBanner.DiskChanged, "");
    }

    private Task<DiskReadResult> ReadFromDiskAsync() =>
        Task.Run(() =>
        {
            FileRead read;
            try
            {
                read = FileReader.Read(Path, MaxBytes);
            }
            catch (Exception)
            {
                return new DiskReadResult(AppLangResourceKind.FileUnreadable, false, null, -1, false, null, CodeFileText.Empty, 0);
            }
            if (read.Problem is { } problem)
            {
                return new DiskReadResult(problem, false, null, -1, false, null, CodeFileText.Empty, 0);
            }
            var bytes = read.Bytes!;
            if (Array.IndexOf(bytes, (byte)0, 0, Math.Min(bytes.Length, 8192)) >= 0)
            {
                return new DiskReadResult(null, true, null, -1, false, null, CodeFileText.Empty, 0);
            }
            var hash = SHA256.HashData(bytes);
            var utf8 = CodeFileText.TryDecode(bytes, out var document);
            if (!utf8)
            {
                var raw = Encoding.UTF8.GetString(bytes).Replace("\r\n", "\n").Replace('\r', '\n');
                document = CodeFileText.Empty with { Text = raw };
            }
            var lineCount = CodeMeta.CountLines(document.Text);
            return new DiskReadResult(null, false, hash, bytes.Length, utf8, utf8 ? null : bytes, document, lineCount);
        });

    private void ApplyRead(DiskReadResult read)
    {
        CancelDirtyCheck();
        _pendingDisk = null;
        IsDirty = false;
        _baseline = null;
        _baselineAlternativeVersionId = null;
        if (read.Problem is { } problem)
        {
            _diskHash = null;
            _diskLength = -1;
            SetTextWithPrecomputedLines("", 0);
            EditorText = "";
            FileSize = 0;
            IsEditing = false;
            SetBanner(CodeBanner.None, "");
            Notice = AppLangResources.Get(problem);
            return;
        }
        if (read.IsBinary)
        {
            _diskHash = null;
            _diskLength = -1;
            SetTextWithPrecomputedLines("", 0);
            EditorText = "";
            FileSize = 0;
            IsEditing = false;
            SetBanner(CodeBanner.None, "");
            Notice = AppLangResources.Get(AppLangResourceKind.FileBinary);
            return;
        }
        var hadNotice = Notice is not null;
        Notice = null;
        _diskHash = read.DiskHash;
        _diskLength = read.DiskLength;
        FileSize = read.DiskLength;

        var utf8 = read.IsUtf8;
        var document = read.Document;
        _fileIsUtf8 = utf8;
        _rawNonUtf8Bytes = read.RawNonUtf8Bytes;
        _document = document;
        IsEditing = UseCodeEditor && utf8 && !Context.IsReadOnly;
        if (Context.IsReadOnly) SetBanner(CodeBanner.ReadOnlyRemote, "此文件以只读方式打开。");
        else if (!UseCodeEditor || utf8) SetBanner(CodeBanner.None, "");
        else SetBanner(CodeBanner.ReadOnlyNotUtf8, AppLangResources.Get(AppLangResourceKind.MdReadOnlyNotUtf8));
        OnPropertyChanged(nameof(CanConvertToUtf8));

        var changed = !string.Equals(Text, document.Text, StringComparison.Ordinal);
        if (changed) SetTextWithPrecomputedLines(document.Text, read.LineCount);
        else LineCount = read.LineCount;

        // Reload into the editor on the first load, after a notice cleared, or whenever the text changed.
        if (UseCodeEditor && (LoadId == 0 || hadNotice || changed || !string.Equals(EditorText, document.Text, StringComparison.Ordinal)))
        {
            EditorText = document.Text;
            LoadId++;
        }
        else
        {
            _baseline = document.Text;
            _baselineAlternativeVersionId = CanUseFastEditorReader ? ReadEditorAlternativeVersionId?.Invoke() : null;
        }
    }

    private void SetTextWithPrecomputedLines(string text, int lineCount)
    {
        _precomputedLineCount = lineCount;
        try
        {
            Text = text;
        }
        finally
        {
            _precomputedLineCount = null;
        }
    }

    private sealed record DiskReadResult(
        AppLangResourceKind? Problem,
        bool IsBinary,
        byte[]? DiskHash,
        long DiskLength,
        bool IsUtf8,
        byte[]? RawNonUtf8Bytes,
        CodeFileText Document,
        int LineCount);

    private void SetBanner(CodeBanner banner, string text)
    {
        BannerText = text;
        Banner = banner;
    }

    // ---- the editor ---------------------------------------------------------------------------------------------

    /// <summary>The view is about to put <see cref="EditorText"/> into the editor: what the editor reports meanwhile is not an edit.</summary>
    public void BeginEditorLoad() => _editorLoading = true;

    /// <summary>The editor holds the loaded document; <paramref name="loadedText"/> is the baseline edits are measured against.</summary>
    public void EditorLoaded(string loadedText)
    {
        CancelDirtyCheck();
        _baseline = loadedText;
        _baselineAlternativeVersionId = CanUseFastEditorReader ? ReadEditorAlternativeVersionId?.Invoke() : null;
        _editorLoading = false;
        Interlocked.Increment(ref _contentVersion);
        IsDirty = _convertedToUtf8PendingSave;
        OnDocumentModifiedForInlineAi();
    }

    /// <summary>The editor's content changed (typing, paste, undo, redo).</summary>
    public void EditorChanged()
    {
        if (_editorLoading || _baseline is null || !IsEditing) return;
        Interlocked.Increment(ref _contentVersion);
        OnDocumentModifiedForInlineAi();
        if (Banner == CodeBanner.SaveFailed) SetBanner(CodeBanner.None, "");

        if (CanUseFastEditorReader)
        {
            if (ReadEditorLineCount is { } readLineCount)
            {
                LineCount = readLineCount();
            }
            if (_convertedToUtf8PendingSave)
            {
                CancelDirtyCheck();
                IsDirty = true;
                return;
            }
            if (_baselineAlternativeVersionId is { } baseAlt && ReadEditorAlternativeVersionId?.Invoke() is { } curAlt)
            {
                if (curAlt == baseAlt)
                {
                    CancelDirtyCheck();
                    IsDirty = false;
                    return;
                }
                IsDirty = true;
                ScheduleDirtyCheck();
                return;
            }
        }

        if (Text.Length <= ExactDirtyLimit)
        {
            UpdateDirty();
            return;
        }
        // A large file is not compared on every keystroke: mark dirty immediately and verify after a pause.
        IsDirty = true;
        ScheduleDirtyCheck();
    }

    private void ScheduleDirtyCheck()
    {
        Interlocked.Increment(ref _dirtyVersion);
        if (_dirtyCheckTimer is null)
        {
            _dirtyCheckTimer = new Timer(OnDirtyCheckTimerElapsed, null, 400, Timeout.Infinite);
        }
        else
        {
            try
            {
                _dirtyCheckTimer.Change(400, Timeout.Infinite);
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private void CancelDirtyCheck()
    {
        Interlocked.Increment(ref _dirtyVersion);
        try
        {
            _dirtyCheckTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void OnDirtyCheckTimerElapsed(object? _)
    {
        if (Disposed) return;
        var scheduledVersion = Volatile.Read(ref _dirtyVersion);
        UiContext.PostToUi(() =>
        {
            if (!Disposed && scheduledVersion == Volatile.Read(ref _dirtyVersion))
            {
                UpdateDirty();
            }
        });
    }

    private void UpdateDirty()
    {
        if (ReadEditor is not { } read || _baseline is null) return;
        if (_convertedToUtf8PendingSave)
        {
            IsDirty = true;
            if (CanUseFastEditorReader && ReadEditorLineCount is { } readLineCount)
            {
                LineCount = readLineCount();
            }
            return;
        }
        var current = read();
        IsDirty = !string.Equals(current, _baseline, StringComparison.Ordinal);
        LineCount = CanUseFastEditorReader && ReadEditorLineCount is { } fastLineCount
            ? fastLineCount()
            : CodeMeta.CountLines(current);
    }

    // ---- disk conflicts ------------------------------------------------------------------------------------------

    /// <summary>"Reload (discard my edits)": the file on disk replaces the document.</summary>
    [RelayCommand]
    private void ReloadFromDisk()
    {
        if (_pendingDisk is not { } pending) return;
        _version++;
        ApplyRead(pending);
    }

    /// <summary>"Keep my edits": the change on disk is acknowledged and the next save overwrites it.</summary>
    [RelayCommand]
    private void KeepMine()
    {
        if (_pendingDisk is { DiskHash: { } hash } pending)
        {
            _diskHash = hash;
            _diskLength = pending.DiskLength;
        }
        else
        {
            _diskHash = null;
            _diskLength = -1;
        }
        _pendingDisk = null;
        SetBanner(CodeBanner.None, "");
    }

    // ---- saving --------------------------------------------------------------------------------------------------

    /// <summary>Optional asynchronous hook run before flushing edits to disk (e.g., plugin <c>textEditor.onWillSave</c>).</summary>
    public Func<Task>? BeforeSaveAsync { get; set; }

    [RelayCommand(CanExecute = nameof(IsDirty))]
    private Task SaveDocumentAsync() => SaveAsync();

    public override async Task<bool> SaveAsync()
    {
        if (!IsEditing || ReadEditor is not { } read || _baseline is null) return true;
        var current = read();
        // Nothing changed (or every change was undone): do not touch the file or its mtime.
        if (!_convertedToUtf8PendingSave && string.Equals(current, _baseline, StringComparison.Ordinal))
        {
            IsDirty = false;
            return true;
        }
        if (Banner == CodeBanner.DiskChanged
            && !await Context.Dialogs.ConfirmAsync(
                AppLangResources.Get(AppLangResourceKind.MdOverwriteTitle),
                AppLangResources.Get(AppLangResourceKind.MdOverwriteBody),
                AppLangResources.Get(AppLangResourceKind.MdOverwrite),
                isDanger: true))
        {
            return false;
        }
        if (BeforeSaveAsync is { } beforeSave)
        {
            await beforeSave();
        }
        // Re-read in case the user or a will-save plugin edited while deciding.
        current = read();
        var document = _document;
        byte[] bytes;
        byte[] hash;
        int lineCount;
        // A file on an SSH / remote host: write to the host first so a failure leaves edits intact locally.
        if (Context.Remote is { } remote)
        {
            (bytes, hash, lineCount) = await Task.Run(() =>
            {
                var encoded = document.Encode(current);
                return (encoded, SHA256.HashData(encoded), CodeMeta.CountLines(current));
            });
            if (Disposed) return false;
            var sent = await remote.WriteAsync(bytes);
            if (sent.Outcome == RemoteWriteOutcome.Declined) return false;
            if (sent.Outcome == RemoteWriteOutcome.Failed)
            {
                SetBanner(CodeBanner.SaveFailed, AppLangResources.Format(AppLangResourceKind.MdSaveFailed, sent.Error ?? ""));
                return false;
            }
            try
            {
                await Task.Run(() => AtomicFileWriter.WriteAllBytes(Path, bytes));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                SetBanner(CodeBanner.SaveFailed, AppLangResources.Format(AppLangResourceKind.MdSaveFailed, e.Message));
                return false;
            }
        }
        else
        {
            try
            {
                (bytes, hash, lineCount) = await Task.Run(() =>
                {
                    var encoded = document.Encode(current);
                    AtomicFileWriter.WriteAllBytes(Path, encoded);
                    return (encoded, SHA256.HashData(encoded), CodeMeta.CountLines(current));
                });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                SetBanner(CodeBanner.SaveFailed, AppLangResources.Format(AppLangResourceKind.MdSaveFailed, e.Message));
                return false;
            }
        }
        if (Disposed) return false;
        CancelDirtyCheck();
        _diskHash = hash;
        _diskLength = bytes.Length;
        _pendingDisk = null;
        _convertedToUtf8PendingSave = false;
        _baseline = current;
        _baselineAlternativeVersionId = CanUseFastEditorReader ? ReadEditorAlternativeVersionId?.Invoke() : null;
        FileSize = bytes.Length;
        SetTextWithPrecomputedLines(current, lineCount);
        EditorText = current;
        IsDirty = false;
        SetBanner(CodeBanner.None, "");
        DocumentSaved?.Invoke(ContentVersion);
        return true;
    }
}

/// <summary>The quiet line of facts the bar shows for a text file; shared by the code and the Markdown viewer.</summary>
internal static class CodeMeta
{
    public static int CountLines(string text) => text.Length == 0 ? 0 : text.AsSpan().Count('\n') + (text[^1] == '\n' ? 0 : 1);

    public static string Describe(string language, int lines, long size)
    {
        var name = language == FileLanguages.PlainText ? AppLangResources.Get(AppLangResourceKind.FilePlainText) : FileLanguages.DisplayName(language);
        return string.Join(" · ", name, AppLangResources.Format(AppLangResourceKind.FileLines, lines.ToString("N0", System.Globalization.CultureInfo.CurrentCulture)), FileReader.FormatSize(size));
    }
}
