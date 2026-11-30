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
        if (command.UnsetEnvironment is { Count: > 0 } unsets)
        {
            // Remove from the parent PTY environment AND unset/re-export inside the interactive login shell so ~/.zshrc
            // or $PROFILE cannot re-inject API keys or overwrite the isolated account directory variable.
            var filtered = new Dictionary<string, string>(
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var (k, v) in builtEnv) filtered[k] = v;
            foreach (var name in unsets)
            {
                if (!command.Environment.ContainsKey(name))
                {
                    filtered.Remove(name);
                }
            }
            builtEnv = filtered;
            var shellSetEnv = FilterCommandLineSafeEnvironment(command.Environment);
            commandLine = commandBuilder.WrapEnvironment(commandLine, shell.Kind, unsets, shellSetEnv);
        }
        // Re-apply the target folder inside the login/interactive shell so /etc/profile (Git Bash), $PROFILE
        // (PowerShell), ~/.bashrc / ~/.zshrc, or packaged shell launchers cannot leave the agent in C:\Users\...
        commandLine = commandBuilder.WrapWorkingDirectory(commandLine, shell.Kind, resolvedDirectory);
        return new LaunchSpec(
            shell.Path,
            shells.GetCommandArguments(shell, commandLine),
            resolvedDirectory,
            builtEnv);
    }

    /// <inheritdoc />
    public bool SupportsConditionalAgentLaunch(string? shellPath = null) =>
        !OperatingSystem.IsWindows() && ResolveShell(shellPath).Kind == ShellKind.Posix;

    /// <inheritdoc />
    public LaunchSpec PlanConditionalAgent(
        AgentCommand attachedCommand,
        AgentCommand detachedCommand,
        string expectedExecutablePath,
        IReadOnlyList<string> detachedUnsetVariables,
        string? workingDirectory,
        string? shellPath = null)
    {
        var shell = ResolveShell(shellPath);
        if (OperatingSystem.IsWindows() || shell.Kind != ShellKind.Posix || string.IsNullOrWhiteSpace(expectedExecutablePath))
        {
            return PlanAgent(detachedCommand, workingDirectory, shellPath);
        }

        var resolvedDirectory = ResolveDirectory(workingDirectory);
        var builtEnv = environment.Build(attachedCommand.Environment);
        var commandLine = BuildPosixConditionalInvocation(
            attachedCommand,
            detachedCommand,
            expectedExecutablePath,
            detachedUnsetVariables);

        if (attachedCommand.UnsetEnvironment is { Count: > 0 } unsets)
        {
            var filtered = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (k, v) in builtEnv) filtered[k] = v;
            foreach (var name in unsets)
            {
                if (!attachedCommand.Environment.ContainsKey(name))
                {
                    filtered.Remove(name);
                }
            }
            builtEnv = filtered;
            var shellSetEnv = FilterCommandLineSafeEnvironment(attachedCommand.Environment);
            commandLine = commandBuilder.WrapEnvironment(commandLine, shell.Kind, unsets, shellSetEnv);
        }

        commandLine = commandBuilder.WrapWorkingDirectory(commandLine, shell.Kind, resolvedDirectory);
        return new LaunchSpec(
            shell.Path,
            shells.GetCommandArguments(shell, commandLine),
            resolvedDirectory,
            builtEnv);
    }

    private string BuildPosixConditionalInvocation(
        AgentCommand attachedCommand,
        AgentCommand detachedCommand,
        string expectedExecutablePath,
        IReadOnlyList<string> detachedUnsetVariables)
    {
        // Evaluate what the bare command actually selects AFTER login startup, cd, and environment wrapping, inside
        // the exact same interactive login shell. Reject aliases (start with "alias "), functions/builtins (no '/'),
        // non-files, non-executables, and any file whose inode/device differs from the scanned binary.
        var exeLiteral = commandBuilder.Quote(detachedCommand.Executable, ShellKind.Posix);
        var expectedLiteral = commandBuilder.Quote(expectedExecutablePath, ShellKind.Posix);
        // Use `\command --` in the verified match branch so even a syntactic alias for the bare name cannot cause a
        // parse error in the untaken branch; keep the detached branch unmodified so aliases/functions run normally.
        var attachedExec = "\\command -- " + commandBuilder.Build(attachedCommand.Executable, attachedCommand.Arguments, ShellKind.Posix);
        var detachedExec = commandBuilder.Build(detachedCommand.Executable, detachedCommand.Arguments, ShellKind.Posix);

        var unsetNames = new List<string> { "_oct_p" };
        foreach (var name in detachedUnsetVariables)
        {
            if (IsValidPosixEnvName(name) && !unsetNames.Contains(name, StringComparer.Ordinal))
            {
                unsetNames.Add(name);
            }
        }
        var detachedUnset = "unset " + string.Join(' ', unsetNames) + "; ";

        return $"_oct_p=$(\\command -v -- {exeLiteral} 2>/dev/null || true); "
            + "case \"$_oct_p\" in alias\\ *) _oct_p='' ;; */*) ;; *) _oct_p='' ;; esac; "
            + $"if [ -n \"$_oct_p\" ] && [ -f \"$_oct_p\" ] && [ -x \"$_oct_p\" ] && [ \"$_oct_p\" -ef {expectedLiteral} ]; then "
            + $"unset _oct_p; {attachedExec}; "
            + $"else {detachedUnset}{detachedExec}; fi";
    }

    private static bool IsValidPosixEnvName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        if (!(name[0] is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or '_')) return false;
        for (var i = 1; i < name.Length; i++)
        {
            if (!(name[i] is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_')) return false;
        }
        return true;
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
