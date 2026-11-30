using Octopus.Core.Agents;
using Octopus.Core.Terminals;
using Octopus.Platform;

namespace Octopus.Terminal;

/// <summary>Plans shell and agent launches from the platform services. Pure: it starts nothing.</summary>
public sealed class TerminalLaunchPlanner(
    IShellResolver shells,
    IShellCommandBuilder commandBuilder,
    ITerminalEnvironment environment,
    IExecutableLocator? locator = null) : ITerminalLaunchPlanner
{
    /// <inheritdoc />
    public LaunchSpec PlanShell(string? workingDirectory, string? shellPath = null) =>
        PlanShell(workingDirectory, shellPath, enableShellIntegration: false, scriptRoot: null);

    /// <inheritdoc />
    public LaunchSpec PlanShell(string? workingDirectory, string? shellPath, bool enableShellIntegration, string? scriptRoot)
    {
        var shell = ResolveShell(shellPath);
        var resolvedDirectory = ResolveDirectory(workingDirectory);
        var spec = new LaunchSpec(
            shell.Path,
            shells.GetInteractiveArguments(shell, resolvedDirectory),
            resolvedDirectory,
            environment.Build());
        if (enableShellIntegration && !string.IsNullOrWhiteSpace(scriptRoot))
        {
            spec = ShellIntegration.ShellIntegrationPlanner.Enrich(shell, spec, scriptRoot);
        }
        return spec;
    }

    /// <inheritdoc />
    public LaunchSpec PlanAgent(AgentCommand command, string? workingDirectory, string? shellPath = null)
    {
        var shell = ResolveShell(shellPath);
        var resolvedDirectory = ResolveDirectory(workingDirectory);
        var commandLine = commandBuilder.Build(command.Executable, command.Arguments, shell.Kind);
        var builtEnv = environment.Build(command.Environment);
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var unsets = new List<string>(command.UnsetEnvironment ?? []);
        var shellSetEnv = new Dictionary<string, string>(comparer);
        string? launchedAccountDirectory = null;

        var defaultAccountUnset = false;
        if (command.DefaultAccountEnvironment is { Length: > 0 } defaultEnv
            && command.DefaultAccountDirectory is { Length: > 0 } defaultDirectory)
        {
            var serviceUnset = command.UnsetEnvironment?.Contains(defaultEnv, comparer) == true;
            if (serviceUnset || !TryGetNonBlank(builtEnv, defaultEnv, comparer, out _))
            {
                // Claude reads ~/.claude.json only while CLAUDE_CONFIG_DIR is unset. When the inherited environment
                // has no value (absent or blank) the default account needs it unset after startup files run as well;
                // exporting ~/.claude would redirect authentication to ~/.claude/.claude.json.
                if (!unsets.Contains(defaultEnv, comparer))
                {
                    unsets.Add(defaultEnv);
                }
                defaultAccountUnset = true;
                launchedAccountDirectory = defaultDirectory;
            }
            else
            {
                TryGetNonBlank(builtEnv, defaultEnv, comparer, out launchedAccountDirectory);
            }
        }

        if (unsets.Count > 0)
        {
            // Remove from the parent PTY environment AND unset/re-export inside the interactive login shell so ~/.zshrc
            // or $PROFILE cannot re-inject API keys or overwrite the isolated account directory variable.
            var filtered = new Dictionary<string, string>(comparer);
            foreach (var (k, v) in builtEnv) filtered[k] = v;
            foreach (var name in unsets)
            {
                var resetDefaultAccount = defaultAccountUnset && comparer.Equals(name, command.DefaultAccountEnvironment);
                if (!resetDefaultAccount && command.Environment.ContainsKey(name))
                {
                    continue;
                }
                filtered.Remove(name);
            }
            builtEnv = filtered;
            foreach (var (k, v) in FilterCommandLineSafeEnvironment(command.Environment))
            {
                if (defaultAccountUnset && comparer.Equals(k, command.DefaultAccountEnvironment))
                {
                    continue;
                }
                shellSetEnv[k] = v;
            }
        }
        if (command.ForceEnvironment is { Count: > 0 } forced)
        {
            // An explicit account directory is re-exported after startup files so a shell profile cannot replace it.
            // When the inherited environment has no value (absent, empty or whitespace), the compiler supplies the
            // selected account directory and this plan records the value that the shell command actually establishes.
            foreach (var name in forced)
            {
                if (defaultAccountUnset && comparer.Equals(name, command.DefaultAccountEnvironment))
                {
                    continue;
                }
                string? value = null;
                if (TryGetNonBlank(builtEnv, name, comparer, out var built))
                {
                    value = built;
                }
                else if (command.ForceEnvironmentValues is { } values
                    && TryGetNonBlank(values, name, comparer, out var forcedValue))
                {
                    value = forcedValue;
                    launchedAccountDirectory = forcedValue;
                }
                if (value is not null)
                {
                    shellSetEnv[name] = value;
                }
            }
        }
        if (unsets.Count > 0 || shellSetEnv.Count > 0)
        {
            commandLine = commandBuilder.WrapEnvironment(
                commandLine,
                shell.Kind,
                unsets.Count > 0 ? unsets : null,
                shellSetEnv.Count > 0 ? shellSetEnv : null);
        }
        // Re-apply the target folder inside the login/interactive shell so /etc/profile (Git Bash), $PROFILE
        // (PowerShell), ~/.bashrc / ~/.zshrc, or packaged shell launchers cannot leave the agent in C:\Users\...
        commandLine = commandBuilder.WrapWorkingDirectory(commandLine, shell.Kind, resolvedDirectory);
        return new LaunchSpec(
            shell.Path,
            shells.GetCommandArguments(shell, commandLine),
            resolvedDirectory,
            builtEnv,
            AccountDirectory: launchedAccountDirectory);
    }

    private static bool TryGetNonBlank(
        IReadOnlyDictionary<string, string> environment,
        string name,
        StringComparer comparer,
        out string value)
    {
        if (environment.TryGetValue(name, out value!) && !string.IsNullOrWhiteSpace(value))
        {
            return true;
        }
        if (!ReferenceEquals(comparer, StringComparer.Ordinal))
        {
            foreach (var (key, candidate) in environment)
            {
                if (comparer.Equals(key, name))
                {
                    value = candidate;
                    return !string.IsNullOrWhiteSpace(candidate);
                }
            }
        }
        value = "";
        return false;
    }

    /// <inheritdoc />
    public LaunchSpec PlanRemoteShell(string host, string? remoteDirectory, string? shellPath = null, IReadOnlyList<string>? sshOptions = null)
    {
        // ssh is started directly, with its arguments as they are: no shell in between, so no quoting for the shell's dialect.
        var options = sshOptions ?? [];
        var built = environment.Build();
        var ssh = FindSsh(built);
        return new LaunchSpec(
            ssh,
            [.. options, "-t", "--", host, RemoteShellCommand(remoteDirectory)],
            ResolveDirectory(null),
            built);
    }

    /// <inheritdoc />
    public LaunchSpec PlanMoshShell(string host, string? remoteDirectory)
    {
        // mosh quotes each word of the command for the host, so the script goes as one argument to sh.
        var built = environment.Build();
        return new LaunchSpec(
            FindProgram("mosh", built),
            ["--", host, "sh", "-c", RemoteShellCommand(remoteDirectory)],
            ResolveDirectory(null),
            built);
    }

    /// <inheritdoc />
    public LaunchSpec PlanTelnet(string host, int? port)
    {
        var built = environment.Build();
        return new LaunchSpec(
            FindProgram("telnet", built),
            port is { } number ? [host, number.ToString(System.Globalization.CultureInfo.InvariantCulture)] : [host],
            ResolveDirectory(null),
            built);
    }

    /// <summary>The ssh program: the one on the terminal's PATH when it can be found, otherwise "ssh" for the system to find.</summary>
    private string FindSsh(IReadOnlyDictionary<string, string> built) => FindProgram("ssh", built);

    private string FindProgram(string name, IReadOnlyDictionary<string, string> built)
    {
        var path = built.TryGetValue("PATH", out var value) ? value : null;
        return locator?.FindAll(name, path).FirstOrDefault() ?? name;
    }

    /// <summary>
    /// What ssh runs on the host: enter the folder, or say that it is missing and stay in the login folder, then start the
    /// login shell. Written for POSIX-style shells, which is what hosts run in practice.
    /// </summary>
    internal static string RemoteShellCommand(string? directory)
    {
        var enter = string.IsNullOrWhiteSpace(directory)
            ? ""
            : "cd -- " + RemotePath(directory.Trim()) + " || printf '%s\\n' 'Octopus: this folder is not on the host; the login folder is open instead.'; ";
        return enter + "exec $SHELL -l";
    }

    /// <summary>A path on the host: <c>~</c> stays for the host's shell to expand, the rest is quoted so nothing in it is read as shell syntax.</summary>
    private static string RemotePath(string path) =>
        path == "~" ? "~"
        : path.StartsWith("~/", StringComparison.Ordinal) ? "~/" + PosixQuote(path[2..])
        : PosixQuote(path);

    private static string PosixQuote(string text) => "'" + text.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    internal static IReadOnlyDictionary<string, string> FilterCommandLineSafeEnvironment(
        IReadOnlyDictionary<string, string> environment,
        StringComparer? comparer = null)
    {
        var hasSecret = false;
        foreach (var key in environment.Keys)
        {
            if (IsProcessOnlySecretVariable(key))
            {
                hasSecret = true;
                break;
            }
        }
        if (!hasSecret)
        {
            return environment;
        }
        var effectiveComparer = comparer
            ?? (OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var filtered = new Dictionary<string, string>(effectiveComparer);
        foreach (var (key, value) in environment)
        {
            if (!IsProcessOnlySecretVariable(key))
            {
                filtered[key] = value;
            }
        }
        return filtered;
    }

    private static bool IsProcessOnlySecretVariable(string name) =>
        string.Equals(name, "OCTOPUS_COLLAB_TOKEN", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "OCTOPUS_SIGNAL_TOKEN", StringComparison.OrdinalIgnoreCase);

    private ShellInfo ResolveShell(string? shellPath) =>
        (string.IsNullOrWhiteSpace(shellPath) ? null : shells.Describe(shellPath)) ?? shells.GetDefaultShell();

    private static string ResolveDirectory(string? directory) =>
        !string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory)
            ? Path.GetFullPath(directory)
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
}
