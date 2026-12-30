using System.Diagnostics;
using System.Text.Json;
using Octopus.Core.Agents;

namespace Octopus.Agents.Providers;

/// <summary>A locally running inference engine discovered on loopback (e.g. Ollama or LM Studio).</summary>
public sealed record DetectedLocalEngine(
    string EngineId,
    string DisplayName,
    string DisplayNameZh,
    string PresetId,
    string RootUrl,
    bool IsRunning,
    int LatencyMs,
    IReadOnlyList<ProviderProtocolEndpoint> Endpoints,
    IReadOnlyList<ManagedModelSpec> Models)
{
    public ModelProviderRecord ToProviderRecord(bool preferChinese = false)
    {
        var record = new ModelProviderRecord
        {
            Id = EngineId,
            Name = preferChinese ? DisplayNameZh : DisplayName,
            Endpoints = Endpoints.Select(static e => new ProviderProtocolEndpoint
            {
                Protocol = e.Protocol,
                BaseUrl = e.BaseUrl,
                Enabled = e.Enabled,
                AuthEnvPreference = e.AuthEnvPreference,
            }).ToList(),
            Enabled = true,
            IsolateConfigDir = true,
            AllowRemoteTunnel = true,
            Source = "local-discovery",
            Models = Models.Select(static m => new ManagedModelSpec
            {
                Id = m.Id,
                DisplayName = m.DisplayName,
                Enabled = m.Enabled,
                Tier = m.Tier,
                SupportedEfforts = m.SupportedEfforts is { Count: > 0 } ? [.. m.SupportedEfforts] : null,
                ContextWindow = m.ContextWindow,
                Protocols = m.Protocols is { Count: > 0 } ? [.. m.Protocols] : null,
            }).ToList(),
            CreatedAt = DateTimeOffset.UtcNow,
            ModelsSyncedAt = Models.Count > 0 ? DateTimeOffset.UtcNow : null,
        };
        record.SyncLegacyFieldsFromEndpoints();
        return record;
    }
}

/// <summary>Discovers running local LLM inference engines on loopback without requiring manual URL/key entry.</summary>
public interface ILocalInferenceScanner
{
    Task<IReadOnlyList<DetectedLocalEngine>> ScanAsync(CancellationToken cancellationToken = default);
    Task<DetectedLocalEngine?> ProbeCustomLoopbackAsync(string baseUrl, string? displayName = null, CancellationToken cancellationToken = default);
}

/// <summary>Probes Ollama (11434), LM Studio (1234), and custom loopback OpenAI-compatible servers.</summary>
public sealed class LocalInferenceScanner : ILocalInferenceScanner, IDisposable
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(1200);
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _ollamaRoot;
    private readonly string _lmStudioRoot;

    public LocalInferenceScanner(
        HttpClient? httpClient = null,
        string ollamaRoot = "http://127.0.0.1:11434",
        string lmStudioRoot = "http://127.0.0.1:1234")
    {
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            _http = new HttpClient(new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                UseCookies = false,
                ConnectTimeout = ProbeTimeout,
            })
            {
                Timeout = ProbeTimeout,
            };
            _ownsHttp = true;
        }

        _ollamaRoot = ollamaRoot.TrimEnd('/');
        _lmStudioRoot = lmStudioRoot.TrimEnd('/');
    }

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }

    public async Task<IReadOnlyList<DetectedLocalEngine>> ScanAsync(CancellationToken cancellationToken = default)
    {
        var ollamaTask = ProbeOllamaAsync(cancellationToken);
        var lmStudioTask = ProbeLmStudioAsync(cancellationToken);
        var results = await Task.WhenAll(ollamaTask, lmStudioTask).ConfigureAwait(false);
        return results;
    }

    public async Task<DetectedLocalEngine?> ProbeCustomLoopbackAsync(
        string baseUrl,
        string? displayName = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)
            || !Uri.TryCreate(baseUrl.Trim().TrimEnd('/'), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || !uri.IsLoopback)
        {
            return null;
        }

        var normalized = uri.AbsoluteUri.TrimEnd('/');
        var openAiBase = normalized.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? normalized : normalized + "/v1";
        var sw = Stopwatch.StartNew();
        var (ok, models) = await TryFetchOpenAiModelsAsync(openAiBase + "/models", cancellationToken).ConfigureAwait(false);
        sw.Stop();
        if (!ok)
        {
            return null;
        }

        var label = string.IsNullOrWhiteSpace(displayName) ? $"Local Server ({uri.Port})" : displayName.Trim();
        var id = $"local-{uri.Port}";
        return new DetectedLocalEngine(
            EngineId: id,
            DisplayName: label,
            DisplayNameZh: label,
            PresetId: "custom-gateway",
            RootUrl: normalized,
            IsRunning: true,
            LatencyMs: (int)sw.ElapsedMilliseconds,
            Endpoints: [new ProviderProtocolEndpoint { Protocol = ProviderProtocol.OpenAIChat, BaseUrl = openAiBase, Enabled = true }],
            Models: models);
    }

    private async Task<DetectedLocalEngine> ProbeOllamaAsync(CancellationToken cancellationToken)
    {
        var endpoints = new List<ProviderProtocolEndpoint>
        {
            new() { Protocol = ProviderProtocol.OpenAIChat, BaseUrl = _ollamaRoot + "/v1", Enabled = true },
            new() { Protocol = ProviderProtocol.Anthropic, BaseUrl = _ollamaRoot, Enabled = true, AuthEnvPreference = "ANTHROPIC_AUTH_TOKEN" },
        };

        var sw = Stopwatch.StartNew();
        var (ok, body) = await TryGetStringAsync(_ollamaRoot + "/api/tags", cancellationToken).ConfigureAwait(false);
        if (ok && body is not null)
        {
            sw.Stop();
            var models = ParseOllamaTags(body);
            return new DetectedLocalEngine(
                EngineId: "ollama-local",
                DisplayName: "Local Ollama",
                DisplayNameZh: "本地 Ollama",
                PresetId: "ollama-local",
                RootUrl: _ollamaRoot,
                IsRunning: true,
                LatencyMs: (int)sw.ElapsedMilliseconds,
                Endpoints: endpoints,
                Models: models);
        }

        var (fallbackOk, fallbackModels) = await TryFetchOpenAiModelsAsync(_ollamaRoot + "/v1/models", cancellationToken).ConfigureAwait(false);
        sw.Stop();
        return new DetectedLocalEngine(
            EngineId: "ollama-local",
            DisplayName: "Local Ollama",
            DisplayNameZh: "本地 Ollama",
            PresetId: "ollama-local",
            RootUrl: _ollamaRoot,
            IsRunning: fallbackOk,
            LatencyMs: fallbackOk ? (int)sw.ElapsedMilliseconds : 0,
            Endpoints: endpoints,
            Models: fallbackOk ? fallbackModels : []);
    }

    private async Task<DetectedLocalEngine> ProbeLmStudioAsync(CancellationToken cancellationToken)
    {
        var endpoints = new List<ProviderProtocolEndpoint>
        {
            new() { Protocol = ProviderProtocol.OpenAIChat, BaseUrl = _lmStudioRoot + "/v1", Enabled = true },
            new() { Protocol = ProviderProtocol.Anthropic, BaseUrl = _lmStudioRoot, Enabled = false, AuthEnvPreference = "ANTHROPIC_AUTH_TOKEN" },
        };

        var sw = Stopwatch.StartNew();
        var (v0Ok, v0Body) = await TryGetStringAsync(_lmStudioRoot + "/api/v0/models", cancellationToken).ConfigureAwait(false);
        if (v0Ok && v0Body is not null)
        {
            sw.Stop();
            var models = ParseLmStudioV0Models(v0Body);
            return new DetectedLocalEngine(
                EngineId: "lmstudio-local",
                DisplayName: "LM Studio Local",
                DisplayNameZh: "LM Studio 本地服务",
                PresetId: "lmstudio-local",
                RootUrl: _lmStudioRoot,
                IsRunning: true,
                LatencyMs: (int)sw.ElapsedMilliseconds,
                Endpoints: endpoints,
                Models: models);
        }

        var (ok, fallbackModels) = await TryFetchOpenAiModelsAsync(_lmStudioRoot + "/v1/models", cancellationToken).ConfigureAwait(false);
        sw.Stop();
        return new DetectedLocalEngine(
            EngineId: "lmstudio-local",
            DisplayName: "LM Studio Local",
            DisplayNameZh: "LM Studio 本地服务",
            PresetId: "lmstudio-local",
            RootUrl: _lmStudioRoot,
            IsRunning: ok,
            LatencyMs: ok ? (int)sw.ElapsedMilliseconds : 0,
            Endpoints: endpoints,
            Models: ok ? fallbackModels : []);
    }

    private async Task<(bool Ok, IReadOnlyList<ManagedModelSpec> Models)> TryFetchOpenAiModelsAsync(
        string url,
        CancellationToken cancellationToken)
    {
        var (ok, body) = await TryGetStringAsync(url, cancellationToken).ConfigureAwait(false);
        if (!ok || body is null)
        {
            return (false, []);
        }

        var parsed = ModelProviderService.ParseModels(ProviderProtocol.OpenAIChat, body);
        foreach (var model in parsed)
        {
            ModelCatalog.Enrich(model);
        }

        return (true, parsed);
    }

    private async Task<(bool Ok, string? Body)> TryGetStringAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(ProbeTimeout);
            using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return (false, null);
            }

            var body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            return (true, body);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or IOException)
        {
            return (false, null);
        }
    }

    internal static IReadOnlyList<ManagedModelSpec> ParseOllamaTags(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("models", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var list = new List<ManagedModelSpec>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = TryStr(item, "name") ?? TryStr(item, "model");
                if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) continue;
                if (!ModelCapabilityFilter.IsChatCapable(id, null, item)) continue;

                string? paramSize = null;
                if (item.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Object)
                {
                    paramSize = TryStr(details, "parameter_size");
                }

                var spec = new ManagedModelSpec
                {
                    Id = id,
                    DisplayName = string.IsNullOrWhiteSpace(paramSize) ? id : $"{id} ({paramSize})",
                    Enabled = true,
                    SupportedEfforts = ModelEffortInference.InferEfforts(id, ProviderProtocol.OpenAIChat),
                };
                ModelCatalog.Enrich(spec);
                list.Add(spec);
            }

            return list;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    internal static IReadOnlyList<ManagedModelSpec> ParseLmStudioV0Models(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var list = new List<ManagedModelSpec>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var type = TryStr(item, "type");
                if (string.Equals(type, "embeddings", StringComparison.OrdinalIgnoreCase)) continue;

                var id = TryStr(item, "id");
                if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) continue;
                if (!ModelCapabilityFilter.IsChatCapable(id, null, item)) continue;

                var state = TryStr(item, "state");
                int? ctx = null;
                if (item.TryGetProperty("loaded_context_length", out var loadedCtx) && loadedCtx.TryGetInt32(out var lc) && lc > 0)
                {
                    ctx = lc;
                }
                else if (item.TryGetProperty("max_context_length", out var maxCtx) && maxCtx.TryGetInt32(out var mc) && mc > 0)
                {
                    ctx = mc;
                }

                var spec = new ManagedModelSpec
                {
                    Id = id,
                    DisplayName = string.Equals(state, "loaded", StringComparison.OrdinalIgnoreCase) ? id : $"{id} (unloaded)",
                    Enabled = !string.Equals(state, "not-loaded", StringComparison.OrdinalIgnoreCase),
                    ContextWindow = ctx,
                    SupportedEfforts = ModelEffortInference.InferEfforts(id, ProviderProtocol.OpenAIChat),
                };
                ModelCatalog.Enrich(spec);
                list.Add(spec);
            }

            return list;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string? TryStr(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;
}
