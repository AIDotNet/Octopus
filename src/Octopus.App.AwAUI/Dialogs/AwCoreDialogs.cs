using System.Globalization;
using AwA.Arc;
using AwAUI.UI;
using Octopus.App.AwAUI.Shell;
using Octopus.App.Localization;
using ArcButton = AwA.Arc.Button;
using UiInput = AwAUI.UI.Input;

namespace Octopus.App.AwAUI.Dialogs;

/// <summary>
/// Modal dialog host rendering the active request from <see cref="AwDialogCoordinator"/> with Arc styling:
/// Confirm / Close-confirmation, Name Input, New Project, Create Branch Worktree, and SSH Host forms.
/// </summary>
public sealed class AwModalDialogHost : Component
{
    public AwDialogCoordinator? Coordinator { get; set; }

    protected override void OnMount()
    {
        AwShellStyles.EnsureRegistered();
        Coordinator?.Changed += OnCoordinatorChanged;
    }

    protected override void OnUnmount()
    {
        Coordinator?.Changed -= OnCoordinatorChanged;
    }

    private void OnCoordinatorChanged(object? sender, EventArgs e) => Invalidate();

    protected override Node Build()
    {
        var coordinator = Coordinator;
        if (coordinator is null || !coordinator.IsOpen || coordinator.ActiveKind is not { } kind)
        {
            return new Fragment([]);
        }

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
            Class = "octopus-modal-card",
            Style = "width:480px;padding:16px;gap:12px;",
            OnPointerDown = e => e.StopPropagation(),
            Children = [dialogBody],
        };
        card.Attributes["data-slot"] = "modal-dialog-card";
        card.Attributes["data-dialog-kind"] = kind.ToString();

        var scrim = new Div
        {
            Class = "octopus-modal-scrim centered",
            OnPointerDown = _ => coordinator.Cancel(),
            Children = [card],
        };
        scrim.Attributes["data-slot"] = "modal-dialog-host";
        return scrim;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwModalDialogHost o && ReferenceEquals(o.Coordinator, Coordinator);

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
    }
}

/// <summary>Reusable confirmation / destructive close confirmation dialog body.</summary>
public sealed class AwConfirmDialogView : Component
{
    public AwConfirmDialogRequest? Request { get; set; }

    public Action? OnConfirm { get; set; }

    public Action? OnCancel { get; set; }

    protected override Node Build()
    {
        var req = Request;
        if (req is null)
        {
            return new Fragment([]);
        }

        return new Div
        {
            Style = "display:flex;flex-direction:column;gap:12px;",
            Children =
            [
                new Text(req.Title) { Style = "font-size:15px;font-weight:600;color:var(--arc-foreground);" },
                new Text(req.Message) { Style = "font-size:12.5px;color:var(--arc-text-secondary);" },
                new Div
                {
                    Style = "display:flex;flex-direction:row;justify-content:flex-end;gap:8px;margin-top:4px;",
                    Children =
                    [
                        new ArcButton
                        {
                            Variant = ButtonVariant.Ghost,
                            Size = ControlSize.Small,
                            OnClick = _ => OnCancel?.Invoke(),
                            Rest = new AttributeDictionary { ["data-dialog-action"] = "cancel" },
                            Children = [new Text(req.CancelLabel ?? AppLangResources.Get(AppLangResourceKind.Cancel))],
                        },
                        new ArcButton
                        {
                            Variant = req.IsDanger ? ButtonVariant.Danger : ButtonVariant.Primary,
                            Size = ControlSize.Small,
                            OnClick = _ => OnConfirm?.Invoke(),
                            Rest = new AttributeDictionary { ["data-dialog-action"] = "confirm" },
                            Children = [new Text(req.ConfirmLabel)],
                        },
                    ],
                },
            ],
        };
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

        var children = new NodeList
        {
            new Text(req.Title) { Style = "font-size:15px;font-weight:600;color:var(--arc-foreground);" },
            new UiInput
            {
                Value = _value,
                Placeholder = req.Placeholder,
                Style = "padding:7px 10px;border-radius:6px;border:1px solid var(--arc-border);background-color:var(--arc-surface);color:var(--arc-foreground);",
                OnInput = e =>
                {
                    _value = e.Value;
                    _error = req.Validate?.Invoke(_value);
                    Invalidate();
                },
                OnSubmit = _ => TrySubmit(req),
            },
        };

        if (!string.IsNullOrWhiteSpace(_error))
        {
            children.Add(new Text(_error) { Style = "font-size:11.5px;color:var(--arc-danger);" });
        }

        children.Add(new Div
        {
            Style = "display:flex;flex-direction:row;justify-content:flex-end;gap:8px;margin-top:4px;",
            Children =
            [
                new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => OnCancel?.Invoke(),
                    Children = [new Text(AppLangResources.Get(AppLangResourceKind.Cancel))],
                },
                new ArcButton
                {
                    Variant = ButtonVariant.Primary,
                    Size = ControlSize.Small,
                    OnClick = _ => TrySubmit(req),
                    Children = [new Text(req.ConfirmLabel ?? AppLangResources.Get(AppLangResourceKind.Save))],
                },
            ],
        });

        return new Div { Style = "display:flex;flex-direction:column;gap:10px;", Children = children };
    }

    private void TrySubmit(AwNameInputDialogRequest req)
    {
        _error = req.Validate?.Invoke(_value);
        if (!string.IsNullOrWhiteSpace(_error))
        {
            Invalidate();
            return;
        }

        OnSubmit?.Invoke(_value.Trim());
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

/// <summary>New Project modal dialog (1:1 counterpart of <c>NewProjectView</c>).</summary>
public sealed class AwNewProjectDialogView : Component
{
    private string _path = string.Empty;
    private string _name = string.Empty;
    private bool _enableSandbox;
    private string? _error;
    private bool _initialized;

    public string InitialPath { get; set; } = string.Empty;

    public Action<AwNewProjectDialogResult>? OnSubmit { get; set; }

    public Action? OnCancel { get; set; }

    protected override Node Build()
    {
        if (!_initialized)
        {
            _path = InitialPath;
            _initialized = true;
        }

        var children = new NodeList
        {
            new Text(AppLangResources.Get(AppLangResourceKind.NewProject)) { Style = "font-size:15px;font-weight:600;" },
            new Text(AppLangResources.Get(AppLangResourceKind.NewProjectDescription)) { Style = "font-size:12px;color:var(--arc-text-secondary);" },
            new Text(AppLangResources.Get(AppLangResourceKind.NewProjectFolder)) { Style = "font-size:11.5px;font-weight:600;color:var(--arc-text-muted);" },
            new UiInput
            {
                Value = _path,
                Placeholder = AppLangResources.Get(AppLangResourceKind.NewProjectFolderPlaceholder),
                Style = "padding:7px 10px;border-radius:6px;border:1px solid var(--arc-border);background-color:var(--arc-surface);color:var(--arc-foreground);",
                OnInput = e =>
                {
                    _path = e.Value;
                    _error = null;
                    Invalidate();
                },
            },
            new Text(AppLangResources.Get(AppLangResourceKind.NewProjectName)) { Style = "font-size:11.5px;font-weight:600;color:var(--arc-text-muted);" },
            new UiInput
            {
                Value = _name,
                Placeholder = AppLangResources.Get(AppLangResourceKind.NewProjectNameHint),
                Style = "padding:7px 10px;border-radius:6px;border:1px solid var(--arc-border);background-color:var(--arc-surface);color:var(--arc-foreground);",
                OnInput = e =>
                {
                    _name = e.Value;
                    Invalidate();
                },
            },
            new Div
            {
                Class = "octopus-row",
                Style = "padding:5px 6px;gap:8px;",
                OnClick = _ =>
                {
                    _enableSandbox = !_enableSandbox;
                    Invalidate();
                },
                Children =
                [
                    new Svg(_enableSandbox ? ArcIcons.CircleCheck : ArcIcons.Circle) { Style = "width:14px;height:14px;color:var(--arc-accent-strong);" },
                    new Text("Sandbox") { Style = "font-size:12px;color:var(--arc-foreground);" },
                ],
            },
        };

        if (!string.IsNullOrWhiteSpace(_error))
        {
            children.Add(new Text(_error) { Style = "font-size:11.5px;color:var(--arc-danger);" });
        }

        children.Add(new Div
        {
            Style = "display:flex;flex-direction:row;justify-content:flex-end;gap:8px;margin-top:4px;",
            Children =
            [
                new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => OnCancel?.Invoke(),
                    Children = [new Text(AppLangResources.Get(AppLangResourceKind.Cancel))],
                },
                new ArcButton
                {
                    Variant = ButtonVariant.Primary,
                    Size = ControlSize.Small,
                    OnClick = _ => Submit(),
                    Children = [new Text(AppLangResources.Get(AppLangResourceKind.NewProjectAdd))],
                },
            ],
        });

        return new Div { Style = "display:flex;flex-direction:column;gap:8px;", Children = children };
    }

    private void Submit()
    {
        var trimmedPath = _path.Trim();
        if (string.IsNullOrWhiteSpace(trimmedPath))
        {
            _error = AppLangResources.Get(AppLangResourceKind.NewProjectFolderRequired);
            Invalidate();
            return;
        }

        var resolvedName = string.IsNullOrWhiteSpace(_name)
            ? System.IO.Path.GetFileName(trimmedPath.TrimEnd('/', '\\'))
            : _name.Trim();
        OnSubmit?.Invoke(new AwNewProjectDialogResult(trimmedPath, string.IsNullOrWhiteSpace(resolvedName) ? trimmedPath : resolvedName, "local", _enableSandbox));
    }

    protected override bool PropsEqual(Component other) =>
        other is AwNewProjectDialogView o && string.Equals(o.InitialPath, InitialPath, StringComparison.Ordinal);

    protected override void AdoptProps(Component other)
    {
        var o = (AwNewProjectDialogView)other;
        InitialPath = o.InitialPath;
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
    private bool _initialized;

    public string ProjectRootPath { get; set; } = string.Empty;

    public IReadOnlyList<string> BaseBranches { get; set; } = ["main"];

    public Action<AwCreateWorkspaceDialogResult>? OnSubmit { get; set; }

    public Action? OnCancel { get; set; }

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

        return new Div
        {
            Style = "display:flex;flex-direction:column;gap:10px;",
            Children =
            [
                new Text(AppLangResources.Get(AppLangResourceKind.WorkspaceNewBranch)) { Style = "font-size:15px;font-weight:600;" },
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
                                Invalidate();
                            },
                            Children = [new Text(AppLangResources.Get(AppLangResourceKind.WorkspaceBranchModeExisting))],
                        },
                    ],
                },
                new Text(AppLangResources.Get(AppLangResourceKind.WorkspaceBaseBranchLabel)) { Style = "font-size:11.5px;color:var(--arc-text-muted);" },
                new UiInput
                {
                    Value = _baseBranch,
                    Placeholder = "main",
                    Style = "padding:7px 10px;border-radius:6px;border:1px solid var(--arc-border);background-color:var(--arc-surface);color:var(--arc-foreground);",
                    OnInput = e =>
                    {
                        _baseBranch = e.Value;
                        Invalidate();
                    },
                },
                new Text(AppLangResources.Get(AppLangResourceKind.WorkspaceBranchNameLabel)) { Style = "font-size:11.5px;color:var(--arc-text-muted);" },
                new UiInput
                {
                    Value = _branchName,
                    Placeholder = AppLangResources.Get(AppLangResourceKind.WorkspaceBranchNamePlaceholder),
                    Style = "padding:7px 10px;border-radius:6px;border:1px solid var(--arc-border);background-color:var(--arc-surface);color:var(--arc-foreground);",
                    OnInput = e =>
                    {
                        _branchName = e.Value;
                        Invalidate();
                    },
                },
                new Div
                {
                    Style = "padding:8px 10px;border-radius:6px;background-color:var(--arc-surface-muted);border:1px solid var(--arc-border-subtle);display:flex;flex-direction:column;gap:3px;",
                    Children =
                    [
                        new Text(AppLangResources.Get(AppLangResourceKind.WorkspacePathPreviewLabel)) { Style = "font-size:11px;color:var(--arc-text-muted);" },
                        new Text(previewPath) { Style = "font-size:11px;font-family:var(--arc-font-mono);color:var(--arc-foreground);" },
                    ],
                },
                new Div
                {
                    Style = "display:flex;flex-direction:row;justify-content:flex-end;gap:8px;margin-top:4px;",
                    Children =
                    [
                        new ArcButton
                        {
                            Variant = ButtonVariant.Ghost,
                            Size = ControlSize.Small,
                            OnClick = _ => OnCancel?.Invoke(),
                            Children = [new Text(AppLangResources.Get(AppLangResourceKind.Cancel))],
                        },
                        new ArcButton
                        {
                            Variant = ButtonVariant.Primary,
                            Size = ControlSize.Small,
                            Disabled = string.IsNullOrWhiteSpace(_branchName),
                            OnClick = _ => OnSubmit?.Invoke(new AwCreateWorkspaceDialogResult(_branchName.Trim(), _baseBranch.Trim(), _useExisting)),
                            Children = [new Text(AppLangResources.Get(AppLangResourceKind.WorkspaceNewBranch))],
                        },
                    ],
                },
            ],
        };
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
            new Text(AppLangResources.Get(AppLangResourceKind.SettingsSshAddTitle)) { Style = "font-size:15px;font-weight:600;" },
            BuildField(AppLangResources.Get(AppLangResourceKind.SettingsSshFieldAlias), "prod-web", _alias, v => { _alias = v; Invalidate(); }),
            BuildField(AppLangResources.Get(AppLangResourceKind.SettingsSshFieldHostName), "10.0.0.5", _hostName, v => { _hostName = v; Invalidate(); }),
            new Div
            {
                Style = "display:flex;flex-direction:row;gap:8px;",
                Children =
                [
                    new Div { Style = "flex:1;", Children = [BuildField(AppLangResources.Get(AppLangResourceKind.SettingsSshFieldUser), "root", _user, v => { _user = v; Invalidate(); })] },
                    new Div { Style = "width:100px;", Children = [BuildField(AppLangResources.Get(AppLangResourceKind.SettingsSshFieldPort), "22", _port, v => { _port = v; Invalidate(); })] },
                ],
            },
            BuildField(AppLangResources.Get(AppLangResourceKind.SettingsSshFieldIdentityFile), "~/.ssh/id_ed25519", _identityFile, v => { _identityFile = v; Invalidate(); }),
            BuildField(AppLangResources.Get(AppLangResourceKind.SettingsSshFieldProxyJump), "bastion", _proxyJump, v => { _proxyJump = v; Invalidate(); }),
        };

        if (!string.IsNullOrWhiteSpace(_error))
        {
            children.Add(new Text(_error) { Style = "font-size:11.5px;color:var(--arc-danger);" });
        }

        children.Add(new Div
        {
            Style = "display:flex;flex-direction:row;justify-content:flex-end;gap:8px;margin-top:4px;",
            Children =
            [
                new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => OnCancel?.Invoke(),
                    Children = [new Text(AppLangResources.Get(AppLangResourceKind.Cancel))],
                },
                new ArcButton
                {
                    Variant = ButtonVariant.Primary,
                    Size = ControlSize.Small,
                    OnClick = _ => Submit(),
                    Children = [new Text(AppLangResources.Get(AppLangResourceKind.SettingsSshAddConfirm))],
                },
            ],
        });

        return new Div { Style = "display:flex;flex-direction:column;gap:8px;", Children = children };
    }

    private void Submit()
    {
        if (string.IsNullOrWhiteSpace(_alias) || string.IsNullOrWhiteSpace(_hostName))
        {
            _error = AppLangResources.Get(AppLangResourceKind.SettingsSshProblemRequired);
            Invalidate();
            return;
        }

        if (!int.TryParse(_port, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPort) || parsedPort is < 1 or > 65535)
        {
            _error = AppLangResources.Get(AppLangResourceKind.SettingsSshProblemPort);
            Invalidate();
            return;
        }

        OnSubmit?.Invoke(new AwSshHostDialogResult(
            _alias.Trim(),
            _hostName.Trim(),
            _user.Trim(),
            parsedPort,
            string.IsNullOrWhiteSpace(_identityFile) ? null : _identityFile.Trim(),
            string.IsNullOrWhiteSpace(_proxyJump) ? null : _proxyJump.Trim()));
    }

    private static Div BuildField(string label, string placeholder, string value, Action<string> onChange) =>
        new()
        {
            Style = "display:flex;flex-direction:column;gap:3px;",
            Children =
            [
                new Text(label) { Style = "font-size:11px;font-weight:600;color:var(--arc-text-muted);" },
                new UiInput
                {
                    Value = value,
                    Placeholder = placeholder,
                    Style = "padding:6px 9px;border-radius:6px;border:1px solid var(--arc-border);background-color:var(--arc-surface);color:var(--arc-foreground);",
                    OnInput = e => onChange(e.Value),
                },
            ],
        };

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
