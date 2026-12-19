using System.Security.Cryptography;
using System.Text;
using AwA.Arc;
using AwA.Arc.Editor.Lsp;
using AwAUI.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.Localization;

namespace Octopus.App.Files;

/// <summary>Request payload sent to <see cref="AwFileTabState.InlineAiHandler"/> when submitting an inline AI prompt.</summary>
public sealed record AwInlineAiRequest(
    string Mode,
    string Prompt,
    string FilePath,
    string LanguageId,
    string FullText,
    string? SelectedText = null,
    int CursorLine = 1,
    Action<string>? OnStreamChunk = null);

/// <summary>Result returned from <see cref="AwFileTabState.InlineAiHandler"/> for Edit or Ask mode.</summary>
public sealed record AwInlineAiResult(
    bool Succeeded,
    string? ResponseText = null,
    string? ProposedContent = null,
    string? ErrorMessage = null);

/// <summary>
/// Stateful view-model backing <see cref="AwFileTabView"/> across code, Markdown, image/SVG, and audio/video
/// files, including local debounced file watching, atomic BOM/CRLF-preserving save, encoding conversion,
/// remote/SSH refresh with unsaved-changes conflict protection (#390), and LSP attachment.
/// </summary>
public sealed partial class AwFileTabState : ObservableObject, IDisposable
{
    public static readonly TimeSpan LocalWatchDebounceDelay = TimeSpan.FromMilliseconds(250);

    private const long MaxWatchReadBytes = 10L * 1024 * 1024;
    private const long SelfSaveSuppressionWindowMs = 750;

    private readonly Lock _watchGate = new();
    private IDisposable? _lspBinding;
    private FileSystemWatcher? _localWatcher;
    private Timer? _localWatchDebounceTimer;
    private string? _watchedFileName;
    private SynchronizationContext? _watchSyncContext;
    private long _suppressLocalWatchUntilTick;
    private int _localReloadInFlight;
    private byte[]? _lastDiskHash;
    private long _lastDiskLength = -1;
    private byte[]? _pendingDiskHash;
    private long _pendingDiskLength = -1;
    private bool _pendingDiskHasBom;
    private string _pendingDiskNewLine = "\n";
    private bool _pendingDiskIsUtf8 = true;
    private string _pendingDiskEncodingName = "UTF-8";
    private byte[]? _pendingDiskRawBytes;
    private bool _hasBom;
    private string _newLine = "\n";
    private byte[]? _rawNonUtf8Bytes;
    private bool _convertedToUtf8PendingSave;
    private CancellationTokenSource? _inlineAiCts;
    private bool _disposed;

    public AwFileTabState(AwFileLocation location, AwFileKind? kind = null, string? languageId = null)
    {
        ArgumentNullException.ThrowIfNull(location);
        Location = location;
        Kind = kind ?? AwFileKinds.Detect(location.DisplayPath);
        LanguageId = string.IsNullOrWhiteSpace(languageId) ? AwFileKinds.LanguageIdFor(location.DisplayPath) : languageId;
    }

    public AwFileLocation Location { get; private set; }

    public AwFileKind Kind { get; }

    public string LanguageId { get; }

    public bool IsRemoteFile => Location.IsRemote;

    public bool ShowHtmlPreviewButton => Kind == AwFileKind.Code && AwFileKinds.IsHtmlFile(Location.DisplayPath);

    public bool IsCodeEditorActive =>
        Kind == AwFileKind.Code
        || (Kind == AwFileKind.Markdown && ShowMarkdownSource)
        || (Kind == AwFileKind.Svg && ShowSvgSource);

    public bool HasBom => _hasBom;

    public string LineEnding => _newLine;

    public bool IsWatchingLocalFile
    {
        get
        {
            lock (_watchGate)
            {
                return _localWatcher is not null;
            }
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnsavedChanges), nameof(CanSave))]
    public partial string Text { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnsavedChanges), nameof(CanSave))]
    public partial string SavedText { get; private set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnsavedChanges), nameof(CanSave))]
    public partial bool IsReadOnly { get; set; }

    [ObservableProperty]
    public partial string? ReadOnlyReason { get; set; }

    [ObservableProperty]
    public partial bool CanConvertToUtf8 { get; set; }

    [ObservableProperty]
    public partial bool HasEncodingWarning { get; set; }

    [ObservableProperty]
    public partial string DetectedEncodingName { get; set; } = "UTF-8";

    [ObservableProperty]
    public partial int LineCount { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FormattedFileSize))]
    public partial long FileSizeBytes { get; private set; }

    [ObservableProperty]
    public partial bool IsRefreshing { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRemoteConflict), nameof(HasAnyConflict))]
    public partial string? PendingRemoteContent { get; private set; }

    [ObservableProperty]
    public partial string? RemoteConflictMessage { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAnyConflict))]
    public partial bool HasDiskChanged { get; set; }

    [ObservableProperty]
    public partial string? PendingDiskContent { get; private set; }

    [ObservableProperty]
    public partial string? DiskConflictMessage { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSaveError))]
    public partial string? SaveError { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNotice))]
    public partial string? Notice { get; set; }

    [ObservableProperty]
    public partial bool WordWrap { get; set; }

    [ObservableProperty]
    public partial bool ShowMinimap { get; set; }

    [ObservableProperty]
    public partial double FontSize { get; set; } = 13.5;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CursorStatusText))]
    public partial int CursorLine { get; set; } = 1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CursorStatusText))]
    public partial int CursorColumn { get; set; } = 1;

    [ObservableProperty]
    public partial bool IsGoToLineOpen { get; set; }

    [ObservableProperty]
    public partial string GoToLineInput { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsInlineAiOpen { get; set; }

    [ObservableProperty]
    public partial string InlineAiMode { get; set; } = "edit";

    [ObservableProperty]
    public partial string InlineAiPrompt { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsInlineAiBusy { get; set; }

    [ObservableProperty]
    public partial string? InlineAiResponse { get; set; }

    [ObservableProperty]
    public partial string? InlineAiProposedContent { get; set; }

    [ObservableProperty]
    public partial string? InlineAiError { get; set; }

    [ObservableProperty]
    public partial string? InlineAiSelectionText { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCodeEditorActive))]
    public partial bool ShowMarkdownSource { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCodeEditorActive))]
    public partial bool ShowSvgSource { get; set; }

    [ObservableProperty]
    public partial double MediaZoom { get; set; } = 1.0;

    [ObservableProperty]
    public partial bool IsImageFit { get; set; } = true;

    [ObservableProperty]
    public partial int ImagePixelWidth { get; set; }

    [ObservableProperty]
    public partial int ImagePixelHeight { get; set; }

    [ObservableProperty]
    public partial string? ImageFormatName { get; set; }

    [ObservableProperty]
    public partial byte[]? ImageBytes { get; set; }

    [ObservableProperty]
    public partial MediaSource? MediaSource { get; set; }

    [ObservableProperty]
    public partial MediaController? MediaController { get; set; }

    [ObservableProperty]
    public partial MediaBackend? MediaBackend { get; set; }

    [ObservableProperty]
    public partial int VideoPixelWidth { get; set; } = 16;

    [ObservableProperty]
    public partial int VideoPixelHeight { get; set; } = 9;

    [ObservableProperty]
    public partial bool VideoLoop { get; set; }

    [ObservableProperty]
    public partial TimeSpan? VideoDuration { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<CodeEditorGitLineChange> GitLineChanges { get; set; } = [];

    [ObservableProperty]
    public partial LanguageClient? LanguageClient { get; set; }

    [ObservableProperty]
    public partial Uri? LspDocumentUri { get; set; }

    [ObservableProperty]
    public partial bool IsLspAttached { get; private set; }

    public bool HasUnsavedChanges =>
        !IsReadOnly && (_convertedToUtf8PendingSave || !string.Equals(Text, SavedText, StringComparison.Ordinal));

    public bool CanSave => !IsReadOnly && HasUnsavedChanges;

    public bool HasRemoteConflict => PendingRemoteContent is not null;

    public bool HasAnyConflict => HasRemoteConflict || HasDiskChanged;

    public bool HasSaveError => !string.IsNullOrWhiteSpace(SaveError);

    public bool HasNotice => !string.IsNullOrWhiteSpace(Notice);

    public string CursorStatusText => $"Ln {CursorLine}, Col {CursorColumn}";

    public string FormattedFileSize => AwCodeFileText.FormatByteSize(FileSizeBytes);

    /// <summary>Optional async writer used by <see cref="SaveAsync"/> (falls back to atomic local file write).</summary>
    public Func<string, CancellationToken, Task>? SaveHandler { get; set; }

    /// <summary>Optional async remote fetcher used by <see cref="RefreshRemoteAsync"/> (#390).</summary>
    public Func<CancellationToken, Task<string>>? RemoteRefreshHandler { get; set; }

    /// <summary>Optional async inline AI handler invoked when submitting a Cmd+K Edit/Ask prompt.</summary>
    public Func<AwInlineAiRequest, CancellationToken, Task<AwInlineAiResult>>? InlineAiHandler { get; set; }

    /// <summary>Optional UI-thread marshal action used by the local <see cref="FileSystemWatcher"/>.</summary>
    public Action<Action>? UiThreadDispatcher { get; set; }

    /// <summary>Raised when a Go-To-Line navigation is requested.</summary>
    public event Action<int, int?>? LineNavigationRequested;

    /// <summary>Raised when an external caller requests opening the editor Find widget.</summary>
    public event Action? FindRequested;

    /// <summary>Raised when an external caller requests opening the editor Find &amp; Replace widget.</summary>
    public event Action? ReplaceRequested;

    /// <summary>Raised when Fit or 1:1 resets the image/SVG pan offset.</summary>
    public event Action? MediaViewportResetRequested;

    /// <summary>Raised after a clean local file is automatically reloaded from disk.</summary>
    public event Action? DiskContentReloaded;

    /// <summary>Loads initial clean content (sets both <see cref="Text"/> and <see cref="SavedText"/>).</summary>
    public void LoadCleanText(string content)
    {
        var normalized = content ?? string.Empty;
        var parsed = AwCodeFileText.FromRawText(normalized);
        _hasBom = false;
        _newLine = parsed.NewLine;
        _rawNonUtf8Bytes = null;
        _convertedToUtf8PendingSave = false;
        HasEncodingWarning = false;
        CanConvertToUtf8 = false;
        DetectedEncodingName = "UTF-8";

        SavedText = normalized;
        Text = normalized;
        LineCount = AwCodeFileText.CountLines(normalized);
        FileSizeBytes = Encoding.UTF8.GetByteCount(normalized);
        PendingRemoteContent = null;
        RemoteConflictMessage = null;
        ClearPendingDiskConflict();
        SaveError = null;
        Notice = null;

        ProbeLocalDiskMetadataIfPresent();
    }

    /// <summary>
    /// Decodes raw bytes with strict UTF-8 detection, recording BOM, line ending style, byte size,
    /// and non-UTF-8 encoding warning state when bytes are not valid UTF-8.
    /// </summary>
    public void LoadRawBytes(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);

        _lastDiskHash = SHA256.HashData(bytes);
        _lastDiskLength = bytes.Length;
        FileSizeBytes = bytes.Length;
        _convertedToUtf8PendingSave = false;
        PendingRemoteContent = null;
        RemoteConflictMessage = null;
        ClearPendingDiskConflict();
        SaveError = null;
        Notice = null;

        if (Kind == AwFileKind.Image)
        {
            ImageBytes = bytes;
            return;
        }

        if (AwCodeFileText.TryDecode(bytes, out var doc, out var encodingName))
        {
            _hasBom = doc.HasBom;
            _newLine = doc.NewLine;
            _rawNonUtf8Bytes = null;
            DetectedEncodingName = encodingName;
            HasEncodingWarning = false;
            CanConvertToUtf8 = false;
            SavedText = doc.Text;
            Text = doc.Text;
            LineCount = AwCodeFileText.CountLines(doc.Text);
        }
        else
        {
            var decoded = AwCodeFileText.DecodeNonUtf8BestEffort(bytes, string.Empty);
            _hasBom = false;
            _newLine = "\n";
            _rawNonUtf8Bytes = bytes;
            DetectedEncodingName = encodingName;
            HasEncodingWarning = true;
            CanConvertToUtf8 = true;
            IsReadOnly = true;
            ReadOnlyReason = AppLangResources.Get(AppLangResourceKind.MdReadOnlyNotUtf8);
            SavedText = decoded;
            Text = decoded;
            LineCount = AwCodeFileText.CountLines(decoded);
        }

        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(CanSave));
    }

    /// <summary>
    /// Converts a non-UTF-8 buffer in memory to UTF-8 and enables editing (persisted to disk when saved).
    /// </summary>
    public bool ConvertToUtf8()
    {
        if (_disposed || (!CanConvertToUtf8 && !HasEncodingWarning))
        {
            return false;
        }

        var decoded = AwCodeFileText.DecodeNonUtf8BestEffort(_rawNonUtf8Bytes, Text);
        _hasBom = false;
        _newLine = "\n";
        _rawNonUtf8Bytes = null;
        _convertedToUtf8PendingSave = true;
        DetectedEncodingName = "UTF-8";
        HasEncodingWarning = false;
        CanConvertToUtf8 = false;
        IsReadOnly = false;
        ReadOnlyReason = null;
        Text = decoded;
        LineCount = AwCodeFileText.CountLines(decoded);
        FileSizeBytes = Encoding.UTF8.GetByteCount(decoded);
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(CanSave));
        return true;
    }

    /// <summary>Applies user editor edits, marking the buffer dirty whenever text diverges from <see cref="SavedText"/>.</summary>
    public void ApplyEditorText(string content)
    {
        if (string.Equals(Text, content, StringComparison.Ordinal))
        {
            return;
        }

        Text = content;
        SaveError = null;
    }

    /// <summary>
    /// Starts a lightweight, debounced (~250ms) local <see cref="FileSystemWatcher"/> when
    /// <see cref="Location"/> points to an existing local file. Safe to call multiple times.
    /// </summary>
    public bool StartLocalWatch()
    {
        if (_disposed || IsRemoteFile || string.IsNullOrWhiteSpace(Location.FilePath))
        {
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(Location.FilePath);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (!File.Exists(fullPath))
        {
            return false;
        }

        var directory = Path.GetDirectoryName(fullPath);
        var fileName = Path.GetFileName(fullPath);
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(fileName) || !Directory.Exists(directory))
        {
            return false;
        }

        lock (_watchGate)
        {
            if (_disposed)
            {
                return false;
            }

            if (_localWatcher is not null)
            {
                return true;
            }

            _watchedFileName = fileName;
            _watchSyncContext = SynchronizationContext.Current;
            FileSystemWatcher? watcher = null;
            try
            {
                watcher = new FileSystemWatcher(directory)
                {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
                };
                watcher.Changed += OnLocalWatcherEvent;
                watcher.Created += OnLocalWatcherEvent;
                watcher.Renamed += OnLocalWatcherRenamed;
                watcher.EnableRaisingEvents = true;

                _localWatchDebounceTimer = new Timer(
                    static state => ((AwFileTabState)state!).OnLocalWatchDebounceElapsed(),
                    this,
                    Timeout.InfiniteTimeSpan,
                    Timeout.InfiniteTimeSpan);
                _localWatcher = watcher;
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException)
            {
                watcher?.Dispose();
                return false;
            }
        }
    }

    /// <summary>Stops and disposes the active local <see cref="FileSystemWatcher"/>, if any.</summary>
    public void StopLocalWatch()
    {
        FileSystemWatcher? watcher;
        Timer? timer;
        lock (_watchGate)
        {
            watcher = _localWatcher;
            _localWatcher = null;
            timer = _localWatchDebounceTimer;
            _localWatchDebounceTimer = null;
            _watchedFileName = null;
        }

        if (watcher is not null)
        {
            watcher.EnableRaisingEvents = false;
            watcher.Changed -= OnLocalWatcherEvent;
            watcher.Created -= OnLocalWatcherEvent;
            watcher.Renamed -= OnLocalWatcherRenamed;
            watcher.Dispose();
        }

        timer?.Dispose();
    }

    public async Task<bool> SaveAsync(CancellationToken ct = default)
    {
        if (_disposed || IsReadOnly)
        {
            return false;
        }

        var encodedBytes = AwCodeFileText.Encode(Text, _hasBom, _newLine);
        Volatile.Write(ref _suppressLocalWatchUntilTick, Environment.TickCount64 + SelfSaveSuppressionWindowMs);

        try
        {
            if (SaveHandler is not null)
            {
                var toSave = AwCodeFileText.ApplyNewLine(Text, _newLine);
                await SaveHandler(toSave, ct);
            }
            else if (!string.IsNullOrWhiteSpace(Location.FilePath))
            {
                await AwAtomicFileWriter.WriteAllBytesAsync(Location.FilePath, encodedBytes, ct);
            }

            Volatile.Write(ref _suppressLocalWatchUntilTick, Environment.TickCount64 + SelfSaveSuppressionWindowMs);
            _lastDiskHash = SHA256.HashData(encodedBytes);
            _lastDiskLength = encodedBytes.Length;
            FileSizeBytes = encodedBytes.Length;
            _convertedToUtf8PendingSave = false;
            SavedText = Text;
            PendingRemoteContent = null;
            RemoteConflictMessage = null;
            ClearPendingDiskConflict();
            SaveError = null;
            OnPropertyChanged(nameof(HasUnsavedChanges));
            OnPropertyChanged(nameof(CanSave));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            SaveError = e.Message;
            return false;
        }
    }

    /// <summary>
    /// Refreshes remote/SSH file content (#390). When clean, updates the editor immediately; when dirty and the
    /// remote content differs from the local unsaved buffer, opens the conflict banner without discarding edits.
    /// </summary>
    public async Task<bool> RefreshRemoteAsync(CancellationToken ct = default)
    {
        if (_disposed || !IsRemoteFile || IsRefreshing || RemoteRefreshHandler is null)
        {
            return false;
        }

        IsRefreshing = true;
        try
        {
            var latest = await RemoteRefreshHandler(ct);
            if (_disposed)
            {
                return false;
            }

            ApplyIncomingRemoteContent(latest);
            return true;
        }
        catch (Exception e) when (e is IOException or InvalidOperationException)
        {
            SaveError = e.Message;
            return false;
        }
        finally
        {
            IsRefreshing = false;
        }
    }

    /// <summary>Processes newly fetched remote/disk content with unsaved-changes conflict detection (#390).</summary>
    public void ApplyIncomingRemoteContent(string remoteContent)
    {
        if (!HasUnsavedChanges)
        {
            SavedText = remoteContent;
            Text = remoteContent;
            PendingRemoteContent = null;
            RemoteConflictMessage = null;
            return;
        }

        if (string.Equals(remoteContent, Text, StringComparison.Ordinal))
        {
            SavedText = remoteContent;
            PendingRemoteContent = null;
            RemoteConflictMessage = null;
            return;
        }

        PendingRemoteContent = remoteContent;
        RemoteConflictMessage = $"Remote file \"{Location.Label}\" changed while you have unsaved edits.";
    }

    /// <summary>Discards local unsaved edits and loads the latest remote content from the conflict banner.</summary>
    public void ReloadFromRemoteConflict()
    {
        if (PendingRemoteContent is not { } latest)
        {
            return;
        }

        _convertedToUtf8PendingSave = false;
        SavedText = latest;
        Text = latest;
        PendingRemoteContent = null;
        RemoteConflictMessage = null;
        SaveError = null;
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(CanSave));
    }

    /// <summary>Discards local unsaved edits and reloads the external disk change from the conflict banner.</summary>
    public void ReloadFromDiskConflict()
    {
        if (PendingDiskContent is { } latest)
        {
            _lastDiskHash = _pendingDiskHash;
            _lastDiskLength = _pendingDiskLength;
            _hasBom = _pendingDiskHasBom;
            _newLine = _pendingDiskNewLine;
            _convertedToUtf8PendingSave = false;
            DetectedEncodingName = _pendingDiskEncodingName;
            if (_pendingDiskIsUtf8)
            {
                _rawNonUtf8Bytes = null;
                HasEncodingWarning = false;
                CanConvertToUtf8 = false;
            }
            else
            {
                _rawNonUtf8Bytes = _pendingDiskRawBytes;
                HasEncodingWarning = true;
                CanConvertToUtf8 = true;
                IsReadOnly = true;
                ReadOnlyReason = AppLangResources.Get(AppLangResourceKind.MdReadOnlyNotUtf8);
            }

            if (_pendingDiskLength >= 0)
            {
                FileSizeBytes = _pendingDiskLength;
            }

            SavedText = latest;
            Text = latest;
            LineCount = AwCodeFileText.CountLines(latest);
            ClearPendingDiskConflict();
            SaveError = null;
            OnPropertyChanged(nameof(HasUnsavedChanges));
            OnPropertyChanged(nameof(CanSave));
            DiskContentReloaded?.Invoke();
            return;
        }

        if (!IsRemoteFile && !string.IsNullOrWhiteSpace(Location.FilePath) && File.Exists(Location.FilePath))
        {
            try
            {
                var bytes = File.ReadAllBytes(Location.FilePath);
                LoadRawBytes(bytes);
                DiskContentReloaded?.Invoke();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                SaveError = e.Message;
            }
        }
    }

    /// <summary>Dismisses the remote or disk conflict banner while preserving local unsaved edits.</summary>
    public void KeepMineOnConflict()
    {
        PendingRemoteContent = null;
        RemoteConflictMessage = null;
        if (_pendingDiskHash is not null)
        {
            _lastDiskHash = _pendingDiskHash;
            _lastDiskLength = _pendingDiskLength;
        }

        ClearPendingDiskConflict();
    }

    public void RequestFind() => FindRequested?.Invoke();

    public void RequestReplace() => ReplaceRequested?.Invoke();

    /// <summary>Opens the inline AI command bar in <c>"edit"</c> or <c>"ask"</c> mode.</summary>
    public void OpenInlineAi(string mode = "edit")
    {
        if (_disposed)
        {
            return;
        }

        InlineAiMode = NormalizeInlineAiMode(mode);
        InlineAiError = null;
        IsInlineAiOpen = true;
    }

    /// <summary>Closes the inline AI command bar, cancelling any in-flight generation and clearing transient preview state.</summary>
    public void CloseInlineAi()
    {
        CancelInlineAi();
        IsInlineAiOpen = false;
        InlineAiError = null;
        InlineAiResponse = null;
        InlineAiProposedContent = null;
    }

    /// <summary>Cancels any in-flight inline AI generation request.</summary>
    public void CancelInlineAi()
    {
        var cts = Interlocked.Exchange(ref _inlineAiCts, null);
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                cts.Dispose();
            }
        }

        IsInlineAiBusy = false;
    }

    /// <summary>Applies <see cref="InlineAiProposedContent"/> to <see cref="Text"/> cleanly and closes the inline AI bar.</summary>
    public bool AcceptInlineAiEdit()
    {
        if (_disposed || IsReadOnly || InlineAiProposedContent is not { } proposed)
        {
            return false;
        }

        ApplyEditorText(proposed);
        InlineAiProposedContent = null;
        InlineAiResponse = null;
        InlineAiError = null;
        IsInlineAiOpen = false;
        return true;
    }

    /// <summary>Submits the current <see cref="InlineAiPrompt"/> to <see cref="InlineAiHandler"/>.</summary>
    public async Task<bool> SubmitInlineAiAsync(string? selectedText = null, CancellationToken ct = default)
    {
        if (_disposed)
        {
            return false;
        }

        var prompt = InlineAiPrompt.Trim();
        if (prompt.Length == 0)
        {
            return false;
        }

        if (InlineAiHandler is not { } handler)
        {
            InlineAiError = AppLangResources.Get(AppLangResourceKind.InlineAiNoProviderHint);
            return false;
        }

        CancelInlineAi();

        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var previous = Interlocked.Exchange(ref _inlineAiCts, linkedCts);
        previous?.Dispose();

        var mode = NormalizeInlineAiMode(InlineAiMode);
        InlineAiMode = mode;
        IsInlineAiBusy = true;
        InlineAiError = null;
        InlineAiResponse = null;
        InlineAiProposedContent = null;

        var effectiveSelection = selectedText ?? InlineAiSelectionText;
        var streamed = new StringBuilder();
        var request = new AwInlineAiRequest(
            Mode: mode,
            Prompt: prompt,
            FilePath: Location.DisplayPath,
            LanguageId: LanguageId,
            FullText: Text,
            SelectedText: effectiveSelection,
            CursorLine: CursorLine,
            OnStreamChunk: chunk =>
            {
                if (string.IsNullOrEmpty(chunk) || linkedCts.IsCancellationRequested || _disposed)
                {
                    return;
                }

                string snapshot;
                lock (streamed)
                {
                    streamed.Append(chunk);
                    snapshot = streamed.ToString();
                }

                PostToUi(() =>
                {
                    if (!_disposed && ReferenceEquals(_inlineAiCts, linkedCts))
                    {
                        InlineAiResponse = snapshot;
                    }
                });
            });

        try
        {
            var result = await handler(request, linkedCts.Token);
            if (_disposed || linkedCts.IsCancellationRequested)
            {
                return false;
            }

            if (result.Succeeded)
            {
                if (result.ResponseText is not null)
                {
                    InlineAiResponse = result.ResponseText;
                }

                if (string.Equals(mode, "edit", StringComparison.OrdinalIgnoreCase) && result.ProposedContent is not null)
                {
                    InlineAiProposedContent = result.ProposedContent;
                }

                InlineAiError = null;
                return true;
            }

            InlineAiError = string.IsNullOrWhiteSpace(result.ErrorMessage)
                ? "Inline AI request failed."
                : result.ErrorMessage;
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception e)
        {
            // Pluggable AI provider delegates may fail with transport, parsing, or runtime errors; surface them in the inline bar.
            InlineAiError = e.Message;
            return false;
        }
        finally
        {
            var active = Interlocked.CompareExchange(ref _inlineAiCts, null, linkedCts);
            if (ReferenceEquals(active, linkedCts))
            {
                IsInlineAiBusy = false;
            }

            linkedCts.Dispose();
        }
    }

    public void ZoomInMedia(double factor = 1.25)
    {
        IsImageFit = false;
        MediaZoom = Math.Clamp(MediaZoom * factor, 0.1, 16.0);
    }

    public void ZoomOutMedia(double factor = 1.25)
    {
        IsImageFit = false;
        MediaZoom = Math.Clamp(MediaZoom / factor, 0.1, 16.0);
    }

    public void SetMediaActualSize()
    {
        IsImageFit = false;
        MediaZoom = 1.0;
        MediaViewportResetRequested?.Invoke();
    }

    public void SetMediaFit()
    {
        IsImageFit = true;
        MediaZoom = 1.0;
        MediaViewportResetRequested?.Invoke();
    }

    public void UpdateMediaFileSize(long bytes)
    {
        if (bytes >= 0)
        {
            FileSizeBytes = bytes;
        }
    }

    public void RequestGoToLine(int line, int? column = null)
    {
        var clampedLine = Math.Max(1, line);
        CursorLine = clampedLine;
        if (column is { } col)
        {
            CursorColumn = Math.Max(1, col);
        }

        LineNavigationRequested?.Invoke(clampedLine, column);
    }

    public bool TrySubmitGoToLineInput()
    {
        if (string.IsNullOrWhiteSpace(GoToLineInput))
        {
            return false;
        }

        var parts = GoToLineInput.Trim().Split(':', StringSplitOptions.RemoveEmptyEntries);
        if (!int.TryParse(parts[0], out var line) || line < 1)
        {
            return false;
        }

        int? col = null;
        if (parts.Length > 1 && int.TryParse(parts[1], out var parsedCol) && parsedCol >= 1)
        {
            col = parsedCol;
        }

        RequestGoToLine(line, col);
        IsGoToLineOpen = false;
        return true;
    }

    /// <summary>Attaches a <see cref="LanguageClient"/> to a live <see cref="CodeEditor"/> instance.</summary>
    public IDisposable? AttachLanguageClientTo(CodeEditor editor)
    {
        ArgumentNullException.ThrowIfNull(editor);
        _lspBinding?.Dispose();
        _lspBinding = null;
        IsLspAttached = false;

        if (LanguageClient is null)
        {
            return null;
        }

        var uri = LspDocumentUri ?? BuildDefaultDocumentUri(Location.FilePath);
        _lspBinding = editor.AttachLanguageClient(LanguageClient, uri, LanguageId);
        IsLspAttached = true;
        return _lspBinding;
    }

    /// <summary>Computes the aspect-ratio-preserving pixel box inside <paramref name="maxWidth"/> x <paramref name="maxHeight"/>.</summary>
    public static (float Width, float Height) ComputeAspectFitSize(
        int mediaWidth,
        int mediaHeight,
        float maxWidth,
        float maxHeight)
    {
        if (maxWidth <= 0 || maxHeight <= 0)
        {
            return (0f, 0f);
        }

        var aspect = mediaWidth > 0 && mediaHeight > 0
            ? (double)mediaWidth / mediaHeight
            : 16.0 / 9.0;

        var width = maxWidth;
        var height = (float)(width / aspect);
        if (height > maxHeight)
        {
            height = maxHeight;
            width = (float)(height * aspect);
        }

        return (Math.Max(1f, width), Math.Max(1f, height));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelInlineAi();
        StopLocalWatch();
        _lspBinding?.Dispose();
        _lspBinding = null;
        IsLspAttached = false;
        ImageBytes = null;
        _rawNonUtf8Bytes = null;
        _pendingDiskRawBytes = null;
        _lastDiskHash = null;
        _pendingDiskHash = null;
        Text = string.Empty;
        SavedText = string.Empty;
        PendingRemoteContent = null;
        PendingDiskContent = null;
        HasDiskChanged = false;
        GitLineChanges = [];
        MediaSource = null;
        (MediaController as IDisposable)?.Dispose();
        MediaController = null;
        SaveHandler = null;
        RemoteRefreshHandler = null;
        InlineAiHandler = null;
        UiThreadDispatcher = null;
        LanguageClient = null;
    }

    partial void OnTextChanged(string value)
    {
        LineCount = AwCodeFileText.CountLines(value);
        if (Kind is AwFileKind.Code or AwFileKind.Markdown or AwFileKind.Svg)
        {
            FileSizeBytes = Encoding.UTF8.GetByteCount(value) + (_hasBom ? 3 : 0);
        }
    }

    partial void OnImageBytesChanged(byte[]? value)
    {
        if (value is not { Length: > 0 })
        {
            return;
        }

        FileSizeBytes = value.Length;
        if (AwImageProbe.TryRead(value) is { } info)
        {
            ImagePixelWidth = info.Width;
            ImagePixelHeight = info.Height;
            ImageFormatName = info.FormatName;
        }
    }

    private void ProbeLocalDiskMetadataIfPresent()
    {
        if (IsRemoteFile
            || Kind is not (AwFileKind.Code or AwFileKind.Markdown or AwFileKind.Svg)
            || string.IsNullOrWhiteSpace(Location.FilePath))
        {
            return;
        }

        try
        {
            var info = new FileInfo(Location.FilePath);
            if (!info.Exists || info.Length > MaxWatchReadBytes)
            {
                return;
            }

            var bytes = File.ReadAllBytes(info.FullName);
            _lastDiskHash = SHA256.HashData(bytes);
            _lastDiskLength = bytes.Length;
            FileSizeBytes = bytes.Length;

            if (AwCodeFileText.TryDecode(bytes, out var doc, out var encodingName))
            {
                _hasBom = doc.HasBom;
                _newLine = doc.NewLine;
                _rawNonUtf8Bytes = null;
                DetectedEncodingName = encodingName;
                HasEncodingWarning = false;
                CanConvertToUtf8 = false;
            }
            else
            {
                _hasBom = false;
                _newLine = "\n";
                _rawNonUtf8Bytes = bytes;
                DetectedEncodingName = encodingName;
                HasEncodingWarning = true;
                CanConvertToUtf8 = true;
                IsReadOnly = true;
                ReadOnlyReason = AppLangResources.Get(AppLangResourceKind.MdReadOnlyNotUtf8);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
    }

    private void OnLocalWatcherEvent(object sender, FileSystemEventArgs e)
    {
        if (!MatchesWatchedFileName(e.FullPath))
        {
            return;
        }

        ScheduleLocalWatchRefresh();
    }

    private void OnLocalWatcherRenamed(object sender, RenamedEventArgs e)
    {
        if (!MatchesWatchedFileName(e.FullPath) && !MatchesWatchedFileName(e.OldFullPath))
        {
            return;
        }

        ScheduleLocalWatchRefresh();
    }

    private bool MatchesWatchedFileName(string? candidatePath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            return false;
        }

        var expected = _watchedFileName;
        if (string.IsNullOrEmpty(expected))
        {
            return false;
        }

        return string.Equals(Path.GetFileName(candidatePath), expected, StringComparison.OrdinalIgnoreCase);
    }

    private void ScheduleLocalWatchRefresh()
    {
        if (_disposed || Environment.TickCount64 < Volatile.Read(ref _suppressLocalWatchUntilTick))
        {
            return;
        }

        lock (_watchGate)
        {
            if (_disposed || _localWatchDebounceTimer is null)
            {
                return;
            }

            try
            {
                _localWatchDebounceTimer.Change(LocalWatchDebounceDelay, Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private void OnLocalWatchDebounceElapsed()
    {
        if (_disposed || Environment.TickCount64 < Volatile.Read(ref _suppressLocalWatchUntilTick))
        {
            return;
        }

        if (Interlocked.Exchange(ref _localReloadInFlight, 1) != 0)
        {
            return;
        }

        try
        {
            var path = Location.FilePath;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return;
            }

            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxWatchReadBytes)
            {
                return;
            }

            var bytes = File.ReadAllBytes(path);
            var hash = SHA256.HashData(bytes);

            if (_lastDiskHash is { } known
                && _lastDiskLength == bytes.Length
                && CryptographicOperations.FixedTimeEquals(hash, known))
            {
                return;
            }

            PostToUi(() => ApplyExternalDiskBytes(bytes, hash));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
        finally
        {
            Interlocked.Exchange(ref _localReloadInFlight, 0);
        }
    }

    private void ApplyExternalDiskBytes(byte[] bytes, byte[] hash)
    {
        if (_disposed)
        {
            return;
        }

        if (_lastDiskHash is { } known
            && _lastDiskLength == bytes.Length
            && CryptographicOperations.FixedTimeEquals(hash, known))
        {
            return;
        }

        if (Kind == AwFileKind.Image)
        {
            _lastDiskHash = hash;
            _lastDiskLength = bytes.Length;
            ImageBytes = bytes;
            DiskContentReloaded?.Invoke();
            return;
        }

        var isUtf8 = AwCodeFileText.TryDecode(bytes, out var doc, out var encodingName);
        var incomingText = isUtf8 ? doc.Text : AwCodeFileText.DecodeNonUtf8BestEffort(bytes, string.Empty);

        if (!HasUnsavedChanges)
        {
            _lastDiskHash = hash;
            _lastDiskLength = bytes.Length;
            _hasBom = isUtf8 && doc.HasBom;
            _newLine = isUtf8 ? doc.NewLine : "\n";
            FileSizeBytes = bytes.Length;
            DetectedEncodingName = encodingName;
            if (isUtf8)
            {
                _rawNonUtf8Bytes = null;
                HasEncodingWarning = false;
                CanConvertToUtf8 = false;
            }
            else
            {
                _rawNonUtf8Bytes = bytes;
                HasEncodingWarning = true;
                CanConvertToUtf8 = true;
                IsReadOnly = true;
                ReadOnlyReason = AppLangResources.Get(AppLangResourceKind.MdReadOnlyNotUtf8);
            }

            SavedText = incomingText;
            Text = incomingText;
            LineCount = AwCodeFileText.CountLines(incomingText);
            ClearPendingDiskConflict();
            DiskContentReloaded?.Invoke();
            return;
        }

        if (string.Equals(incomingText, Text, StringComparison.Ordinal))
        {
            _lastDiskHash = hash;
            _lastDiskLength = bytes.Length;
            _hasBom = isUtf8 && doc.HasBom;
            _newLine = isUtf8 ? doc.NewLine : "\n";
            FileSizeBytes = bytes.Length;
            SavedText = incomingText;
            ClearPendingDiskConflict();
            return;
        }

        _pendingDiskHash = hash;
        _pendingDiskLength = bytes.Length;
        _pendingDiskHasBom = isUtf8 && doc.HasBom;
        _pendingDiskNewLine = isUtf8 ? doc.NewLine : "\n";
        _pendingDiskIsUtf8 = isUtf8;
        _pendingDiskEncodingName = encodingName;
        _pendingDiskRawBytes = isUtf8 ? null : bytes;
        PendingDiskContent = incomingText;
        DiskConflictMessage = $"File \"{Location.Label}\" changed on disk while you have unsaved edits.";
        HasDiskChanged = true;
    }

    private void ClearPendingDiskConflict()
    {
        _pendingDiskHash = null;
        _pendingDiskLength = -1;
        _pendingDiskRawBytes = null;
        PendingDiskContent = null;
        DiskConflictMessage = null;
        HasDiskChanged = false;
    }

    private void PostToUi(Action action)
    {
        if (UiThreadDispatcher is { } dispatcher)
        {
            dispatcher(action);
            return;
        }

        if (_watchSyncContext is { } syncContext)
        {
            syncContext.Post(static state => ((Action)state!)(), action);
            return;
        }

        action();
    }

    private static Uri BuildDefaultDocumentUri(string path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            try
            {
                return new Uri(Path.GetFullPath(path));
            }
            catch (Exception e) when (e is ArgumentException or UriFormatException or NotSupportedException)
            {
            }
        }

        return new Uri("file:///untitled");
    }

    private static string NormalizeInlineAiMode(string? mode) =>
        string.Equals(mode?.Trim(), "ask", StringComparison.OrdinalIgnoreCase) ? "ask" : "edit";
}
