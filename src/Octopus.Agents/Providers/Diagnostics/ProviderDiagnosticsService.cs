using System.Buffers;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Octopus.Agents.Providers.Subscription;
using Octopus.Core.Agents;

namespace Octopus.Agents.Providers;

/// <summary>
/// Sends real upstream inference requests (streaming SSE or non-streaming JSON) across Anthropic Messages,
/// OpenAI Chat Completions, OpenAI Responses, and Gemini APIs to measure HTTP/TTFT/total timings and capture
/// sanitized diagnostics without ever exposing raw credentials. NativeAOT-safe (zero reflection).
/// </summary>
public sealed class ProviderDiagnosticsService : IProviderDiagnosticsService
{
    public const string DefaultPrompt = "Reply with OK.";
    public const int MaxRawBodyChars = 256 * 1024;

    private static readonly Lazy<HttpClient> SharedRemoteHttp = new(() => new HttpClient(new SocketsHttpHandler
    {
        UseProxy = true,
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    { Timeout = Timeout.InfiniteTimeSpan });

    private static readonly Lazy<HttpClient> SharedLoopbackHttp = new(() => new HttpClient(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    { Timeout = Timeout.InfiniteTimeSpan });

    private readonly IModelProviderService _providers;
    private readonly HttpClient? _httpClient;
    private readonly Func<ICoWorkProviderBridge?>? _coworkAccessor;
    private readonly Func<ITeamProviderBridge?>? _teamBridgeAccessor;
    private readonly Func<IProviderSubscriptionService?>? _subscriptionAccessor;

    public ProviderDiagnosticsService(
        IModelProviderService providers,
        HttpClient? httpClient = null,
        ICoWorkProviderBridge? cowork = null,
        Func<ICoWorkProviderBridge?>? coworkFactory = null,
        ITeamProviderBridge? teamBridge = null,
        Func<ITeamProviderBridge?>? teamBridgeFactory = null,
        Func<IProviderSubscriptionService?>? subscriptionFactory = null)
    {
        _providers = providers;
        _httpClient = httpClient;
        _coworkAccessor = coworkFactory ?? (cowork is null ? null : () => cowork);
        _teamBridgeAccessor = teamBridgeFactory ?? (teamBridge is null ? null : () => teamBridge);
        _subscriptionAccessor = subscriptionFactory;
    }

    public async Task<ProviderDiagnosticOutcome> TestModelAsync(
        ProviderDiagnosticRequest request,
        Action<ProviderDiagnosticProgress>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var modelId = request.ModelId?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return FailureOutcome(request, "Model ID is required.");
        }

        var maxTokens = Math.Clamp(request.MaxOutputTokens, 1, 16384);
        var prompt = string.IsNullOrWhiteSpace(request.Prompt) ? DefaultPrompt : request.Prompt.Trim();
        var timeout = TimeSpan.FromSeconds(Math.Clamp(request.TimeoutSeconds, 3, 180));

        var projected = request.Provider.WithProtocolView(request.Protocol);
        if (!string.IsNullOrWhiteSpace(request.OverrideBaseUrl))
        {
            projected.BaseUrl = request.OverrideBaseUrl.Trim().TrimEnd('/');
        }

        string? apiKey = null;
        using var subscriptionCreds = request.OverrideApiKey is null && request.Provider.IsCodexSubscription
            ? await TryResolveSubscriptionCredentialsAsync(projected, cancellationToken).ConfigureAwait(false)
            : null;
        if (request.OverrideApiKey is null && request.Provider.IsCodexSubscription)
        {
            if (subscriptionCreds is null)
            {
                return FailureOutcome(request, "No active Codex subscription account is available; sign in or import an account first.");
            }
        }
        else if (request.OverrideApiKey is null && TeamProviderIds.TryParse(request.Provider.Id, out var teamId, out _))
        {
            var bridge = _teamBridgeAccessor?.Invoke();
            if (bridge is null)
            {
                return FailureOutcome(request, "Octopus Team provider bridge is unavailable.");
            }
            var runtime = await bridge.ResolveRuntimeEndpointAsync(teamId, request.Protocol, cancellationToken).ConfigureAwait(false);
            if (runtime is null)
            {
                return FailureOutcome(request, "Octopus Team session is signed out or unavailable.");
            }
            projected.BaseUrl = runtime.BaseUrl;
            apiKey = runtime.LocalApiKey;
        }
        else if (request.OverrideApiKey is null && CoWorkProviderIds.IsCoWorkProvider(request.Provider.Id))
        {
            var cowork = _coworkAccessor?.Invoke();
            if (cowork is null)
            {
                return FailureOutcome(request, "CoWork provider bridge is unavailable.");
            }
            var runtime = await cowork.ResolveRuntimeEndpointAsync(request.Protocol, cancellationToken).ConfigureAwait(false);
            if (runtime is null)
            {
                return FailureOutcome(request, "CoWork is not linked or authorization expired.");
            }
            projected.BaseUrl = runtime.BaseUrl;
            apiKey = runtime.LocalApiKey;
        }
        else
        {
            apiKey = request.OverrideApiKey ?? await _providers.ReadSecretAsync(request.Provider.Id, cancellationToken).ConfigureAwait(false);
        }

        var baseUrl = ProviderRoute.BaseUrl(projected);
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) || baseUri.Scheme is not ("http" or "https"))
        {
            return FailureOutcome(request, "Invalid Base URL (must start with http:// or https://).");
        }

        var effectiveStream = subscriptionCreds is not null || request.Stream;
        var targetUrl = BuildInferenceUrl(request.Protocol, baseUri, modelId, effectiveStream);
        var sanitizedUrl = SanitizeUrl(targetUrl);
        var requestBody = BuildRequestBodyJson(request.Protocol, modelId, prompt, maxTokens, effectiveStream, request.ReasoningEffort);
        if (subscriptionCreds is not null && request.Protocol == ProviderProtocol.OpenAIResponses)
        {
            var shaped = CodexGatewayShaping.ShapeResponsesRequestBody(Encoding.UTF8.GetBytes(requestBody));
            requestBody = Encoding.UTF8.GetString(shaped.Body);
        }

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, targetUrl)
        {
            Content = new StringContent(requestBody, Encoding.UTF8, "application/json"),
        };
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(effectiveStream ? "text/event-stream" : "application/json"));
        if (subscriptionCreds is not null)
        {
            CodexGatewayShaping.ApplyCodexRequestHeaders(httpRequest, subscriptionCreds, stream: effectiveStream);
        }
        else
        {
            ProviderRoute.Authenticate(httpRequest, projected, apiKey);
        }

        var sanitizedReqHeaders = CollectSanitizedRequestHeaders(httpRequest);
        using var ownedProxyClient = _httpClient is null && !string.IsNullOrWhiteSpace(subscriptionCreds?.HttpProxy)
            ? CodexSubscriptionProtocol.CreateHttpClient(subscriptionCreds.HttpProxy, Timeout.InfiniteTimeSpan)
            : null;
        var client = _httpClient ?? ownedProxyClient ?? (baseUri.IsLoopback ? SharedLoopbackHttp.Value : SharedRemoteHttp.Value);

        onProgress?.Invoke(new ProviderDiagnosticProgress("connecting", null, null, null, null, null, "", "", "", null));

        var startTs = Stopwatch.GetTimestamp();
        int? statusCode = null;
        string? reasonPhrase = null;
        string? contentType = null;
        var httpResponseMs = 0;
        int? firstTokenMs = null;
        var responseHeaders = new List<ProviderDiagnosticHeader>();
        var preview = new StringBuilder();
        var thinking = new StringBuilder();
        var raw = new StringBuilder();
        var rawTruncated = false;
        ProviderDiagnosticUsage? usage = null;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linkedCts.CancelAfter(timeout);

        try
        {
            using var firstResponse = await client.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token).ConfigureAwait(false);
            HttpResponseMessage? retryResponse = null;
            if (firstResponse.StatusCode == System.Net.HttpStatusCode.Unauthorized
                && subscriptionCreds is { CanRefresh: true }
                && _subscriptionAccessor?.Invoke() is { } subSvc)
            {
                try
                {
                    var refreshed = await subSvc.RefreshAfterUnauthorizedAsync(projected, subscriptionCreds.AccountId, linkedCts.Token).ConfigureAwait(false);
                    using var retryReq = new HttpRequestMessage(HttpMethod.Post, targetUrl)
                    {
                        Content = new StringContent(requestBody, Encoding.UTF8, "application/json"),
                    };
                    retryReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(effectiveStream ? "text/event-stream" : "application/json"));
                    CodexGatewayShaping.ApplyCodexRequestHeaders(retryReq, refreshed, stream: effectiveStream);
                    retryResponse = await client.SendAsync(retryReq, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token).ConfigureAwait(false);
                }
                catch (SubscriptionAuthException)
                {
                }
            }

            using var ownedRetry = retryResponse;
            var response = ownedRetry ?? firstResponse;
            var headersTs = Stopwatch.GetTimestamp();
            httpResponseMs = ElapsedMs(startTs, headersTs);
            statusCode = (int)response.StatusCode;
            reasonPhrase = response.ReasonPhrase;
            contentType = response.Content.Headers.ContentType?.MediaType;
            responseHeaders = CollectSanitizedResponseHeaders(response);

            onProgress?.Invoke(new ProviderDiagnosticProgress(
                "streaming",
                statusCode,
                httpResponseMs,
                null,
                null,
                null,
                "",
                "",
                "",
                contentType));

            var isEventStream = effectiveStream
                && (string.Equals(contentType, "text/event-stream", StringComparison.OrdinalIgnoreCase)
                    || (response.IsSuccessStatusCode && string.IsNullOrWhiteSpace(contentType)));

            if (!response.IsSuccessStatusCode)
            {
                var errBody = await response.Content.ReadAsStringAsync(linkedCts.Token).ConfigureAwait(false);
                AppendRaw(raw, errBody, ref rawTruncated);
                var totalMs = ElapsedMs(startTs, Stopwatch.GetTimestamp());
                var errMsg = ExtractUpstreamErrorMessage(errBody) ?? $"HTTP {statusCode} ({reasonPhrase})";
                return new ProviderDiagnosticOutcome(
                    Succeeded: false,
                    ModelId: modelId,
                    Protocol: request.Protocol,
                    StatusCode: statusCode,
                    ReasonPhrase: reasonPhrase,
                    HttpResponseMs: httpResponseMs,
                    FirstTokenWaitMs: null,
                    TtftMs: null,
                    TotalMs: totalMs,
                    PreviewText: "",
                    ThinkingText: "",
                    RawBody: raw.ToString(),
                    RawBodyTruncated: rawTruncated,
                    ResponseContentType: contentType,
                    RequestMethod: "POST",
                    SanitizedRequestUrl: sanitizedUrl,
                    RequestBodyJson: requestBody,
                    RequestHeaders: sanitizedReqHeaders,
                    ResponseHeaders: responseHeaders,
                    ErrorMessage: errMsg);
            }

            if (isEventStream)
            {
                await using var stream = await response.Content.ReadAsStreamAsync(linkedCts.Token).ConfigureAwait(false);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                string? currentEvent = null;
                var lastProgressTs = headersTs;

                while (true)
                {
                    var line = await reader.ReadLineAsync(linkedCts.Token).ConfigureAwait(false);
                    if (line is null)
                    {
                        break;
                    }

                    AppendRaw(raw, line + "\n", ref rawTruncated);

                    if (line.Length == 0)
                    {
                        currentEvent = null;
                        continue;
                    }

                    if (line.StartsWith("event:", StringComparison.OrdinalIgnoreCase))
                    {
                        currentEvent = line[6..].Trim();
                        continue;
                    }

                    if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var payload = line[5..].Trim();
                    if (payload.Length == 0 || string.Equals(payload, "[DONE]", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var (textDelta, thinkingDelta, chunkUsage, chunkError) = ParseStreamChunk(request.Protocol, currentEvent, payload);
                    if (!string.IsNullOrEmpty(chunkError))
                    {
                        var errTotalMs = ElapsedMs(startTs, Stopwatch.GetTimestamp());
                        return new ProviderDiagnosticOutcome(
                            Succeeded: false,
                            ModelId: modelId,
                            Protocol: request.Protocol,
                            StatusCode: statusCode,
                            ReasonPhrase: reasonPhrase,
                            HttpResponseMs: httpResponseMs,
                            FirstTokenWaitMs: firstTokenMs is { } f ? Math.Max(0, f - httpResponseMs) : null,
                            TtftMs: firstTokenMs,
                            TotalMs: errTotalMs,
                            PreviewText: preview.ToString(),
                            ThinkingText: thinking.ToString(),
                            RawBody: raw.ToString(),
                            RawBodyTruncated: rawTruncated,
                            ResponseContentType: contentType,
                            RequestMethod: "POST",
                            SanitizedRequestUrl: sanitizedUrl,
                            RequestBodyJson: requestBody,
                            RequestHeaders: sanitizedReqHeaders,
                            ResponseHeaders: responseHeaders,
                            Usage: usage,
                            ErrorMessage: chunkError);
                    }

                    var hadToken = false;
                    if (!string.IsNullOrEmpty(textDelta))
                    {
                        preview.Append(textDelta);
                        hadToken = true;
                    }
                    if (!string.IsNullOrEmpty(thinkingDelta))
                    {
                        thinking.Append(thinkingDelta);
                        hadToken = true;
                    }
                    if (chunkUsage is not null)
                    {
                        usage = MergeUsage(usage, chunkUsage);
                    }

                    var nowTs = Stopwatch.GetTimestamp();
                    if (hadToken && firstTokenMs is null)
                    {
                        firstTokenMs = ElapsedMs(startTs, nowTs);
                    }

                    if (onProgress is not null && (hadToken || ElapsedMs(lastProgressTs, nowTs) >= 80))
                    {
                        lastProgressTs = nowTs;
                        onProgress(new ProviderDiagnosticProgress(
                            "streaming",
                            statusCode,
                            httpResponseMs,
                            firstTokenMs is { } f ? Math.Max(0, f - httpResponseMs) : null,
                            firstTokenMs,
                            ElapsedMs(startTs, nowTs),
                            preview.ToString(),
                            thinking.ToString(),
                            raw.ToString(),
                            contentType));
                    }
                }
            }
            else
            {
                var bodyText = await response.Content.ReadAsStringAsync(linkedCts.Token).ConfigureAwait(false);
                AppendRaw(raw, bodyText, ref rawTruncated);
                var (text, think, parsedUsage, parseError) = ParseCompleteBody(request.Protocol, bodyText);
                if (!string.IsNullOrEmpty(text)) preview.Append(text);
                if (!string.IsNullOrEmpty(think)) thinking.Append(think);
                usage = parsedUsage;
                if (preview.Length > 0 || thinking.Length > 0)
                {
                    firstTokenMs = ElapsedMs(startTs, Stopwatch.GetTimestamp());
                }

                if (!string.IsNullOrEmpty(parseError))
                {
                    var errTotalMs = ElapsedMs(startTs, Stopwatch.GetTimestamp());
                    return new ProviderDiagnosticOutcome(
                        Succeeded: false,
                        ModelId: modelId,
                        Protocol: request.Protocol,
                        StatusCode: statusCode,
                        ReasonPhrase: reasonPhrase,
                        HttpResponseMs: httpResponseMs,
                        FirstTokenWaitMs: firstTokenMs is { } f ? Math.Max(0, f - httpResponseMs) : null,
                        TtftMs: firstTokenMs,
                        TotalMs: errTotalMs,
                        PreviewText: preview.ToString(),
                        ThinkingText: thinking.ToString(),
                        RawBody: raw.ToString(),
                        RawBodyTruncated: rawTruncated,
                        ResponseContentType: contentType,
                        RequestMethod: "POST",
                        SanitizedRequestUrl: sanitizedUrl,
                        RequestBodyJson: requestBody,
                        RequestHeaders: sanitizedReqHeaders,
                        ResponseHeaders: responseHeaders,
                        Usage: usage,
                        ErrorMessage: parseError);
                }
            }

            var finalTotalMs = ElapsedMs(startTs, Stopwatch.GetTimestamp());
            var firstWaitMs = firstTokenMs is { } ft ? Math.Max(0, ft - httpResponseMs) : (int?)null;
            double? tokPerSec = null;
            if (usage?.OutputTokens is > 0 && finalTotalMs > 0)
            {
                var genMs = firstTokenMs is { } f && finalTotalMs > f ? finalTotalMs - f : finalTotalMs;
                if (genMs > 0)
                {
                    tokPerSec = Math.Round(usage.OutputTokens.Value * 1000.0 / genMs, 1);
                }
            }

            onProgress?.Invoke(new ProviderDiagnosticProgress(
                "completed",
                statusCode,
                httpResponseMs,
                firstWaitMs,
                firstTokenMs,
                finalTotalMs,
                preview.ToString(),
                thinking.ToString(),
                raw.ToString(),
                contentType));

            return new ProviderDiagnosticOutcome(
                Succeeded: true,
                ModelId: modelId,
                Protocol: request.Protocol,
                StatusCode: statusCode,
                ReasonPhrase: reasonPhrase,
                HttpResponseMs: httpResponseMs,
                FirstTokenWaitMs: firstWaitMs,
                TtftMs: firstTokenMs,
                TotalMs: finalTotalMs,
                PreviewText: preview.ToString(),
                ThinkingText: thinking.ToString(),
                RawBody: raw.ToString(),
                RawBodyTruncated: rawTruncated,
                ResponseContentType: contentType,
                RequestMethod: "POST",
                SanitizedRequestUrl: sanitizedUrl,
                RequestBodyJson: requestBody,
                RequestHeaders: sanitizedReqHeaders,
                ResponseHeaders: responseHeaders,
                Usage: usage,
                TokensPerSecond: tokPerSec,
                ErrorMessage: null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            var totalMs = ElapsedMs(startTs, Stopwatch.GetTimestamp());
            return new ProviderDiagnosticOutcome(
                Succeeded: false,
                ModelId: modelId,
                Protocol: request.Protocol,
                StatusCode: statusCode,
                ReasonPhrase: reasonPhrase,
                HttpResponseMs: httpResponseMs,
                FirstTokenWaitMs: firstTokenMs is { } f ? Math.Max(0, f - httpResponseMs) : null,
                TtftMs: firstTokenMs,
                TotalMs: totalMs,
                PreviewText: preview.ToString(),
                ThinkingText: thinking.ToString(),
                RawBody: raw.ToString(),
                RawBodyTruncated: rawTruncated,
                ResponseContentType: contentType,
                RequestMethod: "POST",
                SanitizedRequestUrl: sanitizedUrl,
                RequestBodyJson: requestBody,
                RequestHeaders: sanitizedReqHeaders,
                ResponseHeaders: responseHeaders,
                Usage: usage,
                ErrorMessage: "Test cancelled.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or IOException or JsonException)
        {
            var totalMs = ElapsedMs(startTs, Stopwatch.GetTimestamp());
            var msg = ex is OperationCanceledException or TaskCanceledException
                ? $"Request timed out after {timeout.TotalSeconds:0}s."
                : ex.Message;
            return new ProviderDiagnosticOutcome(
                Succeeded: false,
                ModelId: modelId,
                Protocol: request.Protocol,
                StatusCode: statusCode,
                ReasonPhrase: reasonPhrase,
                HttpResponseMs: httpResponseMs,
                FirstTokenWaitMs: firstTokenMs is { } f ? Math.Max(0, f - httpResponseMs) : null,
                TtftMs: firstTokenMs,
                TotalMs: totalMs,
                PreviewText: preview.ToString(),
                ThinkingText: thinking.ToString(),
                RawBody: raw.ToString(),
                RawBodyTruncated: rawTruncated,
                ResponseContentType: contentType,
                RequestMethod: "POST",
                SanitizedRequestUrl: sanitizedUrl,
                RequestBodyJson: requestBody,
                RequestHeaders: sanitizedReqHeaders,
                ResponseHeaders: responseHeaders,
                Usage: usage,
                ErrorMessage: msg);
        }
    }

    public async Task<IReadOnlyList<ProviderDiagnosticOutcome>> TestBatchAsync(
        ProviderBatchTestRequest request,
        Action<ProviderBatchModelEvent>? onModelEvent = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var modelIds = request.ModelIds
            .Where(static m => !string.IsNullOrWhiteSpace(m))
            .Select(static m => m.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (modelIds.Count == 0)
        {
            return [];
        }

        var results = new ProviderDiagnosticOutcome[modelIds.Count];
        var concurrency = Math.Clamp(request.MaxConcurrency, 1, 8);
        using var gate = new SemaphoreSlim(concurrency, concurrency);

        var tasks = new Task[modelIds.Count];
        for (var i = 0; i < modelIds.Count; i++)
        {
            var idx = i;
            var modelId = modelIds[idx];
            tasks[idx] = Task.Run(async () =>
            {
                try
                {
                    await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    results[idx] = FailureOutcome(
                        new ProviderDiagnosticRequest(request.Provider, request.Protocol, modelId),
                        "Test cancelled.");
                    return;
                }

                try
                {
                    onModelEvent?.Invoke(new ProviderBatchModelEvent(modelId, IsRunning: true, Outcome: null));
                    var singleReq = new ProviderDiagnosticRequest(
                        Provider: request.Provider,
                        Protocol: request.Protocol,
                        ModelId: modelId,
                        Stream: request.Stream,
                        MaxOutputTokens: request.MaxOutputTokens,
                        Prompt: request.Prompt,
                        OverrideBaseUrl: request.OverrideBaseUrl,
                        OverrideApiKey: request.OverrideApiKey,
                        TimeoutSeconds: request.TimeoutSeconds);
                    var outcome = await TestModelAsync(singleReq, onProgress: null, cancellationToken).ConfigureAwait(false);
                    results[idx] = outcome;
                    onModelEvent?.Invoke(new ProviderBatchModelEvent(modelId, IsRunning: false, Outcome: outcome));
                }
                finally
                {
                    gate.Release();
                }
            }, CancellationToken.None);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return results;
    }

    public static string ResolveEffectiveBaseUrl(ModelProviderRecord provider, ProviderProtocol protocol) =>
        ProviderRoute.BaseUrl(provider, protocol);

    public static string BuildInferenceUrl(ProviderProtocol protocol, Uri baseUri, string modelId, bool stream)
    {
        var prefix = baseUri.AbsolutePath.TrimEnd('/');
        var root = baseUri.GetLeftPart(UriPartial.Authority);

        switch (protocol)
        {
            case ProviderProtocol.Anthropic:
            {
                var path = prefix.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                    ? prefix + "/messages"
                    : prefix + "/v1/messages";
                return root + path;
            }
            case ProviderProtocol.OpenAIResponses:
            {
                var path = string.IsNullOrEmpty(prefix)
                    ? "/v1/responses"
                    : prefix + "/responses";
                return root + path;
            }
            case ProviderProtocol.Gemini:
            case ProviderProtocol.GeminiOfficialKey:
            {
                var escapedModel = Uri.EscapeDataString(modelId);
                var action = stream ? "streamGenerateContent?alt=sse" : "generateContent";
                var path = prefix.EndsWith("/v1beta", StringComparison.OrdinalIgnoreCase)
                    ? $"{prefix}/models/{escapedModel}:{action}"
                    : $"{prefix}/v1beta/models/{escapedModel}:{action}";
                return root + path;
            }
            default:
            {
                var path = string.IsNullOrEmpty(prefix)
                    ? "/v1/chat/completions"
                    : prefix + "/chat/completions";
                return root + path;
            }
        }
    }

    public async Task<ProviderEffortProbeResult> ProbeSupportedEffortsAsync(
        ModelProviderRecord provider,
        ProviderProtocol protocol,
        string modelId,
        IReadOnlyList<string>? candidateEfforts = null,
        string? overrideBaseUrl = null,
        string? overrideApiKey = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var trimmedModel = modelId?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(trimmedModel))
        {
            return new ProviderEffortProbeResult(false, [], ErrorMessage: "Model ID is required.");
        }

        IReadOnlyList<string> candidates = candidateEfforts is { Count: > 0 }
            ? [.. candidateEfforts.Where(static e => !string.IsNullOrWhiteSpace(e)).Select(static e => e.Trim().ToLowerInvariant()).Distinct(StringComparer.OrdinalIgnoreCase)]
            : ["minimal", "low", "medium", "high", "xhigh", "max"];
        if (candidates.Count == 0)
        {
            return new ProviderEffortProbeResult(false, [], ErrorMessage: "No candidate reasoning effort levels to probe.");
        }

        var outcomes = new ProviderDiagnosticOutcome[candidates.Count];
        using var gate = new SemaphoreSlim(3, 3);
        var tasks = new Task[candidates.Count];
        for (var i = 0; i < candidates.Count; i++)
        {
            var index = i;
            var effort = candidates[i];
            tasks[i] = Task.Run(async () =>
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var req = new ProviderDiagnosticRequest(
                        Provider: provider,
                        Protocol: protocol,
                        ModelId: trimmedModel,
                        Stream: false,
                        MaxOutputTokens: 16,
                        Prompt: "Reply OK.",
                        OverrideBaseUrl: overrideBaseUrl,
                        OverrideApiKey: overrideApiKey,
                        TimeoutSeconds: 12,
                        ReasoningEffort: effort);
                    outcomes[index] = await TestModelAsync(req, onProgress: null, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    gate.Release();
                }
            }, cancellationToken);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        var accepted = new List<string>();
        var hinted = new List<string>();
        string? lastError = null;
        for (var i = 0; i < outcomes.Length; i++)
        {
            var outcome = outcomes[i];
            if (outcome.Succeeded)
            {
                accepted.Add(candidates[i]);
            }
            else
            {
                lastError ??= outcome.ErrorMessage;
                ExtractHintedEffortsFromError(outcome.ErrorMessage, hinted);
                ExtractHintedEffortsFromError(outcome.RawBody, hinted);
            }
        }

        if (accepted.Count > 0)
        {
            var ordered = ModelEffortInference.SortByEffortRank(accepted, static e => e);
            return new ProviderEffortProbeResult(
                Succeeded: true,
                SupportedEfforts: ordered,
                Summary: string.Join(", ", ordered));
        }

        if (hinted.Count > 0)
        {
            var orderedHinted = ModelEffortInference.SortByEffortRank(
                hinted.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                static e => e);
            return new ProviderEffortProbeResult(
                Succeeded: true,
                SupportedEfforts: orderedHinted,
                Summary: string.Join(", ", orderedHinted));
        }

        return new ProviderEffortProbeResult(
            Succeeded: false,
            SupportedEfforts: [],
            ErrorMessage: lastError ?? "Upstream did not accept any probed reasoning effort levels.");
    }

    private static void ExtractHintedEffortsFromError(string? text, List<string> target)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        // OpenAI / compatible gateways often report: "Supported values are: 'low', 'medium', 'high', 'xhigh'."
        var markerIndex = text.IndexOf("supported values", StringComparison.OrdinalIgnoreCase);
        if (markerIndex < 0)
        {
            markerIndex = text.IndexOf("must be one of", StringComparison.OrdinalIgnoreCase);
        }

        if (markerIndex < 0)
        {
            return;
        }

        var slice = text[markerIndex..Math.Min(text.Length, markerIndex + 240)];
        foreach (var token in KnownProbeHintTokens)
        {
            if (slice.Contains($"'{token}'", StringComparison.OrdinalIgnoreCase)
                || slice.Contains($"\"{token}\"", StringComparison.OrdinalIgnoreCase)
                || slice.Contains($"`{token}`", StringComparison.OrdinalIgnoreCase))
            {
                target.Add(token);
            }
        }
    }

    private static readonly string[] KnownProbeHintTokens =
        ["none", "minimal", "low", "medium", "high", "xhigh", "max", "ultra", "persistent"];

    public static string BuildRequestBodyJson(
        ProviderProtocol protocol,
        string modelId,
        string prompt,
        int maxOutputTokens,
        bool stream,
        string? reasoningEffort = null)
    {
        var trimmedEffort = string.IsNullOrWhiteSpace(reasoningEffort) ? null : reasoningEffort.Trim();
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            switch (protocol)
            {
                case ProviderProtocol.Anthropic:
                    writer.WriteString("model", modelId);
                    writer.WriteNumber("max_tokens", maxOutputTokens);
                    writer.WriteBoolean("stream", stream);
                    if (trimmedEffort is not null)
                    {
                        writer.WritePropertyName("output_config");
                        writer.WriteStartObject();
                        writer.WriteString("effort", trimmedEffort);
                        writer.WriteEndObject();
                    }
                    writer.WritePropertyName("messages");
                    writer.WriteStartArray();
                    writer.WriteStartObject();
                    writer.WriteString("role", "user");
                    writer.WriteString("content", prompt);
                    writer.WriteEndObject();
                    writer.WriteEndArray();
                    break;
                case ProviderProtocol.OpenAIResponses:
                    writer.WriteString("model", modelId);
                    writer.WriteNumber("max_output_tokens", maxOutputTokens);
                    writer.WriteBoolean("stream", stream);
                    if (trimmedEffort is not null)
                    {
                        writer.WritePropertyName("reasoning");
                        writer.WriteStartObject();
                        writer.WriteString("effort", trimmedEffort);
                        writer.WriteEndObject();
                    }
                    writer.WriteString("input", prompt);
                    break;
                case ProviderProtocol.Gemini:
                case ProviderProtocol.GeminiOfficialKey:
                    writer.WritePropertyName("contents");
                    writer.WriteStartArray();
                    writer.WriteStartObject();
                    writer.WriteString("role", "user");
                    writer.WritePropertyName("parts");
                    writer.WriteStartArray();
                    writer.WriteStartObject();
                    writer.WriteString("text", prompt);
                    writer.WriteEndObject();
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                    writer.WriteEndArray();
                    writer.WritePropertyName("generationConfig");
                    writer.WriteStartObject();
                    writer.WriteNumber("maxOutputTokens", maxOutputTokens);
                    if (trimmedEffort is not null)
                    {
                        writer.WritePropertyName("thinkingConfig");
                        writer.WriteStartObject();
                        writer.WriteString("thinkingLevel", trimmedEffort.ToUpperInvariant());
                        writer.WriteEndObject();
                    }
                    writer.WriteEndObject();
                    break;
                default:
                    writer.WriteString("model", modelId);
                    writer.WriteNumber("max_tokens", maxOutputTokens);
                    writer.WriteBoolean("stream", stream);
                    if (trimmedEffort is not null)
                    {
                        writer.WriteString("reasoning_effort", trimmedEffort);
                    }
                    writer.WritePropertyName("messages");
                    writer.WriteStartArray();
                    writer.WriteStartObject();
                    writer.WriteString("role", "user");
                    writer.WriteString("content", prompt);
                    writer.WriteEndObject();
                    writer.WriteEndArray();
                    break;
            }
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static string RedactHeaderValue(string headerName, string rawValue)
    {
        if (string.IsNullOrEmpty(rawValue))
        {
            return rawValue;
        }

        var lower = headerName.ToLowerInvariant();
        var isSensitive = lower is "authorization" or "proxy-authorization" or "x-api-key" or "x-goog-api-key" or "api-key"
            or "cookie" or "set-cookie"
            || lower.Contains("token", StringComparison.Ordinal)
            || lower.Contains("secret", StringComparison.Ordinal)
            || lower.Contains("api-key", StringComparison.Ordinal)
            || lower.Contains("apikey", StringComparison.Ordinal);

        if (!isSensitive)
        {
            return rawValue;
        }

        if (lower is "cookie" or "set-cookie")
        {
            return "[REDACTED]";
        }

        var trimmed = rawValue.Trim();
        var prefix = "";
        var secretPart = trimmed;
        var space = trimmed.IndexOf(' ');
        if (space > 0 && space < 16)
        {
            prefix = trimmed[..(space + 1)];
            secretPart = trimmed[(space + 1)..].Trim();
        }

        if (secretPart.Length <= 8)
        {
            return prefix + "***";
        }

        return $"{prefix}{secretPart[..4]}***{secretPart[^4..]}";
    }

    public static string SanitizeUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Query))
        {
            return url;
        }

        var pairs = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
        var sanitized = new List<string>(pairs.Length);
        foreach (var pair in pairs)
        {
            var eq = pair.IndexOf('=');
            var key = eq >= 0 ? pair[..eq] : pair;
            var lower = key.ToLowerInvariant();
            if (lower is "key" or "api_key" or "apikey" or "token" or "access_token")
            {
                sanitized.Add($"{key}=[REDACTED]");
            }
            else
            {
                sanitized.Add(pair);
            }
        }

        var builder = new UriBuilder(uri) { Query = string.Join('&', sanitized) };
        return builder.Uri.AbsoluteUri;
    }

    private static List<ProviderDiagnosticHeader> CollectSanitizedRequestHeaders(HttpRequestMessage request)
    {
        var list = new List<ProviderDiagnosticHeader>();
        foreach (var (name, values) in request.Headers)
        {
            list.Add(new ProviderDiagnosticHeader(name, RedactHeaderValue(name, string.Join(", ", values))));
        }

        if (request.Content is not null)
        {
            foreach (var (name, values) in request.Content.Headers)
            {
                list.Add(new ProviderDiagnosticHeader(name, RedactHeaderValue(name, string.Join(", ", values))));
            }
        }

        return list;
    }

    private static List<ProviderDiagnosticHeader> CollectSanitizedResponseHeaders(HttpResponseMessage response)
    {
        var list = new List<ProviderDiagnosticHeader>();
        foreach (var (name, values) in response.Headers)
        {
            list.Add(new ProviderDiagnosticHeader(name, RedactHeaderValue(name, string.Join(", ", values))));
        }

        foreach (var (name, values) in response.Content.Headers)
        {
            list.Add(new ProviderDiagnosticHeader(name, RedactHeaderValue(name, string.Join(", ", values))));
        }

        return list;
    }

    private static (string? Text, string? Thinking, ProviderDiagnosticUsage? Usage, string? Error) ParseStreamChunk(
        ProviderProtocol protocol,
        string? eventName,
        string payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (null, null, null, null);
            }

            if (TryExtractErrorObject(root) is { } err)
            {
                return (null, null, null, err);
            }

            return protocol switch
            {
                ProviderProtocol.Anthropic => ParseAnthropicStreamChunk(root, eventName),
                ProviderProtocol.OpenAIResponses => ParseOpenAiResponsesStreamChunk(root, eventName),
                ProviderProtocol.Gemini or ProviderProtocol.GeminiOfficialKey => ParseGeminiBodyOrChunk(root),
                _ => ParseOpenAiChatStreamChunk(root),
            };
        }
        catch (JsonException)
        {
            return (null, null, null, null);
        }
    }

    private static (string? Text, string? Thinking, ProviderDiagnosticUsage? Usage, string? Error) ParseCompleteBody(
        ProviderProtocol protocol,
        string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (null, null, null, null);
            }

            if (TryExtractErrorObject(root) is { } err)
            {
                return (null, null, null, err);
            }

            return protocol switch
            {
                ProviderProtocol.Anthropic => ParseAnthropicComplete(root),
                ProviderProtocol.OpenAIResponses => ParseOpenAiResponsesComplete(root),
                ProviderProtocol.Gemini or ProviderProtocol.GeminiOfficialKey => ParseGeminiBodyOrChunk(root),
                _ => ParseOpenAiChatComplete(root),
            };
        }
        catch (JsonException)
        {
            return (body.Trim(), null, null, null);
        }
    }

    private static (string? Text, string? Thinking, ProviderDiagnosticUsage? Usage, string? Error) ParseAnthropicStreamChunk(
        JsonElement root,
        string? eventName)
    {
        var type = TryGetString(root, "type") ?? eventName;
        if (string.Equals(type, "content_block_delta", StringComparison.OrdinalIgnoreCase)
            && root.TryGetProperty("delta", out var delta)
            && delta.ValueKind == JsonValueKind.Object)
        {
            var deltaType = TryGetString(delta, "type");
            if (string.Equals(deltaType, "text_delta", StringComparison.OrdinalIgnoreCase))
            {
                return (TryGetString(delta, "text"), null, null, null);
            }
            if (string.Equals(deltaType, "thinking_delta", StringComparison.OrdinalIgnoreCase))
            {
                return (null, TryGetString(delta, "thinking"), null, null);
            }
        }
        else if (string.Equals(type, "message_start", StringComparison.OrdinalIgnoreCase)
            && root.TryGetProperty("message", out var msg)
            && msg.ValueKind == JsonValueKind.Object
            && msg.TryGetProperty("usage", out var startUsage))
        {
            return (null, null, ParseAnthropicUsage(startUsage), null);
        }
        else if (string.Equals(type, "message_delta", StringComparison.OrdinalIgnoreCase)
            && root.TryGetProperty("usage", out var deltaUsage))
        {
            return (null, null, ParseAnthropicUsage(deltaUsage), null);
        }

        return (null, null, null, null);
    }

    private static (string? Text, string? Thinking, ProviderDiagnosticUsage? Usage, string? Error) ParseAnthropicComplete(JsonElement root)
    {
        var text = new StringBuilder();
        var think = new StringBuilder();
        if (root.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
            {
                if (block.ValueKind != JsonValueKind.Object) continue;
                var bType = TryGetString(block, "type");
                if (string.Equals(bType, "thinking", StringComparison.OrdinalIgnoreCase))
                {
                    think.Append(TryGetString(block, "thinking"));
                }
                else if (string.Equals(bType, "text", StringComparison.OrdinalIgnoreCase))
                {
                    text.Append(TryGetString(block, "text"));
                }
            }
        }

        var usage = root.TryGetProperty("usage", out var u) ? ParseAnthropicUsage(u) : null;
        return (text.ToString(), think.ToString(), usage, null);
    }

    private static (string? Text, string? Thinking, ProviderDiagnosticUsage? Usage, string? Error) ParseOpenAiChatStreamChunk(JsonElement root)
    {
        string? text = null;
        string? thinking = null;
        if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0)
        {
            var first = choices[0];
            if (first.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
            {
                text = TryGetString(delta, "content");
                thinking = TryGetString(delta, "reasoning_content") ?? TryGetString(delta, "reasoning");
            }
        }

        var usage = root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object
            ? ParseOpenAiUsage(u)
            : null;
        return (text, thinking, usage, null);
    }

    private static (string? Text, string? Thinking, ProviderDiagnosticUsage? Usage, string? Error) ParseOpenAiChatComplete(JsonElement root)
    {
        string? text = null;
        string? thinking = null;
        if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0)
        {
            var first = choices[0];
            if (first.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.Object)
            {
                text = TryGetString(msg, "content");
                thinking = TryGetString(msg, "reasoning_content") ?? TryGetString(msg, "reasoning");
            }
        }

        var usage = root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object
            ? ParseOpenAiUsage(u)
            : null;
        return (text, thinking, usage, null);
    }

    private static (string? Text, string? Thinking, ProviderDiagnosticUsage? Usage, string? Error) ParseOpenAiResponsesStreamChunk(
        JsonElement root,
        string? eventName)
    {
        var type = TryGetString(root, "type") ?? eventName;
        if (string.Equals(type, "response.output_text.delta", StringComparison.OrdinalIgnoreCase))
        {
            return (TryGetString(root, "delta"), null, null, null);
        }
        if (string.Equals(type, "response.reasoning_summary_text.delta", StringComparison.OrdinalIgnoreCase)
            || string.Equals(type, "response.reasoning_text.delta", StringComparison.OrdinalIgnoreCase))
        {
            return (null, TryGetString(root, "delta"), null, null);
        }
        if (string.Equals(type, "response.completed", StringComparison.OrdinalIgnoreCase)
            && root.TryGetProperty("response", out var resp)
            && resp.ValueKind == JsonValueKind.Object
            && resp.TryGetProperty("usage", out var u)
            && u.ValueKind == JsonValueKind.Object)
        {
            return (null, null, ParseOpenAiUsage(u), null);
        }

        return (null, null, null, null);
    }

    private static (string? Text, string? Thinking, ProviderDiagnosticUsage? Usage, string? Error) ParseOpenAiResponsesComplete(JsonElement root)
    {
        var text = new StringBuilder();
        var think = new StringBuilder();
        if (TryGetString(root, "output_text") is { Length: > 0 } direct)
        {
            text.Append(direct);
        }
        else if (root.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in output.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                {
                    foreach (var part in content.EnumerateArray())
                    {
                        if (part.ValueKind != JsonValueKind.Object) continue;
                        var pType = TryGetString(part, "type");
                        if (pType is "output_text" or "text")
                        {
                            text.Append(TryGetString(part, "text"));
                        }
                        else if (pType is "reasoning_text" or "summary_text")
                        {
                            think.Append(TryGetString(part, "text"));
                        }
                    }
                }
            }
        }

        var usage = root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object
            ? ParseOpenAiUsage(u)
            : null;
        return (text.ToString(), think.ToString(), usage, null);
    }

    private static (string? Text, string? Thinking, ProviderDiagnosticUsage? Usage, string? Error) ParseGeminiBodyOrChunk(JsonElement root)
    {
        var text = new StringBuilder();
        var think = new StringBuilder();
        if (root.TryGetProperty("candidates", out var candidates) && candidates.ValueKind == JsonValueKind.Array && candidates.GetArrayLength() > 0)
        {
            var first = candidates[0];
            if (first.TryGetProperty("content", out var content)
                && content.ValueKind == JsonValueKind.Object
                && content.TryGetProperty("parts", out var parts)
                && parts.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in parts.EnumerateArray())
                {
                    if (part.ValueKind != JsonValueKind.Object) continue;
                    var chunk = TryGetString(part, "text");
                    if (string.IsNullOrEmpty(chunk)) continue;
                    if (part.TryGetProperty("thought", out var thoughtEl) && thoughtEl.ValueKind == JsonValueKind.True)
                    {
                        think.Append(chunk);
                    }
                    else
                    {
                        text.Append(chunk);
                    }
                }
            }
        }

        ProviderDiagnosticUsage? usage = null;
        if (root.TryGetProperty("usageMetadata", out var meta) && meta.ValueKind == JsonValueKind.Object)
        {
            usage = new ProviderDiagnosticUsage(
                InputTokens: TryGetInt(meta, "promptTokenCount"),
                OutputTokens: TryGetInt(meta, "candidatesTokenCount"),
                CacheReadTokens: TryGetInt(meta, "cachedContentTokenCount"));
        }

        return (text.Length > 0 ? text.ToString() : null, think.Length > 0 ? think.ToString() : null, usage, null);
    }

    private static ProviderDiagnosticUsage ParseAnthropicUsage(JsonElement u) => new(
        InputTokens: TryGetInt(u, "input_tokens"),
        OutputTokens: TryGetInt(u, "output_tokens"),
        CacheReadTokens: TryGetInt(u, "cache_read_input_tokens"),
        CacheCreationTokens: TryGetInt(u, "cache_creation_input_tokens"));

    private static ProviderDiagnosticUsage ParseOpenAiUsage(JsonElement u) => new(
        InputTokens: TryGetInt(u, "prompt_tokens") ?? TryGetInt(u, "input_tokens"),
        OutputTokens: TryGetInt(u, "completion_tokens") ?? TryGetInt(u, "output_tokens"));

    private static ProviderDiagnosticUsage MergeUsage(ProviderDiagnosticUsage? prev, ProviderDiagnosticUsage next) => new(
        InputTokens: next.InputTokens ?? prev?.InputTokens,
        OutputTokens: next.OutputTokens ?? prev?.OutputTokens,
        CacheReadTokens: next.CacheReadTokens ?? prev?.CacheReadTokens,
        CacheCreationTokens: next.CacheCreationTokens ?? prev?.CacheCreationTokens);

    private static string? ExtractUpstreamErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            return TryExtractErrorObject(doc.RootElement);
        }
        catch (JsonException)
        {
            var trimmed = body.Trim();
            return trimmed.Length > 240 ? trimmed[..240] + "…" : trimmed;
        }
    }

    private static string? TryExtractErrorObject(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (root.TryGetProperty("error", out var err))
        {
            if (err.ValueKind == JsonValueKind.String) return err.GetString();
            if (err.ValueKind == JsonValueKind.Object)
            {
                return TryGetString(err, "message") ?? TryGetString(err, "type") ?? TryGetString(err, "code");
            }
        }
        return null;
    }

    private static void AppendRaw(StringBuilder raw, string text, ref bool truncated)
    {
        if (truncated || string.IsNullOrEmpty(text)) return;
        var remaining = MaxRawBodyChars - raw.Length;
        if (remaining <= 0)
        {
            truncated = true;
            return;
        }
        if (text.Length > remaining)
        {
            raw.Append(text, 0, remaining);
            truncated = true;
        }
        else
        {
            raw.Append(text);
        }
    }

    private async Task<ResolvedSubscriptionCredentials?> TryResolveSubscriptionCredentialsAsync(
        ModelProviderRecord provider,
        CancellationToken cancellationToken)
    {
        var subscriptions = _subscriptionAccessor?.Invoke();
        if (subscriptions is null)
        {
            return null;
        }

        try
        {
            return await subscriptions.ResolveCredentialsAsync(provider, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (SubscriptionAuthException)
        {
            return null;
        }
    }

    private static ProviderDiagnosticOutcome FailureOutcome(ProviderDiagnosticRequest request, string error) => new(
        Succeeded: false,
        ModelId: request.ModelId,
        Protocol: request.Protocol,
        StatusCode: null,
        ReasonPhrase: null,
        HttpResponseMs: 0,
        FirstTokenWaitMs: null,
        TtftMs: null,
        TotalMs: 0,
        PreviewText: "",
        ThinkingText: "",
        RawBody: "",
        RawBodyTruncated: false,
        ResponseContentType: null,
        RequestMethod: "POST",
        SanitizedRequestUrl: "",
        RequestBodyJson: "",
        RequestHeaders: [],
        ResponseHeaders: [],
        ErrorMessage: error);

    private static int ElapsedMs(long startTs, long endTs) =>
        Math.Max(0, (int)Stopwatch.GetElapsedTime(startTs, endTs).TotalMilliseconds);

    private static string? TryGetString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static int? TryGetInt(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var val) ? val : null;
}
