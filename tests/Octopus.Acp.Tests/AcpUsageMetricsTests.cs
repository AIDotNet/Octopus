using Octopus.Acp.Protocol;

namespace Octopus.Acp.Tests;

public sealed class AcpUsageMetricsTests
{
    [Theory]
    [InlineData(661_101)] // Provider reports TotalTokens = Input + Output
    [InlineData(0)]       // Provider omits TotalTokens
    public void DeepSeek_inclusive_input_computes_true_cache_hit_rate_instead_of_50_percent(long totalTokens)
    {
        var metrics = AcpUsageMetrics.Analyze(new AcpUsage
        {
            InputTokens = 660_900,
            CachedReadTokens = 660_100,
            OutputTokens = 201,
            TotalTokens = totalTokens,
        });

        Assert.True(metrics.InputIncludesCacheRead);
        Assert.Equal(660_900, metrics.PromptInputTokens);
        Assert.Equal(800, metrics.UncachedInputTokens);
        Assert.Equal(661_101, metrics.NormalizedTotalTokens);
        Assert.NotNull(metrics.CacheHitRate);
        Assert.InRange(metrics.CacheHitRate!.Value, 0.9987, 0.9989);
    }

    [Fact]
    public void DeepSeek_reasoning_with_separate_thought_tokens_stays_inclusive()
    {
        var metrics = AcpUsageMetrics.Analyze(new AcpUsage
        {
            InputTokens = 100_000,
            CachedReadTokens = 99_000,
            OutputTokens = 500,
            ThoughtTokens = 2_000,
            TotalTokens = 102_500,
        });

        Assert.True(metrics.InputIncludesCacheRead);
        Assert.False(metrics.OutputIncludesThought);
        Assert.Equal(100_000, metrics.PromptInputTokens);
        Assert.Equal(1_000, metrics.UncachedInputTokens);
        Assert.NotNull(metrics.CacheHitRate);
        Assert.InRange(metrics.CacheHitRate!.Value, 0.9899, 0.9901);
    }

    [Fact]
    public void OpenAI_reasoning_with_embedded_thought_tokens_stays_inclusive_and_detects_embedded_thought()
    {
        var metrics = AcpUsageMetrics.Analyze(new AcpUsage
        {
            InputTokens = 100_000,
            CachedReadTokens = 95_000,
            OutputTokens = 2_000,
            ThoughtTokens = 500,
            TotalTokens = 102_000,
        });

        Assert.True(metrics.InputIncludesCacheRead);
        Assert.True(metrics.OutputIncludesThought);
        Assert.Equal(100_000, metrics.PromptInputTokens);
        Assert.Equal(5_000, metrics.UncachedInputTokens);
        Assert.NotNull(metrics.CacheHitRate);
        Assert.InRange(metrics.CacheHitRate!.Value, 0.9499, 0.9501);
    }

    [Fact]
    public void OpenAI_or_DeepSeek_full_cache_hit_reaches_100_percent_and_never_exceeds_it()
    {
        var metrics = AcpUsageMetrics.Analyze(new AcpUsage
        {
            InputTokens = 5_000,
            CachedReadTokens = 5_000,
            OutputTokens = 200,
            TotalTokens = 5_200,
        });

        Assert.True(metrics.InputIncludesCacheRead);
        Assert.Equal(5_000, metrics.PromptInputTokens);
        Assert.Equal(0, metrics.UncachedInputTokens);
        Assert.Equal(1.0, metrics.CacheHitRate);
    }

    [Theory]
    [InlineData(50_600)] // Provider reports TotalTokens
    [InlineData(0)]      // Provider omits TotalTokens
    public void Anthropic_cold_cache_includes_cached_write_in_prompt_denominator(long totalTokens)
    {
        var metrics = AcpUsageMetrics.Analyze(new AcpUsage
        {
            InputTokens = 100,
            CachedReadTokens = 0,
            CachedWriteTokens = 50_000,
            OutputTokens = 500,
            TotalTokens = totalTokens,
        });

        Assert.False(metrics.InputIncludesCacheRead);
        Assert.False(metrics.InputIncludesCacheWrite);
        Assert.Equal(50_100, metrics.PromptInputTokens);
        Assert.Equal(100, metrics.UncachedInputTokens);
        Assert.Equal(50_600, metrics.NormalizedTotalTokens);
        Assert.Equal(0.0, metrics.CacheHitRate);
    }

    [Fact]
    public void Anthropic_warm_cache_with_cache_read_greater_than_input_uses_exclusive_sum()
    {
        var metrics = AcpUsageMetrics.Analyze(new AcpUsage
        {
            InputTokens = 500,
            CachedReadTokens = 50_000,
            CachedWriteTokens = 1_000,
            OutputTokens = 300,
            TotalTokens = 51_800,
        });

        Assert.False(metrics.InputIncludesCacheRead);
        Assert.Equal(51_500, metrics.PromptInputTokens);
        Assert.Equal(500, metrics.UncachedInputTokens);
        Assert.NotNull(metrics.CacheHitRate);
        Assert.InRange(metrics.CacheHitRate!.Value, 50_000.0 / 51_500.0 - 0.0001, 50_000.0 / 51_500.0 + 0.0001);
    }

    [Fact]
    public void Anthropic_warm_cache_with_cache_read_below_input_uses_total_checksum_to_detect_exclusive()
    {
        var metrics = AcpUsageMetrics.Analyze(new AcpUsage
        {
            InputTokens = 10_000,
            CachedReadTokens = 4_000,
            CachedWriteTokens = 2_000,
            OutputTokens = 500,
            TotalTokens = 16_500,
        });

        Assert.False(metrics.InputIncludesCacheRead);
        Assert.Equal(16_000, metrics.PromptInputTokens);
        Assert.Equal(10_000, metrics.UncachedInputTokens);
        Assert.Equal(0.25, metrics.CacheHitRate);
    }

    [Fact]
    public void Anthropic_exact_50_percent_with_equal_input_and_cache_read_uses_total_checksum()
    {
        var metrics = AcpUsageMetrics.Analyze(new AcpUsage
        {
            InputTokens = 5_000,
            CachedReadTokens = 5_000,
            OutputTokens = 500,
            TotalTokens = 10_500,
        });

        Assert.False(metrics.InputIncludesCacheRead);
        Assert.Equal(10_000, metrics.PromptInputTokens);
        Assert.Equal(0.5, metrics.CacheHitRate);
    }

    [Fact]
    public void Codex_acp_exclusive_usage_with_embedded_thought_tokens_computes_90_percent()
    {
        var metrics = AcpUsageMetrics.Analyze(new AcpUsage
        {
            InputTokens = 10_000,
            CachedReadTokens = 90_000,
            OutputTokens = 500,
            ThoughtTokens = 200,
            TotalTokens = 100_500,
        });

        Assert.False(metrics.InputIncludesCacheRead);
        Assert.True(metrics.OutputIncludesThought);
        Assert.Equal(100_000, metrics.PromptInputTokens);
        Assert.Equal(0.9, metrics.CacheHitRate);
    }

    [Fact]
    public void Grok_or_Copilot_inclusive_of_both_cache_read_and_write_computes_accurate_hit_rate()
    {
        var metrics = AcpUsageMetrics.Analyze(new AcpUsage
        {
            InputTokens = 20_000,
            CachedReadTokens = 5_000,
            CachedWriteTokens = 2_000,
            OutputTokens = 1_000,
            TotalTokens = 21_000,
        });

        Assert.True(metrics.InputIncludesCacheRead);
        Assert.True(metrics.InputIncludesCacheWrite);
        Assert.Equal(20_000, metrics.PromptInputTokens);
        Assert.Equal(13_000, metrics.UncachedInputTokens);
        Assert.Equal(0.25, metrics.CacheHitRate);
    }

    [Fact]
    public void Gemini_or_AgY_exclusive_usage_with_large_cached_read_computes_accurate_hit_rate()
    {
        var metrics = AcpUsageMetrics.Analyze(new AcpUsage
        {
            InputTokens = 2_000,
            CachedReadTokens = 40_000,
            OutputTokens = 100,
            TotalTokens = 42_100,
        });

        Assert.False(metrics.InputIncludesCacheRead);
        Assert.Equal(42_000, metrics.PromptInputTokens);
        Assert.NotNull(metrics.CacheHitRate);
        Assert.InRange(metrics.CacheHitRate!.Value, 40_000.0 / 42_000.0 - 0.0001, 40_000.0 / 42_000.0 + 0.0001);
    }

    [Fact]
    public void Bogus_oversized_total_tokens_does_not_force_inclusive_provider_into_50_percent_plateau()
    {
        var metrics = AcpUsageMetrics.Analyze(new AcpUsage
        {
            InputTokens = 100_000,
            CachedReadTokens = 90_000,
            OutputTokens = 200,
            TotalTokens = 1_000_000,
        });

        Assert.True(metrics.InputIncludesCacheRead);
        Assert.Equal(100_000, metrics.PromptInputTokens);
        Assert.Equal(0.9, metrics.CacheHitRate);
    }

    [Fact]
    public void Zero_null_and_negative_edge_cases_never_throw_or_produce_invalid_rates()
    {
        Assert.Null(AcpUsageMetrics.Analyze(null).CacheHitRate);
        Assert.Null(AcpUsageMetrics.Analyze(new AcpUsage()).CacheHitRate);
        Assert.Null(AcpUsageMetrics.Analyze(new AcpUsage { InputTokens = 10_000, OutputTokens = 500, TotalTokens = 10_500 }).CacheHitRate);
        Assert.Null(AcpUsageMetrics.Analyze(new AcpUsage { InputTokens = -5, CachedReadTokens = -10 }).CacheHitRate);

        var onlyCached = AcpUsageMetrics.Analyze(new AcpUsage
        {
            InputTokens = 0,
            CachedReadTokens = 5_000,
            OutputTokens = 100,
            TotalTokens = 5_100,
        });
        Assert.Equal(5_000, onlyCached.PromptInputTokens);
        Assert.Equal(1.0, onlyCached.CacheHitRate);
    }
}
