using System.Globalization;
using AwA.Arc;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using Octopus.App.AwAUI.Composition;
using Octopus.App.AwAUI.Platform;
using Octopus.App.AwAUI.Shell;
using Octopus.App.Common.Abstractions;
using Octopus.App.Localization;
using ArcButton = AwA.Arc.Button;
using UiInput = AwAUI.UI.Input;

namespace Octopus.App.AwAUI.Dialogs;

/// <summary>
/// Modal dialog host rendering the active request from <see cref="AwDialogCoordinator"/> with Arc styling:
/// Confirm / Close-confirmation, Name Input, New Project, Create Branch Worktree, and SSH Host forms.
/// Supports consistent Enter submit and Escape cancel keyboard handling across all 5 dialog kinds.
/// </summary>
public sealed class AwModalDialogHost : Component
{
    public AwDialogCoordinator? Coordinator { get; set; }

    /// <summary>Optional native folder picker override forwarded to <see cref="AwNewProjectDialogView"/>.</summary>
    public Func<CancellationToken, Task<string?>>? OnPickFolder { get; set; }

    /// <summary>Optional <see cref="IAppStoragePicker"/> override forwarded to <see cref="AwNewProjectDialogView"/>.</summary>
    public IAppStoragePicker? StoragePicker { get; set; }

    protected override void OnMount()
    {
        AwShellStyles.EnsureRegistered();
        AwDialogStyles.EnsureRegistered();
        Coordinator?.Changed += OnCoordinatorChanged;
        AppLangResources.LanguageChanged += OnLanguageChanged;
    }

    protected override void OnUnmount()
    {
        Coordinator?.Changed -= OnCoordinatorChanged;
        AppLangResources.LanguageChanged -= OnLanguageChanged;
    }

    /// <summary>Handles Escape key dismissal on the modal dialog host.</summary>
    public bool HandleKeyDown(KeyEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        var coordinator = Coordinator;
        if (coordinator is null || !coordinator.IsOpen)
        {
            return false;
        }

        if (AwDialogKeyHelper.IsEscape(e))
        {
            e.PreventDefault();
            e.StopPropagation();
            coordinator.Cancel();
            return true;
        }

        return false;
    }

    private void OnCoordinatorChanged(object? sender, EventArgs e) => Invalidate();

    private void OnLanguageChanged(object? sender, string _) => Invalidate();

    protected override Node Build()
    {
        var coordinator = Coordinator;
        if (coordinator is null || !coordinator.IsOpen || coordinator.ActiveKind is not { } kind)
        {
            return new Fragment([]);
        }

        var folderPicker = OnPickFolder ?? coordinator.OnPickFolder;
        var storagePicker = StoragePicker ?? coordinator.StoragePicker;

        Node dialogBody = kind switch
        {
            AwDialogKind.Confirm when coordinator.ActivePayload is AwConfirmDialogRequest req =>
                new AwConfirmDialogView
                {
                    Request = req,
                    OnConfirm = () => coordinator.Complete(true),
                    OnCancel = coordinator.Cancel,
                },
            AwDialogKind.NameInput when coordinator.ActivePayload is AwNameInputDialogRequest req =>
                new AwNameInputDialogView
                {
                    Request = req,
                    OnSubmit = value => coordinator.Complete(value),
                    OnCancel = coordinator.Cancel,
                },
            AwDialogKind.NewProject =>
                new AwNewProjectDialogView
                {
                    InitialPath = coordinator.ActivePayload as string ?? string.Empty,
                    OnPickFolder = folderPicker,
                    StoragePicker = storagePicker,
                    OnSubmit = result => coordinator.Complete(result),
                    OnCancel = coordinator.Cancel,
                },
            AwDialogKind.CreateWorkspace when coordinator.ActivePayload is AwDialogCoordinator.CreateWorkspacePayload payload =>
                new AwCreateWorkspaceDialogView
                {
                    ProjectRootPath = payload.ProjectRootPath,
                    BaseBranches = payload.BaseBranches,
                    OnSubmit = result => coordinator.Complete(result),
                    OnCancel = coordinator.Cancel,
                },
            AwDialogKind.SshHost when coordinator.ActivePayload is AwSshHostDialogResult initial =>
                new AwSshHostFormDialogView
                {
                    Initial = initial,
                    OnSubmit = result => coordinator.Complete(result),
                    OnCancel = coordinator.Cancel,
                },
            _ => new Fragment([]),
        };

        var card = new Div
        {
            Class = "octopus-modal-card octo-dialog-card",
            TabIndex = 0,
            OnPointerDown = e => e.StopPropagation(),
            OnKeyDown = e => HandleKeyDown(e),
            Children = [dialogBody],
        };
        card.Attributes["data-slot"] = "modal-dialog-card";
        card.Attributes["data-dialog-kind"] = kind.ToString();

        var scrim = new Div
        {
            Class = "octopus-modal-scrim centered",
            TabIndex = 0,
            OnPointerDown = _ => coordinator.Cancel(),
            OnKeyDown = e => HandleKeyDown(e),
            Children = [card],
        };
        scrim.Attributes["data-slot"] = "modal-dialog-host";
        return scrim;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwModalDialogHost o
        && ReferenceEquals(o.Coordinator, Coordinator)
        && ReferenceEquals(o.OnPickFolder, OnPickFolder)
        && ReferenceEquals(o.StoragePicker, StoragePicker);

    protected override void AdoptProps(Component other)
    {
        var o = (AwModalDialogHost)other;
        if (!ReferenceEquals(Coordinator, o.Coordinator))
        {
            if (IsMounted)
            {
                Coordinator?.Changed -= OnCoordinatorChanged;
            }

            Coordinator = o.Coordinator;
            if (IsMounted)
            {
                Coordinator?.Changed += OnCoordinatorChanged;
            }
        }

        OnPickFolder = o.OnPickFolder;
        StoragePicker = o.StoragePicker;
    }
}

/// <summary>Reusable confirmation / destructive close confirmation dialog body.</summary>
public sealed class AwConfirmDialogView : Component
{
    public AwConfirmDialogRequest? Request { get; set; }

    public Action? OnConfirm { get; set; }

    public Action? OnCancel { get; set; }

    protected override void OnMount() => AwDialogStyles.EnsureRegistered();

    public void HandleKeyDown(KeyEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (AwDialogKeyHelper.IsEscape(e))
        {
            e.PreventDefault();
            e.StopPropagation();
            OnCancel?.Invoke();
        }
        else if (AwDialogKeyHelper.IsEnter(e))
        {
            e.PreventDefault();
            e.StopPropagation();
            OnConfirm?.Invoke();
        }
    }

    protected override Node Build()
    {
        var req = Request;
        if (req is null)
        {
            return new Fragment([]);
        }

        var root = new Div
        {
            Class = "octo-dialog-body",
            TabIndex = 0,
            OnKeyDown = HandleKeyDown,
            Children =
            [
                AwDialogUiHelper.BuildHeader(
                    req.IsDanger ? ArcIcons.TriangleAlert : ArcIcons.CircleHelp,
                    req.Title,
                    description: null,
                    OnCancel,
                    isDanger: req.IsDanger),
                new Text(req.Message)
                {
                    Style = "font-size:13px;line-height:1.5;color:var(--arc-text-secondary);",
                },
                AwDialogUiHelper.BuildFooter(
                    req.CancelLabel ?? AppLangResources.Get(AppLangResourceKind.Cancel),
                    req.ConfirmLabel,
                    req.IsDanger ? ButtonVariant.Danger : ButtonVariant.Primary,
                    confirmDisabled: false,
                    OnCancel,
                    OnConfirm),
            ],
        };
        root.Attributes["data-slot"] = "confirm-dialog-body";
        return root;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwConfirmDialogView o && Equals(o.Request, Request);

    protected override void AdoptProps(Component other)
    {
        var o = (AwConfirmDialogView)other;
        Request = o.Request;
        OnConfirm = o.OnConfirm;
        OnCancel = o.OnCancel;
    }
}

/// <summary>Reusable validated single-field text/name input dialog (1:1 counterpart of <c>NameInputView</c>).</summary>
public sealed class AwNameInputDialogView : Component
{
    private string _value = string.Empty;
    private string? _error;
    private bool _initialized;

    public AwNameInputDialogRequest? Request { get; set; }

    public Action<string>? OnSubmit { get; set; }

    public Action? OnCancel { get; set; }

    public string CurrentValue => _value;

    public string? ValidationError => _error;

    protected override void OnMount() => AwDialogStyles.EnsureRegistered();

    public void SetValue(string value)
    {
        _value = value ?? string.Empty;
        _error = Request?.Validate?.Invoke(_value);
        Invalidate();
    }

    public bool TrySubmit()
    {
        var req = Request;
        if (req is null)
        {
            return false;
        }

        _error = req.Validate?.Invoke(_value);
        if (!string.IsNullOrWhiteSpace(_error))
        {
            Invalidate();
            return false;
        }

        OnSubmit?.Invoke(_value.Trim());
        return true;
    }

    public void HandleKeyDown(KeyEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (AwDialogKeyHelper.IsEscape(e))
        {
            e.PreventDefault();
            e.StopPropagation();
            OnCancel?.Invoke();
        }
        else if (AwDialogKeyHelper.IsEnter(e))
        {
            e.PreventDefault();
            e.StopPropagation();
            TrySubmit();
        }
    }

    protected override Node Build()
    {
        var req = Request;
        if (req is null)
        {
            return new Fragment([]);
        }

        if (!_initialized)
        {
            _value = req.InitialValue;
            _initialized = true;
        }

        var input = new UiInput
        {
            Value = _value,
            Placeholder = req.Placeholder,
            Class = "octo-dialog-input",
            OnInput = e =>
            {
                _value = e.Value;
                _error = req.Validate?.Invoke(_value);
                Invalidate();
            },
            OnSubmit = _ => TrySubmit(),
            OnKeyDown = HandleKeyDown,
        };
        input.Attributes["data-dialog-input"] = "name";

        var children = new NodeList
        {
            AwDialogUiHelper.BuildHeader(ArcIcons.Pencil, req.Title, description: null, OnCancel),
            input,
        };

        if (!string.IsNullOrWhiteSpace(_error))
        {
            children.Add(AwDialogUiHelper.BuildErrorBanner(_error));
        }

        children.Add(AwDialogUiHelper.BuildFooter(
            AppLangResources.Get(AppLangResourceKind.Cancel),
            req.ConfirmLabel ?? AppLangResources.Get(AppLangResourceKind.Save),
            ButtonVariant.Primary,
            confirmDisabled: false,
            OnCancel,
            () => TrySubmit()));

        var root = new Div
        {
            Class = "octo-dialog-body",
            TabIndex = 0,
            OnKeyDown = HandleKeyDown,
            Children = children,
        };
        root.Attributes["data-slot"] = "name-input-dialog-body";
        return root;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwNameInputDialogView o && Equals(o.Request, Request);

    protected override void AdoptProps(Component other)
    {
        var o = (AwNameInputDialogView)other;
        if (!Equals(Request, o.Request))
        {
            _initialized = false;
            _error = null;
        }

        Request = o.Request;
        OnSubmit = o.OnSubmit;
        OnCancel = o.OnCancel;
    }
}

/// <summary>New Project modal dialog with native OS folder picker integration (1:1 counterpart of <c>NewProjectView</c>).</summary>
public sealed class AwNewProjectDialogView : Component
{
    private string _path = string.Empty;
    private string _name = string.Empty;
    private bool _enableSandbox;
    private bool _isPickingFolder;
    private string? _error;
    private bool _initialized;

    public string InitialPath { get; set; } = string.Empty;

    /// <summary>Optional native folder picker delegate; falls back to <see cref="StoragePicker"/> or <see cref="AwAppHost"/>.</summary>
    public Func<CancellationToken, Task<string?>>? OnPickFolder { get; set; }

    /// <summary>Optional <see cref="IAppStoragePicker"/> used when <see cref="OnPickFolder"/> is unset.</summary>
    public IAppStoragePicker? StoragePicker { get; set; }

    /// <summary>When true (default), validates that the chosen local directory exists before submitting.</summary>
    public bool ValidateDirectoryExists { get; set; } = true;

    public Action<AwNewProjectDialogResult>? OnSubmit { get; set; }

    public Action? OnCancel { get; set; }

    public string CurrentPath => _path;

    public string CurrentName => _name;

    public bool IsSandboxEnabled => _enableSandbox;

    public bool IsPickingFolder => _isPickingFolder;

    public string? ValidationError => _error;

    protected override void OnMount() => AwDialogStyles.EnsureRegistered();

    public void SetPath(string path)
    {
        _path = path ?? string.Empty;
        _error = null;
        Invalidate();
    }

    public void SetName(string name)
    {
        _name = name ?? string.Empty;
        Invalidate();
    }

    /// <summary>
    /// Opens the native OS folder picker asynchronously, populating the folder path and automatically filling
    /// the project name from <see cref="System.IO.Path.GetFileName(string?)"/> when the name field is empty.
    /// </summary>
    public async Task<string?> BrowseFolderAsync(CancellationToken ct = default)
    {
        if (_isPickingFolder)
        {
            return null;
        }

        _isPickingFolder = true;
        _error = null;
        InvalidateOnUiThread();

        try
        {
            var selected = await AwDialogCoordinator.ResolveFolderPickerAsync(
                OnPickFolder,
                StoragePicker,
                title: AppLangResources.Get(AppLangResourceKind.ChooseProjectFolder),
                startDirectory: string.IsNullOrWhiteSpace(_path) ? null : ExpandHomePath(_path.Trim()),
                ct: ct).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(selected))
            {
                var trimmed = selected.Trim();
                _path = trimmed;
                if (string.IsNullOrWhiteSpace(_name))
                {
                    var inferred = DeriveProjectName(trimmed);
                    if (!string.IsNullOrWhiteSpace(inferred))
                    {
                        _name = inferred;
                    }
                }

                _error = null;
            }

            return selected;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _error = ex.Message;
            return null;
        }
        finally
        {
            _isPickingFolder = false;
            InvalidateOnUiThread();
        }
    }

    public bool TrySubmit()
    {
        var trimmedPath = _path.Trim();
        if (string.IsNullOrWhiteSpace(trimmedPath))
        {
            _error = AppLangResources.Get(AppLangResourceKind.NewProjectFolderRequired);
            Invalidate();
            return false;
        }

        var expandedPath = ExpandHomePath(trimmedPath);
        if (ValidateDirectoryExists && !Directory.Exists(expandedPath))
        {
            _error = AppLangResources.Get(AppLangResourceKind.NewProjectFolderMissing);
            Invalidate();
            return false;
        }

        var resolvedName = string.IsNullOrWhiteSpace(_name)
            ? DeriveProjectName(expandedPath)
            : _name.Trim();
        _error = null;
        OnSubmit?.Invoke(new AwNewProjectDialogResult(
            expandedPath,
            string.IsNullOrWhiteSpace(resolvedName) ? expandedPath : resolvedName,
            "local",
            _enableSandbox));
        return true;
    }

    public void HandleKeyDown(KeyEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (AwDialogKeyHelper.IsEscape(e))
        {
            e.PreventDefault();
            e.StopPropagation();
            OnCancel?.Invoke();
        }
        else if (AwDialogKeyHelper.IsEnter(e))
        {
            e.PreventDefault();
            e.StopPropagation();
            TrySubmit();
        }
    }

    protected override Node Build()
    {
        if (!_initialized)
        {
            _path = InitialPath;
            _initialized = true;
        }

        var pathInput = new UiInput
        {
            Value = _path,
            Placeholder = AppLangResources.Get(AppLangResourceKind.NewProjectFolderPlaceholder),
            Class = "octo-dialog-input",
            Style = "flex:1;min-width:0;",
            OnInput = e =>
            {
                _path = e.Value;
                _error = null;
                Invalidate();
            },
            OnSubmit = _ => TrySubmit(),
            OnKeyDown = HandleKeyDown,
        };
        pathInput.Attributes["data-dialog-input"] = "project-path";

        var browseButton = new ArcButton
        {
            Variant = ButtonVariant.Secondary,
            Size = ControlSize.Small,
            IsLoading = _isPickingFolder,
            Disabled = _isPickingFolder,
            OnClick = e => _ = BrowseFolderAsync(),
            Rest = new AttributeDictionary { ["data-dialog-action"] = "browse-folder" },
            Children =
            [
                new Svg(ArcIcons.FolderOpen) { Style = "width:14px;height:14px;" },
                new Text(AppLangResources.Get(AppLangResourceKind.NewProjectBrowse)),
            ],
        };

        var nameInput = new UiInput
        {
            Value = _name,
            Placeholder = AppLangResources.Get(AppLangResourceKind.NewProjectNameHint),
            Class = "octo-dialog-input",
            OnInput = e =>
            {
                _name = e.Value;
                Invalidate();
            },
            OnSubmit = _ => TrySubmit(),
            OnKeyDown = HandleKeyDown,
        };
        nameInput.Attributes["data-dialog-input"] = "project-name";

        var sandboxToggle = new Div
        {
            Class = "octo-dialog-toggle",
            OnClick = _ =>
            {
                _enableSandbox = !_enableSandbox;
                Invalidate();
            },
            Children =
            [
                new Svg(_enableSandbox ? ArcIcons.CircleCheck : ArcIcons.Circle)
                {
                    Style = "width:15px;height:15px;color:var(--arc-accent-strong);flex-shrink:0;",
                },
                new Text(AppLangResources.Get(AppLangResourceKind.SettingsNavSandboxes))
                {
                    Style = "font-size:12.5px;color:var(--arc-foreground);",
                },
            ],
        };
        sandboxToggle.Attributes["data-dialog-toggle"] = "sandbox";

        var children = new NodeList
        {
            AwDialogUiHelper.BuildHeader(
                ArcIcons.FolderOpen,
                AppLangResources.Get(AppLangResourceKind.NewProject),
                AppLangResources.Get(AppLangResourceKind.NewProjectDescription),
                OnCancel),
            new Div
            {
                Class = "octo-dialog-field",
                Children =
                [
                    new Text(AppLangResources.Get(AppLangResourceKind.NewProjectFolder)) { Class = "octo-dialog-label" },
                    new Div
                    {
                        Class = "octo-dialog-input-row",
                        Children = [pathInput, browseButton],
                    },
                ],
            },
            new Div
            {
                Class = "octo-dialog-field",
                Children =
                [
                    new Text(AppLangResources.Get(AppLangResourceKind.NewProjectName)) { Class = "octo-dialog-label" },
                    nameInput,
                ],
            },
            sandboxToggle,
        };

        if (!string.IsNullOrWhiteSpace(_error))
        {
            children.Add(AwDialogUiHelper.BuildErrorBanner(_error));
        }

        children.Add(AwDialogUiHelper.BuildFooter(
            AppLangResources.Get(AppLangResourceKind.Cancel),
            AppLangResources.Get(AppLangResourceKind.NewProjectAdd),
            ButtonVariant.Primary,
            confirmDisabled: _isPickingFolder,
            OnCancel,
            () => TrySubmit()));

        var root = new Div
        {
            Class = "octo-dialog-body",
            TabIndex = 0,
            OnKeyDown = HandleKeyDown,
            Children = children,
        };
        root.Attributes["data-slot"] = "new-project-dialog-body";
        return root;
    }

    private void InvalidateOnUiThread()
    {
        if (AwAppHost.IsInitialized && AwAppHost.TryGetExisting<AwPlatformServices>() is { Dispatcher: { } dispatcher } && !dispatcher.CheckAccess())
        {
            dispatcher.Post(Invalidate);
            return;
        }

        Invalidate();
    }

    internal static string DeriveProjectName(string path)
    {
        var trimmed = path.Trim().TrimEnd('/', '\\');
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return string.Empty;
        }

        var name = System.IO.Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? trimmed : name;
    }

    private static string ExpandHomePath(string path)
    {
        if (path == "~")
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return System.IO.Path.Combine(home, path[2..]);
        }

        return path;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwNewProjectDialogView o
        && string.Equals(o.InitialPath, InitialPath, StringComparison.Ordinal)
        && ReferenceEquals(o.OnPickFolder, OnPickFolder)
        && ReferenceEquals(o.StoragePicker, StoragePicker)
        && o.ValidateDirectoryExists == ValidateDirectoryExists;

    protected override void AdoptProps(Component other)
    {
        var o = (AwNewProjectDialogView)other;
        if (!string.Equals(InitialPath, o.InitialPath, StringComparison.Ordinal))
        {
            _initialized = false;
            _error = null;
        }

        InitialPath = o.InitialPath;
        OnPickFolder = o.OnPickFolder;
        StoragePicker = o.StoragePicker;
        ValidateDirectoryExists = o.ValidateDirectoryExists;
        OnSubmit = o.OnSubmit;
        OnCancel = o.OnCancel;
    }
}

/// <summary>Create Git Branch Worktree dialog (1:1 counterpart of <c>CreateWorkspaceView</c>).</summary>
public sealed class AwCreateWorkspaceDialogView : Component
{
    private string _branchName = string.Empty;
    private string _baseBranch = "main";
    private bool _useExisting;
    private string? _error;
    private bool _initialized;

    public string ProjectRootPath { get; set; } = string.Empty;

    public IReadOnlyList<string> BaseBranches { get; set; } = ["main"];

    public Action<AwCreateWorkspaceDialogResult>? OnSubmit { get; set; }

    public Action? OnCancel { get; set; }

    public string CurrentBranchName => _branchName;

    public string CurrentBaseBranch => _baseBranch;

    public string? ValidationError => _error;

    protected override void OnMount() => AwDialogStyles.EnsureRegistered();

    public void SetBranchName(string branchName)
    {
        _branchName = branchName ?? string.Empty;
        _error = null;
        Invalidate();
    }

    public void SetBaseBranch(string baseBranch)
    {
        _baseBranch = baseBranch ?? string.Empty;
        Invalidate();
    }

    public bool TrySubmit()
    {
        var trimmedBranch = _branchName.Trim();
        if (string.IsNullOrWhiteSpace(trimmedBranch))
        {
            _error = AppLangResources.Get(_useExisting
                ? AppLangResourceKind.WorkspaceValidationExistingRequired
                : AppLangResourceKind.WorkspaceValidationBranchRequired);
            Invalidate();
            return false;
        }

        _error = null;
        OnSubmit?.Invoke(new AwCreateWorkspaceDialogResult(trimmedBranch, _baseBranch.Trim(), _useExisting));
        return true;
    }

    public void HandleKeyDown(KeyEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (AwDialogKeyHelper.IsEscape(e))
        {
            e.PreventDefault();
            e.StopPropagation();
            OnCancel?.Invoke();
        }
        else if (AwDialogKeyHelper.IsEnter(e))
        {
            e.PreventDefault();
            e.StopPropagation();
            TrySubmit();
        }
    }

    protected override Node Build()
    {
        if (!_initialized)
        {
            _baseBranch = BaseBranches.Count > 0 ? BaseBranches[0] : "main";
            _initialized = true;
        }

        var sanitized = string.IsNullOrWhiteSpace(_branchName)
            ? "<branch>"
            : _branchName.Trim().Replace('/', '-');
        var previewPath = string.IsNullOrWhiteSpace(ProjectRootPath)
            ? $"~/.octopus/workspaces/{sanitized}"
            : $"{ProjectRootPath}/.worktrees/{sanitized}";

        var projectLabel = string.IsNullOrWhiteSpace(ProjectRootPath)
            ? "~/.octopus/workspaces"
            : AwNewProjectDialogView.DeriveProjectName(ProjectRootPath);

        var baseBranchInput = new UiInput
        {
            Value = _baseBranch,
            Placeholder = "main",
            Class = "octo-dialog-input",
            OnInput = e =>
            {
                _baseBranch = e.Value;
                Invalidate();
            },
            OnSubmit = _ => TrySubmit(),
            OnKeyDown = HandleKeyDown,
        };
        baseBranchInput.Attributes["data-dialog-input"] = "base-branch";

        var branchNameInput = new UiInput
        {
            Value = _branchName,
            Placeholder = AppLangResources.Get(_useExisting
                ? AppLangResourceKind.WorkspaceExistingBranchPlaceholder
                : AppLangResourceKind.WorkspaceBranchNamePlaceholder),
            Class = "octo-dialog-input",
            OnInput = e =>
            {
                _branchName = e.Value;
                _error = null;
                Invalidate();
            },
            OnSubmit = _ => TrySubmit(),
            OnKeyDown = HandleKeyDown,
        };
        branchNameInput.Attributes["data-dialog-input"] = "branch-name";

        var children = new NodeList
        {
            AwDialogUiHelper.BuildHeader(
                ArcIcons.GitBranch,
                AppLangResources.Get(AppLangResourceKind.WorkspaceNewBranch),
                AppLangResources.Format(AppLangResourceKind.WorkspaceDialogDescription, (object)projectLabel),
                OnCancel),
            new Div
            {
                Style = "display:flex;flex-direction:row;gap:6px;",
                Children =
                [
                    new ArcButton
                    {
                        Variant = !_useExisting ? ButtonVariant.Primary : ButtonVariant.Secondary,
                        Size = ControlSize.Small,
                        OnClick = _ =>
                        {
                            _useExisting = false;
                            _error = null;
                            Invalidate();
                        },
                        Children = [new Text(AppLangResources.Get(AppLangResourceKind.WorkspaceBranchModeNew))],
                    },
                    new ArcButton
                    {
                        Variant = _useExisting ? ButtonVariant.Primary : ButtonVariant.Secondary,
                        Size = ControlSize.Small,
                        OnClick = _ =>
                        {
                            _useExisting = true;
                            _error = null;
                            Invalidate();
                        },
                        Children = [new Text(AppLangResources.Get(AppLangResourceKind.WorkspaceBranchModeExisting))],
                    },
                ],
            },
            new Div
            {
                Class = "octo-dialog-field",
                Children =
                [
                    new Text(AppLangResources.Get(AppLangResourceKind.WorkspaceBaseBranchLabel)) { Class = "octo-dialog-label" },
                    baseBranchInput,
                ],
            },
            new Div
            {
                Class = "octo-dialog-field",
                Children =
                [
                    new Text(AppLangResources.Get(AppLangResourceKind.WorkspaceBranchNameLabel)) { Class = "octo-dialog-label" },
                    branchNameInput,
                ],
            },
            new Div
            {
                Class = "octo-dialog-preview",
                Children =
                [
                    new Text(AppLangResources.Get(AppLangResourceKind.WorkspacePathPreviewLabel))
                    {
                        Style = "font-size:11px;color:var(--arc-text-muted);",
                    },
                    new Text(previewPath)
                    {
                        Style = "font-size:11.5px;font-family:var(--arc-font-mono);color:var(--arc-foreground);",
                    },
                ],
            },
        };

        if (!string.IsNullOrWhiteSpace(_error))
        {
            children.Add(AwDialogUiHelper.BuildErrorBanner(_error));
        }

        children.Add(AwDialogUiHelper.BuildFooter(
            AppLangResources.Get(AppLangResourceKind.Cancel),
            AppLangResources.Get(AppLangResourceKind.WorkspaceDialogCreate),
            ButtonVariant.Primary,
            confirmDisabled: string.IsNullOrWhiteSpace(_branchName),
            OnCancel,
            () => TrySubmit()));

        var root = new Div
        {
            Class = "octo-dialog-body",
            TabIndex = 0,
            OnKeyDown = HandleKeyDown,
            Children = children,
        };
        root.Attributes["data-slot"] = "create-workspace-dialog-body";
        return root;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwCreateWorkspaceDialogView o && string.Equals(o.ProjectRootPath, ProjectRootPath, StringComparison.Ordinal);

    protected override void AdoptProps(Component other)
    {
        var o = (AwCreateWorkspaceDialogView)other;
        ProjectRootPath = o.ProjectRootPath;
        BaseBranches = o.BaseBranches;
        OnSubmit = o.OnSubmit;
        OnCancel = o.OnCancel;
    }
}

/// <summary>SSH Host connection form dialog (1:1 counterpart of <c>SshHostFormView</c>).</summary>
public sealed class AwSshHostFormDialogView : Component
{
    private string _alias = string.Empty;
    private string _hostName = string.Empty;
    private string _user = string.Empty;
    private string _port = "22";
    private string _identityFile = string.Empty;
    private string _proxyJump = string.Empty;
    private string? _error;
    private bool _initialized;

    public AwSshHostDialogResult? Initial { get; set; }

    public Action<AwSshHostDialogResult>? OnSubmit { get; set; }

    public Action? OnCancel { get; set; }

    public string? ValidationError => _error;

    protected override void OnMount() => AwDialogStyles.EnsureRegistered();

    public void SetFields(string alias, string hostName, string user = "", string port = "22", string? identityFile = null, string? proxyJump = null)
    {
        _alias = alias ?? string.Empty;
        _hostName = hostName ?? string.Empty;
        _user = user ?? string.Empty;
        _port = port ?? "22";
        _identityFile = identityFile ?? string.Empty;
        _proxyJump = proxyJump ?? string.Empty;
        _error = null;
        _initialized = true;
        Invalidate();
    }

    public bool TrySubmit()
    {
        if (string.IsNullOrWhiteSpace(_alias) || string.IsNullOrWhiteSpace(_hostName))
        {
            _error = AppLangResources.Get(AppLangResourceKind.SettingsSshProblemRequired);
            Invalidate();
            return false;
        }

        if (!int.TryParse(_port, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPort) || parsedPort is < 1 or > 65535)
        {
            _error = AppLangResources.Get(AppLangResourceKind.SettingsSshProblemPort);
            Invalidate();
            return false;
        }

        _error = null;
        OnSubmit?.Invoke(new AwSshHostDialogResult(
            _alias.Trim(),
            _hostName.Trim(),
            _user.Trim(),
            parsedPort,
            string.IsNullOrWhiteSpace(_identityFile) ? null : _identityFile.Trim(),
            string.IsNullOrWhiteSpace(_proxyJump) ? null : _proxyJump.Trim()));
        return true;
    }

    public void HandleKeyDown(KeyEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (AwDialogKeyHelper.IsEscape(e))
        {
            e.PreventDefault();
            e.StopPropagation();
            OnCancel?.Invoke();
        }
        else if (AwDialogKeyHelper.IsEnter(e))
        {
            e.PreventDefault();
            e.StopPropagation();
            TrySubmit();
        }
    }

    protected override Node Build()
    {
        if (!_initialized && Initial is not null)
        {
            _alias = Initial.Alias;
            _hostName = Initial.HostName;
            _user = Initial.User;
            _port = Initial.Port.ToString(CultureInfo.InvariantCulture);
            _identityFile = Initial.IdentityFile ?? string.Empty;
            _proxyJump = Initial.ProxyJump ?? string.Empty;
            _initialized = true;
        }

        var children = new NodeList
        {
            AwDialogUiHelper.BuildHeader(
                ArcIcons.Server,
                AppLangResources.Get(AppLangResourceKind.SettingsSshAddTitle),
                AppLangResources.Get(AppLangResourceKind.SettingsSshAddDescription),
                OnCancel),
            BuildField("alias", AppLangResources.Get(AppLangResourceKind.SettingsSshFieldAlias), "prod-web", _alias, v => { _alias = v; _error = null; Invalidate(); }),
            BuildField("hostname", AppLangResources.Get(AppLangResourceKind.SettingsSshFieldHostName), "10.0.0.5", _hostName, v => { _hostName = v; _error = null; Invalidate(); }),
            new Div
            {
                Style = "display:flex;flex-direction:row;gap:8px;",
                Children =
                [
                    new Div { Style = "flex:1;min-width:0;", Children = [BuildField("user", AppLangResources.Get(AppLangResourceKind.SettingsSshFieldUser), "root", _user, v => { _user = v; Invalidate(); })] },
                    new Div { Style = "width:104px;flex-shrink:0;", Children = [BuildField("port", AppLangResources.Get(AppLangResourceKind.SettingsSshFieldPort), "22", _port, v => { _port = v; _error = null; Invalidate(); })] },
                ],
            },
            BuildField("identity-file", AppLangResources.Get(AppLangResourceKind.SettingsSshFieldIdentityFile), "~/.ssh/id_ed25519", _identityFile, v => { _identityFile = v; Invalidate(); }),
            BuildField("proxy-jump", AppLangResources.Get(AppLangResourceKind.SettingsSshFieldProxyJump), "bastion", _proxyJump, v => { _proxyJump = v; Invalidate(); }),
        };

        if (!string.IsNullOrWhiteSpace(_error))
        {
            children.Add(AwDialogUiHelper.BuildErrorBanner(_error));
        }

        children.Add(AwDialogUiHelper.BuildFooter(
            AppLangResources.Get(AppLangResourceKind.Cancel),
            AppLangResources.Get(AppLangResourceKind.SettingsSshAddConfirm),
            ButtonVariant.Primary,
            confirmDisabled: false,
            OnCancel,
            () => TrySubmit()));

        var root = new Div
        {
            Class = "octo-dialog-body",
            TabIndex = 0,
            OnKeyDown = HandleKeyDown,
            Children = children,
        };
        root.Attributes["data-slot"] = "ssh-host-dialog-body";
        return root;
    }

    private Div BuildField(string fieldId, string label, string placeholder, string value, Action<string> onChange)
    {
        var input = new UiInput
        {
            Value = value,
            Placeholder = placeholder,
            Class = "octo-dialog-input",
            OnInput = e => onChange(e.Value),
            OnSubmit = _ => TrySubmit(),
            OnKeyDown = HandleKeyDown,
        };
        input.Attributes["data-dialog-input"] = fieldId;

        return new Div
        {
            Class = "octo-dialog-field",
            Children =
            [
                new Text(label) { Class = "octo-dialog-label" },
                input,
            ],
        };
    }

    protected override bool PropsEqual(Component other) =>
        other is AwSshHostFormDialogView o && Equals(o.Initial, Initial);

    protected override void AdoptProps(Component other)
    {
        var o = (AwSshHostFormDialogView)other;
        if (!Equals(Initial, o.Initial))
        {
            _initialized = false;
            _error = null;
        }

        Initial = o.Initial;
        OnSubmit = o.OnSubmit;
        OnCancel = o.OnCancel;
    }
}

internal static class AwDialogKeyHelper
{
    public static bool IsEscape(KeyEvent e) =>
        e.PhysicalKey == PhysicalKey.Escape || string.Equals(e.Key, "Escape", StringComparison.OrdinalIgnoreCase);

    public static bool IsEnter(KeyEvent e) =>
        e.PhysicalKey == PhysicalKey.Enter
        || e.PhysicalKey == PhysicalKey.NumpadEnter
        || string.Equals(e.Key, "Enter", StringComparison.OrdinalIgnoreCase);
}

internal static class AwDialogUiHelper
{
    public static Div BuildHeader(
        SvgDocument icon,
        string title,
        string? description,
        Action? onClose,
        bool isDanger = false)
    {
        var titleChildren = new NodeList
        {
            new Text(title) { Class = "octo-dialog-title" },
        };

        if (!string.IsNullOrWhiteSpace(description))
        {
            titleChildren.Add(new Text(description) { Class = "octo-dialog-desc" });
        }

        return new Div
        {
            Class = "octo-dialog-header",
            Children =
            [
                new Div
                {
                    Class = "octo-dialog-header-main",
                    Children =
                    [
                        new Div
                        {
                            Class = isDanger ? "octo-dialog-icon danger" : "octo-dialog-icon",
                            Children = [new Svg(icon) { Style = "width:16px;height:16px;" }],
                        },
                        new Div
                        {
                            Class = "octo-dialog-title-stack",
                            Children = titleChildren,
                        },
                    ],
                },
                new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => onClose?.Invoke(),
                    Rest = new AttributeDictionary
                    {
                        ["data-dialog-action"] = "close",
                        ["aria-label"] = AppLangResources.Get(AppLangResourceKind.UpdateClose),
                    },
                    Children = [new Svg(ArcIcons.X) { Style = "width:14px;height:14px;" }],
                },
            ],
        };
    }

    public static Div BuildErrorBanner(string message)
    {
        var banner = new Div
        {
            Class = "octo-dialog-error",
            Children =
            [
                new Svg(ArcIcons.CircleAlert) { Style = "width:14px;height:14px;flex-shrink:0;" },
                new Text(message) { Style = "flex:1;min-width:0;" },
            ],
        };
        banner.Attributes["data-slot"] = "dialog-error";
        return banner;
    }

    public static Div BuildFooter(
        string cancelLabel,
        string confirmLabel,
        ButtonVariant confirmVariant,
        bool confirmDisabled,
        Action? onCancel,
        Action? onConfirm) =>
        new()
        {
            Class = "octo-dialog-footer",
            Children =
            [
                new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => onCancel?.Invoke(),
                    Rest = new AttributeDictionary { ["data-dialog-action"] = "cancel" },
                    Children = [new Text(cancelLabel)],
                },
                new ArcButton
                {
                    Variant = confirmVariant,
                    Size = ControlSize.Small,
                    Disabled = confirmDisabled,
                    OnClick = _ => onConfirm?.Invoke(),
                    Rest = new AttributeDictionary { ["data-dialog-action"] = "confirm" },
                    Children = [new Text(confirmLabel)],
                },
            ],
        };
}
