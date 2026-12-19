using AwA.Arc;
using AwA.Arc.Editor.Lsp;
using AwAUI.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Octopus.App.Files;

/// <summary>
/// Stateful view-model backing <see cref="AwFileTabView"/> across code, Markdown, image/SVG, and audio/video
/// files, including remote/SSH refresh with unsaved-changes conflict protection (#390) and LSP attachment.
/// </summary>
public sealed partial class AwFileTabState : ObservableObject, IDisposable
{
    private IDisposable? _lspBinding;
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

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnsavedChanges), nameof(CanSave))]
    public partial string Text { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnsavedChanges), nameof(CanSave))]
    public partial string SavedText { get; private set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    public partial bool IsReadOnly { get; set; }

    [ObservableProperty]
    public partial string? ReadOnlyReason { get; set; }

    [ObservableProperty]
    public partial bool CanConvertToUtf8 { get; set; }

    [ObservableProperty]
    public partial bool IsRefreshing { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRemoteConflict))]
    public partial string? PendingRemoteContent { get; private set; }

    [ObservableProperty]
    public partial string? RemoteConflictMessage { get; private set; }

    [ObservableProperty]
    public partial string? SaveError { get; set; }

    [ObservableProperty]
    public partial string? Notice { get; set; }

    [ObservableProperty]
    public partial bool WordWrap { get; set; }

    [ObservableProperty]
    public partial bool ShowMinimap { get; set; }

    [ObservableProperty]
    public partial double FontSize { get; set; } = 13.5;

    [ObservableProperty]
    public partial int CursorLine { get; set; } = 1;

    [ObservableProperty]
    public partial int CursorColumn { get; set; } = 1;

    [ObservableProperty]
    public partial bool IsGoToLineOpen { get; set; }

    [ObservableProperty]
    public partial string GoToLineInput { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool ShowMarkdownSource { get; set; }

    [ObservableProperty]
    public partial bool ShowSvgSource { get; set; }

    [ObservableProperty]
    public partial double MediaZoom { get; set; } = 1.0;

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
    public partial IReadOnlyList<CodeEditorGitLineChange> GitLineChanges { get; set; } = [];

    [ObservableProperty]
    public partial LanguageClient? LanguageClient { get; set; }

    [ObservableProperty]
    public partial Uri? LspDocumentUri { get; set; }

    [ObservableProperty]
    public partial bool IsLspAttached { get; private set; }

    public bool HasUnsavedChanges => !IsReadOnly && !string.Equals(Text, SavedText, StringComparison.Ordinal);

    public bool CanSave => !IsReadOnly && HasUnsavedChanges;

    public bool HasRemoteConflict => PendingRemoteContent is not null;

    public bool HasSaveError => !string.IsNullOrWhiteSpace(SaveError);

    public bool HasNotice => !string.IsNullOrWhiteSpace(Notice);

    public string CursorStatusText => $"Ln {CursorLine}, Col {CursorColumn}";

    /// <summary>Optional async writer used by <see cref="SaveAsync"/> (falls back to atomic local file write).</summary>
    public Func<string, CancellationToken, Task>? SaveHandler { get; set; }

    /// <summary>Optional async remote fetcher used by <see cref="RefreshRemoteAsync"/> (#390).</summary>
    public Func<CancellationToken, Task<string>>? RemoteRefreshHandler { get; set; }

    /// <summary>Raised when a Go-To-Line navigation is requested.</summary>
    public event Action<int, int?>? LineNavigationRequested;

    /// <summary>Loads initial clean content (sets both <see cref="Text"/> and <see cref="SavedText"/>).</summary>
    public void LoadCleanText(string content)
    {
        SavedText = content;
        Text = content;
        PendingRemoteContent = null;
        RemoteConflictMessage = null;
        SaveError = null;
        Notice = null;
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

    public async Task<bool> SaveAsync(CancellationToken ct = default)
    {
        if (_disposed || IsReadOnly)
        {
            return false;
        }

        try
        {
            if (SaveHandler is not null)
            {
                await SaveHandler(Text, ct);
            }
            else if (!string.IsNullOrWhiteSpace(Location.FilePath))
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(Location.FilePath));
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                await File.WriteAllTextAsync(Location.FilePath, Text, ct);
            }

            SavedText = Text;
            PendingRemoteContent = null;
            RemoteConflictMessage = null;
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

        SavedText = latest;
        Text = latest;
        PendingRemoteContent = null;
        RemoteConflictMessage = null;
        SaveError = null;
    }

    /// <summary>Dismisses the conflict banner while preserving local unsaved edits.</summary>
    public void KeepMineOnConflict()
    {
        PendingRemoteContent = null;
        RemoteConflictMessage = null;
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
        _lspBinding?.Dispose();
        _lspBinding = null;
        IsLspAttached = false;
        ImageBytes = null;
        Text = string.Empty;
        SavedText = string.Empty;
        PendingRemoteContent = null;
        GitLineChanges = [];
        MediaSource = null;
        (MediaController as IDisposable)?.Dispose();
        MediaController = null;
        SaveHandler = null;
        RemoteRefreshHandler = null;
        LanguageClient = null;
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
}
