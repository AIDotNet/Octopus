namespace Octopus.App.AwAUI.Dialogs;

public enum AwDialogKind
{
    Confirm,
    NameInput,
    NewProject,
    CreateWorkspace,
    SshHost,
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

/// <summary>Async modal dialog service contract for AwAUI workbench views and tests.</summary>
public interface IAwDialogService
{
    Task<bool> ConfirmAsync(string title, string message, string confirmLabel, bool isDanger = false, CancellationToken ct = default);

    Task<string?> PromptNameAsync(AwNameInputDialogRequest request, CancellationToken ct = default);

    Task<AwNewProjectDialogResult?> ShowNewProjectAsync(string? initialPath = null, CancellationToken ct = default);

    Task<AwCreateWorkspaceDialogResult?> ShowCreateWorkspaceAsync(string projectRootPath, IReadOnlyList<string>? baseBranches = null, CancellationToken ct = default);

    Task<AwSshHostDialogResult?> ShowSshHostFormAsync(AwSshHostDialogResult? initial = null, CancellationToken ct = default);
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
