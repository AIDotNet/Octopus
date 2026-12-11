using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Octopus.Core.Sandboxes;
using Octopus.Core.Terminals;
using Octopus.Terminal;

namespace Octopus.Sandbox.Providers.Floo;

/// <summary>
/// Floo sandbox provider: isolated micro-VM sandboxes from Floo's managed cloud, reached over
/// the same HTTPS wire the <c>floo-sandbox</c> Python SDK speaks (POST <c>/v1/sandbox/&lt;call&gt;</c>
/// on <c>https://api.getfloo.com</c>, a line of JSON arguments followed by any payload bytes).
/// Auth is a Floo API key: the profile secret, or <c>FLOO_KEY</c> / <c>FLOO_API_KEY</c> from the
/// environment. The profile endpoint may override the API base URL, and the profile cloud pool
/// may carry a Floo org id (<c>X-Floo-Org-Id</c>) for keys that belong to a person.
/// </summary>
public sealed class FlooSandboxProvider : ISandboxProvider, IDisposable
{
    private const string DefaultEndpoint = "https://api.getfloo.com";
    private const string AppName = "octopus";
    private readonly HttpClient _http;

    public FlooSandboxProvider()
        : this(new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(10) })
        {
            Timeout = TimeSpan.FromSeconds(90),
        })
    {
    }

    internal FlooSandboxProvider(HttpMessageHandler handler)
        : this(new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(90) })
    {
    }

    private FlooSandboxProvider(HttpClient http)
    {
        _http = http;
    }

    public void Dispose() => _http.Dispose();

    public SandboxProviderKind Kind => SandboxProviderKind.Floo;

    public SandboxProviderCapabilities Capabilities => SandboxProviderCapabilities.For(Kind);

    public async Task<SandboxDetectionResult> DetectAsync(
        string? endpointOverride = null,
        string? apiKey = null,
        string? sshHost = null,
        CancellationToken cancellationToken = default)
    {
        var endpoint = NormalizeEndpoint(endpointOverride);
        if (ResolveApiKey(apiKey) is null)
        {
            return new SandboxDetectionResult(
                Kind,
                Available: false,
                Endpoint: endpoint,
                Detail: "No Floo API key: save one on the profile or set FLOO_KEY.");
        }

        try
        {
            // Listing managed sandboxes verifies the key and org without creating anything.
            await CallAsync(
                endpoint,
                apiKey,
                orgId: null,
                "list",
                writer =>
                {
                    writer.WriteStartObject("tags");
                    writer.WriteString(SandboxLabels.Managed, SandboxLabels.ManagedValue);
                    writer.WriteEndObject();
                },
                payload: null,
                cancellationToken).ConfigureAwait(false);
            return new SandboxDetectionResult(Kind, Available: true, Version: "Floo", Endpoint: endpoint);
        }
        catch (Exception e) when (e is InvalidOperationException or HttpRequestException or TaskCanceledException)
        {
            return new SandboxDetectionResult(Kind, Available: false, Endpoint: endpoint, Detail: e.Message);
        }
    }

    public async Task<SandboxInstanceInfo> EnsureInstanceAsync(
        SandboxInstanceSpec spec,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        var endpoint = NormalizeEndpoint(spec.Profile.Endpoint);
        if (!string.IsNullOrWhiteSpace(spec.ExistingInstanceId))
        {
            var existing = await InspectAsync(
                spec.Profile, spec.ExistingInstanceId, spec.ApiKey, spec.ExposedPorts, spec.ContainerWorkdir, cancellationToken)
                .ConfigureAwait(false);
            if (existing is { State: SandboxInstanceState.Running })
            {
                return existing;
            }
            if (existing is { State: SandboxInstanceState.Stopped })
            {
                onProgress?.Invoke($"Resuming Floo sandbox {existing.InstanceId}...");
                try
                {
                    await CallSandboxAsync(endpoint, spec.ApiKey, spec.Profile.CloudPool, "resume", existing.InstanceId, cancellationToken)
                        .ConfigureAwait(false);
                    var resumed = await InspectAsync(
                        spec.Profile, existing.InstanceId, spec.ApiKey, spec.ExposedPorts, spec.ContainerWorkdir, cancellationToken)
                        .ConfigureAwait(false);
                    if (resumed is not null)
                    {
                        return resumed;
                    }
                }
                catch (FlooCallException)
                {
                    // A sandbox that cannot resume (finished, or not persistent) is recreated below.
                }
            }
        }

        onProgress?.Invoke($"Provisioning Floo sandbox ({spec.Image})...");
        var app = await CallAsync(
            endpoint,
            spec.ApiKey,
            spec.Profile.CloudPool,
            "app",
            writer =>
            {
                writer.WriteString("name", AppName);
                writer.WriteBoolean("create_if_missing", true);
            },
            payload: null,
            cancellationToken).ConfigureAwait(false);
        var appId = GetString(app.Fields, "app_id")
            ?? throw new InvalidOperationException("Floo returned no app id.");

        await EnsureImageAsync(endpoint, spec, onProgress, cancellationToken).ConfigureAwait(false);

        var created = await CallAsync(
            endpoint,
            spec.ApiKey,
            spec.Profile.CloudPool,
            "create",
            writer => WriteCreateArgs(writer, appId, spec),
            payload: null,
            cancellationToken).ConfigureAwait(false);
        var sandboxId = GetString(created.Fields, "sandbox_id")
            ?? throw new InvalidOperationException("Floo returned an empty sandbox ID.");

        await CallAsync(
            endpoint,
            spec.ApiKey,
            spec.Profile.CloudPool,
            "set_tags",
            writer =>
            {
                writer.WriteString("sandbox_id", sandboxId);
                WriteStringMap(writer, "tags", spec.Labels);
            },
            payload: null,
            cancellationToken).ConfigureAwait(false);

        await CallAsync(
            endpoint,
            spec.ApiKey,
            spec.Profile.CloudPool,
            "mkdir",
            writer =>
            {
                writer.WriteString("sandbox_id", sandboxId);
                writer.WriteString("path", spec.ContainerWorkdir);
                writer.WriteBoolean("parents", true);
            },
            payload: null,
            cancellationToken).ConfigureAwait(false);

        foreach (var command in spec.InitCommands)
        {
            if (string.IsNullOrWhiteSpace(command))
            {
                continue;
            }
            onProgress?.Invoke($"Running init command: {command}");
            try
            {
                await RunCommandAsync(
                    endpoint, spec.ApiKey, spec.Profile.CloudPool, sandboxId,
                    [spec.Shell, "-lc", command], spec.ContainerWorkdir, spec.Environment, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (FlooCallException)
            {
                // Best-effort init execution; never block terminal attach on a failed init command.
            }
        }

        var ports = await ResolvePortsAsync(
            endpoint, spec.ApiKey, spec.Profile.CloudPool, sandboxId, spec.ExposedPorts, cancellationToken)
            .ConfigureAwait(false);
        return new SandboxInstanceInfo(
            sandboxId, Kind, SandboxInstanceState.Running, ports, spec.ContainerWorkdir, spec.Labels);
    }

    public Task<SandboxInstanceInfo?> InspectInstanceAsync(
        SandboxProfile profile,
        string instanceId,
        string? apiKey = null,
        CancellationToken cancellationToken = default) =>
        InspectAsync(profile, instanceId, apiKey, profile.ExposedPorts, profile.MountPolicy.ContainerWorkdir, cancellationToken);

    public async Task StopInstanceAsync(
        SandboxProfile profile,
        string instanceId,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await CallSandboxAsync(
                NormalizeEndpoint(profile.Endpoint), apiKey, profile.CloudPool, "pause", instanceId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (FlooCallException e) when (e.IsNotFound)
        {
        }
    }

    public async Task DestroyInstanceAsync(
        SandboxProfile profile,
        string instanceId,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await CallSandboxAsync(
                NormalizeEndpoint(profile.Endpoint), apiKey, profile.CloudPool, "terminate", instanceId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (FlooCallException e) when (e.IsNotFound)
        {
        }
    }

    public async Task<IReadOnlyList<SandboxInstanceInfo>> ListManagedInstancesAsync(
        SandboxProfile profile,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        var endpoint = NormalizeEndpoint(profile.Endpoint);
        FlooAnswer answer;
        try
        {
            answer = await CallAsync(
                endpoint,
                apiKey,
                profile.CloudPool,
                "list",
                writer =>
                {
                    writer.WriteStartObject("tags");
                    writer.WriteString(SandboxLabels.Managed, SandboxLabels.ManagedValue);
                    writer.WriteEndObject();
                },
                payload: null,
                cancellationToken).ConfigureAwait(false);
        }
        catch (FlooCallException)
        {
            return [];
        }

        var managed = new List<SandboxInstanceInfo>();
        if (answer.Fields.TryGetProperty("sandboxes", out var sandboxes) && sandboxes.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in sandboxes.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } id)
                {
                    managed.Add(new SandboxInstanceInfo(
                        id, Kind, SandboxInstanceState.Running, [], profile.MountPolicy.ContainerWorkdir));
                }
            }
        }
        return managed;
    }

    public async Task<ITerminalConnection> AttachTerminalAsync(
        SandboxProfile profile,
        string instanceId,
        SandboxExecSpec exec,
        int columns,
        int rows,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        var endpoint = NormalizeEndpoint(profile.Endpoint);
        IReadOnlyList<string> command = exec.Command.Count > 0 ? exec.Command : [profile.Shell];
        var started = await CallAsync(
            endpoint,
            apiKey,
            profile.CloudPool,
            "run",
            writer =>
            {
                writer.WriteString("sandbox_id", instanceId);
                writer.WriteStartArray("args");
                foreach (var arg in command)
                {
                    writer.WriteStringValue(arg);
                }
                writer.WriteEndArray();
                writer.WriteString("workdir", exec.WorkingDirectory);
                WriteStringMap(writer, "env", exec.Environment);
                writer.WriteNull("timeout");
                writer.WriteStartArray("pty");
                writer.WriteNumberValue(Math.Max(1, rows));
                writer.WriteNumberValue(Math.Max(1, columns));
                writer.WriteEndArray();
            },
            payload: null,
            cancellationToken).ConfigureAwait(false);
        var processId = GetString(started.Fields, "process_id")
            ?? throw new InvalidOperationException("Floo returned no process id for the terminal command.");
        return new FlooPtyConnection(this, endpoint, apiKey, profile.CloudPool, instanceId, processId, started);
    }

    internal async Task<FlooAnswer> CallAsync(
        string endpoint,
        string? apiKey,
        string? orgId,
        string call,
        Action<Utf8JsonWriter> writeArgs,
        byte[]? payload,
        CancellationToken cancellationToken)
    {
        var key = ResolveApiKey(apiKey)
            ?? throw new InvalidOperationException("No Floo API key: save one on the profile or set FLOO_KEY.");
        using var body = new MemoryStream();
        using (var writer = new Utf8JsonWriter(body))
        {
            writer.WriteStartObject();
            writeArgs(writer);
            writer.WriteEndObject();
        }
        body.WriteByte((byte)'\n');
        if (payload is { Length: > 0 })
        {
            body.Write(payload, 0, payload.Length);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{endpoint}/v1/sandbox/{call}");
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {key}");
        request.Headers.TryAddWithoutValidation("Floo-Sandbox-Wire", "1");
        if (!string.IsNullOrWhiteSpace(orgId))
        {
            request.Headers.TryAddWithoutValidation("X-Floo-Org-Id", orgId.Trim());
        }
        request.Content = new ByteArrayContent(body.ToArray());
        request.Content.Headers.TryAddWithoutValidation("Content-Type", "application/octet-stream");

        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var newline = Array.IndexOf(bytes, (byte)'\n');
        var line = newline >= 0 ? bytes.AsSpan(0, newline) : bytes.AsSpan();
        var rest = newline >= 0 ? bytes[(newline + 1)..] : Array.Empty<byte>();
        JsonElement fields;
        try
        {
            using var document = JsonDocument.Parse(line.ToArray());
            fields = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new InvalidOperationException(
                $"Floo sandbox call '{call}' failed ({(int)response.StatusCode}): {Encoding.UTF8.GetString(bytes)}");
        }
        if (fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty("error", out var error))
        {
            var raised = GetString(error, "raised") ?? "Error";
            var message = GetString(error, "message") ?? $"Floo sandbox call '{call}' failed.";
            throw new FlooCallException(raised, message);
        }
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Floo sandbox call '{call}' failed ({(int)response.StatusCode}): {Encoding.UTF8.GetString(bytes)}");
        }
        return new FlooAnswer(fields, rest);
    }

    private async Task<SandboxInstanceInfo?> InspectAsync(
        SandboxProfile profile,
        string instanceId,
        string? apiKey,
        IReadOnlyList<int> exposedPorts,
        string workdir,
        CancellationToken cancellationToken)
    {
        var endpoint = NormalizeEndpoint(profile.Endpoint);
        Dictionary<string, string>? tags;
        try
        {
            var answer = await CallSandboxAsync(endpoint, apiKey, profile.CloudPool, "get_tags", instanceId, cancellationToken)
                .ConfigureAwait(false);
            tags = ReadStringMap(answer.Fields, "tags");
        }
        catch (FlooCallException e) when (e.IsNotFound)
        {
            return null;
        }

        var waited = await CallAsync(
            endpoint,
            apiKey,
            profile.CloudPool,
            "wait",
            writer =>
            {
                writer.WriteString("sandbox_id", instanceId);
                writer.WriteNumber("seconds", 0);
            },
            payload: null,
            cancellationToken).ConfigureAwait(false);
        var finished = waited.Fields.TryGetProperty("exit_code", out var exitCode)
            && exitCode.ValueKind == JsonValueKind.Number;
        IReadOnlyList<SandboxPortMapping> ports = finished
            ? []
            : await ResolvePortsAsync(endpoint, apiKey, profile.CloudPool, instanceId, exposedPorts, cancellationToken)
                .ConfigureAwait(false);
        return new SandboxInstanceInfo(
            instanceId,
            Kind,
            finished ? SandboxInstanceState.Stopped : SandboxInstanceState.Running,
            ports,
            workdir,
            tags);
    }

    private async Task EnsureImageAsync(
        string endpoint,
        SandboxInstanceSpec spec,
        Action<string>? onProgress,
        CancellationToken cancellationToken)
    {
        // Floo builds a sandbox image from a Dockerfile; a registry image is a one-line FROM.
        // The first build can take minutes, so poll like the Python SDK does.
        var dockerfile = $"FROM {spec.Image}\n";
        for (var attempt = 0; attempt < 60; attempt++)
        {
            var answer = await CallAsync(
                endpoint,
                spec.ApiKey,
                spec.Profile.CloudPool,
                "image",
                writer =>
                {
                    writer.WriteString("dockerfile", dockerfile);
                    writer.WriteNumber("seconds", 20);
                },
                payload: null,
                cancellationToken).ConfigureAwait(false);
            if (answer.Fields.TryGetProperty("built", out var built) && built.ValueKind == JsonValueKind.True)
            {
                return;
            }
            onProgress?.Invoke($"Building Floo sandbox image ({spec.Image})...");
        }
        throw new InvalidOperationException($"Floo sandbox image '{spec.Image}' did not finish building.");
    }

    private async Task RunCommandAsync(
        string endpoint,
        string? apiKey,
        string? orgId,
        string sandboxId,
        IReadOnlyList<string> command,
        string workdir,
        IReadOnlyDictionary<string, string> environment,
        CancellationToken cancellationToken)
    {
        var started = await CallAsync(
            endpoint,
            apiKey,
            orgId,
            "run",
            writer =>
            {
                writer.WriteString("sandbox_id", sandboxId);
                writer.WriteStartArray("args");
                foreach (var arg in command)
                {
                    writer.WriteStringValue(arg);
                }
                writer.WriteEndArray();
                writer.WriteString("workdir", workdir);
                WriteStringMap(writer, "env", environment);
                writer.WriteNumber("timeout", 120);
            },
            payload: null,
            cancellationToken).ConfigureAwait(false);
        var processId = GetString(started.Fields, "process_id");
        var taken = ChunkCount(started.Fields);
        while (!IsEnded(started.Fields) && processId is not null)
        {
            started = await CallAsync(
                endpoint,
                apiKey,
                orgId,
                "output",
                writer =>
                {
                    writer.WriteString("sandbox_id", sandboxId);
                    writer.WriteString("process_id", processId);
                    writer.WriteNumber("after", taken);
                    writer.WriteNumber("seconds", 20);
                },
                payload: null,
                cancellationToken).ConfigureAwait(false);
            taken += ChunkCount(started.Fields);
        }
    }

    private async Task<IReadOnlyList<SandboxPortMapping>> ResolvePortsAsync(
        string endpoint,
        string? apiKey,
        string? orgId,
        string sandboxId,
        IReadOnlyList<int> exposedPorts,
        CancellationToken cancellationToken)
    {
        if (exposedPorts.Count == 0)
        {
            return [];
        }
        var tunnels = new Dictionary<int, string>();
        try
        {
            var answer = await CallSandboxAsync(endpoint, apiKey, orgId, "tunnels", sandboxId, cancellationToken)
                .ConfigureAwait(false);
            if (answer.Fields.TryGetProperty("tunnels", out var map) && map.ValueKind == JsonValueKind.Object)
            {
                foreach (var entry in map.EnumerateObject())
                {
                    if (int.TryParse(entry.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port)
                        && GetString(entry.Value, "host") is { Length: > 0 } host)
                    {
                        var tunnelPort = entry.Value.TryGetProperty("port", out var value)
                            && value.ValueKind == JsonValueKind.Number
                                ? value.GetInt32()
                                : 443;
                        tunnels[port] = tunnelPort == 443 ? $"https://{host}" : $"https://{host}:{tunnelPort}";
                    }
                }
            }
        }
        catch (FlooCallException)
        {
            // Preview URLs are best-effort; the sandbox itself is already running.
        }
        return exposedPorts
            .Select(port => new SandboxPortMapping
            {
                ContainerPort = port,
                PreviewUrl = tunnels.GetValueOrDefault(port),
            })
            .ToList();
    }

    private Task<FlooAnswer> CallSandboxAsync(
        string endpoint,
        string? apiKey,
        string? orgId,
        string call,
        string sandboxId,
        CancellationToken cancellationToken) =>
        CallAsync(
            endpoint,
            apiKey,
            orgId,
            call,
            writer => writer.WriteString("sandbox_id", sandboxId),
            payload: null,
            cancellationToken);

    private static void WriteCreateArgs(Utf8JsonWriter writer, string appId, SandboxInstanceSpec spec)
    {
        writer.WriteString("app_id", appId);
        // No lifetime cap: the worktree binding owns the sandbox until it is stopped or destroyed.
        writer.WriteNull("timeout");
        writer.WriteString("dockerfile", $"FROM {spec.Image}\n");
        writer.WriteBoolean("persistent", true);
        if (spec.Environment.Count > 0)
        {
            WriteStringMap(writer, "env", spec.Environment);
        }
        if (spec.ExposedPorts.Count > 0)
        {
            writer.WriteStartArray("ports");
            foreach (var port in spec.ExposedPorts.Take(8))
            {
                writer.WriteNumberValue(port);
            }
            writer.WriteEndArray();
        }
        if (spec.NetworkPolicy == SandboxNetworkPolicy.Deny)
        {
            writer.WriteStartObject("network");
            writer.WriteBoolean("blocked", true);
            writer.WriteEndObject();
        }
        else if (spec.NetworkPolicy == SandboxNetworkPolicy.EgressOnly && spec.Profile.AllowedDomains.Count > 0)
        {
            writer.WriteStartObject("network");
            writer.WriteStartArray("cidrs");
            writer.WriteEndArray();
            writer.WriteStartArray("domains");
            foreach (var domain in spec.Profile.AllowedDomains)
            {
                writer.WriteStringValue(domain);
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        if (spec.Resources.CpuMilli > 0 || spec.Resources.MemoryMb > 0)
        {
            // Floo sizes are [request, limit] pairs and round up to a fixed size (largest:
            // 4 vCPUs, 4096 MiB), so clamp the profile limits to what a sandbox can hold.
            var cpuLimit = Math.Clamp(spec.Resources.CpuMilli / 1000.0, 1.0, 4.0);
            var memory = Math.Clamp(spec.Resources.MemoryMb, 512, 4096);
            writer.WriteStartArray("cpu");
            writer.WriteNumberValue(cpuLimit / 4);
            writer.WriteNumberValue(cpuLimit);
            writer.WriteEndArray();
            writer.WriteStartArray("memory");
            writer.WriteNumberValue(memory);
            writer.WriteNumberValue(memory);
            writer.WriteEndArray();
        }
    }

    internal static string NormalizeEndpoint(string? endpoint) =>
        string.IsNullOrWhiteSpace(endpoint) ? DefaultEndpoint : endpoint.Trim().TrimEnd('/');

    private static string? ResolveApiKey(string? apiKey)
    {
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            return apiKey.Trim();
        }
        var fromEnvironment = Environment.GetEnvironmentVariable("FLOO_KEY");
        if (string.IsNullOrWhiteSpace(fromEnvironment))
        {
            fromEnvironment = Environment.GetEnvironmentVariable("FLOO_API_KEY");
        }
        return string.IsNullOrWhiteSpace(fromEnvironment) ? null : fromEnvironment.Trim();
    }

    internal static string? GetString(JsonElement fields, string name) =>
        fields.ValueKind == JsonValueKind.Object
        && fields.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    internal static bool IsEnded(JsonElement fields) =>
        fields.TryGetProperty("ended", out var ended) && ended.ValueKind == JsonValueKind.True;

    internal static int ChunkCount(JsonElement fields) =>
        fields.TryGetProperty("chunks", out var chunks) && chunks.ValueKind == JsonValueKind.Array
            ? chunks.GetArrayLength()
            : 0;

    private static Dictionary<string, string>? ReadStringMap(JsonElement fields, string name)
    {
        if (!fields.TryGetProperty(name, out var map) || map.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in map.EnumerateObject())
        {
            if (entry.Value.ValueKind == JsonValueKind.String)
            {
                result[entry.Name] = entry.Value.GetString() ?? "";
            }
        }
        return result;
    }

    private static void WriteStringMap(
        Utf8JsonWriter writer, string name, IReadOnlyDictionary<string, string> values)
    {
        writer.WriteStartObject(name);
        foreach (var (key, value) in values)
        {
            writer.WriteString(key, value);
        }
        writer.WriteEndObject();
    }
}

internal sealed record FlooAnswer(JsonElement Fields, byte[] Payload);

internal sealed class FlooCallException(string raised, string message) : InvalidOperationException(message)
{
    public string Raised { get; } = raised;

    public bool IsNotFound => Raised == "NotFoundError";
}

/// <summary>
/// <see cref="ITerminalConnection"/> over a Floo sandbox PTY command: output is polled with the
/// wire's <c>output</c> call (chunks are counted, so a lost answer is simply asked for again),
/// input goes through <c>stdin</c>, and resizes through <c>resize_pty</c>.
/// </summary>
internal sealed class FlooPtyConnection : ITerminalConnection
{
    private static readonly byte[] CtrlC = [0x03];
    private readonly FlooSandboxProvider _provider;
    private readonly string _endpoint;
    private readonly string? _apiKey;
    private readonly string? _orgId;
    private readonly string _sandboxId;
    private readonly string _processId;
    private readonly FlooAnswer _started;
    private readonly TaskCompletionSource<TerminalExit> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposed;

    public FlooPtyConnection(
        FlooSandboxProvider provider,
        string endpoint,
        string? apiKey,
        string? orgId,
        string sandboxId,
        string processId,
        FlooAnswer started)
    {
        _provider = provider;
        _endpoint = endpoint;
        _apiKey = apiKey;
        _orgId = orgId;
        _sandboxId = sandboxId;
        _processId = processId;
        _started = started;
    }

    public int ProcessId => 0;

    public Task<TerminalExit> Exited => _exited.Task;

    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var answer = _started;
        var taken = 0;
        while (Volatile.Read(ref _disposed) == 0 && !cancellationToken.IsCancellationRequested)
        {
            foreach (var chunk in Chunks(answer))
            {
                yield return chunk;
            }
            taken += FlooSandboxProvider.ChunkCount(answer.Fields);
            if (FlooSandboxProvider.IsEnded(answer.Fields))
            {
                break;
            }
            try
            {
                answer = await _provider.CallAsync(
                    _endpoint,
                    _apiKey,
                    _orgId,
                    "output",
                    writer =>
                    {
                        writer.WriteString("sandbox_id", _sandboxId);
                        writer.WriteString("process_id", _processId);
                        writer.WriteNumber("after", taken);
                        writer.WriteNumber("seconds", 20);
                    },
                    payload: null,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is FlooCallException or HttpRequestException or TaskCanceledException)
            {
                break;
            }
        }
        var returnCode = answer.Fields.TryGetProperty("returncode", out var code)
            && code.ValueKind == JsonValueKind.Number
                ? code.GetInt32()
                : 0;
        _exited.TrySetResult(new TerminalExit(returnCode, null));
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || input.IsEmpty)
        {
            return;
        }
        try
        {
            await _provider.CallAsync(
                _endpoint,
                _apiKey,
                _orgId,
                "stdin",
                writer =>
                {
                    writer.WriteString("sandbox_id", _sandboxId);
                    writer.WriteString("process_id", _processId);
                    writer.WriteBoolean("end", false);
                },
                input.ToArray(),
                cancellationToken).ConfigureAwait(false);
        }
        catch (FlooCallException)
        {
            // The command already ended; terminal input has nowhere to go.
        }
    }

    public async ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }
        try
        {
            await _provider.CallAsync(
                _endpoint,
                _apiKey,
                _orgId,
                "resize_pty",
                writer =>
                {
                    writer.WriteString("sandbox_id", _sandboxId);
                    writer.WriteString("process_id", _processId);
                    writer.WriteNumber("rows", Math.Max(1, rows));
                    writer.WriteNumber("columns", Math.Max(1, columns));
                },
                payload: null,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (FlooCallException)
        {
        }
    }

    public ValueTask SignalAsync(TerminalSignal signal) => signal switch
    {
        TerminalSignal.Interrupt or TerminalSignal.Terminate => WriteAsync(CtrlC),
        _ => DisposeAsync(),
    };

    public ValueTask<string?> GetForegroundProcessNameAsync() => ValueTask.FromResult<string?>(null);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        try
        {
            await _provider.CallAsync(
                _endpoint,
                _apiKey,
                _orgId,
                "kill",
                writer =>
                {
                    writer.WriteString("sandbox_id", _sandboxId);
                    writer.WriteString("process_id", _processId);
                },
                payload: null,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (FlooCallException)
        {
        }
        _exited.TrySetResult(new TerminalExit(0, null));
    }

    private static IEnumerable<ReadOnlyMemory<byte>> Chunks(FlooAnswer answer)
    {
        if (!answer.Fields.TryGetProperty("chunks", out var chunks) || chunks.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }
        var offset = 0;
        foreach (var chunk in chunks.EnumerateArray())
        {
            // Each chunk is [descriptor, size]; a PTY merges stdout and stderr, so both go to the terminal.
            if (chunk.ValueKind != JsonValueKind.Array || chunk.GetArrayLength() != 2)
            {
                yield break;
            }
            var size = chunk[1].GetInt32();
            if (size < 0 || offset + size > answer.Payload.Length)
            {
                yield break;
            }
            if (size > 0)
            {
                yield return answer.Payload.AsMemory(offset, size);
            }
            offset += size;
        }
    }
}
