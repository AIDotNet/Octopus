namespace Octopus.Acp.Protocol;

/// <summary>
/// Provider-normalized breakdown of an <see cref="AcpUsage"/> payload.
/// Reconciles inclusive providers (OpenAI, DeepSeek, Gemini, Grok, Copilot, where <c>InputTokens</c> already
/// includes <c>CachedReadTokens</c>) and exclusive providers (Anthropic/Claude, Codex-ACP, Devin, Antigravity,
/// where <c>InputTokens</c> counts only uncached input tokens).
/// </summary>
public readonly record struct AcpUsageMetrics(
    long PromptInputTokens,
    long UncachedInputTokens,
    long CachedReadTokens,
    long CachedWriteTokens,
    long OutputTokens,
    long ThoughtTokens,
    long NormalizedTotalTokens,
    double? CacheHitRate,
    bool InputIncludesCacheRead,
    bool InputIncludesCacheWrite,
    bool OutputIncludesThought)
{
    public static AcpUsageMetrics Analyze(AcpUsage? usage)
    {
        if (usage is null)
        {
            return default;
        }

        return Analyze(
            usage.InputTokens,
            usage.OutputTokens,
            usage.ThoughtTokens ?? 0,
            usage.CachedReadTokens ?? 0,
            usage.CachedWriteTokens ?? 0,
            usage.TotalTokens,
            usage.CachedReadTokens.HasValue);
    }

    public static AcpUsageMetrics Analyze(
        long inputTokens,
        long outputTokens,
        long thoughtTokens,
        long cachedReadTokens,
        long cachedWriteTokens,
        long totalTokens,
        bool hasCachedField)
    {
        var input = Math.Max(0, inputTokens);
        var output = Math.Max(0, outputTokens);
        var thought = Math.Max(0, thoughtTokens);
        var cachedRead = Math.Max(0, cachedReadTokens);
        var cachedWrite = Math.Max(0, cachedWriteTokens);
        var reportedTotal = Math.Max(0, totalTokens);

        var (promptInput, inputIncludesCacheRead, inputIncludesCacheWrite) = ResolveInputAccounting(
            input,
            output,
            thought,
            cachedRead,
            cachedWrite,
            reportedTotal);

        var uncachedInput = inputIncludesCacheRead
            ? Math.Max(0, input - cachedRead - (inputIncludesCacheWrite ? cachedWrite : 0))
            : input;

        var outputIncludesThought = IsThoughtEmbeddedInOutput(promptInput, output, thought, reportedTotal);
        var normalizedTotal = reportedTotal > 0
            ? reportedTotal
            : promptInput + output + (outputIncludesThought ? 0 : thought);

        double? cacheHitRate = null;
        if ((hasCachedField || cachedRead > 0) && promptInput > 0)
        {
            cacheHitRate = Math.Clamp((double)cachedRead / promptInput, 0.0, 1.0);
        }

        return new AcpUsageMetrics(
            PromptInputTokens: promptInput,
            UncachedInputTokens: uncachedInput,
            CachedReadTokens: cachedRead,
            CachedWriteTokens: cachedWrite,
            OutputTokens: output,
            ThoughtTokens: thought,
            NormalizedTotalTokens: normalizedTotal,
            CacheHitRate: cacheHitRate,
            InputIncludesCacheRead: inputIncludesCacheRead,
            InputIncludesCacheWrite: inputIncludesCacheWrite,
            OutputIncludesThought: outputIncludesThought);
    }

    private static (long PromptInput, bool IncludesCacheRead, bool IncludesCacheWrite) ResolveInputAccounting(
        long input,
        long output,
        long thought,
        long cachedRead,
        long cachedWrite,
        long reportedTotal)
    {
        if (input == 0)
        {
            return (cachedRead + cachedWrite, false, false);
        }

        if (cachedRead == 0 && cachedWrite == 0)
        {
            return (input, true, true);
        }

        // Cached read tokens cannot be a subset of input tokens when they exceed input tokens.
        if (cachedRead > input)
        {
            return (input + cachedRead + cachedWrite, false, false);
        }

        var canBeFullyInclusive = cachedRead + cachedWrite <= input;
        var exclusivePrompt = input + cachedRead + cachedWrite;

        if (reportedTotal > 0)
        {
            var exclusiveErr = MinTotalError(reportedTotal, exclusivePrompt, output, thought);
            var exclusiveTolerance = Math.Max(64, exclusivePrompt / 20);

            if (canBeFullyInclusive)
            {
                var inclusiveErr = MinTotalError(reportedTotal, input, output, thought);
                var bestPrompt = input;
                var bestErr = inclusiveErr;
                var bestIncludesRead = true;
                var bestIncludesWrite = true;

                if (cachedRead > 0 && cachedWrite > 0)
                {
                    var hybridPrompt = input + cachedWrite;
                    var hybridErr = MinTotalError(reportedTotal, hybridPrompt, output, thought);
                    var hybridTolerance = Math.Max(64, hybridPrompt / 20);
                    if (hybridErr < bestErr && hybridErr <= hybridTolerance)
                    {
                        bestPrompt = hybridPrompt;
                        bestErr = hybridErr;
                        bestIncludesRead = true;
                        bestIncludesWrite = false;
                    }
                }

                if (exclusiveErr < bestErr && exclusiveErr <= exclusiveTolerance)
                {
                    return (exclusivePrompt, false, false);
                }

                return (bestPrompt, bestIncludesRead, bestIncludesWrite);
            }

            // cachedRead <= input but cachedRead + cachedWrite > input (e.g. Anthropic cold cache or hybrid).
            if (cachedRead > 0 && cachedWrite > 0)
            {
                var hybridPrompt = input + cachedWrite;
                var hybridErr = MinTotalError(reportedTotal, hybridPrompt, output, thought);
                var hybridTolerance = Math.Max(64, hybridPrompt / 20);
                if (hybridErr < exclusiveErr && hybridErr <= hybridTolerance)
                {
                    return (hybridPrompt, true, false);
                }
            }

            return (exclusivePrompt, false, false);
        }

        // TotalTokens omitted: inclusive providers (OpenAI / DeepSeek / Gemini / Grok / Copilot) satisfy
        // cachedRead + cachedWrite <= input; Anthropic-style cold/warm cache with cachedRead + cachedWrite > input is exclusive.
        if (!canBeFullyInclusive)
        {
            return (exclusivePrompt, false, false);
        }

        return (input, true, true);
    }

    private static long MinTotalError(long reportedTotal, long promptInput, long output, long thought)
    {
        var withSeparateThought = Math.Abs(reportedTotal - (promptInput + output + thought));
        if (thought <= 0 || thought > output)
        {
            return withSeparateThought;
        }

        // When thought <= output, thought may already be counted inside output (e.g. OpenAI / Codex reasoning tokens).
        var withEmbeddedThought = Math.Abs(reportedTotal - (promptInput + output));
        return Math.Min(withSeparateThought, withEmbeddedThought);
    }

    private static bool IsThoughtEmbeddedInOutput(long promptInput, long output, long thought, long reportedTotal)
    {
        if (thought <= 0 || thought > output || reportedTotal <= 0)
        {
            return false;
        }

        var embeddedErr = Math.Abs(reportedTotal - (promptInput + output));
        var separateErr = Math.Abs(reportedTotal - (promptInput + output + thought));
        return embeddedErr < separateErr;
    }
}
