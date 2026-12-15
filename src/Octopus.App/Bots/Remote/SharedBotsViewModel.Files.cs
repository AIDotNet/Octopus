using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.Composition;
using Octopus.App.Files;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.Core.Projects;
using Octopus.FileSystem;
using Octopus.Remote.Protocol;
using Octopus.Storage;

namespace Octopus.App.Bots.Remote;

/// <summary>A retained native document tab belonging to one Bot on one host.</summary>
public sealed class SharedBotFileDocument : ObservableObject, IDisposable
{
    private readonly IDisposable? _writer;
    public SharedBotFileDocument(string hostId, string botId, string remotePath, FileTabViewModel model, bool isReadOnly, IDisposable? writer = null)
    {
        (HostId, BotId, RemotePath, Model, IsReadOnly, _writer) = (hostId, botId, remotePath, model, isReadOnly, writer);
        model.PropertyChanged += OnModelChanged;
    }
    public string HostId { get; }
    public string BotId { get; }
    public string RemotePath { get; }
    public string Title => Model.FileName;
    public FileTabViewModel Model { get; }
    public bool IsReadOnly { get; }
    public bool HasUnsavedChanges => Model.HasUnsavedChanges;
    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FileTabViewModel.HasUnsavedChanges)) OnPropertyChanged(nameof(HasUnsavedChanges));
    }
    public void Dispose()
    {
        Model.PropertyChanged -= OnModelChanged;
        _writer?.Dispose();
        Model.Dispose();
    }
}

public sealed partial class SharedBotsViewModel
{
    private int _fileOpenVersion;
    public ObservableCollection<SharedBotFileDocument> OpenFiles { get; } = [];
    [ObservableProperty] public partial SharedBotFileDocument? SelectedFile { get; set; }

    public async Task OpenPanelFileAsync(SharedBotRowViewModel owner, string path)
    {
        if (_disposed || !IsSelectedOwner(owner)) return;
        var version = ++_fileOpenVersion;
        var existing = OpenFiles.FirstOrDefault(f => f.HostId == owner.HostId && f.BotId == owner.Id && f.RemotePath == path);
        if (existing is not null)
        {
            SelectedFile = existing;
            return;
        }
        bool CurrentFile() => !_disposed && version == _fileOpenVersion && IsSelectedOwner(owner);
        try
        {
            if (_runtime.ClientOf(owner.HostId) is not { } client) throw new IOException("主机未连接，暂时无法打开文件。");
            var access = AppHost.Get<RemoteProjectAccess>();
            var tree = access.TreeOfHost(owner.HostId);
            var localPath = await AppHost.Get<RemoteFiles>().CopyAsync(tree, owner.HostId, path, _refreshLifetime.Token);
            if (!CurrentFile()) return;
            var bytes = await File.ReadAllBytesAsync(localPath, _refreshLifetime.Token);
            if (!CurrentFile()) return;
            var fileName = EditableBotFileName(owner.Message.HomePath, path);
            var isSkillFile = IsBotSkillFile(owner.Message.HomePath, path);
            var canWriteBotFile = fileName is not null && bytes.Length <= BotFileLimits.MaxBytes && client.SupportsConditionalBotFileWrite;
            var canWriteSkillFile = isSkillFile && bytes.Length <= BotFileLimits.MaxBytes;
            var canWrite = canWriteBotFile || canWriteSkillFile;
            // The callback captures this file's immutable owner. Selecting another Bot never changes its write target.
            RemoteBotFileCopy? writer = canWriteBotFile
                ? new(path, bytes, async (expected, content, ct) =>
                {
                    if (_disposed || _runtime.ClientOf(owner.HostId) is not { } current) throw new IOException("主机未连接，修改仍保留在此标签页。");
                    await current.WriteBotFileAsync(owner.Id, fileName!, expected, content, ct);
                })
                : canWriteSkillFile
                    ? new(path, bytes, async (_, content, ct) =>
                    {
                        if (_disposed || _runtime.ClientOf(owner.HostId) is not { } current) throw new IOException("主机未连接，修改仍保留在此标签页。");
                        await current.WriteFileAsync(path, new UTF8Encoding(false, true).GetBytes(content), ct);
                    })
                    : null;
            var normalized = path.Replace('\\', '/');
            var cut = normalized.LastIndexOf('/');
            var location = new FileLocation(localPath, cut >= 0 ? normalized[..(cut + 1)] : "", cut >= 0 ? normalized[(cut + 1)..] : normalized);
            var settings = AppHost.Get<ISettingsStore>();
            var terminal = settings.Current.Terminal;
            var context = new FileViewerContext(location, terminal.FontFamily, terminal.FontSize is > 6 and < 60 ? terminal.FontSize : 13,
                _dialogs, Remote: writer, Settings: settings, IsReadOnly: !canWrite);
            var model = new FileTabViewModel(new ProjectItem { Kind = ProjectItemKind.File, FilePath = localPath, RemotePath = path },
                AppHost.Get<IFileTreeService>(), settings, dialogs: _dialogs, viewerContext: context, watchFile: false);
            var document = new SharedBotFileDocument(owner.HostId, owner.Id, path, model, !canWrite, writer);
            OpenFiles.Add(document);
            SelectedFile = document;
            ErrorText = "";
        }
        catch (Exception e) when (e is IOException or RemoteException or UnauthorizedAccessException or OperationCanceledException)
        {
            if (CurrentFile()) ErrorText = e.Message;
        }
    }

    public async Task<bool> ClosePanelFileAsync(SharedBotFileDocument document)
    {
        if (!OpenFiles.Contains(document)) return true;
        if (document.HasUnsavedChanges && !await _dialogs.ConfirmAsync("关闭未保存的文件", "放弃此标签页的修改并关闭文件？", "放弃修改", true)) return false;
        if (ReferenceEquals(SelectedFile, document)) SelectedFile = null;
        OpenFiles.Remove(document);
        document.Dispose();
        return true;
    }

    private bool IsSelectedOwner(SharedBotRowViewModel owner) => SelectedBot is { } selected && selected.HostId == owner.HostId && selected.Id == owner.Id;

    internal static string? EditableBotFileName(string root, string path)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(path)) return null;
        var normalizedRoot = root.Replace('\\', '/').TrimEnd('/');
        var normalizedPath = path.Replace('\\', '/');
        var comparison = normalizedRoot.Length > 1 && normalizedRoot[1] == ':' || normalizedRoot.StartsWith("//", StringComparison.Ordinal)
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var name in new[] { "SOUL.md", "MEMORY.md" })
        {
            if (string.Equals(normalizedPath, normalizedRoot + "/" + name, comparison)) return name;
        }
        return null;
    }

    internal static bool IsBotSkillFile(string root, string path)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(path)) return false;
        var normalizedRoot = root.Replace('\\', '/').TrimEnd('/');
        var normalizedPath = path.Replace('\\', '/');
        var comparison = normalizedRoot.Length > 1 && normalizedRoot[1] == ':' || normalizedRoot.StartsWith("//", StringComparison.Ordinal)
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var skillsPrefix = normalizedRoot + "/skills/";
        return normalizedPath.StartsWith(skillsPrefix, comparison) && normalizedPath.Length > skillsPrefix.Length;
    }

    private void HidePanelFile()
    {
        ++_fileOpenVersion;
        SelectedFile = null;
    }

    private void DisposePanelFiles()
    {
        ++_fileOpenVersion;
        SelectedFile = null;
        foreach (var document in OpenFiles) document.Dispose();
        OpenFiles.Clear();
    }
}

/// <summary>The native editor's save bridge: compare and replace the exact host file atomically.</summary>
internal sealed class RemoteBotFileCopy(string remotePath, byte[] synced,
    Func<byte[], string, CancellationToken, Task> write) : IRemoteFileCopy, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private byte[] _synced = synced.ToArray();
    private bool _disposed;
    public string RemotePath => remotePath;

    public async Task<RemoteWriteResult> WriteAsync(byte[] bytes, CancellationToken cancellationToken = default)
    {
        if (_disposed) return new(RemoteWriteOutcome.Failed, "文件已关闭，修改未写入主机。");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var entered = false;
        try
        {
            await _gate.WaitAsync(linked.Token);
            entered = true;
            if (bytes.Length > BotFileLimits.MaxBytes) throw new IOException("SOUL.md 和 MEMORY.md 最多可保存 128 KiB。");
            var text = new UTF8Encoding(false, true).GetString(bytes);
            await write(_synced, text, linked.Token);
            _synced = bytes.ToArray();
            return new(RemoteWriteOutcome.Written);
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or DecoderFallbackException or ObjectDisposedException)
        {
            return new(RemoteWriteOutcome.Failed, e.Message);
        }
        finally
        {
            if (entered) _gate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
