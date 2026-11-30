namespace Octopus.Plugins.Runtime;

public sealed record PluginProjectInfo(
    string Id,
    string Name,
    string Path,
    string? Color,
    string DeviceKey = "local",
    string LocationKind = "local",
    string? SshHost = null,
    string? RemoteHost = null,
    /// <summary>Directories of the project's branch workspaces; a session running in one belongs to the project.</summary>
    IReadOnlyList<string>? WorkspacePaths = null);

/// <summary>The projects as plugins see them; implemented by the app (the plugin layer does not know its project service).</summary>
public interface IPluginProjectContext
{
    PluginProjectInfo? Current { get; }
    IReadOnlyList<PluginProjectInfo> All { get; }
    event EventHandler? CurrentChanged;
}

/// <summary>No projects: for tests and for running plugins without the app.</summary>
public sealed class NoProjects : IPluginProjectContext
{
    public PluginProjectInfo? Current => null;
    public IReadOnlyList<PluginProjectInfo> All => [];
    public event EventHandler? CurrentChanged { add { } remove { } }
}
