using Octopus.Acp.Protocol;
using Octopus.App.Activity;
using Xunit;

namespace Octopus.Cli.Tests;

public sealed class SessionTelemetryServiceTests
{
    private sealed class FakeTimeProvider : TimeProvider
    {
        private long _ticks = TimeSpan.TicksPerSecond * 1000;
        private DateTimeOffset _utcNow = new(2026, 12, 13, 3, 0, 0, TimeSpan.Zero);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta)
        {
            _ticks += delta.Ticks;
            _utcNow += delta;
        }
    }

    [Fact]
    public void Figures_from_another_computer_are_shown_until_the_session_runs_here()
    {
        using var source = new SessionTelemetryService();
        source.RecordTurnComplete("item", "claude", "Claude", "m", new AcpUsage { InputTokens = 60, OutputTokens = 40, TotalTokens = 100 }, 2);
        using var service = new SessionTelemetryService();
        service.SetActiveItem("item");
        var raised = 0;
        service.Changed += (_, _) => raised++;

        service.ReportSnapshot(source.Get("item")!);

        Assert.Equal(100, service.Active?.TotalTokens);
        Assert.Equal(1, raised);

        service.RegisterSession("item", "claude", "Claude", "m");
        Assert.Equal(0, service.Active?.TotalTokens);
    }

    [Fact]
    public void Live_streaming_tps_ignores_long_tool_pauses_between_bursts()
    {
        var clock = new FakeTimeProvider();
        using var service = new SessionTelemetryService(timeProvider: clock);
        service.SetActiveItem("codex-item");
        service.RegisterSession("codex-item", "codex", "Codex CLI", "gpt-6.3-astra");

        service.RecordTurnStart("codex-item", "codex", "Codex CLI", "gpt-6.3-astra");

        // Burst 1: 40 ASCII chars (~10 tok) streamed over 0.5s -> ~40 tok/s (2 chunks of ~10 tok each = ~20 tok / 0.5s)
        service.RecordStreamChunk("codex-item", new string('a', 40), isThought: false);
        clock.Advance(TimeSpan.FromMilliseconds(500));
        service.RecordStreamChunk("codex-item", new string('b', 40), isThought: false);

        var afterBurst1 = service.Active!;
        Assert.True(afterBurst1.IsStreaming);
        Assert.InRange(afterBurst1.CurrentTps, 35.0, 45.0);

        // 60 seconds spent executing shell tools with zero text output.
        service.RecordToolCallState("codex-item", "call-1", isRunning: true);
        clock.Advance(TimeSpan.FromSeconds(60));
        service.RecordToolCallState("codex-item", "call-1", isRunning: false);

        // First tiny chunk after the 60s tool pause must NOT tank CurrentTps to ~0.3 tok/s.
        service.RecordStreamChunk("codex-item", "ok", isThought: false);
        var afterToolChunk = service.Active!;
        Assert.InRange(afterToolChunk.CurrentTps, 35.0, 45.0);

        // Burst 2: 200 ASCII chars (~50 tok) over 0.5s -> ~100 tok/s.
        clock.Advance(TimeSpan.FromMilliseconds(500));
        service.RecordStreamChunk("codex-item", new string('c', 200), isThought: false);
        var afterBurst2 = service.Active!;
        Assert.InRange(afterBurst2.CurrentTps, 95.0, 108.0);
    }

    [Fact]
    public void Turn_complete_excludes_tool_execution_time_from_final_tps()
    {
        var clock = new FakeTimeProvider();
        using var service = new SessionTelemetryService(timeProvider: clock);
        service.SetActiveItem("codex-item");
        service.RegisterSession("codex-item", "codex", "Codex CLI", "gpt-6.3-astra");

        service.RecordTurnStart("codex-item", "codex", "Codex CLI", "gpt-6.3-astra");

        // 2s model thinking/generation before tool call.
        clock.Advance(TimeSpan.FromSeconds(2));
        service.RecordStreamChunk("codex-item", new string('a', 80), isThought: false);

        // 40s overlapping tool calls.
        service.RecordToolCallState("codex-item", "tool-1", isRunning: true);
        clock.Advance(TimeSpan.FromSeconds(15));
        service.RecordToolCallState("codex-item", "tool-2", isRunning: true);
        clock.Advance(TimeSpan.FromSeconds(15));
        service.RecordToolCallState("codex-item", "tool-1", isRunning: false);
        clock.Advance(TimeSpan.FromSeconds(10));
        service.RecordToolCallState("codex-item", "tool-2", isRunning: false);

        // 3s final model generation -> total wall = 45s, tool wait = 40s, active model time = 5s.
        clock.Advance(TimeSpan.FromSeconds(3));
        service.RecordStreamChunk("codex-item", new string('b', 120), isThought: false);

        // Codex-ACP style usage: uncached input + cached read + output (thought is subset of output).
        service.RecordTurnComplete(
            "codex-item",
            "codex",
            "Codex CLI",
            "gpt-6.3-astra",
            new AcpUsage
            {
                InputTokens = 10_000,
                CachedReadTokens = 90_000,
                OutputTokens = 500,
                ThoughtTokens = 200,
                TotalTokens = 100_500,
            },
            elapsedSeconds: 45.0);

        var snap = service.Active!;
        Assert.False(snap.IsStreaming);
        Assert.False(snap.IsTpsEstimated);
        // 500 output tokens / (45s - 40s) = 100 tok/s (not 500/45 = 11.1 tok/s).
        Assert.InRange(snap.CurrentTps, 99.0, 101.0);
        Assert.Equal(100_500, snap.TotalTokens);
        Assert.NotNull(snap.CacheHitRate);
        Assert.InRange(snap.CacheHitRate!.Value, 0.899, 0.901);
    }

    [Fact]
    public void Cumulative_usage_preserves_provider_total_tokens_without_double_counting_thoughts()
    {
        var clock = new FakeTimeProvider();
        using var service = new SessionTelemetryService(timeProvider: clock);
        service.SetActiveItem("codex-item");
        service.RegisterSession("codex-item", "codex", "Codex CLI", "gpt-6.3-astra");

        service.RecordCumulativeUsage("codex-item", new AcpUsage
        {
            InputTokens = 410_280,
            CachedReadTokens = 3_972_608,
            OutputTokens = 83_154,
            ThoughtTokens = 32_510,
            TotalTokens = 4_466_042,
        });

        var snap = service.Active!;
        Assert.Equal(4_466_042, snap.TotalTokens);
        Assert.Equal(83_154, snap.TotalOutputTokens);
        Assert.Equal(32_510, snap.TotalThoughtTokens);
        Assert.NotNull(snap.SessionCacheHitRate);
        Assert.InRange(snap.SessionCacheHitRate!.Value, 3_972_608.0 / (410_280.0 + 3_972_608.0) - 0.0001, 3_972_608.0 / (410_280.0 + 3_972_608.0) + 0.0001);
    }

    [Fact]
    public void DeepSeek_reasoning_turns_preserve_true_cache_hit_rate_with_thought_tokens()
    {
        var clock = new FakeTimeProvider();
        using var service = new SessionTelemetryService(timeProvider: clock);
        service.SetActiveItem("dsh-item");
        service.RegisterSession("dsh-item", "deepseek-harness", "DeepSeek Harness", "deepseek-reasoner");

        // Turn 1: cold cache with separate thought tokens.
        service.RecordTurnStart("dsh-item", "deepseek-harness", "DeepSeek Harness", "deepseek-reasoner");
        service.RecordTurnComplete(
            "dsh-item",
            "deepseek-harness",
            "DeepSeek Harness",
            "deepseek-reasoner",
            new AcpUsage
            {
                InputTokens = 10_000,
                CachedReadTokens = 0,
                OutputTokens = 300,
                ThoughtTokens = 1_200,
                TotalTokens = 11_500,
            },
            elapsedSeconds: 3.0);

        var afterTurn1 = service.Active!;
        Assert.Equal(0.0, afterTurn1.CacheHitRate);
        Assert.Equal(0.0, afterTurn1.SessionCacheHitRate);

        // Turn 2: warm cache (Issue #520 style) with thought tokens -> must report ~99.9%, NOT 50%.
        service.RecordTurnStart("dsh-item", "deepseek-harness", "DeepSeek Harness", "deepseek-reasoner");
        service.RecordTurnComplete(
            "dsh-item",
            "deepseek-harness",
            "DeepSeek Harness",
            "deepseek-reasoner",
            new AcpUsage
            {
                InputTokens = 660_900,
                CachedReadTokens = 660_100,
                OutputTokens = 201,
                ThoughtTokens = 1_500,
                TotalTokens = 662_601,
            },
            elapsedSeconds: 4.0);

        var afterTurn2 = service.Active!;
        Assert.NotNull(afterTurn2.CacheHitRate);
        Assert.InRange(afterTurn2.CacheHitRate!.Value, 0.9987, 0.9989);
        Assert.NotNull(afterTurn2.SessionCacheHitRate);
        Assert.InRange(afterTurn2.SessionCacheHitRate!.Value, 660_100.0 / 670_900.0 - 0.0001, 660_100.0 / 670_900.0 + 0.0001);
    }

    [Fact]
    public void Anthropic_cold_cache_write_turn_followed_by_warm_turn_computes_accurate_session_cache_hit_rate()
    {
        var clock = new FakeTimeProvider();
        using var service = new SessionTelemetryService(timeProvider: clock);
        service.SetActiveItem("claude-item");
        service.RegisterSession("claude-item", "claude", "Claude Code", "claude-sonnet-4");

        // Turn 1: cold cache creation (100 uncached + 50,000 cache write).
        service.RecordTurnStart("claude-item", "claude", "Claude Code", "claude-sonnet-4");
        service.RecordTurnComplete(
            "claude-item",
            "claude",
            "Claude Code",
            "claude-sonnet-4",
            new AcpUsage
            {
                InputTokens = 100,
                CachedReadTokens = 0,
                CachedWriteTokens = 50_000,
                OutputTokens = 500,
                TotalTokens = 50_600,
            },
            elapsedSeconds: 2.0);

        Assert.Equal(0.0, service.Active!.CacheHitRate);
        Assert.Equal(0.0, service.Active!.SessionCacheHitRate);

        // Turn 2: warm cache read (500 uncached + 50,000 cache read + 1,000 cache write).
        service.RecordTurnStart("claude-item", "claude", "Claude Code", "claude-sonnet-4");
        service.RecordTurnComplete(
            "claude-item",
            "claude",
            "Claude Code",
            "claude-sonnet-4",
            new AcpUsage
            {
                InputTokens = 500,
                CachedReadTokens = 50_000,
                CachedWriteTokens = 1_000,
                OutputTokens = 300,
                TotalTokens = 51_800,
            },
            elapsedSeconds: 2.0);

        var snap = service.Active!;
        Assert.InRange(snap.CacheHitRate!.Value, 50_000.0 / 51_500.0 - 0.0001, 50_000.0 / 51_500.0 + 0.0001);
        // Session denominator must be 50,100 + 51,500 = 101,600 (not 100 + 51,500 = 51,600).
        Assert.InRange(snap.SessionCacheHitRate!.Value, 50_000.0 / 101_600.0 - 0.0001, 50_000.0 / 101_600.0 + 0.0001);
    }

    [Fact]
    public void Cumulative_usage_without_total_tokens_does_not_poison_inclusive_cache_hit_rate_across_turns()
    {
        var clock = new FakeTimeProvider();
        using var service = new SessionTelemetryService(timeProvider: clock);
        service.SetActiveItem("cum-item");
        service.RegisterSession("cum-item", "deepseek-harness", "DeepSeek Harness", "deepseek-chat");

        // Turn 1: inclusive cumulative usage with TotalTokens omitted (0).
        service.RecordTurnStart("cum-item", "deepseek-harness", "DeepSeek Harness", "deepseek-chat");
        service.RecordCumulativeUsage("cum-item", new AcpUsage
        {
            InputTokens = 100_000,
            CachedReadTokens = 0,
            OutputTokens = 200,
            TotalTokens = 0,
        });
        service.RecordTurnComplete("cum-item", "deepseek-harness", "DeepSeek Harness", "deepseek-chat", usage: null, elapsedSeconds: 2.0);

        var turn1 = service.Active!;
        Assert.Equal(100_200, turn1.TotalTokens);
        Assert.Equal(0.0, turn1.CacheHitRate);
        Assert.Equal(0.0, turn1.SessionCacheHitRate);

        // Turn 2: cumulative grows by +660,900 input (+660,100 cachedRead), +201 output, TotalTokens still omitted.
        service.RecordTurnStart("cum-item", "deepseek-harness", "DeepSeek Harness", "deepseek-chat");
        service.RecordCumulativeUsage("cum-item", new AcpUsage
        {
            InputTokens = 760_900,
            CachedReadTokens = 660_100,
            OutputTokens = 401,
            TotalTokens = 0,
        });

        // Even mid-turn (before RecordTurnComplete), SessionCacheHitRate must stay synced and <= 1.0.
        var midTurn2 = service.Active!;
        Assert.InRange(midTurn2.SessionCacheHitRate!.Value, 660_100.0 / 760_900.0 - 0.0001, 660_100.0 / 760_900.0 + 0.0001);

        service.RecordTurnComplete("cum-item", "deepseek-harness", "DeepSeek Harness", "deepseek-chat", usage: null, elapsedSeconds: 2.0);

        var turn2 = service.Active!;
        Assert.Equal(761_301, turn2.TotalTokens);
        Assert.Equal(660_900, turn2.LastInputTokens);
        Assert.Equal(660_100, turn2.LastCachedReadTokens);
        Assert.InRange(turn2.CacheHitRate!.Value, 660_100.0 / 660_900.0 - 0.0001, 660_100.0 / 660_900.0 + 0.0001);
        Assert.InRange(turn2.SessionCacheHitRate!.Value, 660_100.0 / 760_900.0 - 0.0001, 660_100.0 / 760_900.0 + 0.0001);
    }
}
