using System.Globalization;
using AwA.Arc;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.Common.Abstractions;
using Octopus.App.Common.Icons;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Platform;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using ArcButton = AwA.Arc.Button;
using UiInput = AwAUI.UI.Input;

namespace Octopus.App.Dialogs;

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
            AwDialogKind.Appearance when coordinator.ActivePayload is AwAppearanceDialogRequest req =>
                new AwAppearanceDialogView
                {
                    Request = req,
                    StoragePicker = storagePicker,
                    OnSubmit = result => coordinator.Complete(result),
                    OnCancel = coordinator.Cancel,
                },
            AwDialogKind.FanOutDispatch when coordinator.ActivePayload is AwFanOutDispatchRequest req =>
                new AwFanOutDispatchDialogView
                {
                    Request = req,
                    OnSubmit = result => coordinator.Complete(result),
                    OnCancel = coordinator.Cancel,
                },
            AwDialogKind.WorktreeConvergence when coordinator.ActivePayload is AwWorktreeConvergenceRequest req =>
                new AwWorktreeConvergenceDialogView
                {
                    Request = req,
                    OnSubmit = result => coordinator.Complete(result),
                    OnCancel = coordinator.Cancel,
                },
            AwDialogKind.CreatePullRequest when coordinator.ActivePayload is AwCreatePullRequestRequest req =>
                new AwCreatePullRequestDialogView
                {
                    Request = req,
                    OnSubmit = result => coordinator.Complete(result),
                    OnCancel = coordinator.Cancel,
                },
            AwDialogKind.RelocateProject when coordinator.ActivePayload is AwRelocateProjectRequest req =>
                new AwRelocateProjectDialogView
                {
                    Request = req,
                    OnBrowseFolder = folderPicker is not null
                        ? () => folderPicker(CancellationToken.None)
                        : (storagePicker is not null ? () => storagePicker.PickFolderAsync() : null),
                    OnSubmit = result => coordinator.Complete(result),
                    OnCancel = coordinator.Cancel,
                },
            AwDialogKind.ProjectSandbox when coordinator.ActivePayload is AwProjectSandboxRequest req =>
                new AwProjectSandboxDialogView
                {
                    Request = req,
                    OnSubmit = result => coordinator.Complete(result),
                    OnCancel = coordinator.Cancel,
                },
            AwDialogKind.TunnelForm when coordinator.ActivePayload is AwTunnelFormRequest req =>
                new AwTunnelFormDialogView
                {
                    Request = req,
                    OnSubmit = result => coordinator.Complete(result),
                    OnCancel = coordinator.Cancel,
                },
            AwDialogKind.InspectWorkspaces when coordinator.ActivePayload is AwInspectWorkspacesRequest req =>
                new AwInspectWorkspacesDialogView
                {
                    Request = req,
                    OnClose = () => coordinator.Complete(true),
                },
            _ => new Fragment([]),
        };

        var cardClass = kind switch
        {
            AwDialogKind.Confirm or AwDialogKind.NameInput => "octopus-modal-card octo-dialog-card compact",
            AwDialogKind.CreateWorkspace
                or AwDialogKind.FanOutDispatch
                or AwDialogKind.WorktreeConvergence
                or AwDialogKind.CreatePullRequest
                or AwDialogKind.InspectWorkspaces => "octopus-modal-card octo-dialog-card wide",
            _ => "octopus-modal-card octo-dialog-card",
        };

        var card = new Div
        {
            Class = cardClass,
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
                    req.Title,
                    req.Message,
                    OnCancel),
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

        var contentChildren = new NodeList
        {
            new Div
            {
                Class = "octo-dialog-field",
                Children =
                [
                    new Text(AppLangResources.Get(AppLangResourceKind.NewProjectName)) { Class = "octo-dialog-label" },
                    input,
                ],
            },
        };

        if (!string.IsNullOrWhiteSpace(_error))
        {
            contentChildren.Add(AwDialogUiHelper.BuildErrorBanner(_error));
        }

        var children = new NodeList
        {
            AwDialogUiHelper.BuildHeader(req.Title, description: null, OnCancel),
            new Div
            {
                Class = "octo-dialog-content",
                Children = contentChildren,
            },
            AwDialogUiHelper.BuildFooter(
                AppLangResources.Get(AppLangResourceKind.Cancel),
                req.ConfirmLabel ?? AppLangResources.Get(AppLangResourceKind.Save),
                ButtonVariant.Primary,
                confirmDisabled: false,
                OnCancel,
                () => TrySubmit()),
        };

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

        var contentChildren = new NodeList
        {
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
                    new Text(AppLangResources.Get(AppLangResourceKind.NewProjectNameHint)) { Class = "octo-dialog-hint" },
                ],
            },
            sandboxToggle,
        };

        if (!string.IsNullOrWhiteSpace(_error))
        {
            contentChildren.Add(AwDialogUiHelper.BuildErrorBanner(_error));
        }

        var children = new NodeList
        {
            AwDialogUiHelper.BuildHeader(
                AppLangResources.Get(AppLangResourceKind.NewProject),
                AppLangResources.Get(AppLangResourceKind.NewProjectDescription),
                OnCancel),
            new Div
            {
                Class = "octo-dialog-content",
                Children = contentChildren,
            },
            AwDialogUiHelper.BuildFooter(
                AppLangResources.Get(AppLangResourceKind.Cancel),
                AppLangResources.Get(AppLangResourceKind.NewProjectAdd),
                ButtonVariant.Primary,
                confirmDisabled: _isPickingFolder,
                OnCancel,
                () => TrySubmit()),
        };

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

        var contentChildren = new NodeList
        {
            new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:8px;",
                Children =
                [
                    new Text(AppLangResources.Get(AppLangResourceKind.WorkspaceBranchModeNew))
                    {
                        Style = "font-size:12px;color:var(--arc-text-secondary);",
                    },
                    new Div
                    {
                        Class = "octo-dialog-segmented",
                        Children =
                        [
                            new Div
                            {
                                Class = !_useExisting ? "octo-dialog-segment-btn active" : "octo-dialog-segment-btn",
                                OnClick = _ =>
                                {
                                    _useExisting = false;
                                    _error = null;
                                    Invalidate();
                                },
                                Children = [new Text(AppLangResources.Get(AppLangResourceKind.WorkspaceBranchModeNew))],
                            },
                            new Div
                            {
                                Class = _useExisting ? "octo-dialog-segment-btn active" : "octo-dialog-segment-btn",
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
                ],
            },
            new Div
            {
                Style = "display:flex;flex-direction:row;gap:10px;width:100%;",
                Children =
                [
                    new Div
                    {
                        Class = "octo-dialog-field",
                        Style = "flex:0.85;min-width:0;",
                        Children =
                        [
                            new Text(AppLangResources.Get(AppLangResourceKind.WorkspaceBaseBranchLabel)) { Class = "octo-dialog-label" },
                            baseBranchInput,
                        ],
                    },
                    new Div
                    {
                        Class = "octo-dialog-field",
                        Style = "flex:1.4;min-width:0;",
                        Children =
                        [
                            new Text(AppLangResources.Get(AppLangResourceKind.WorkspaceBranchNameLabel)) { Class = "octo-dialog-label" },
                            branchNameInput,
                        ],
                    },
                ],
            },
            new Div
            {
                Class = "octo-dialog-preview",
                Children =
                [
                    new Div
                    {
                        Style = "display:flex;flex-direction:row;align-items:center;gap:5px;",
                        Children =
                        [
                            new Svg(ArcIcons.Folder) { Style = "width:12px;height:12px;color:var(--arc-text-muted);flex-shrink:0;" },
                            new Text(AppLangResources.Get(AppLangResourceKind.WorkspacePathPreviewLabel))
                            {
                                Style = "font-size:11px;color:var(--arc-text-muted);",
                            },
                        ],
                    },
                    new Text(previewPath)
                    {
                        Style = "font-size:12px;font-family:var(--arc-font-mono);color:var(--arc-foreground);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;",
                    },
                ],
            },
        };

        if (!string.IsNullOrWhiteSpace(_error))
        {
            contentChildren.Add(AwDialogUiHelper.BuildErrorBanner(_error));
        }

        var children = new NodeList
        {
            AwDialogUiHelper.BuildHeader(
                AppLangResources.Get(AppLangResourceKind.WorkspaceNewBranch),
                AppLangResources.Format(AppLangResourceKind.WorkspaceDialogDescription, (object)projectLabel),
                OnCancel),
            new Div
            {
                Class = "octo-dialog-content",
                Children = contentChildren,
            },
            AwDialogUiHelper.BuildFooter(
                AppLangResources.Get(AppLangResourceKind.Cancel),
                AppLangResources.Get(AppLangResourceKind.WorkspaceDialogCreate),
                ButtonVariant.Primary,
                confirmDisabled: string.IsNullOrWhiteSpace(_branchName),
                OnCancel,
                () => TrySubmit()),
        };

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

        var contentChildren = new NodeList
        {
            BuildField(
                "alias",
                AppLangResources.Get(AppLangResourceKind.SettingsSshFieldAlias),
                "prod-web",
                _alias,
                v => { _alias = v; _error = null; Invalidate(); },
                hint: AppLangResources.Get(AppLangResourceKind.SettingsSshFieldAliasHint)),
            BuildField(
                "hostname",
                AppLangResources.Get(AppLangResourceKind.SettingsSshFieldHostName),
                "10.0.0.5",
                _hostName,
                v => { _hostName = v; _error = null; Invalidate(); },
                hint: AppLangResources.Get(AppLangResourceKind.SettingsSshFieldHostNameHint)),
            new Div
            {
                Style = "display:flex;flex-direction:row;gap:10px;",
                Children =
                [
                    new Div { Style = "flex:1;min-width:0;", Children = [BuildField("user", AppLangResources.Get(AppLangResourceKind.SettingsSshFieldUser), "root", _user, v => { _user = v; Invalidate(); })] },
                    new Div { Style = "width:116px;flex-shrink:0;", Children = [BuildField("port", AppLangResources.Get(AppLangResourceKind.SettingsSshFieldPort), "22", _port, v => { _port = v; _error = null; Invalidate(); })] },
                ],
            },
            BuildField("identity-file", AppLangResources.Get(AppLangResourceKind.SettingsSshFieldIdentityFile), "~/.ssh/id_ed25519", _identityFile, v => { _identityFile = v; Invalidate(); }),
            BuildField("proxy-jump", AppLangResources.Get(AppLangResourceKind.SettingsSshFieldProxyJump), "bastion", _proxyJump, v => { _proxyJump = v; Invalidate(); }),
        };

        if (!string.IsNullOrWhiteSpace(_error))
        {
            contentChildren.Add(AwDialogUiHelper.BuildErrorBanner(_error));
        }

        var children = new NodeList
        {
            AwDialogUiHelper.BuildHeader(
                AppLangResources.Get(AppLangResourceKind.SettingsSshAddTitle),
                AppLangResources.Get(AppLangResourceKind.SettingsSshAddDescription),
                OnCancel),
            new Div
            {
                Class = "octo-dialog-content",
                Children = contentChildren,
            },
            AwDialogUiHelper.BuildFooter(
                AppLangResources.Get(AppLangResourceKind.Cancel),
                AppLangResources.Get(AppLangResourceKind.SettingsSshAddConfirm),
                ButtonVariant.Primary,
                confirmDisabled: false,
                OnCancel,
                () => TrySubmit()),
        };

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

    private Div BuildField(string fieldId, string label, string placeholder, string value, Action<string> onChange, string? hint = null)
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

        var fieldChildren = new NodeList
        {
            new Text(label) { Class = "octo-dialog-label" },
            input,
        };
        if (!string.IsNullOrWhiteSpace(hint))
        {
            fieldChildren.Add(new Text(hint) { Class = "octo-dialog-hint" });
        }

        return new Div
        {
            Class = "octo-dialog-field",
            Children = fieldChildren,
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

/// <summary>Project / Device icon, color, and custom image picker dialog (1:1 counterpart of <c>ProjectAppearanceView</c> / 09p).</summary>
public sealed class AwAppearanceDialogView : Component
{
    private static readonly string[] PaletteColors =
    [
        "#6366F1", "#0EA5E9", "#10B981", "#F59E0B",
        "#EF4444", "#EC4899", "#8B5CF6", "#14B8A6",
    ];

    private string _color = "#6366F1";
    private string? _icon;
    private string? _imagePath;
    private string _search = string.Empty;
    private string _category = "line";
    private bool _initialized;

    public AwAppearanceDialogRequest? Request { get; set; }

    public IAppStoragePicker? StoragePicker { get; set; }

    public Action<AwAppearanceDialogResult>? OnSubmit { get; set; }

    public Action? OnCancel { get; set; }

    protected override void OnMount()
    {
        AwDialogStyles.EnsureRegistered();
        AwSidebarStyles.EnsureRegistered();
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
            OnSubmit?.Invoke(new AwAppearanceDialogResult(_color, _icon, _imagePath));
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
            _color = string.IsNullOrWhiteSpace(req.InitialColor) ? PaletteColors[0] : req.InitialColor;
            _icon = req.InitialIcon;
            _imagePath = req.InitialImagePath;
            _initialized = true;
        }

        var initial = string.IsNullOrWhiteSpace(req.EntityName)
            ? "?"
            : char.ConvertFromUtf32(char.ConvertToUtf32(req.EntityName.Trim(), 0)).ToUpperInvariant();
        var loadedImg = AwSidebarStyles.TryLoadIconImage(_imagePath);

        Node previewInner;
        if (loadedImg is not null)
        {
            previewInner = new Image { Source = loadedImg, Alt = req.EntityName, Class = "octopus-rail-chip-img" };
        }
        else if (PixelIcons.Parse(_icon) is { } pixel)
        {
            previewInner = new PixelIconView { Icon = pixel, Size = 36, Foreground = Color.White };
        }
        else if (AwSidebarStyles.ResolveProjectLucideIcon(_icon) is { } lucideSvg)
        {
            previewInner = new Svg(lucideSvg) { Style = "width:26px;height:26px;color:#FFFFFF;" };
        }
        else
        {
            previewInner = new Text(initial) { Style = "font-size:20px;font-weight:700;color:#FFFFFF;" };
        }

        var swatches = new NodeList();
        foreach (var hex in PaletteColors)
        {
            var captured = hex;
            var isSelected = string.Equals(_color, captured, StringComparison.OrdinalIgnoreCase);
            swatches.Add(new Div
            {
                Class = isSelected ? "octo-appearance-swatch-ring selected" : "octo-appearance-swatch-ring",
                OnClick = _ =>
                {
                    _color = captured;
                    _imagePath = null;
                    Invalidate();
                },
                Children =
                [
                    new Div
                    {
                        Class = "octo-appearance-swatch",
                        Style = $"background-color:{captured};",
                    },
                ],
            });
        }

        var categories = new NodeList();
        AppendCategoryPill(categories, "line", AppLangResources.Get(AppLangResourceKind.IconCategoryLine));
        AppendCategoryPill(categories, "fun", AppLangResources.Get(AppLangResourceKind.IconCategoryFun));
        AppendCategoryPill(categories, "nature", AppLangResources.Get(AppLangResourceKind.IconCategoryNature));
        AppendCategoryPill(categories, "life", AppLangResources.Get(AppLangResourceKind.IconCategoryLife));
        AppendCategoryPill(categories, "work", AppLangResources.Get(AppLangResourceKind.IconCategoryWork));
        AppendCategoryPill(categories, "dev", AppLangResources.Get(AppLangResourceKind.IconCategoryDev));
        AppendCategoryPill(categories, "brands", AppLangResources.Get(AppLangResourceKind.IconCategoryBrands));
        AppendCategoryPill(categories, "letters", AppLangResources.Get(AppLangResourceKind.IconCategoryLetters));
        AppendCategoryPill(categories, "other", AppLangResources.Get(AppLangResourceKind.IconCategoryOther));

        var iconCells = BuildIconGridCells();

        var searchInput = new UiInput
        {
            Value = _search,
            Placeholder = AppLangResources.Get(AppLangResourceKind.SearchIcons),
            Class = "octo-dialog-input",
            OnInput = e =>
            {
                _search = e.Value;
                Invalidate();
            },
            OnKeyDown = HandleKeyDown,
        };

        var pickImageBtn = new ArcButton
        {
            Variant = ButtonVariant.Secondary,
            Size = ControlSize.Small,
            OnClick = e => _ = PickPictureAsync(),
            Children =
            [
                new Svg(ArcIcons.Image) { Style = "width:14px;height:14px;" },
                new Text(AppLangResources.Get(AppLangResourceKind.ProjectAppearanceChoosePicture)),
            ],
        };

        var removeImageBtn = new ArcButton
        {
            Variant = ButtonVariant.Ghost,
            Size = ControlSize.Small,
            Disabled = string.IsNullOrWhiteSpace(_imagePath),
            OnClick = _ =>
            {
                _imagePath = null;
                Invalidate();
            },
            Children = [new Text(AppLangResources.Get(AppLangResourceKind.ProjectAppearanceRemovePicture))],
        };

        var title = AppLangResources.Get(req.IsDevice ? AppLangResourceKind.DeviceAppearanceTitle : AppLangResourceKind.ProjectAppearanceTitle);
        var desc = AppLangResources.Get(req.IsDevice ? AppLangResourceKind.DeviceAppearanceDescription : AppLangResourceKind.ProjectAppearanceDescription);

        var root = new Div
        {
            Class = "octo-dialog-body",
            TabIndex = 0,
            OnKeyDown = HandleKeyDown,
            Children =
            [
                AwDialogUiHelper.BuildHeader(title, desc, OnCancel),
                new Div
                {
                    Class = "octo-dialog-content",
                    Children =
                    [
                        new Div
                        {
                            Style = "display:flex;flex-direction:row;align-items:center;gap:12px;",
                            Children =
                            [
                                new Div
                                {
                                    Class = req.IsDevice ? "octo-appearance-preview-tile round" : "octo-appearance-preview-tile",
                                    Style = $"background-color:{(loadedImg is not null ? "transparent" : _color)};",
                                    Children = [previewInner],
                                },
                                new Div
                                {
                                    Style = "display:flex;flex-direction:column;gap:2px;flex:1;min-width:0;",
                                    Children =
                                    [
                                        new Text(req.EntityName) { Style = "font-size:13.5px;font-weight:600;color:var(--arc-foreground);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;" },
                                        new Text(req.Subtitle) { Style = "font-size:11px;color:var(--arc-text-muted);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;" },
                                    ],
                                },
                            ],
                        },
                        new Div
                        {
                            Class = "octo-dialog-field",
                            Children =
                            [
                                new Text(AppLangResources.Get(AppLangResourceKind.ProjectAppearanceColor)) { Class = "octo-dialog-label" },
                                new Div { Style = "display:flex;flex-direction:row;flex-wrap:wrap;gap:4px;", Children = swatches },
                            ],
                        },
                        new Div
                        {
                            Class = "octo-dialog-field",
                            Children =
                            [
                                new Text(AppLangResources.Get(AppLangResourceKind.ProjectAppearanceIcon)) { Class = "octo-dialog-label" },
                                searchInput,
                                new Div { Style = "display:flex;flex-direction:row;flex-wrap:wrap;gap:2px;", Children = categories },
                                new Div { Class = "octo-appearance-icon-grid", Children = iconCells },
                            ],
                        },
                        new Div
                        {
                            Class = "octo-dialog-field",
                            Children =
                            [
                                new Text(AppLangResources.Get(AppLangResourceKind.ProjectAppearancePicture)) { Class = "octo-dialog-label" },
                                new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:8px;", Children = [pickImageBtn, removeImageBtn] },
                                new Text(AppLangResources.Get(AppLangResourceKind.ProjectAppearancePictureHint)) { Class = "octo-dialog-hint" },
                            ],
                        },
                    ],
                },
                AwDialogUiHelper.BuildFooter(
                    AppLangResources.Get(AppLangResourceKind.Cancel),
                    AppLangResources.Get(AppLangResourceKind.Save),
                    ButtonVariant.Primary,
                    confirmDisabled: false,
                    OnCancel,
                    () => OnSubmit?.Invoke(new AwAppearanceDialogResult(_color, _icon, _imagePath))),
            ],
        };
        root.Attributes["data-slot"] = "appearance-dialog-body";
        return root;
    }

    private void AppendCategoryPill(NodeList target, string id, string label)
    {
        var active = string.IsNullOrWhiteSpace(_search) && string.Equals(_category, id, StringComparison.Ordinal);
        target.Add(new Div
        {
            Class = active ? "octo-appearance-cat-pill active" : "octo-appearance-cat-pill",
            OnClick = _ =>
            {
                _category = id;
                _search = string.Empty;
                Invalidate();
            },
            Children = [new Text(label)],
        });
    }

    private NodeList BuildIconGridCells()
    {
        var cells = new NodeList();
        var query = _search.Trim();

        if (string.IsNullOrEmpty(query) && string.Equals(_category, "line", StringComparison.Ordinal))
        {
            var initialSelected = string.IsNullOrEmpty(_icon) && string.IsNullOrEmpty(_imagePath);
            cells.Add(new Div
            {
                Class = initialSelected ? "octo-appearance-icon-btn selected" : "octo-appearance-icon-btn",
                OnClick = _ =>
                {
                    _icon = null;
                    _imagePath = null;
                    Invalidate();
                },
                Children = [new Text("Aa") { Style = "font-size:12px;font-weight:700;" }],
            });

            foreach (var name in AwSidebarStyles.OfferedProjectIconNames)
            {
                if (AwSidebarStyles.ResolveProjectLucideIcon(name) is not { } svg)
                {
                    continue;
                }

                var captured = name;
                var selected = string.Equals(_icon, captured, StringComparison.Ordinal) && string.IsNullOrEmpty(_imagePath);
                cells.Add(new Div
                {
                    Class = selected ? "octo-appearance-icon-btn selected" : "octo-appearance-icon-btn",
                    OnClick = _ =>
                    {
                        _icon = captured;
                        _imagePath = null;
                        Invalidate();
                    },
                    Children = [new Svg(svg) { Style = "width:16px;height:16px;" }],
                });
            }

            return cells;
        }

        if (!string.IsNullOrEmpty(query))
        {
            foreach (var name in AwSidebarStyles.OfferedProjectIconNames)
            {
                if (!name.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || AwSidebarStyles.ResolveProjectLucideIcon(name) is not { } svg)
                {
                    continue;
                }

                var captured = name;
                var selected = string.Equals(_icon, captured, StringComparison.Ordinal) && string.IsNullOrEmpty(_imagePath);
                cells.Add(new Div
                {
                    Class = selected ? "octo-appearance-icon-btn selected" : "octo-appearance-icon-btn",
                    OnClick = _ =>
                    {
                        _icon = captured;
                        _imagePath = null;
                        Invalidate();
                    },
                    Children = [new Svg(svg) { Style = "width:16px;height:16px;" }],
                });
            }
        }

        foreach (var pixel in PixelIcons.All)
        {
            if (!string.IsNullOrEmpty(query))
            {
                if (!pixel.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                    && !pixel.Id.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }
            else if (!string.Equals(pixel.Category, _category, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var stored = PixelIcons.Prefix + pixel.Id;
            var selected = string.Equals(_icon, stored, StringComparison.Ordinal) && string.IsNullOrEmpty(_imagePath);
            cells.Add(new Div
            {
                Class = selected ? "octo-appearance-icon-btn selected" : "octo-appearance-icon-btn",
                OnClick = _ =>
                {
                    _icon = stored;
                    _imagePath = null;
                    Invalidate();
                },
                Children = [new PixelIconView { Icon = pixel, Size = 18, Foreground = Color.White }],
            });
        }

        return cells;
    }

    private async Task PickPictureAsync()
    {
        var picker = StoragePicker;
        if (picker is null && AwAppHost.IsInitialized)
        {
            picker = AwAppHost.TryGetExisting<IAppStoragePicker>();
            if (picker is null && AwAppHost.TryGetExisting<AwPlatformServices>() is { StoragePicker.IsSupported: true } platform)
            {
                picker = new AwStoragePickerAdapter(platform.StoragePicker);
            }
        }

        if (picker is null)
        {
            return;
        }

        try
        {
            var picked = await picker.OpenFileAsync(
                new AppOpenFileOptions(Title: AppLangResources.Get(AppLangResourceKind.ProjectAppearanceChoosePicture))).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(picked))
            {
                _imagePath = picked;
                if (AwAppHost.IsInitialized && AwAppHost.TryGetExisting<AwPlatformServices>() is { Dispatcher: { } dispatcher } && !dispatcher.CheckAccess())
                {
                    dispatcher.Post(Invalidate);
                }
                else
                {
                    Invalidate();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or InvalidOperationException)
        {
            // Ignore cancelled or inaccessible image picks.
        }
    }

    protected override bool PropsEqual(Component other) =>
        other is AwAppearanceDialogView o && Equals(o.Request, Request);

    protected override void AdoptProps(Component other)
    {
        var o = (AwAppearanceDialogView)other;
        if (!Equals(Request, o.Request))
        {
            _initialized = false;
        }

        Request = o.Request;
        StoragePicker = o.StoragePicker;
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
        string title,
        string? description,
        Action? onClose)
    {
        var titleChildren = new NodeList
        {
            new Text(title) { Class = "octo-dialog-title" },
        };

        if (!string.IsNullOrWhiteSpace(description))
        {
            titleChildren.Add(new Text(description) { Class = "octo-dialog-desc" });
        }

        var closeBtn = new Div
        {
            Class = "octo-dialog-close-btn",
            OnClick = _ => onClose?.Invoke(),
            Children = [new Svg(ArcIcons.X) { Style = "width:14px;height:14px;" }],
        };
        closeBtn.Attributes["data-dialog-action"] = "close";
        closeBtn.Attributes["aria-label"] = AppLangResources.Get(AppLangResourceKind.UpdateClose);

        return new Div
        {
            Class = "octo-dialog-header",
            Children =
            [
                new Div
                {
                    Class = "octo-dialog-header-main",
                    Children = titleChildren,
                },
                closeBtn,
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
        Action? onConfirm)
    {
        var cancelBtn = new Div
        {
            Class = "octo-dialog-btn-cancel",
            OnClick = _ => onCancel?.Invoke(),
            Children = [new Text(cancelLabel)],
        };
        cancelBtn.Attributes["data-dialog-action"] = "cancel";

        var confirmClass = confirmVariant == ButtonVariant.Danger
            ? "octo-dialog-btn-danger"
            : (confirmDisabled ? "octo-dialog-btn-primary disabled" : "octo-dialog-btn-primary");
        var confirmBtn = new Div
        {
            Class = confirmClass,
            OnClick = _ =>
            {
                if (!confirmDisabled)
                {
                    onConfirm?.Invoke();
                }
            },
            Children = [new Text(confirmLabel)],
        };
        confirmBtn.Attributes["data-dialog-action"] = "confirm";

        return new Div
        {
            Class = "octo-dialog-footer",
            Children = [cancelBtn, confirmBtn],
        };
    }
}
