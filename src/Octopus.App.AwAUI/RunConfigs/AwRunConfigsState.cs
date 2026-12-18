using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.Core.Projects;

namespace Octopus.App.AwAUI.RunConfigs;

/// <summary>Selectable target workspace/worktree scope for <see cref="AwRunConfigsView"/>.</summary>
public sealed record AwRunConfigWorkspaceScope(string Id, string Label, string Path, bool IsWorktree = false);

/// <summary>Editable environment variable row in the <see cref="AwRunConfigsView"/> form.</summary>
public sealed partial class AwRunConfigEnvRow : ObservableObject
{
    public AwRunConfigEnvRow(string key = "", string value = "", bool isSecret = false)
    {
        Key = key;
        Value = value;
        IsSecret = isSecret;
    }

    [ObservableProperty]
    public partial string Key { get; set; }

    [ObservableProperty]
    public partial string Value { get; set; }

    [ObservableProperty]
    public partial bool IsSecret { get; set; }
}

/// <summary>
/// Stateful view-model backing <see cref="AwRunConfigsView"/>: manages <see cref="ProjectRunConfiguration"/>
/// entries, active running state (start/stop), worktree targeting, and inline add/edit form validation.
/// </summary>
public sealed partial class AwRunConfigsState : ObservableObject
{
    private readonly HashSet<string> _runningIds = new(StringComparer.Ordinal);

    public AwRunConfigsState(string? targetWorkspacePath = null)
    {
        TargetWorkspacePath = targetWorkspacePath ?? string.Empty;
    }

    public ObservableCollection<ProjectRunConfiguration> Configurations { get; } = [];

    public ObservableCollection<AwRunConfigWorkspaceScope> Workspaces { get; } = [];

    public ObservableCollection<AwRunConfigEnvRow> EditEnvRows { get; } = [];

    [ObservableProperty]
    public partial string TargetWorkspacePath { get; set; }

    [ObservableProperty]
    public partial string? SelectedWorkspaceId { get; set; }

    [ObservableProperty]
    public partial bool CanManage { get; set; } = true;

    [ObservableProperty]
    public partial bool IsEditing { get; private set; }

    [ObservableProperty]
    public partial string? EditingConfigId { get; private set; }

    [ObservableProperty]
    public partial string EditName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string EditCommand { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string EditWorkingDirectory { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? EditorError { get; private set; }

    public Action<ProjectRunConfiguration, string>? OnStartConfiguration { get; set; }

    public Action<ProjectRunConfiguration>? OnStopConfiguration { get; set; }

    public Action<ProjectRunConfiguration>? OnConfigurationSaved { get; set; }

    public Action<ProjectRunConfiguration>? OnConfigurationDeleted { get; set; }

    public bool IsRunning(string configId) => _runningIds.Contains(configId);

    public int RunningCount => _runningIds.Count;

    public void SelectWorkspace(string workspaceId)
    {
        var found = Workspaces.FirstOrDefault(w => string.Equals(w.Id, workspaceId, StringComparison.Ordinal));
        if (found is null)
        {
            return;
        }

        SelectedWorkspaceId = found.Id;
        TargetWorkspacePath = found.Path;
    }

    public bool Start(string configId)
    {
        var config = Find(configId);
        if (config is null)
        {
            return false;
        }

        _runningIds.Add(config.Id);
        var effectiveCwd = ResolveWorkingDirectory(config.WorkingDirectory);
        OnStartConfiguration?.Invoke(config, effectiveCwd);
        OnPropertyChanged(nameof(RunningCount));
        return true;
    }

    public bool Stop(string configId)
    {
        var config = Find(configId);
        if (config is null || !_runningIds.Remove(config.Id))
        {
            return false;
        }

        OnStopConfiguration?.Invoke(config);
        OnPropertyChanged(nameof(RunningCount));
        return true;
    }

    public bool ToggleRun(string configId) => IsRunning(configId) ? Stop(configId) : Start(configId);

    public void StartAdd()
    {
        EditingConfigId = null;
        EditName = string.Empty;
        EditCommand = string.Empty;
        EditWorkingDirectory = string.Empty;
        EditorError = null;
        EditEnvRows.Clear();
        IsEditing = true;
    }

    public void StartEdit(string configId)
    {
        var config = Find(configId);
        if (config is null)
        {
            return;
        }

        EditingConfigId = config.Id;
        EditName = config.Name;
        EditCommand = config.Command;
        EditWorkingDirectory = config.WorkingDirectory ?? string.Empty;
        EditorError = null;
        EditEnvRows.Clear();

        var secretSet = new HashSet<string>(config.SecretEnvKeys ?? [], StringComparer.Ordinal);
        if (config.Env is not null)
        {
            foreach (var (key, value) in config.Env)
            {
                EditEnvRows.Add(new AwRunConfigEnvRow(key, value, secretSet.Contains(key)));
            }
        }

        foreach (var secretKey in secretSet)
        {
            if (config.Env is null || !config.Env.ContainsKey(secretKey))
            {
                EditEnvRows.Add(new AwRunConfigEnvRow(secretKey, string.Empty, isSecret: true));
            }
        }

        IsEditing = true;
    }

    public void AddEnvRow(bool isSecret = false)
    {
        EditEnvRows.Add(new AwRunConfigEnvRow(isSecret: isSecret));
        OnPropertyChanged(nameof(EditEnvRows));
    }

    public void RemoveEnvRow(AwRunConfigEnvRow row)
    {
        if (EditEnvRows.Remove(row))
        {
            OnPropertyChanged(nameof(EditEnvRows));
        }
    }

    public bool SaveEdit()
    {
        var name = EditName.Trim();
        var command = EditCommand.Trim();
        if (name.Length == 0)
        {
            EditorError = "Configuration name is required.";
            return false;
        }

        if (command.Length == 0)
        {
            EditorError = "Command is required.";
            return false;
        }

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        var secrets = new List<string>();
        foreach (var row in EditEnvRows)
        {
            var key = row.Key.Trim();
            if (key.Length == 0)
            {
                continue;
            }

            if (row.IsSecret)
            {
                secrets.Add(key);
            }
            else
            {
                env[key] = row.Value;
            }
        }

        ProjectRunConfiguration target;
        if (EditingConfigId is { } existingId && Find(existingId) is { } existing)
        {
            existing.Name = name;
            existing.Command = command;
            existing.WorkingDirectory = string.IsNullOrWhiteSpace(EditWorkingDirectory) ? null : EditWorkingDirectory.Trim();
            existing.Env = env;
            existing.SecretEnvKeys = secrets;
            target = existing;
        }
        else
        {
            target = new ProjectRunConfiguration
            {
                Id = Guid.NewGuid().ToString("N")[..8],
                Name = name,
                Command = command,
                WorkingDirectory = string.IsNullOrWhiteSpace(EditWorkingDirectory) ? null : EditWorkingDirectory.Trim(),
                Env = env,
                SecretEnvKeys = secrets,
            };
            Configurations.Add(target);
        }

        IsEditing = false;
        EditingConfigId = null;
        EditorError = null;
        OnConfigurationSaved?.Invoke(target);
        OnPropertyChanged(nameof(Configurations));
        return true;
    }

    public void CancelEdit()
    {
        IsEditing = false;
        EditingConfigId = null;
        EditorError = null;
    }

    public bool Delete(string configId)
    {
        var config = Find(configId);
        if (config is null || config.IsTeamSourced)
        {
            return false;
        }

        _runningIds.Remove(config.Id);
        Configurations.Remove(config);
        OnConfigurationDeleted?.Invoke(config);
        OnPropertyChanged(nameof(Configurations));
        return true;
    }

    public string ResolveWorkingDirectory(string? relativeOrAbsolute)
    {
        if (string.IsNullOrWhiteSpace(relativeOrAbsolute))
        {
            return TargetWorkspacePath;
        }

        if (Path.IsPathRooted(relativeOrAbsolute) || string.IsNullOrWhiteSpace(TargetWorkspacePath))
        {
            return relativeOrAbsolute;
        }

        return Path.GetFullPath(Path.Combine(TargetWorkspacePath, relativeOrAbsolute));
    }

    private ProjectRunConfiguration? Find(string configId) =>
        Configurations.FirstOrDefault(c => string.Equals(c.Id, configId, StringComparison.Ordinal));
}
