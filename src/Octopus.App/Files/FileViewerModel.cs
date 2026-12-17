using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.Ssh;
using Octopus.Storage;

namespace Octopus.App.Files;

/// <summary>What a viewer is given when it is created.</summary>
/// <param name="Remote">The file is a copy of one on an SSH host: a save is written to the host first (null: this computer's file).</param>
/// <param name="ProjectRoot">The root folder of the owning project, if any (used as the LSP workspace root).</param>
/// <param name="Settings">The live settings store, so viewers react when experimental flags are toggled.</param>
public sealed record FileViewerContext(
    FileLocation Location,
    string? MonoFontFamily,
    double FontSize,
    IDialogService Dialogs,
    IRemoteFileCopy? Remote = null,
    string? ProjectRoot = null,
    ISettingsStore? Settings = null,
    bool IsReadOnly = false)
{
    public string Path => Location.Path;
}

/// <summary>
/// The model behind one viewer of a file tab. The tab (<see cref="FileTabViewModel"/>) owns the file watcher and the
/// shared info bar; a viewer reads the file, says what the bar shows, and may take edits. Each kind has one subclass
/// and one view, registered together in <see cref="FileViewers"/>.
/// </summary>
public abstract partial class FileViewerModel(FileViewerContext context) : ObservableObject, IDisposable
{
    protected FileViewerContext Context { get; private set; } = context;

    public FileLocation Location => Context.Location;
    public string Path => Context.Path;
    public bool IsRemoteFile => Context.Remote is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRefreshRemote))]
    [NotifyCanExecuteChangedFor(nameof(RefreshRemoteCommand))]
    public partial bool IsRefreshing { get; private set; }

    public bool CanRefreshRemote => IsRemoteFile && !IsRefreshing;

    protected virtual long MaxRemoteRefreshBytes => RemoteFiles.MaxCopyBytes;

    /// <summary>Updates the target file location after a project folder relocation while keeping in-memory edits intact.</summary>
    public virtual void Relocate(FileLocation location, string? projectRoot = null)
    {
        Context = Context with { Location = location, ProjectRoot = projectRoot ?? Context.ProjectRoot };
        OnPropertyChanged(nameof(Location));
        OnPropertyChanged(nameof(Path));
    }

    /// <summary>Set when there is nothing to show (missing, too large, unreadable, damaged): the view puts an empty state with this text in place of its content.</summary>
    [ObservableProperty] public partial string? Notice { get; protected set; }

    public bool HasNotice => Notice is not null;
    public bool HasContent => Notice is null;

    partial void OnNoticeChanged(string? value)
    {
        OnPropertyChanged(nameof(HasNotice));
        OnPropertyChanged(nameof(HasContent));
        NoticeChanged();
    }

    /// <summary>A subclass whose own properties depend on <see cref="Notice"/> raises their change here.</summary>
    protected virtual void NoticeChanged() { }

    /// <summary>True while edits are held that are not on disk (the tab asks before it closes).</summary>
    public virtual bool HasUnsavedChanges => false;

    /// <summary>True when the viewer takes edits right now (the save shortcut means something).</summary>
    public virtual bool CanSave => false;

    /// <summary>Writes the edits to the file. False when the person declined or it failed; true also when there was nothing to write.</summary>
    public virtual Task<bool> SaveAsync() => Task.FromResult(true);

    /// <summary>Reads the file for the first time.</summary>
    public abstract Task LoadAsync();

    /// <summary>The file changed on disk: by default it is simply read again.</summary>
    public virtual Task OnFileChangedAsync() => LoadAsync();

    /// <summary>Re-downloads the remote host's copy of this file and reloads the viewer without discarding unsaved edits.</summary>
    [RelayCommand(CanExecute = nameof(CanRefreshRemote))]
    public Task RefreshRemoteAsync() => RefreshRemoteCoreAsync(silent: false);

    private bool _autoRefreshQueued;
    private long _lastAutoRefreshTick;

    /// <summary>
    /// Quietly fetches the remote file after a host FS-watch push, rate-limiting repeated triggers and skipping
    /// temp-file writes or viewer reloads when the synced bytes are unchanged.
    /// </summary>
    public Task AutoRefreshRemoteAsync()
    {
        if (Disposed || Context.Remote is null) return Task.CompletedTask;
        if (IsRefreshing)
        {
            _autoRefreshQueued = true;
            return Task.CompletedTask;
        }
        var now = Environment.TickCount64;
        if (now - _lastAutoRefreshTick < 400)
        {
            _autoRefreshQueued = true;
            return Task.CompletedTask;
        }
        return RefreshRemoteCoreAsync(silent: true);
    }

    private async Task RefreshRemoteCoreAsync(bool silent)
    {
        if (Disposed || Context.Remote is not { } remote || IsRefreshing) return;
        IsRefreshing = true;
        try
        {
            var maxBytes = MaxRemoteRefreshBytes;
            byte[] bytes;
            try
            {
                bytes = await remote.ReadLatestAsync(maxBytes);
            }
            catch (Exception e) when (e is SshCommandException or IOException)
            {
                if (Disposed || silent) return;
                var reason = e is SshFileTooLargeException or Octopus.FileSystem.RemoteFileTooLargeException
                    ? AppLangResources.Format(AppLangResourceKind.RemoteFileTooLarge, maxBytes / (1024 * 1024))
                    : e.Message;
                await Context.Dialogs.ConfirmAsync(
                    AppLangResources.Get(AppLangResourceKind.FileRefreshRemoteFailedTitle),
                    reason,
                    AppLangResources.Get(AppLangResourceKind.RemoteOpenFailedClose));
                return;
            }
            if (Disposed || string.IsNullOrWhiteSpace(Path)) return;
            if (silent && remote.MatchesSynced(bytes)) return;

            var localPath = Path;
            await Task.Run(() => WriteRemoteCacheFile(localPath, bytes));
            if (Disposed) return;

            await OnFileChangedAsync();
            if (!HasUnsavedChanges)
            {
                remote.AcceptSynced(bytes);
            }
        }
        finally
        {
            _lastAutoRefreshTick = Environment.TickCount64;
            IsRefreshing = false;
            if (_autoRefreshQueued && !Disposed)
            {
                _autoRefreshQueued = false;
                _ = RefreshAfterCooldownAsync();
            }
        }
    }

    private async Task RefreshAfterCooldownAsync()
    {
        await Task.Delay(450);
        if (!Disposed && !IsRefreshing)
        {
            await RefreshRemoteCoreAsync(silent: true);
        }
    }

    private static void WriteRemoteCacheFile(string localPath, byte[] bytes)
    {
        var directory = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(localPath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
        if (File.Exists(localPath))
        {
            var attrs = File.GetAttributes(localPath);
            if ((attrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(localPath, attrs & ~FileAttributes.ReadOnly);
            }
        }
        AtomicFileWriter.WriteAllBytes(localPath, bytes);
    }

    /// <summary>Scrolls and places the caret at a 1-based line (and optional column/length) when supported by the viewer.</summary>
    public virtual void NavigateToLine(int line, int? column = null, int? length = null) { }

    protected bool Disposed { get; private set; }

    public virtual void Dispose() => Disposed = true;
}
