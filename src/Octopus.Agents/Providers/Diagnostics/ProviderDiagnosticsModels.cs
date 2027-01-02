using Octopus.Core.Agents;

namespace Octopus.Agents.Providers;

/// <summary>Request parameters for running a real upstream model inference diagnostic test.</summary>
public sealed record ProviderDiagnosticRequest(
    ModelProviderRecord Provider,
    ProviderProtocol Protocol,
    string ModelId,
    bool Stream = true,
    int MaxOutputTokens = 256,
    string? Prompt = null,
    string? OverrideBaseUrl = null,
    string? OverrideApiKey = null,
    int TimeoutSeconds = 30,
    string? ReasoningEffort = null);

/// <summary>Result of probing which reasoning/thinking effort levels a model accepts on an upstream provider (#633).</summary>
public sealed record ProviderEffortProbeResult(
    bool Succeeded,
    IReadOnlyList<string> SupportedEfforts,
    string? Summary = null,
    string? ErrorMessage = null);

/// <summary>Token usage counters extracted from an upstream response when available.</summary>
public sealed record ProviderDiagnosticUsage(
    int? InputTokens = null,
    int? OutputTokens = null,
    int? CacheReadTokens = null,
    int? CacheCreationTokens = null);

/// <summary>One sanitized HTTP header displayed in the test diagnostic tabs.</summary>
public sealed record ProviderDiagnosticHeader(string Name, string Value);

/// <summary>Live streaming progress snapshot pushed to the UI while a single-model test runs.</summary>
public sealed record ProviderDiagnosticProgress(
    string Phase,
    int? StatusCode,
    int? HttpResponseMs,
    int? FirstTokenWaitMs,
    int? TtftMs,
    int? TotalMs,
    string PreviewText,
    string ThinkingText,
    string RawBody,
    string? ResponseContentType);

/// <summary>Complete outcome of a single-model upstream inference test, including timings and sanitized diagnostics.</summary>
public sealed record ProviderDiagnosticOutcome(
    bool Succeeded,
    string ModelId,
    ProviderProtocol Protocol,
    int? StatusCode,
    string? ReasonPhrase,
    int HttpResponseMs,
    int? FirstTokenWaitMs,
    int? TtftMs,
    int TotalMs,
    string PreviewText,
    string ThinkingText,
    string RawBody,
    bool RawBodyTruncated,
    string? ResponseContentType,
    string RequestMethod,
    string SanitizedRequestUrl,
    string RequestBodyJson,
    IReadOnlyList<ProviderDiagnosticHeader> RequestHeaders,
    IReadOnlyList<ProviderDiagnosticHeader> ResponseHeaders,
    ProviderDiagnosticUsage? Usage = null,
    double? TokensPerSecond = null,
    string? ErrorMessage = null);

/// <summary>Request parameters for running a concurrent batch of model inference tests against one provider.</summary>
public sealed record ProviderBatchTestRequest(
    ModelProviderRecord Provider,
    ProviderProtocol Protocol,
    IReadOnlyList<string> ModelIds,
    bool Stream = true,
    int MaxOutputTokens = 256,
    string? Prompt = null,
    string? OverrideBaseUrl = null,
    string? OverrideApiKey = null,
    int MaxConcurrency = 3,
    int TimeoutSeconds = 30);

/// <summary>Per-model lifecycle update emitted during a batch provider test run.</summary>
public sealed record ProviderBatchModelEvent(
    string ModelId,
    bool IsRunning,
    ProviderDiagnosticOutcome? Outcome);

/// <summary>Runs real single-model and batch inference diagnostic tests across all supported wire protocols.</summary>
public interface IProviderDiagnosticsService
{
    Task<ProviderDiagnosticOutcome> TestModelAsync(
        ProviderDiagnosticRequest request,
        Action<ProviderDiagnosticProgress>? onProgress = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ProviderDiagnosticOutcome>> TestBatchAsync(
        ProviderBatchTestRequest request,
        Action<ProviderBatchModelEvent>? onModelEvent = null,
        CancellationToken cancellationToken = default);

    Task<ProviderEffortProbeResult> ProbeSupportedEffortsAsync(
        ModelProviderRecord provider,
        ProviderProtocol protocol,
        string modelId,
        IReadOnlyList<string>? candidateEfforts = null,
        string? overrideBaseUrl = null,
        string? overrideApiKey = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new ProviderEffortProbeResult(false, [], ErrorMessage: "Effort probing is not available."));
}
