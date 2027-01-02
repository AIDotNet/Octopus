using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Octopus.Core.Sandboxes;
using Octopus.Core.Terminals;
using Octopus.Platform;
using Octopus.Terminal;

namespace Octopus.Sandbox.Providers.WslContainer;

/// <summary>Result of invoking a <c>wslc.exe</c> CLI subcommand.</summary>
internal sealed record WslCliResult(int ExitCode, string StdOut, string StdErr, bool NotFound = false);

/// <summary>
/// Windows native WSL Containers (<c>wslc.exe</c>) sandbox provider.
/// Manages isolated Linux containers on Windows without requiring Docker Desktop, supporting
/// bind mounts (including CJK and spaces), loopback port forwarding, Dockerfile builds,
/// interactive PTY sessions via <c>wslc exec -i -t</c>, and non-TTY stdio via <c>wslc exec -i</c>.
/// </summary>
public sealed partial class WslContainerSandboxProvider : ISandboxProvider
{
    private const string DefaultBinaryName = "wslc.exe";
    private static readonly Version MinimumSupportedVersion = new(2, 9, 3);

    private readonly ITerminalConnectionFactory _ptyFactory;
    private readonly Func<string, IReadOnlyList<string>, CancellationToken, Task<WslCliResult>> _runCliAsync;
    private readonly Func<bool> _isWindows;

    public WslContainerSandboxProvider(ITerminalConnectionFactory ptyFactory)
        : this(ptyFactory, RunProcessCliAsync, OperatingSystem.IsWindows)
    {
    }

    internal WslContainerSandboxProvider(
        ITerminalConnectionFactory ptyFactory,
        Func<string, IReadOnlyList<string>, CancellationToken, Task<WslCliResult>> runCliAsync,
        Func<bool> isWindows)
    {
        _ptyFactory = ptyFactory;
        _runCliAsync = runCliAsync;
        _isWindows = isWindows;
    }

    public SandboxProviderKind Kind => SandboxProviderKind.WslContainer;

    public SandboxProviderCapabilities Capabilities => SandboxProviderCapabilities.For(Kind);

    public async Task<SandboxDetectionResult> DetectAsync(
        string? endpointOverride = null,
        string? apiKey = null,
        string? sshHost = null,
        CancellationToken cancellationToken = default)
    {
        if (!_isWindows())
        {
            return new SandboxDetectionResult(
                Kind,
                Available: false,
                Detail: "WSL Containers (wslc.exe) is only available on Windows.");
        }

        var binary = ResolveBinary(endpointOverride);
        var versionRes = await _runCliAsync(binary, ["version"], cancellationToken).ConfigureAwait(false);
        if (versionRes.NotFound)
        {
            return new SandboxDetectionResult(
                Kind,
                Available: false,
                Endpoint: binary,
                Detail: "wslc.exe was not found. Install or update WSL (wsl --update) to version 2.9.3+ with WSL Containers enabled.");
        }

        if (versionRes.ExitCode != 0)
        {
            var fallbackVersion = await _runCliAsync(binary, ["--version"], cancellationToken).ConfigureAwait(false);
            if (fallbackVersion.NotFound)
            {
                return new SandboxDetectionResult(
                    Kind,
                    Available: false,
                    Endpoint: binary,
                    Detail: "wslc.exe was not found. Install or update WSL (wsl --update) to version 2.9.3+ with WSL Containers enabled.");
            }
            if (fallbackVersion.ExitCode == 0)
            {
                versionRes = fallbackVersion;
            }
        }

        var versionText = CombineNonEmpty(versionRes.StdOut, versionRes.StdErr);
        var parsedVersion = TryParseVersion(versionText);
        if (versionRes.ExitCode != 0 && parsedVersion is null)
        {
            var reason = string.IsNullOrWhiteSpace(versionText) ? "wslc.exe returned an error" : versionText;
            return new SandboxDetectionResult(
                Kind,
                Available: false,
                Endpoint: binary,
                Detail: $"Failed to query wslc.exe version ({reason}). Run 'wsl --update' to verify your WSL installation.");
        }

        var displayVersion = parsedVersion?.ToString() ?? FirstLine(versionText);
        if (parsedVersion is not null && parsedVersion < MinimumSupportedVersion)
        {
            return new SandboxDetectionResult(
                Kind,
                Available: false,
                Version: displayVersion,
                Endpoint: binary,
                Detail: $"WSL Containers version {displayVersion} is not supported (requires {MinimumSupportedVersion}+). Run 'wsl --update' to upgrade.");
        }

        var infoRes = await _runCliAsync(binary, ["info"], cancellationToken).ConfigureAwait(false);
        if (infoRes.ExitCode != 0 && LooksLikeUnknownCommand(infoRes.StdErr, infoRes.StdOut))
        {
            infoRes = await _runCliAsync(binary, ["system", "info"], cancellationToken).ConfigureAwait(false);
        }

        if (infoRes.ExitCode != 0)
        {
            var reason = FirstLine(CombineNonEmpty(infoRes.StdErr, infoRes.StdOut));
            var detail = string.IsNullOrWhiteSpace(reason)
                ? "WSL Containers runtime is unavailable. Ensure WSL is running and your user has permission to access wslc."
                : $"WSL Containers runtime is unavailable ({reason}). Ensure WSL is running and your user has permission to access wslc.";
            return new SandboxDetectionResult(
                Kind,
                Available: false,
                Version: displayVersion,
                Endpoint: binary,
                Detail: detail);
        }

        return new SandboxDetectionResult(
            Kind,
            Available: true,
            Version: displayVersion,
            Endpoint: binary);
    }

    public async Task<SandboxInstanceInfo> EnsureInstanceAsync(
        SandboxInstanceSpec spec,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        if (!_isWindows())
        {
            throw new PlatformNotSupportedException("WSL Containers (wslc.exe) is only supported on Windows.");
        }

        var binary = ResolveBinary(spec.Profile.Endpoint);
        var name = !string.IsNullOrWhiteSpace(spec.ExistingInstanceId) ? spec.ExistingInstanceId : spec.InstanceName;

        var existing = await InspectContainerAsync(binary, name, spec.ContainerWorkdir, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            if (existing.State == SandboxInstanceState.Running)
            {
                return existing;
            }

            onProgress?.Invoke($"Starting WSL Container {name}...");
            var start = await _runCliAsync(binary, ["start", name], cancellationToken).ConfigureAwait(false);
            if (start.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"WSL Container start failed: {CombineNonEmpty(start.StdErr, start.StdOut)}");
            }

            return await InspectContainerAsync(binary, name, spec.ContainerWorkdir, cancellationToken).ConfigureAwait(false)
                ?? existing with { State = SandboxInstanceState.Running };
        }

        var args = BuildRunArguments(name, spec);
        onProgress?.Invoke($"Creating WSL Container ({spec.Image})...");
        var run = await _runCliAsync(binary, args, cancellationToken).ConfigureAwait(false);
        if (run.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"WSL Container start failed: {CombineNonEmpty(run.StdErr, run.StdOut)}");
        }

        if (spec.InitCommands is { Count: > 0 })
        {
            foreach (var cmd in spec.InitCommands)
            {
                onProgress?.Invoke($"Running init command: {cmd}");
                var initRes = await _runCliAsync(
                    binary,
                    ["exec", "-w", spec.ContainerWorkdir, name, spec.Shell, "-lc", cmd],
                    cancellationToken).ConfigureAwait(false);
                if (initRes.ExitCode != 0)
                {
                    throw new InvalidOperationException(
                        $"WSL Container init command failed (exit {initRes.ExitCode}): {CombineNonEmpty(initRes.StdErr, initRes.StdOut)}");
                }
            }
        }

        var inspected = await InspectContainerAsync(binary, name, spec.ContainerWorkdir, cancellationToken).ConfigureAwait(false);
        if (inspected is not null)
        {
            return inspected;
        }

        var fallbackPorts = spec.ExposedPorts
            .Where(static p => p is >= 1 and <= 65535)
            .Distinct()
            .Select(static p => new SandboxPortMapping { ContainerPort = p, HostPort = p })
            .ToList();
        return new SandboxInstanceInfo(name, Kind, SandboxInstanceState.Running, fallbackPorts, spec.ContainerWorkdir, BuildManagedLabels(spec));
    }

    public async Task<SandboxInstanceInfo?> InspectInstanceAsync(
        SandboxProfile profile,
        string instanceId,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        if (!_isWindows() || string.IsNullOrWhiteSpace(instanceId))
        {
            return null;
        }

        return await InspectContainerAsync(
            ResolveBinary(profile.Endpoint),
            instanceId,
            profile.MountPolicy.ContainerWorkdir,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task StopInstanceAsync(
        SandboxProfile profile,
        string instanceId,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        if (!_isWindows() || string.IsNullOrWhiteSpace(instanceId))
        {
            return;
        }

        var res = await _runCliAsync(ResolveBinary(profile.Endpoint), ["stop", instanceId], cancellationToken).ConfigureAwait(false);
        if (res.ExitCode != 0 && !LooksLikeNotFoundOrAlreadyStopped(res.StdErr, res.StdOut))
        {
            throw new InvalidOperationException(
                $"WSL Container stop failed: {CombineNonEmpty(res.StdErr, res.StdOut)}");
        }
    }

    public async Task DestroyInstanceAsync(
        SandboxProfile profile,
        string instanceId,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        if (!_isWindows() || string.IsNullOrWhiteSpace(instanceId))
        {
            return;
        }

        var binary = ResolveBinary(profile.Endpoint);

        // Guard against accidentally removing user-created containers when labels are present.
        var existing = await InspectContainerAsync(binary, instanceId, profile.MountPolicy.ContainerWorkdir, cancellationToken)
            .ConfigureAwait(false);
        if (existing is { Labels.Count: > 0 } && !IsManagedByOctopus(existing.Labels))
        {
            throw new InvalidOperationException(
                $"Refusing to remove WSL Container '{instanceId}' because it is not managed by Octopus.");
        }

        _ = await _runCliAsync(binary, ["stop", instanceId], cancellationToken).ConfigureAwait(false);
        // Never pass -v / --volumes so host source files and user volumes remain untouched.
        var rm = await _runCliAsync(binary, ["rm", instanceId], cancellationToken).ConfigureAwait(false);
        if (rm.ExitCode != 0 && !LooksLikeNotFoundOrAlreadyStopped(rm.StdErr, rm.StdOut))
        {
            throw new InvalidOperationException(
                $"WSL Container remove failed: {CombineNonEmpty(rm.StdErr, rm.StdOut)}");
        }
    }

    public async Task<IReadOnlyList<SandboxInstanceInfo>> ListManagedInstancesAsync(
        SandboxProfile profile,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        if (!_isWindows())
        {
            return [];
        }

        var binary = ResolveBinary(profile.Endpoint);
        var res = await _runCliAsync(binary, ["list", "--all", "--format", "json"], cancellationToken).ConfigureAwait(false);
        if (res.ExitCode != 0)
        {
            res = await _runCliAsync(binary, ["container", "list", "--all", "--format", "json"], cancellationToken).ConfigureAwait(false);
        }

        if (res.ExitCode != 0 || string.IsNullOrWhiteSpace(res.StdOut))
        {
            return [];
        }

        return ParseManagedListOutput(res.StdOut, profile.MountPolicy.ContainerWorkdir);
    }

    public Task<ITerminalConnection> AttachTerminalAsync(
        SandboxProfile profile,
        string instanceId,
        SandboxExecSpec exec,
        int columns,
        int rows,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        if (!_isWindows())
        {
            throw new PlatformNotSupportedException("WSL Containers (wslc.exe) is only supported on Windows.");
        }

        var binary = ResolveBinary(profile.Endpoint);
        var args = BuildExecArguments(instanceId, exec, allocateTty: true);
        var launch = new LaunchSpec(binary, args, null, new Dictionary<string, string>(StringComparer.Ordinal));
        return Task.FromResult(_ptyFactory.Start(launch, columns, rows));
    }

    public Task<ISandboxStdioConnection> AttachStdioAsync(
        SandboxProfile profile,
        string instanceId,
        SandboxExecSpec exec,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        if (!_isWindows())
        {
            throw new PlatformNotSupportedException("WSL Containers (wslc.exe) is only supported on Windows.");
        }

        var binary = ResolveBinary(profile.Endpoint);
        var args = BuildExecArguments(instanceId, exec, allocateTty: false);
        var psi = new ProcessStartInfo
        {
            FileName = binary,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        var process = new Process { StartInfo = psi };
        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException($"Failed to start '{binary}' for exec.");
        }

        return Task.FromResult<ISandboxStdioConnection>(new WslContainerStdioConnection(process));
    }

    public async Task<string> GetLogsAsync(
        SandboxProfile profile,
        string instanceId,
        int tailLines = 200,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        if (!_isWindows() || string.IsNullOrWhiteSpace(instanceId))
        {
            return "";
        }

        var binary = ResolveBinary(profile.Endpoint);
        var res = await _runCliAsync(
            binary,
            ["logs", "--tail", Math.Max(1, tailLines).ToString(CultureInfo.InvariantCulture), instanceId],
            cancellationToken).ConfigureAwait(false);
        if (res.ExitCode != 0 && LooksLikeUnknownFlag(res.StdErr, res.StdOut))
        {
            res = await _runCliAsync(binary, ["logs", instanceId], cancellationToken).ConfigureAwait(false);
        }

        return CombineNonEmpty(res.StdOut, res.StdErr);
    }

    public async Task BuildImageAsync(
        SandboxProfile profile,
        string contextDirectory,
        string dockerfileRelativePath,
        string imageTag,
        IReadOnlyDictionary<string, string>? buildArgs = null,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        if (!_isWindows())
        {
            throw new PlatformNotSupportedException("WSL Containers (wslc.exe) is only supported on Windows.");
        }

        var binary = ResolveBinary(profile.Endpoint);
        var args = BuildImageArguments(contextDirectory, dockerfileRelativePath, imageTag, buildArgs);
        onProgress?.Invoke($"Building WSL Container image '{imageTag}'...");
        var res = await _runCliAsync(binary, args, cancellationToken).ConfigureAwait(false);
        if (res.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"WSL Container image build failed: {CombineNonEmpty(res.StdErr, res.StdOut)}");
        }
    }

    internal static List<string> BuildRunArguments(string name, SandboxInstanceSpec spec)
    {
        var args = new List<string> { "run", "-d", "--name", name, "--workdir", spec.ContainerWorkdir };

        foreach (var (key, value) in BuildManagedLabels(spec))
        {
            args.AddRange(["--label", $"{key}={value}"]);
        }

        if (spec.Resources.CpuMilli > 0)
        {
            var cpus = Math.Max(1, (int)Math.Ceiling(spec.Resources.CpuMilli / 1000.0));
            args.AddRange(["--cpus", cpus.ToString(CultureInfo.InvariantCulture)]);
        }

        if (spec.Resources.MemoryMb > 0)
        {
            args.AddRange(["--memory", $"{spec.Resources.MemoryMb}m"]);
        }

        if (spec.Resources.PidsLimit > 0)
        {
            args.AddRange(["--pids-limit", spec.Resources.PidsLimit.ToString(CultureInfo.InvariantCulture)]);
        }

        if (spec.NetworkPolicy == SandboxNetworkPolicy.Deny)
        {
            args.AddRange(["--network", "none"]);
        }

        foreach (var mount in spec.Mounts)
        {
            var normalizedHost = NormalizeBindHostPath(mount.HostPath);
            args.AddRange(["-v", $"{normalizedHost}:{mount.ContainerPath}{(mount.ReadOnly ? ":ro" : "")}"]);
        }

        foreach (var port in spec.ExposedPorts.Where(static p => p is >= 1 and <= 65535).Distinct())
        {
            args.AddRange(["-p", $"127.0.0.1:{port}:{port}"]);
        }

        foreach (var (key, value) in spec.Environment)
        {
            args.AddRange(["-e", $"{key}={value}"]);
        }

        args.Add(spec.Image);
        args.AddRange(["/bin/sh", "-c", "trap 'exit 0' TERM INT; while true; do sleep 3600 & wait $!; done"]);
        return args;
    }

    internal static List<string> BuildExecArguments(string instanceId, SandboxExecSpec exec, bool allocateTty)
    {
        var args = new List<string> { "exec", "-i" };
        if (allocateTty)
        {
            args.Add("-t");
        }

        if (!string.IsNullOrWhiteSpace(exec.WorkingDirectory))
        {
            args.AddRange(["-w", exec.WorkingDirectory]);
        }

        if (!string.IsNullOrWhiteSpace(exec.User))
        {
            args.AddRange(["-u", exec.User]);
        }

        foreach (var (key, value) in exec.Environment)
        {
            args.AddRange(["-e", $"{key}={value}"]);
        }

        args.Add(instanceId);
        args.AddRange(exec.Command);
        return args;
    }

    internal static List<string> BuildImageArguments(
        string contextDirectory,
        string dockerfileRelativePath,
        string imageTag,
        IReadOnlyDictionary<string, string>? buildArgs)
    {
        var args = new List<string> { "build", "-t", imageTag };
        if (!string.IsNullOrWhiteSpace(dockerfileRelativePath))
        {
            var dockerfilePath = Path.IsPathRooted(dockerfileRelativePath)
                ? dockerfileRelativePath
                : Path.Combine(contextDirectory, dockerfileRelativePath);
            args.AddRange(["-f", dockerfilePath]);
        }

        if (buildArgs is not null)
        {
            foreach (var (key, value) in buildArgs)
            {
                if (!string.IsNullOrWhiteSpace(key))
                {
                    args.AddRange(["--build-arg", $"{key}={value}"]);
                }
            }
        }

        args.Add(contextDirectory);
        return args;
    }

    /// <summary>
    /// Converts Windows backslashes to forward slashes for VirtioFS bind mounts while preserving drive letters,
    /// spaces, and Unicode/CJK characters (e.g. <c>C:\Users\张三\My Project</c> -> <c>C:/Users/张三/My Project</c>).
    /// </summary>
    internal static string NormalizeBindHostPath(string hostPath)
    {
        var trimmed = hostPath.Trim();
        if (trimmed.StartsWith(@"\\?\", StringComparison.Ordinal) && trimmed.Length > 4)
        {
            trimmed = trimmed[4..];
        }

        var normalized = trimmed.Replace('\\', '/');
        while (normalized.Length > 3 && normalized.EndsWith('/'))
        {
            normalized = normalized[..^1];
        }

        return normalized;
    }

    internal static Version? TryParseVersion(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        var match = SemverRegex().Match(output);
        if (!match.Success)
        {
            return null;
        }

        return Version.TryParse(match.Value, out var version) ? version : null;
    }

    internal static SandboxInstanceInfo? ParseInspectOutput(string json, string fallbackId, string defaultWorkdir)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var obj = root.ValueKind == JsonValueKind.Array
                ? (root.GetArrayLength() > 0 ? root[0] : default)
                : root;
            if (obj.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            return ParseContainerObject(obj, fallbackId, defaultWorkdir);
        }
        catch (JsonException)
        {
            // Fallback for non-JSON inspect output when container exists.
            var state = json.Contains("running", StringComparison.OrdinalIgnoreCase)
                ? SandboxInstanceState.Running
                : SandboxInstanceState.Stopped;
            return new SandboxInstanceInfo(fallbackId, SandboxProviderKind.WslContainer, state, [], defaultWorkdir);
        }
    }

    internal static IReadOnlyList<SandboxInstanceInfo> ParseManagedListOutput(string output, string defaultWorkdir)
    {
        var list = new List<SandboxInstanceInfo>();
        if (string.IsNullOrWhiteSpace(output))
        {
            return list;
        }

        var trimmed = output.Trim();
        if (trimmed.StartsWith('['))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in doc.RootElement.EnumerateArray())
                    {
                        if (ParseContainerObject(item, null, defaultWorkdir) is { } info && IsManagedByOctopus(info.Labels))
                        {
                            list.Add(info);
                        }
                    }
                }
            }
            catch (JsonException)
            {
            }
            return list;
        }

        // Support NDJSON (`--format json` emitting one JSON object per line).
        foreach (var rawLine in trimmed.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!rawLine.StartsWith('{'))
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(rawLine);
                if (ParseContainerObject(doc.RootElement, null, defaultWorkdir) is { } info && IsManagedByOctopus(info.Labels))
                {
                    list.Add(info);
                }
            }
            catch (JsonException)
            {
            }
        }

        return list;
    }

    private async Task<SandboxInstanceInfo?> InspectContainerAsync(
        string binary,
        string instanceId,
        string defaultWorkdir,
        CancellationToken cancellationToken)
    {
        var res = await _runCliAsync(binary, ["inspect", instanceId], cancellationToken).ConfigureAwait(false);
        if (res.ExitCode != 0)
        {
            return null;
        }

        return ParseInspectOutput(res.StdOut, instanceId, defaultWorkdir);
    }

    private static SandboxInstanceInfo? ParseContainerObject(JsonElement obj, string? fallbackId, string defaultWorkdir)
    {
        if (obj.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var name = TryGetString(obj, "Name", "name", "Names", "names")?.TrimStart('/');
        var id = TryGetString(obj, "Id", "ID", "id");
        var instanceId = !string.IsNullOrWhiteSpace(name)
            ? name
            : !string.IsNullOrWhiteSpace(id)
                ? id
                : fallbackId;
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return null;
        }

        var state = ParseState(obj);
        var labels = ParseLabels(obj);
        var workdir = TryGetString(obj, "WorkingDir", "workingDir")
            ?? (TryGetPropertyIgnoreCase(obj, "Config", out var cfg) ? TryGetString(cfg, "WorkingDir", "workingDir") : null)
            ?? defaultWorkdir;
        var ports = ParsePortMappings(obj);

        return new SandboxInstanceInfo(
            instanceId,
            SandboxProviderKind.WslContainer,
            state,
            ports,
            workdir,
            labels.Count > 0 ? labels : null);
    }

    private static SandboxInstanceState ParseState(JsonElement obj)
    {
        if (TryGetPropertyIgnoreCase(obj, "State", out var stateEl))
        {
            if (stateEl.ValueKind == JsonValueKind.Object)
            {
                if (TryGetPropertyIgnoreCase(stateEl, "Running", out var runningEl)
                    && runningEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    if (runningEl.GetBoolean())
                    {
                        return SandboxInstanceState.Running;
                    }
                }

                var status = TryGetString(stateEl, "Status", "status");
                if (!string.IsNullOrWhiteSpace(status))
                {
                    return MapStateString(status);
                }
            }
            else if (stateEl.ValueKind == JsonValueKind.String)
            {
                return MapStateString(stateEl.GetString());
            }
        }

        var flatStatus = TryGetString(obj, "Status", "status");
        return MapStateString(flatStatus);
    }

    private static SandboxInstanceState MapStateString(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return SandboxInstanceState.Stopped;
        }

        if (status.Contains("running", StringComparison.OrdinalIgnoreCase)
            || status.StartsWith("up ", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "up", StringComparison.OrdinalIgnoreCase))
        {
            return SandboxInstanceState.Running;
        }

        if (status.Contains("starting", StringComparison.OrdinalIgnoreCase)
            || status.Contains("creating", StringComparison.OrdinalIgnoreCase))
        {
            return SandboxInstanceState.Starting;
        }

        if (status.Contains("error", StringComparison.OrdinalIgnoreCase)
            || status.Contains("dead", StringComparison.OrdinalIgnoreCase))
        {
            return SandboxInstanceState.Error;
        }

        return SandboxInstanceState.Stopped;
    }

    private static Dictionary<string, string> ParseLabels(JsonElement obj)
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        if (TryGetPropertyIgnoreCase(obj, "Config", out var cfg) && cfg.ValueKind == JsonValueKind.Object)
        {
            ReadLabelsElement(cfg, labels);
        }

        ReadLabelsElement(obj, labels);
        return labels;
    }

    private static void ReadLabelsElement(JsonElement parent, Dictionary<string, string> target)
    {
        if (!TryGetPropertyIgnoreCase(parent, "Labels", out var labelsEl))
        {
            return;
        }

        if (labelsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in labelsEl.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString() is { } val)
                {
                    target[prop.Name] = val;
                }
            }
        }
        else if (labelsEl.ValueKind == JsonValueKind.String && labelsEl.GetString() is { } csv)
        {
            foreach (var pair in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var eq = pair.IndexOf('=');
                if (eq > 0)
                {
                    target[pair[..eq].Trim()] = pair[(eq + 1)..].Trim();
                }
            }
        }
    }

    private static List<SandboxPortMapping> ParsePortMappings(JsonElement obj)
    {
        var ports = new List<SandboxPortMapping>();
        if (TryGetPropertyIgnoreCase(obj, "NetworkSettings", out var net)
            && net.ValueKind == JsonValueKind.Object
            && TryGetPropertyIgnoreCase(net, "Ports", out var portsObj)
            && portsObj.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in portsObj.EnumerateObject())
            {
                var parts = prop.Name.Split('/');
                if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var containerPort))
                {
                    continue;
                }

                if (prop.Value.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var binding in prop.Value.EnumerateArray())
                {
                    if (binding.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var hostPortStr = TryGetString(binding, "HostPort", "hostPort");
                    if (!int.TryParse(hostPortStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hostPort))
                    {
                        continue;
                    }

                    ports.Add(new SandboxPortMapping
                    {
                        ContainerPort = containerPort,
                        HostPort = hostPort,
                    });
                }
            }
        }

        return ports;
    }

    private static Dictionary<string, string> BuildManagedLabels(SandboxInstanceSpec spec)
    {
        var labels = new Dictionary<string, string>(spec.Labels, StringComparer.Ordinal)
        {
            [SandboxLabels.Managed] = SandboxLabels.ManagedValue,
            [SandboxLabels.ProjectId] = spec.ProjectId,
            [SandboxLabels.ProfileId] = spec.ProfileId,
        };
        if (!string.IsNullOrWhiteSpace(spec.WorkspaceId))
        {
            labels[SandboxLabels.WorkspaceId] = spec.WorkspaceId;
        }

        return labels;
    }

    private static bool IsManagedByOctopus(IReadOnlyDictionary<string, string>? labels) =>
        labels is not null
        && labels.TryGetValue(SandboxLabels.Managed, out var value)
        && string.Equals(value, SandboxLabels.ManagedValue, StringComparison.OrdinalIgnoreCase);

    private static string ResolveBinary(string? endpointOverride) =>
        string.IsNullOrWhiteSpace(endpointOverride) ? DefaultBinaryName : endpointOverride.Trim();

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            if (obj.TryGetProperty(name, out value))
            {
                return true;
            }

            foreach (var prop in obj.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static string? TryGetString(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (TryGetPropertyIgnoreCase(obj, name, out var el) && el.ValueKind == JsonValueKind.String)
            {
                return el.GetString();
            }
        }

        return null;
    }

    private static bool LooksLikeUnknownCommand(string stdErr, string stdOut)
    {
        var text = CombineNonEmpty(stdErr, stdOut);
        return text.Contains("unknown command", StringComparison.OrdinalIgnoreCase)
            || text.Contains("unrecognized", StringComparison.OrdinalIgnoreCase)
            || text.Contains("usage:", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeUnknownFlag(string stdErr, string stdOut)
    {
        var text = CombineNonEmpty(stdErr, stdOut);
        return text.Contains("unknown flag", StringComparison.OrdinalIgnoreCase)
            || text.Contains("unrecognized", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeNotFoundOrAlreadyStopped(string stdErr, string stdOut)
    {
        var text = CombineNonEmpty(stdErr, stdOut);
        return text.Contains("not found", StringComparison.OrdinalIgnoreCase)
            || text.Contains("no such container", StringComparison.OrdinalIgnoreCase)
            || text.Contains("not running", StringComparison.OrdinalIgnoreCase)
            || text.Contains("already stopped", StringComparison.OrdinalIgnoreCase);
    }

    private static string CombineNonEmpty(string first, string second)
    {
        var a = first?.Trim() ?? "";
        var b = second?.Trim() ?? "";
        if (a.Length == 0) return b;
        if (b.Length == 0) return a;
        return a + "\n" + b;
    }

    private static string FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "";
        }

        var idx = text.IndexOfAny(['\r', '\n']);
        return (idx >= 0 ? text[..idx] : text).Trim();
    }

    private static async Task<WslCliResult> RunProcessCliAsync(
        string fileName,
        IReadOnlyList<string> args,
        CancellationToken cancellationToken)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = fileName,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                },
            };
            foreach (var arg in args)
            {
                proc.StartInfo.ArgumentList.Add(arg);
            }

            if (!proc.Start())
            {
                return new WslCliResult(-1, "", $"Failed to start '{fileName}'.");
            }

            using var procStreams = new ProcessStreamLease(proc);
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);
            await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return new WslCliResult(
                proc.ExitCode,
                await stdoutTask.ConfigureAwait(false),
                await stderrTask.ConfigureAwait(false));
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode is 2 or 3)
        {
            return new WslCliResult(-1, "", ex.Message, NotFound: true);
        }
        catch (FileNotFoundException ex)
        {
            return new WslCliResult(-1, "", ex.Message, NotFound: true);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            return new WslCliResult(-1, "", ex.Message);
        }
    }

    [GeneratedRegex(@"\b\d+\.\d+\.\d+(?:\.\d+)?\b", RegexOptions.CultureInvariant)]
    private static partial Regex SemverRegex();
}
