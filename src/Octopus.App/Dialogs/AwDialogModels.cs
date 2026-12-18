using AwAUI.Platform;
using Octopus.App.Common.Abstractions;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Platform;

namespace Octopus.App.Dialogs;

public enum AwDialogKind
{
    Confirm,
    NameInput,
    NewProject,
    CreateWorkspace,
    SshHost,
    Appearance,
}

public sealed record AwConfirmDialogRequest(
    string Title,
    string Message,
    string ConfirmLabel,
    string? CancelLabel = null,
    bool IsDanger = false);

public sealed record AwNameInputDialogRequest(
    string Title,
    string Placeholder,
    string InitialValue = "",
    string? ConfirmLabel = null,
    Func<string, string?>? Validate = null);

public sealed record AwNewProjectDialogResult(
    string Path,
    string Name,
    string Location = "local",
    bool EnableSandbox = false);

public sealed record AwCreateWorkspaceDialogResult(
    string BranchName,
    string BaseBranch,
    bool UseExistingBranch = false,
    string? CustomBaseDirectory = null);

public sealed record AwSshHostDialogResult(
    string Alias,
    string HostName,
    string User = "",
    int Port = 22,
    string? IdentityFile = null,
    string? ProxyJump = null,
    string? TestCommand = null);

public sealed record AwAppearanceDialogRequest(
    string EntityName,
    string Subtitle,
    string? InitialColor,
    string? InitialIcon,
    string? InitialImagePath,
    bool IsDevice = false);

public sealed record AwAppearanceDialogResult(
    string? Color,
    string? Icon,
    string? ImagePath);

/// <summary>Adapts <see cref="AwStoragePicker"/> to the UI-agnostic <see cref="IAppStoragePicker"/> contract.</summary>
public sealed class AwStoragePickerAdapter : IAppStoragePicker
{
    private readonly AwStoragePicker _picker;

    public AwStoragePickerAdapter(AwStoragePicker picker)
    {
        _picker = picker ?? throw new ArgumentNullException(nameof(picker));
    }

    public async Task<string?> OpenFileAsync(AppOpenFileOptions? options = null, CancellationToken cancellationToken = default)
    {
        var file = await _picker.OpenFileAsync(ToFilePickerOptions(options?.Title), cancellationToken).ConfigureAwait(false);
        return file?.Path;
    }

    public async Task<IReadOnlyList<string>> OpenFilesAsync(AppOpenFileOptions? options = null, CancellationToken cancellationToken = default)
    {
        var files = await _picker.OpenFilesAsync(ToFilePickerOptions(options?.Title), cancellationToken).ConfigureAwait(false);
        if (files.Count == 0)
        {
            return [];
        }

        var paths = new List<string>(files.Count);
        foreach (var file in files)
        {
            if (!string.IsNullOrWhiteSpace(file.Path))
            {
                paths.Add(file.Path);
            }
        }

        return paths;
    }

    public async Task<string?> SaveFileAsync(AppSaveFileOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var file = await _picker.SaveFileAsync(ToFilePickerOptions(options.Title), cancellationToken).ConfigureAwait(false);
        return file?.Path;
    }

    public async Task<string?> PickFolderAsync(AppFolderPickerOptions? options = null, CancellationToken cancellationToken = default)
    {
        var folder = await _picker.OpenFolderAsync(ToFilePickerOptions(options?.Title), cancellationToken).ConfigureAwait(false);
        if (folder is null)
        {
            return null;
        }

        return !string.IsNullOrWhiteSpace(folder.Path) ? folder.Path : folder.Name;
    }

    public async Task<IReadOnlyList<string>> PickFoldersAsync(AppFolderPickerOptions? options = null, CancellationToken cancellationToken = default)
    {
        var picked = await PickFolderAsync(options, cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(picked) ? [] : [picked];
    }

    private static FilePickerOptions ToFilePickerOptions(string? title) =>
        new()
        {
            Title = title ?? AppLangResources.Get(AppLangResourceKind.ChooseProjectFolder),
        };
}

/// <summary>Async modal dialog service contract for AwAUI workbench views and tests.</summary>
public interface IAwDialogService
{
    Task<bool> ConfirmAsync(string title, string message, string confirmLabel, bool isDanger = false, CancellationToken ct = default);

    Task<string?> PromptNameAsync(AwNameInputDialogRequest request, CancellationToken ct = default);

    Task<AwNewProjectDialogResult?> ShowNewProjectAsync(string? initialPath = null, CancellationToken ct = default);

    Task<AwCreateWorkspaceDialogResult?> ShowCreateWorkspaceAsync(string projectRootPath, IReadOnlyList<string>? baseBranches = null, CancellationToken ct = default);

    Task<AwSshHostDialogResult?> ShowSshHostFormAsync(AwSshHostDialogResult? initial = null, CancellationToken ct = default);

    Task<AwAppearanceDialogResult?> ShowAppearanceAsync(AwAppearanceDialogRequest request, CancellationToken ct = default) =>
        Task.FromResult<AwAppearanceDialogResult?>(null);
}

/// <summary>
/// Active modal dialog session coordinator backing <see cref="AwModalDialogHost"/>.
/// Supports both interactive UI submission and deterministic headless test resolution.
/// </summary>
public sealed class AwDialogCoordinator : IAwDialogService
{
    private ActiveDialog? _active;

    public bool IsOpen => _active is not null;

    public AwDialogKind? ActiveKind => _active?.Kind;

    public object? ActivePayload => _active?.Payload;

    /// <summary>Optional native folder picker callback invoked by dialogs such as <see cref="AwNewProjectDialogView"/>.</summary>
    public Func<CancellationToken, Task<string?>>? OnPickFolder { get; set; }

    /// <summary>Optional <see cref="IAppStoragePicker"/> used when <see cref="OnPickFolder"/> is not explicitly set.</summary>
    public IAppStoragePicker? StoragePicker { get; set; }

    public event EventHandler? Changed;

    public Task<bool> ConfirmAsync(string title, string message, string confirmLabel, bool isDanger = false, CancellationToken ct = default)
    {
        var req = new AwConfirmDialogRequest(title, message, confirmLabel, IsDanger: isDanger);
        return EnqueueAsync<bool>(AwDialogKind.Confirm, req, fallbackOnCancel: false, ct);
    }

    public Task<string?> PromptNameAsync(AwNameInputDialogRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return EnqueueAsync<string?>(AwDialogKind.NameInput, request, fallbackOnCancel: null, ct);
    }

    public Task<AwNewProjectDialogResult?> ShowNewProjectAsync(string? initialPath = null, CancellationToken ct = default) =>
        EnqueueAsync<AwNewProjectDialogResult?>(AwDialogKind.NewProject, initialPath ?? string.Empty, fallbackOnCancel: null, ct);

    public Task<AwCreateWorkspaceDialogResult?> ShowCreateWorkspaceAsync(
        string projectRootPath,
        IReadOnlyList<string>? baseBranches = null,
        CancellationToken ct = default)
    {
        var payload = new CreateWorkspacePayload(projectRootPath, baseBranches is { Count: > 0 } ? baseBranches : ["main"]);
        return EnqueueAsync<AwCreateWorkspaceDialogResult?>(AwDialogKind.CreateWorkspace, payload, fallbackOnCancel: null, ct);
    }

    public Task<AwSshHostDialogResult?> ShowSshHostFormAsync(AwSshHostDialogResult? initial = null, CancellationToken ct = default) =>
        EnqueueAsync<AwSshHostDialogResult?>(AwDialogKind.SshHost, initial ?? new AwSshHostDialogResult(string.Empty, string.Empty), fallbackOnCancel: null, ct);

    public Task<AwAppearanceDialogResult?> ShowAppearanceAsync(AwAppearanceDialogRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return EnqueueAsync<AwAppearanceDialogResult?>(AwDialogKind.Appearance, request, fallbackOnCancel: null, ct);
    }

    /// <summary>
    /// Picks a folder using <see cref="OnPickFolder"/>, <see cref="StoragePicker"/>, or the initialized
    /// <see cref="AwAppHost"/> platform storage picker as a seamless out-of-the-box fallback.
    /// </summary>
    public Task<string?> PickFolderAsync(string? title = null, string? startDirectory = null, CancellationToken ct = default) =>
        ResolveFolderPickerAsync(OnPickFolder, StoragePicker, title, startDirectory, ct);

    public void Complete(object? result)
    {
        var current = _active;
        if (current is null)
        {
            return;
        }

        _active = null;
        Changed?.Invoke(this, EventArgs.Empty);
        current.Complete(result);
    }

    public void Cancel()
    {
        var current = _active;
        if (current is null)
        {
            return;
        }

        _active = null;
        Changed?.Invoke(this, EventArgs.Empty);
        current.Cancel();
    }

    internal static Task<string?> ResolveFolderPickerAsync(
        Func<CancellationToken, Task<string?>>? explicitCallback,
        IAppStoragePicker? explicitStoragePicker,
        string? title = null,
        string? startDirectory = null,
        CancellationToken ct = default)
    {
        if (explicitCallback is not null)
        {
            return explicitCallback(ct);
        }

        var options = new AppFolderPickerOptions(
            Title: title ?? AppLangResources.Get(AppLangResourceKind.ChooseProjectFolder),
            StartDirectory: string.IsNullOrWhiteSpace(startDirectory) ? null : startDirectory);

        if (explicitStoragePicker is not null)
        {
            return explicitStoragePicker.PickFolderAsync(options, ct);
        }

        if (AwAppHost.IsInitialized)
        {
            if (AwAppHost.TryGetExisting<IAppStoragePicker>() is { } registeredPicker)
            {
                return registeredPicker.PickFolderAsync(options, ct);
            }

            if (AwAppHost.TryGetExisting<AwPlatformServices>() is { StoragePicker.IsSupported: true } platform)
            {
                return new AwStoragePickerAdapter(platform.StoragePicker).PickFolderAsync(options, ct);
            }
        }

        return Task.FromResult<string?>(null);
    }

    private Task<T> EnqueueAsync<T>(AwDialogKind kind, object payload, T fallbackOnCancel, CancellationToken ct)
    {
        Cancel();
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = new ActiveDialog(
            kind,
            payload,
            result => tcs.TrySetResult(result is T typed ? typed : fallbackOnCancel),
            () => tcs.TrySetResult(fallbackOnCancel));
        _active = active;

        if (ct.CanBeCanceled)
        {
            ct.Register(() =>
            {
                if (ReferenceEquals(_active, active))
                {
                    Cancel();
                }
                else
                {
                    tcs.TrySetResult(fallbackOnCancel);
                }
            });
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return tcs.Task;
    }

    internal sealed record CreateWorkspacePayload(string ProjectRootPath, IReadOnlyList<string> BaseBranches);

    private sealed class ActiveDialog(AwDialogKind kind, object payload, Action<object?> complete, Action cancel)
    {
        public AwDialogKind Kind { get; } = kind;

        public object Payload { get; } = payload;

        public void Complete(object? result) => complete(result);

        public void Cancel() => cancel();
    }
}
