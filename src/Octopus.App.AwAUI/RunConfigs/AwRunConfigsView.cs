using System.Collections.Specialized;
using System.ComponentModel;
using AwA.Arc;
using AwAUI.UI;
using Octopus.Core.Projects;
using ArcButton = AwA.Arc.Button;
using ArcInput = AwA.Arc.Input;
using Component = AwAUI.UI.Component;

namespace Octopus.App.AwAUI.RunConfigs;

/// <summary>
/// Arc-styled Run Configurations panel supporting start/stop execution, workspace/worktree scope switching,
/// team/env/secret badges, and inline add/edit forms.
/// </summary>
public sealed class AwRunConfigsView : Component
{
    private AwRunConfigsState? _subscribedState;

    public AwRunConfigsState State { get; set; } = new();

    protected override void OnMount()
    {
        SubscribeState(State);
    }

    protected override void OnUnmount()
    {
        UnsubscribeState();
    }

    protected override Node Build()
    {
        SubscribeState(State);

        var root = new Div
        {
            Attributes =
            {
                ["data-slot"] = "run-configs-view",
                ["data-mode"] = State.IsEditing ? "edit" : "list",
            },
            Style = "display: flex; flex-direction: column; width: 100%; height: 100%; padding: 8px; gap: 8px;",
            Children = { BuildHeader() },
        };

        if (State.Workspaces.Count > 0)
        {
            root.Children.Add(BuildWorkspacePills());
        }

        root.Children.Add(new ScrollArea
        {
            Orientation = ScrollOrientation.Vertical,
            ShowFadeMask = false,
            Class = "flex-1",
            Children = new NodeList
            {
                State.IsEditing ? BuildEditForm() : BuildListBody(),
            },
        });

        return root;
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwRunConfigsView)other;
        State = o.State;
        SubscribeState(State);
    }

    private Node BuildHeader()
    {
        var right = new Div
        {
            Style = "display: flex; flex-direction: row; align-items: center; gap: 4px;",
        };

        if (!State.IsEditing)
        {
            right.Children.Add(new ArcButton
            {
                Variant = ButtonVariant.Secondary,
                Size = ControlSize.Small,
                Disabled = !State.CanManage,
                OnClick = _ => State.StartAdd(),
                Rest = new AttributeDictionary { ["data-slot"] = "run-config-add-btn" },
                Children = new NodeList
                {
                    new Icon { Document = ArcIcons.Plus, Size = "12px" },
                    new Span { Style = "margin-left: 4px;", Children = { new Text("Add") } },
                },
            });
        }

        return new Div
        {
            Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between; gap: 8px;",
            Children =
            {
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 6px;",
                    Children =
                    {
                        new Icon { Document = ArcIcons.Play, Size = "14px" },
                        new Span
                        {
                            Style = "font-size: var(--arc-type-sm); font-weight: 600;",
                            Children = { new Text("Run Configurations") },
                        },
                    },
                },
                right,
            },
        };
    }

    private Node BuildWorkspacePills()
    {
        var row = new Div
        {
            Attributes = { ["data-slot"] = "run-config-workspaces" },
            Style = "display: flex; flex-direction: row; flex-wrap: wrap; gap: 4px;",
        };

        foreach (var ws in State.Workspaces)
        {
            var wsId = ws.Id;
            var isSelected = string.Equals(State.SelectedWorkspaceId, wsId, StringComparison.Ordinal);
            row.Children.Add(new ArcButton
            {
                Key = wsId,
                Variant = isSelected ? ButtonVariant.Primary : ButtonVariant.Secondary,
                Size = ControlSize.Small,
                OnClick = _ => State.SelectWorkspace(wsId),
                Children = new NodeList
                {
                    new Icon { Document = ws.IsWorktree ? ArcIcons.GitBranch : ArcIcons.Folder, Size = "11px" },
                    new Span { Style = "margin-left: 4px;", Children = { new Text(ws.Label) } },
                },
            });
        }

        return row;
    }

    private Node BuildListBody()
    {
        if (State.Configurations.Count == 0)
        {
            return new EmptyState
            {
                Icon = ArcIcons.Terminal,
                Title = "No run configurations",
                Description = "Add a command to build, test, or launch this workspace.",
                ActionLabel = "Add Configuration",
                OnAction = State.CanManage ? State.StartAdd : null,
            };
        }

        var list = new Div
        {
            Style = "display: flex; flex-direction: column; gap: 6px;",
        };

        foreach (var config in State.Configurations)
        {
            list.Children.Add(BuildConfigCard(config));
        }

        return list;
    }

    private Node BuildConfigCard(ProjectRunConfiguration config)
    {
        var configId = config.Id;
        var running = State.IsRunning(configId);
        var envCount = config.Env?.Count ?? 0;
        var secretCount = config.SecretEnvKeys?.Count ?? 0;

        var badges = new Div
        {
            Style = "display: flex; flex-direction: row; align-items: center; gap: 4px; flex-wrap: wrap;",
            Children =
            {
                new Span
                {
                    Style = "font-size: var(--arc-type-sm); font-weight: 600;",
                    Children = { new Text(config.Name) },
                },
            },
        };

        if (running)
        {
            badges.Children.Add(new Div
            {
                Attributes = { ["data-slot"] = "run-config-running-badge" },
                Children =
                {
                    new Badge
                    {
                        Variant = BadgeVariant.Success,
                        ShowDot = true,
                        Children = new NodeList { new Text("Running") },
                    },
                },
            });
        }

        if (config.IsTeamSourced)
        {
            badges.Children.Add(new Badge { Variant = BadgeVariant.Accent, Children = new NodeList { new Text("Team") } });
        }

        if (envCount > 0)
        {
            badges.Children.Add(new Badge { Variant = BadgeVariant.Secondary, Children = new NodeList { new Text($"{envCount} env") } });
        }

        if (secretCount > 0)
        {
            badges.Children.Add(new Badge { Variant = BadgeVariant.Outline, Children = new NodeList { new Text($"{secretCount} secret") } });
        }

        var actions = new Div
        {
            Style = "display: flex; flex-direction: row; align-items: center; gap: 2px; flex-shrink: 0;",
            Children =
            {
                new ArcButton
                {
                    Variant = running ? ButtonVariant.Danger : ButtonVariant.Primary,
                    Size = ControlSize.Small,
                    OnClick = _ => State.ToggleRun(configId),
                    Rest = new AttributeDictionary
                    {
                        ["data-slot"] = running ? "run-config-stop-btn" : "run-config-start-btn",
                        ["data-config-id"] = configId,
                    },
                    Children = new NodeList { new Icon { Document = running ? ArcIcons.Square : ArcIcons.Play, Size = "12px" } },
                },
                new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => State.StartEdit(configId),
                    Rest = new AttributeDictionary
                    {
                        ["data-slot"] = "run-config-edit-btn",
                        ["data-config-id"] = configId,
                    },
                    Children = new NodeList { new Icon { Document = ArcIcons.Pencil, Size = "12px" } },
                },
            },
        };

        if (!config.IsTeamSourced)
        {
            actions.Children.Add(new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => State.Delete(configId),
                Rest = new AttributeDictionary
                {
                    ["data-slot"] = "run-config-delete-btn",
                    ["data-config-id"] = configId,
                },
                Children = new NodeList { new Icon { Document = ArcIcons.Trash2, Size = "12px" } },
            });
        }

        return new Div
        {
            Key = configId,
            Attributes =
            {
                ["data-slot"] = "run-config-card",
                ["data-config-id"] = configId,
                ["data-running"] = running ? "true" : "false",
            },
            Children =
            {
                new Card
                {
                    Children = new NodeList
                    {
                        new Div
                        {
                            Style = "display: flex; flex-direction: column; gap: 4px; padding: 8px 10px;",
                            Children =
                            {
                                new Div
                                {
                                    Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between; gap: 8px;",
                                    Children = { badges, actions },
                                },
                                new Span
                                {
                                    Style = "font-family: var(--arc-font-mono); font-size: var(--arc-type-xs); color: var(--arc-text-secondary);",
                                    Children = { new Text(config.Command) },
                                },
                                new Span
                                {
                                    Style = "font-family: var(--arc-font-mono); font-size: 11px; color: var(--arc-text-muted);",
                                    Children = { new Text(State.ResolveWorkingDirectory(config.WorkingDirectory)) },
                                },
                            },
                        },
                    },
                },
            },
        };
    }

    private Node BuildEditForm()
    {
        var form = new Div
        {
            Attributes = { ["data-slot"] = "run-config-edit-form" },
            Style = "display: flex; flex-direction: column; gap: 8px;",
            Children =
            {
                new Span
                {
                    Style = "font-size: var(--arc-type-sm); font-weight: 600;",
                    Children = { new Text(State.EditingConfigId is null ? "Add Run Configuration" : "Edit Run Configuration") },
                },
                new ArcInput
                {
                    Size = ControlSize.Small,
                    Value = State.EditName,
                    Placeholder = "Name (e.g. Dev Server)",
                    ValueChanged = v => State.EditName = v,
                    Rest = new AttributeDictionary { ["data-slot"] = "run-config-name-input" },
                },
                new ArcInput
                {
                    Size = ControlSize.Small,
                    Value = State.EditCommand,
                    Placeholder = "Command (e.g. dotnet run)",
                    ValueChanged = v => State.EditCommand = v,
                    Rest = new AttributeDictionary { ["data-slot"] = "run-config-cmd-input" },
                },
                new ArcInput
                {
                    Size = ControlSize.Small,
                    Value = State.EditWorkingDirectory,
                    Placeholder = "Working directory (optional, relative to workspace)",
                    ValueChanged = v => State.EditWorkingDirectory = v,
                    Rest = new AttributeDictionary { ["data-slot"] = "run-config-cwd-input" },
                },
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between;",
                    Children =
                    {
                        new Span { Style = "font-size: var(--arc-type-xs); color: var(--arc-text-secondary);", Children = { new Text("Environment") } },
                        new Div
                        {
                            Style = "display: flex; flex-direction: row; gap: 4px;",
                            Children =
                            {
                                new ArcButton
                                {
                                    Variant = ButtonVariant.Ghost,
                                    Size = ControlSize.Small,
                                    OnClick = _ => State.AddEnvRow(isSecret: false),
                                    Children = new NodeList { new Text("+ Env") },
                                },
                                new ArcButton
                                {
                                    Variant = ButtonVariant.Ghost,
                                    Size = ControlSize.Small,
                                    OnClick = _ => State.AddEnvRow(isSecret: true),
                                    Children = new NodeList { new Text("+ Secret") },
                                },
                            },
                        },
                    },
                },
            },
        };

        for (var i = 0; i < State.EditEnvRows.Count; i++)
        {
            var row = State.EditEnvRows[i];
            form.Children.Add(new Div
            {
                Key = $"env-{i}",
                Style = "display: flex; flex-direction: row; align-items: center; gap: 4px;",
                Children =
                {
                    new ArcInput
                    {
                        Size = ControlSize.Small,
                        Value = row.Key,
                        Placeholder = "KEY",
                        ValueChanged = v => row.Key = v,
                    },
                    new ArcInput
                    {
                        Size = ControlSize.Small,
                        Value = row.Value,
                        InputType = row.IsSecret ? "password" : "text",
                        Placeholder = row.IsSecret ? "Secret" : "value",
                        ValueChanged = v => row.Value = v,
                    },
                    new ArcButton
                    {
                        Variant = ButtonVariant.Ghost,
                        Size = ControlSize.Small,
                        OnClick = _ =>
                        {
                            row.IsSecret = !row.IsSecret;
                            Invalidate();
                        },
                        Children = new NodeList { new Icon { Document = row.IsSecret ? ArcIcons.Lock : ArcIcons.LockOpen, Size = "12px" } },
                    },
                    new ArcButton
                    {
                        Variant = ButtonVariant.Ghost,
                        Size = ControlSize.Small,
                        OnClick = _ => State.RemoveEnvRow(row),
                        Children = new NodeList { new Icon { Document = ArcIcons.X, Size = "12px" } },
                    },
                },
            });
        }

        if (!string.IsNullOrWhiteSpace(State.EditorError))
        {
            form.Children.Add(new Alert
            {
                Tone = AlertTone.Danger,
                Description = State.EditorError,
            });
        }

        form.Children.Add(new Div
        {
            Style = "display: flex; flex-direction: row; justify-content: flex-end; gap: 6px; margin-top: 4px;",
            Children =
            {
                new ArcButton
                {
                    Variant = ButtonVariant.Secondary,
                    Size = ControlSize.Small,
                    OnClick = _ => State.CancelEdit(),
                    Children = new NodeList { new Text("Cancel") },
                },
                new ArcButton
                {
                    Variant = ButtonVariant.Primary,
                    Size = ControlSize.Small,
                    OnClick = _ => State.SaveEdit(),
                    Rest = new AttributeDictionary { ["data-slot"] = "run-config-save-btn" },
                    Children = new NodeList { new Text("Save") },
                },
            },
        });

        return form;
    }

    private void HandleStateChanged(object? sender, PropertyChangedEventArgs e) => Invalidate();

    private void HandleCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => Invalidate();

    private void SubscribeState(AwRunConfigsState target)
    {
        if (ReferenceEquals(_subscribedState, target))
        {
            return;
        }

        UnsubscribeState();
        _subscribedState = target;
        _subscribedState.PropertyChanged += HandleStateChanged;
        _subscribedState.Configurations.CollectionChanged += HandleCollectionChanged;
        _subscribedState.Workspaces.CollectionChanged += HandleCollectionChanged;
        _subscribedState.EditEnvRows.CollectionChanged += HandleCollectionChanged;
    }

    private void UnsubscribeState()
    {
        if (_subscribedState is null)
        {
            return;
        }

        _subscribedState.PropertyChanged -= HandleStateChanged;
        _subscribedState.Configurations.CollectionChanged -= HandleCollectionChanged;
        _subscribedState.Workspaces.CollectionChanged -= HandleCollectionChanged;
        _subscribedState.EditEnvRows.CollectionChanged -= HandleCollectionChanged;
        _subscribedState = null;
    }
}
