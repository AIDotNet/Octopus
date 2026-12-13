using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using TKCode.Arc;

namespace Octopus.Mobile.Files;

/// <summary>Semantic file category used for color-coded tiles and type sorting.</summary>
public enum FileVisualKind
{
    Folder,
    Markdown,
    Config,
    Code,
    Image,
    Video,
    Text,
    Other,
}

/// <summary>
/// Full mobile file manager for a project or Bot workspace on the host:
/// browse with breadcrumbs, instant search, hidden-file/sort controls, create file/folder,
/// rename, delete, download, copy path, and launch straight into the mobile code/Markdown editor.
/// </summary>
public sealed partial class FilesViewModel : ObservableObject, IDisposable
{
    /// <summary>Upper bound on entries kept per folder; virtualization keeps thousands of rows smooth on a phone.</summary>
    public const int MaxEntries = 5000;

    private readonly IRemoteWorkspace _workspace;
    private readonly INavigator _navigator;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _downloadCts;
    private IReadOnlyList<FileRowViewModel> _allEntries = [];
    private int _loads;

    /// <summary>Supplies the page's <see cref="TopLevel"/> for platform save pickers &amp; clipboard; set by <see cref="FilesPage"/>.</summary>
    public Func<TopLevel?>? TopLevelProvider { get; set; }

    /// <summary>Raised with a short feedback line after a file operation succeeds or fails.</summary>
    public event Action<string>? ToastRequested;

    /// <summary>Raised when the user requests copying a path to the device clipboard.</summary>
    public event Action<string>? CopyTextRequested;

    /// <param name="root">The folder to start in: the project's own, a branch workspace's, or one inside them.</param>
    public FilesViewModel(RemoteProject project, string root, IRemoteWorkspace workspace, INavigator navigator)
    {
        Project = project;
        _workspace = workspace;
        _navigator = navigator;
        Folder = root;
        CreateKindLabels =
        [
            MobileLangResources.Get(MobileLangResourceKind.FilesNewFile),
            MobileLangResources.Get(MobileLangResourceKind.FilesNewFolder),
        ];
        Crumbs.Add(new FileCrumbViewModel(root == project.Path ? project.Name : NameOf(root), root, OpenCrumb, isRoot: true, isCurrent: true));
    }

    public RemoteProject Project { get; }
    public IReadOnlyList<string> CreateKindLabels { get; }

    /// <summary>The folder shown, as the host names it.</summary>
    [ObservableProperty] public partial string Folder { get; private set; }
    [ObservableProperty] public partial bool IsLoading { get; private set; }
    [ObservableProperty] public partial bool IsMutating { get; private set; }
    [ObservableProperty] public partial string? ErrorText { get; private set; }
    [ObservableProperty] public partial string? CappedText { get; private set; }
    [ObservableProperty] public partial string SearchQuery { get; set; } = "";
    [ObservableProperty] public partial bool ShowHiddenFiles { get; set; } = true;
    [ObservableProperty] public partial bool SortByType { get; set; }
    [ObservableProperty] public partial bool IsDownloading { get; private set; }
    [ObservableProperty] public partial string? DownloadingLabel { get; private set; }
    [ObservableProperty] public partial double DownloadProgress { get; private set; }
    /// <summary>Atomically swapped row list bound to the virtualized <c>ListBox</c> (avoids N per-item collection events).</summary>
    [ObservableProperty] public partial IReadOnlyList<FileRowViewModel> Entries { get; private set; } = [];

    // Create File / Folder Sheet state
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCreatingFile), nameof(CreateNamePlaceholder))]
    public partial int CreateKindIndex { get; set; } // 0 = File, 1 = Folder
    [ObservableProperty] public partial bool IsCreateSheetOpen { get; set; }
    [ObservableProperty] public partial string CreateName { get; set; } = "";
    [ObservableProperty] public partial string CreateInitialContent { get; set; } = "";
    [ObservableProperty] public partial string? CreateError { get; set; }

    // Per-row ActionSheet, Rename Sheet & Delete Confirmation state
    [ObservableProperty] public partial bool IsRowMenuOpen { get; set; }
    [ObservableProperty] public partial FileRowViewModel? MenuRow { get; private set; }
    [ObservableProperty] public partial bool IsRenameSheetOpen { get; set; }
    [ObservableProperty] public partial string RenameNewName { get; set; } = "";
    [ObservableProperty] public partial string? RenameError { get; set; }
    [ObservableProperty] public partial bool IsDeleteConfirmOpen { get; set; }

    public string Title => Crumbs[^1].Name;
    /// <summary>The folder started in, then each one walked into; each opens that folder again.</summary>
    public ObservableCollection<FileCrumbViewModel> Crumbs { get; } = [];

    public bool CanEditFiles => _workspace.SupportsFiles(Project.Host);
    public bool HasError => !string.IsNullOrEmpty(ErrorText);
    public bool HasEntries => !IsLoading && !HasError && Entries.Count > 0;
    public bool IsEmpty => !IsLoading && !HasError && _allEntries.Count == 0;
    public bool IsSearchEmpty => !IsLoading && !HasError && _allEntries.Count > 0 && Entries.Count == 0;
    public bool IsCapped => CappedText is not null;
    public bool ShowSearch => !IsLoading && !HasError && (_allEntries.Count > 0 || !string.IsNullOrEmpty(SearchQuery));
    public bool HasSummary => !IsLoading && !HasError;
    public string SummaryText => MobileLangResources.Format(
        MobileLangResourceKind.FilesSummaryCounts,
        Entries.Count(e => e.IsDirectory),
        Entries.Count(e => !e.IsDirectory));
    public string SortChipText => MobileLangResources.Get(SortByType
        ? MobileLangResourceKind.FilesSortByType
        : MobileLangResourceKind.FilesSortByName);

    public bool IsCreatingFile => CreateKindIndex == 0;
    public string CreateNamePlaceholder => MobileLangResources.Get(IsCreatingFile
        ? MobileLangResourceKind.FilesFileNamePlaceholder
        : MobileLangResourceKind.FilesFolderNamePlaceholder);
    public bool HasCreateError => !string.IsNullOrEmpty(CreateError);
    public bool HasRenameError => !string.IsNullOrEmpty(RenameError);

    public string MenuRowTitle => MenuRow?.Name ?? "";
    public bool MenuRowIsFile => MenuRow is { IsDirectory: false };
    public bool MenuRowCanEdit => MenuRow is { CanEdit: true };
    public string DeleteConfirmTitle => MobileLangResources.Format(MobileLangResourceKind.FilesDeleteConfirmTitle, MenuRowTitle);
    public string DeleteConfirmBody => MobileLangResources.Get(MenuRow is { IsDirectory: true }
        ? MobileLangResourceKind.FilesDeleteFolderConfirmBody
        : MobileLangResourceKind.FilesDeleteFileConfirmBody);

    /// <summary>Reads <see cref="Folder"/> again.</summary>
    public Task LoadAsync() => LoadCoreAsync(silent: false);

    /// <summary>Refreshes the current folder without flashing the full loading skeleton (used on returning from the editor).</summary>
    public Task RefreshSilentlyAsync() => LoadCoreAsync(silent: true);

    private async Task LoadCoreAsync(bool silent)
    {
        var load = ++_loads;
        var folder = Folder;
        if (!silent)
        {
            IsLoading = true;
            ErrorText = null;
            Refresh();
        }
        try
        {
            var entries = await _workspace.ListFilesAsync(Project, folder, _lifetime.Token);
            if (load != _loads || _lifetime.IsCancellationRequested) return;
            var count = Math.Min(entries.Count, MaxEntries);
            var rows = new FileRowViewModel[count];
            for (var i = 0; i < count; i++) rows[i] = new FileRowViewModel(entries[i], Open, DownloadRowAsync, OpenRowMenu);
            _allEntries = rows;
            ErrorText = null;
            ApplyFilter();
            CappedText = entries.Count > MaxEntries ? string.Format(MobileLangResources.Get(MobileLangResourceKind.FilesCapped), MaxEntries) : null;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (IOException e)
        {
            if (load != _loads) return;
            if (!silent)
            {
                _allEntries = [];
                Entries = [];
                CappedText = null;
                ErrorText = e.Message;
            }
        }
        finally
        {
            if (load == _loads && !_lifetime.IsCancellationRequested)
            {
                IsLoading = false;
                Refresh();
            }
        }
    }

    public void Dispose()
    {
        CancelDownload();
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    [RelayCommand]
    private void Back() => _navigator.Back();

    [RelayCommand]
    private Task RetryAsync() => LoadAsync();

    [RelayCommand]
    private void ToggleHiddenFiles() => ShowHiddenFiles = !ShowHiddenFiles;

    [RelayCommand]
    private void ToggleSortOrder() => SortByType = !SortByType;

    [RelayCommand]
    private void OpenCreateSheet() => OpenCreate(kindIndex: 0);

    [RelayCommand]
    private void OpenCreateFile() => OpenCreate(kindIndex: 0);

    [RelayCommand]
    private void OpenCreateFolder() => OpenCreate(kindIndex: 1);

    private void OpenCreate(int kindIndex)
    {
        CreateKindIndex = kindIndex;
        CreateName = "";
        CreateInitialContent = "";
        CreateError = null;
        IsCreateSheetOpen = true;
    }

    [RelayCommand]
    private async Task ConfirmCreateAsync()
    {
        if (IsMutating) return;
        var name = CreateName.Trim();
        if (!IsValidEntryName(name))
        {
            CreateError = MobileLangResources.Get(MobileLangResourceKind.FilesInvalidName);
            return;
        }

        var targetPath = CombineHostPath(Folder, name);
        var isFile = IsCreatingFile;
        var initialContent = isFile ? CreateInitialContent : null;
        CreateError = null;
        IsMutating = true;
        try
        {
            if (isFile)
            {
                await _workspace.CreateFileAsync(Project, targetPath, initialContent, _lifetime.Token);
            }
            else
            {
                await _workspace.CreateDirectoryAsync(Project, targetPath, _lifetime.Token);
            }

            IsCreateSheetOpen = false;
            ToastRequested?.Invoke(MobileLangResources.Format(MobileLangResourceKind.FilesCreatedToast, name));
            await RefreshSilentlyAsync();

            if (isFile && string.IsNullOrEmpty(initialContent) && !MobileFileLinks.IsImageExtension(name) && !MobileFileLinks.IsVideoExtension(name))
            {
                _navigator.ShowFileForEdit(Project, targetPath, CurrentLocationLabel());
            }
        }
        catch (IOException e)
        {
            CreateError = e.Message;
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            IsMutating = false;
        }
    }

    private void OpenRowMenu(FileRowViewModel row)
    {
        MenuRow = row;
        OnPropertyChanged(nameof(MenuRowTitle));
        OnPropertyChanged(nameof(MenuRowIsFile));
        OnPropertyChanged(nameof(MenuRowCanEdit));
        OnPropertyChanged(nameof(DeleteConfirmTitle));
        OnPropertyChanged(nameof(DeleteConfirmBody));
        IsRowMenuOpen = true;
    }

    [RelayCommand]
    private void OpenMenuRow()
    {
        var target = MenuRow;
        IsRowMenuOpen = false;
        if (target is not null) Open(target);
    }

    [RelayCommand]
    private void EditMenuRow()
    {
        var target = MenuRow;
        IsRowMenuOpen = false;
        if (target is not { CanEdit: true }) return;
        _navigator.ShowFileForEdit(Project, target.Path, CurrentLocationLabel());
    }

    [RelayCommand]
    private void CopyMenuRowPath()
    {
        var target = MenuRow;
        IsRowMenuOpen = false;
        if (target is null) return;
        CopyTextRequested?.Invoke(target.Path);
        ToastRequested?.Invoke(MobileLangResources.Get(MobileLangResourceKind.FilesPathCopiedToast));
    }

    [RelayCommand]
    private Task DownloadMenuRowAsync()
    {
        var target = MenuRow;
        IsRowMenuOpen = false;
        return target is { IsDirectory: false } ? DownloadRowAsync(target) : Task.CompletedTask;
    }

    [RelayCommand]
    private void StartRenameMenuRow()
    {
        if (MenuRow is null) return;
        IsRowMenuOpen = false;
        RenameNewName = MenuRow.Name;
        RenameError = null;
        IsRenameSheetOpen = true;
    }

    [RelayCommand]
    private async Task ConfirmRenameAsync()
    {
        var target = MenuRow;
        if (target is null || IsMutating) return;
        var nextName = RenameNewName.Trim();
        if (!IsValidEntryName(nextName))
        {
            RenameError = MobileLangResources.Get(MobileLangResourceKind.FilesInvalidName);
            return;
        }
        if (string.Equals(nextName, target.Name, StringComparison.Ordinal))
        {
            IsRenameSheetOpen = false;
            return;
        }

        var nextPath = CombineHostPath(Folder, nextName);
        RenameError = null;
        IsMutating = true;
        try
        {
            await _workspace.RenameFileAsync(Project, target.Path, nextPath, _lifetime.Token);
            IsRenameSheetOpen = false;
            ToastRequested?.Invoke(MobileLangResources.Format(MobileLangResourceKind.FilesRenamedToast, nextName));
            await RefreshSilentlyAsync();
        }
        catch (IOException e)
        {
            RenameError = e.Message;
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            IsMutating = false;
        }
    }

    [RelayCommand]
    private void RequestDeleteMenuRow()
    {
        if (MenuRow is null) return;
        IsRowMenuOpen = false;
        OnPropertyChanged(nameof(DeleteConfirmTitle));
        OnPropertyChanged(nameof(DeleteConfirmBody));
        IsDeleteConfirmOpen = true;
    }

    [RelayCommand]
    private async Task ConfirmDeleteAsync()
    {
        var target = MenuRow;
        IsDeleteConfirmOpen = false;
        if (target is null || IsMutating) return;
        IsMutating = true;
        try
        {
            await _workspace.DeleteFileAsync(Project, target.Path, target.IsDirectory, _lifetime.Token);
            ToastRequested?.Invoke(MobileLangResources.Format(MobileLangResourceKind.FilesDeletedToast, target.Name));
            await RefreshSilentlyAsync();
        }
        catch (IOException e)
        {
            ToastRequested?.Invoke(e.Message);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            IsMutating = false;
        }
    }

    [RelayCommand]
    private void CancelDownload()
    {
        var cts = Interlocked.Exchange(ref _downloadCts, null);
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private async Task DownloadRowAsync(FileRowViewModel row)
    {
        if (IsDownloading || row.IsDirectory || _lifetime.IsCancellationRequested) return;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _downloadCts = cts;
        IsDownloading = true;
        DownloadProgress = 0;
        DownloadingLabel = string.Format(MobileLangResources.Get(MobileLangResourceKind.FileDownloading), row.Name);
        try
        {
            var progress = new DirectProgress<double>(fraction =>
            {
                void Apply()
                {
                    if (!IsDownloading) return;
                    DownloadProgress = fraction;
                    var percent = (int)Math.Round(Math.Clamp(fraction, 0, 1) * 100);
                    DownloadingLabel = percent > 0
                        ? string.Format(MobileLangResources.Get(MobileLangResourceKind.FileDownloadingPercent), row.Name, percent)
                        : string.Format(MobileLangResources.Get(MobileLangResourceKind.FileDownloading), row.Name);
                }
                if (Dispatcher.UIThread.CheckAccess()) Apply();
                else Dispatcher.UIThread.Post(Apply);
            });

            var notice = await FileDownloading.DownloadAndSaveAsync(
                _workspace,
                Project,
                row.Path,
                TopLevelProvider?.Invoke(),
                progress,
                cts.Token);
            if (!string.IsNullOrEmpty(notice) && !_lifetime.IsCancellationRequested)
            {
                ToastRequested?.Invoke(notice);
            }
        }
        finally
        {
            Interlocked.CompareExchange(ref _downloadCts, null, cts);
            IsDownloading = false;
            DownloadingLabel = null;
            DownloadProgress = 0;
        }
    }

    /// <summary>A folder is walked into; a file opens, with where it is (the parts walked) under its name.</summary>
    private void Open(FileRowViewModel row)
    {
        if (row.IsDirectory)
        {
            Crumbs.Add(new FileCrumbViewModel(row.Name, row.Path, OpenCrumb));
            SyncCrumbStates();
            SearchQuery = "";
            Folder = row.Path;
            _ = LoadAsync();
        }
        else
        {
            _navigator.ShowFile(Project, row.Path, CurrentLocationLabel());
        }
    }

    private void OpenCrumb(FileCrumbViewModel crumb)
    {
        var index = Crumbs.IndexOf(crumb);
        if (index < 0) return;
        while (Crumbs.Count > index + 1) Crumbs.RemoveAt(Crumbs.Count - 1);
        SyncCrumbStates();
        SearchQuery = "";
        Folder = crumb.Path;
        _ = LoadAsync();
    }

    private void SyncCrumbStates()
    {
        for (var i = 0; i < Crumbs.Count; i++)
        {
            Crumbs[i].IsCurrent = i == Crumbs.Count - 1;
        }
        OnPropertyChanged(nameof(Title));
    }

    private string CurrentLocationLabel() =>
        Crumbs.Count > 1 ? string.Join("/", Crumbs.Skip(1).Select(crumb => crumb.Name)) : Crumbs[0].Name;

    partial void OnSearchQueryChanged(string value)
    {
        ApplyFilter();
        Refresh();
    }

    partial void OnShowHiddenFilesChanged(bool value)
    {
        ApplyFilter();
        Refresh();
    }

    partial void OnSortByTypeChanged(bool value)
    {
        ApplyFilter();
        OnPropertyChanged(nameof(SortChipText));
        Refresh();
    }

    partial void OnCreateErrorChanged(string? value) => OnPropertyChanged(nameof(HasCreateError));
    partial void OnRenameErrorChanged(string? value) => OnPropertyChanged(nameof(HasRenameError));

    private void ApplyFilter()
    {
        var query = SearchQuery.Trim();
        IEnumerable<FileRowViewModel> seq = _allEntries;
        if (!ShowHiddenFiles)
        {
            seq = seq.Where(row => !row.IsHidden);
        }
        if (query.Length > 0)
        {
            seq = seq.Where(row => row.Name.Contains(query, StringComparison.OrdinalIgnoreCase));
        }
        if (SortByType)
        {
            seq = seq
                .OrderByDescending(row => row.IsDirectory)
                .ThenBy(row => System.IO.Path.GetExtension(row.Name), StringComparer.OrdinalIgnoreCase)
                .ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase);
        }
        Entries = seq.ToList();
    }

    private void Refresh()
    {
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(HasEntries));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(IsSearchEmpty));
        OnPropertyChanged(nameof(IsCapped));
        OnPropertyChanged(nameof(ShowSearch));
        OnPropertyChanged(nameof(HasSummary));
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(SortChipText));
    }

    /// <summary>The last part of a host path, with either separator.</summary>
    internal static string NameOf(string path)
    {
        var trimmed = path.TrimEnd('/', '\\');
        var cut = trimmed.LastIndexOfAny(['/', '\\']);
        return cut >= 0 && cut < trimmed.Length - 1 ? trimmed[(cut + 1)..] : trimmed.Length > 0 ? trimmed : path;
    }

    internal static bool IsValidEntryName(string name) =>
        !string.IsNullOrWhiteSpace(name)
        && name is not "." and not ".."
        && !name.Contains('/')
        && !name.Contains('\\')
        && !name.Contains('\0');

    internal static string CombineHostPath(string folder, string name)
    {
        var sep = folder.Contains('\\') && !folder.Contains('/') ? '\\' : '/';
        return folder.TrimEnd('/', '\\') + sep + name;
    }
}

/// <summary>A file or folder row in the virtualized explorer with semantic icon coloring &amp; actions.</summary>
public sealed partial class FileRowViewModel : ObservableObject
{
    private readonly RemoteFileEntry _entry;
    private readonly Action<FileRowViewModel> _open;
    private readonly Func<FileRowViewModel, Task>? _download;
    private readonly Action<FileRowViewModel>? _openMenu;

    public FileRowViewModel(
        RemoteFileEntry entry,
        Action<FileRowViewModel> open,
        Func<FileRowViewModel, Task>? download = null,
        Action<FileRowViewModel>? openMenu = null)
    {
        _entry = entry;
        _open = open;
        _download = download;
        _openMenu = openMenu;
        VisualKind = Classify(entry);
        TypeLabel = FormatTypeLabel(entry, VisualKind);
        IconTint = BrushFor(VisualKind);
    }

    public string Name => _entry.Name;
    public string Path => _entry.Path;
    public bool IsDirectory => _entry.IsDirectory;
    public bool IsHidden => _entry.IsHidden || _entry.Name.StartsWith('.');
    public bool CanDownload => !_entry.IsDirectory;
    public bool CanEdit => !_entry.IsDirectory && !MobileFileLinks.IsImageExtension(_entry.Name) && !MobileFileLinks.IsVideoExtension(_entry.Name);
    public FileVisualKind VisualKind { get; }
    public bool IsFolderKind => VisualKind == FileVisualKind.Folder;
    public bool IsMarkdownKind => VisualKind == FileVisualKind.Markdown;
    public bool IsConfigKind => VisualKind == FileVisualKind.Config;
    public bool IsCodeKind => VisualKind == FileVisualKind.Code;
    public bool IsImageKind => VisualKind == FileVisualKind.Image;
    public bool IsVideoKind => VisualKind == FileVisualKind.Video;
    public string TypeLabel { get; }
    public IBrush IconTint { get; }

    public Geometry Icon => VisualKind switch
    {
        FileVisualKind.Folder => ArcIcons.Folder,
        FileVisualKind.Image => ArcIcons.Image,
        FileVisualKind.Video => ArcIcons.FilePlay,
        FileVisualKind.Config => ArcIcons.SlidersHorizontal,
        FileVisualKind.Code => ArcIcons.Terminal,
        _ => ArcIcons.FileText,
    };

    [RelayCommand]
    private void Open() => _open(this);

    [RelayCommand]
    private Task DownloadAsync() => _download is not null && !_entry.IsDirectory ? _download(this) : Task.CompletedTask;

    [RelayCommand]
    private void OpenMenu() => _openMenu?.Invoke(this);

    internal static FileVisualKind Classify(RemoteFileEntry entry)
    {
        if (entry.IsDirectory) return FileVisualKind.Folder;
        var name = entry.Name;
        if (MobileFileLinks.IsImageExtension(name)) return FileVisualKind.Image;
        if (MobileFileLinks.IsVideoExtension(name)) return FileVisualKind.Video;
        if (MobileFileLinks.IsMarkdownExtension(name)) return FileVisualKind.Markdown;
        var ext = System.IO.Path.GetExtension(name).ToLowerInvariant();
        if (ext is ".json" or ".yaml" or ".yml" or ".toml" or ".ini" or ".env" or ".config" or ".props" or ".targets" or ".editorconfig"
            || name.StartsWith(".env", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, ".gitignore", StringComparison.OrdinalIgnoreCase))
        {
            return FileVisualKind.Config;
        }
        if (ext is ".cs" or ".ts" or ".tsx" or ".js" or ".jsx" or ".py" or ".go" or ".rs" or ".java" or ".kt" or ".swift"
            or ".c" or ".cpp" or ".h" or ".sh" or ".zsh" or ".bash" or ".ps1" or ".sql" or ".html" or ".css" or ".scss"
            or ".xml" or ".axaml" or ".xaml" or ".csproj" or ".slnx")
        {
            return FileVisualKind.Code;
        }
        if (ext is ".txt" or ".log" or ".csv") return FileVisualKind.Text;
        return FileVisualKind.Other;
    }

    internal static string FormatTypeLabel(RemoteFileEntry entry, FileVisualKind kind)
    {
        if (entry.IsDirectory) return MobileLangResources.Get(MobileLangResourceKind.FilesTypeFolder);
        var ext = System.IO.Path.GetExtension(entry.Name).TrimStart('.').ToUpperInvariant();
        return kind switch
        {
            FileVisualKind.Markdown => MobileLangResources.Get(MobileLangResourceKind.FilesTypeMarkdown),
            FileVisualKind.Image => string.IsNullOrEmpty(ext) ? MobileLangResources.Get(MobileLangResourceKind.FilesTypeImage) : $"{ext} · {MobileLangResources.Get(MobileLangResourceKind.FilesTypeImage)}",
            FileVisualKind.Video => string.IsNullOrEmpty(ext) ? MobileLangResources.Get(MobileLangResourceKind.FilesTypeVideo) : $"{ext} · {MobileLangResources.Get(MobileLangResourceKind.FilesTypeVideo)}",
            FileVisualKind.Config => string.IsNullOrEmpty(ext) ? MobileLangResources.Get(MobileLangResourceKind.FilesTypeConfig) : $"{ext} · {MobileLangResources.Get(MobileLangResourceKind.FilesTypeConfig)}",
            FileVisualKind.Code => string.IsNullOrEmpty(ext) ? MobileLangResources.Get(MobileLangResourceKind.FilesTypeCode) : ext,
            FileVisualKind.Text => string.IsNullOrEmpty(ext) ? MobileLangResources.Get(MobileLangResourceKind.FilesTypeText) : ext,
            _ => string.IsNullOrEmpty(ext) ? MobileLangResources.Get(MobileLangResourceKind.FilesTypeFile) : ext,
        };
    }

    private static IBrush BrushFor(FileVisualKind kind) => kind switch
    {
        FileVisualKind.Folder => SolidColorBrush.Parse("#F59E0B"),
        FileVisualKind.Markdown => SolidColorBrush.Parse("#3B82F6"),
        FileVisualKind.Config => SolidColorBrush.Parse("#10B981"),
        FileVisualKind.Code => SolidColorBrush.Parse("#8B5CF6"),
        FileVisualKind.Image => SolidColorBrush.Parse("#EC4899"),
        FileVisualKind.Video => SolidColorBrush.Parse("#A855F7"),
        _ => SolidColorBrush.Parse("#94A3B8"),
    };
}

/// <summary>Synchronous <see cref="IProgress{T}"/> adapter that runs its callback immediately so callers control thread marshaling.</summary>
internal sealed class DirectProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}

/// <summary>A folder above the list: the one started in, or one walked into.</summary>
public sealed partial class FileCrumbViewModel : ObservableObject
{
    private readonly Action<FileCrumbViewModel> _open;

    public FileCrumbViewModel(string name, string path, Action<FileCrumbViewModel> open, bool isRoot = false, bool isCurrent = false)
    {
        Name = name;
        Path = path;
        _open = open;
        IsRoot = isRoot;
        IsCurrent = isCurrent;
    }

    public string Name { get; }
    public string Path { get; }
    public bool IsRoot { get; }
    public bool ShowSeparator => !IsRoot;
    [ObservableProperty] public partial bool IsCurrent { get; set; }

    [RelayCommand]
    private void Open() => _open(this);
}
