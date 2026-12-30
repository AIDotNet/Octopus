using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Acp.Protocol;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Desktop sessions feed the figures the session telemetry plugin shows in the status bar.</summary>
public sealed class SessionTelemetryReportingTests
{
    private const string BarItemId = "octopus.session-telemetry.metrics";

    [Fact]
    public async Task Status_bar_shows_the_session_in_front_and_follows_a_click_on_another_tab()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await LiveRuntimeTestHost.StartAsync(
            ct,
            static services => services.Replace(ServiceDescriptor.Singleton<IAwAgentTransportFactory>(new AnsweringTransportFactory())));
        await host.AddGitProjectAsync("telemetry", ct);
        var runtime = host.Runtime;
        var telemetry = runtime.PluginHost!.TelemetryService;
        var first = runtime.OpenAgentTab("claude")!;
        var second = runtime.OpenAgentTab("claude")!;

        await SendAsync(first.Id, "cached 400");
        await SendAsync(second.Id, "cached 750");

        Assert.Equal(second.Id, telemetry.Active?.ItemId);
        WaitUntil(() => BarText().Contains("75%", StringComparison.Ordinal), BarText);

        Assert.True(runtime.ActiveProjectDock!.ActivateTab(first.Id));

        Assert.Equal(first.Id, telemetry.Active?.ItemId);
        WaitUntil(() => BarText().Contains("40%", StringComparison.Ordinal), BarText);

        async Task SendAsync(string itemId, string prompt)
        {
            var controller = runtime.FindAgentSession(itemId)!;
            await controller.EnsureStartedAsync(cancellationToken: ct);
            await controller.SendPromptAsync(prompt, cancellationToken: ct);
        }

        string BarText() => runtime.PluginHost!.StatusBar.VisibleItems.FirstOrDefault(static i => i.Id == BarItemId)?.Text ?? string.Empty;
    }

    [Fact]
    public async Task A_turn_reports_its_text_tokens_and_context()
    {
        var ct = TestContext.Current.CancellationToken;
        using var telemetry = new SessionTelemetryService();
        var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport();
        await using var controller = CreateController(transport, telemetry);
        SessionTelemetrySnapshot? duringTurn = null;
        transport.OnPrompt = (_, _, _, _) =>
        {
            transport.Emit(new AcpTextDeltaEvent("reasoning", new string('t', 40), null));
            transport.Emit(new AcpTextDeltaEvent("message", new string('m', 40), null));
            transport.Emit(new AcpUsageEvent(new AcpContextUsage { Used = 50_000, Size = 200_000, CostAmount = 0.5, CostCurrency = "USD" }));
            duringTurn = telemetry.Get("s1");
            return Task.FromResult(new AcpPromptResult
            {
                StopReason = "end_turn",
                Usage = new AcpUsage { InputTokens = 1_000, OutputTokens = 200, CachedReadTokens = 3_000, TotalTokens = 4_200 },
            });
        };

        await controller.StartAsync(cancellationToken: ct);
        await controller.SendPromptAsync("hi", cancellationToken: ct);

        Assert.NotNull(duringTurn);
        Assert.True(duringTurn.IsStreaming);
        Assert.True(duringTurn.CurrentTps > 0);
        var snapshot = telemetry.Get("s1");
        Assert.NotNull(snapshot);
        Assert.False(snapshot.IsStreaming);
        Assert.Equal(1, snapshot.TurnCount);
        Assert.Equal(4_200, snapshot.TotalTokens);
        Assert.Equal(200, snapshot.LastOutputTokens);
        Assert.Equal(0.75, snapshot.CacheHitRate);
        Assert.Equal(50_000, snapshot.ContextUsed);
        Assert.Equal(200_000, snapshot.ContextSize);
        Assert.Equal(0.5, snapshot.CostAmount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_turn_that_is_cancelled_or_fails_stops_streaming(bool cancel)
    {
        var ct = TestContext.Current.CancellationToken;
        using var telemetry = new SessionTelemetryService();
        var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport();
        await using var controller = CreateController(transport, telemetry);
        transport.OnPrompt = async (_, _, _, promptToken) =>
        {
            transport.Emit(new AcpTextDeltaEvent("message", new string('m', 40), null));
            if (!cancel)
            {
                throw new IOException("lost");
            }

            await Task.Delay(Timeout.Infinite, promptToken);
            return new AcpPromptResult();
        };

        await controller.StartAsync(cancellationToken: ct);
        var turn = controller.SendPromptAsync("hi", cancellationToken: ct);
        if (cancel)
        {
            Assert.True(telemetry.Get("s1")?.IsStreaming);
            await controller.CancelTurnAsync(ct);
        }

        await Assert.ThrowsAnyAsync<Exception>(() => turn);
        Assert.False(telemetry.Get("s1")?.IsStreaming);

        // Trailing text of the ended turn must not open a turn that nothing closes.
        transport.Emit(new AcpTextDeltaEvent("message", "late", null));
        Assert.False(telemetry.Get("s1")?.IsStreaming);
    }

    [Fact]
    public async Task Speed_leaves_out_tool_time_and_the_text_of_subagents()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualClock();
        using var telemetry = new SessionTelemetryService(timeProvider: clock);
        var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport();
        await using var controller = CreateController(transport, telemetry, clock);
        transport.OnPrompt = (_, _, _, _) =>
        {
            transport.Emit(new AcpTextDeltaEvent("message", new string('m', 400), null));
            Assert.StartsWith("~", controller.State.Composer.TelemetrySpeedText, StringComparison.Ordinal);
            clock.Advance(TimeSpan.FromSeconds(1));
            transport.Emit(new AcpToolCallEvent(new AcpToolCallUpdate { ToolCallId = "t1", Title = "build", Status = "in_progress" }));
            clock.Advance(TimeSpan.FromSeconds(30));
            transport.Emit(new AcpToolCallEvent(new AcpToolCallUpdate { ToolCallId = "t1", StdoutDelta = "…" }) { IsToolCallUpdate = true });
            transport.Emit(new AcpTextDeltaEvent("message", new string('s', 40_000), null) { SessionId = "subagent" });
            clock.Advance(TimeSpan.FromSeconds(30));
            transport.Emit(new AcpToolCallEvent(new AcpToolCallUpdate { ToolCallId = "t1", Status = "completed" }) { IsToolCallUpdate = true });
            clock.Advance(TimeSpan.FromSeconds(1));
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn", Usage = new AcpUsage { OutputTokens = 100, TotalTokens = 100 } });
        };

        await controller.StartAsync(cancellationToken: ct);
        await controller.SendPromptAsync("hi", cancellationToken: ct);

        var snapshot = telemetry.Get("s1")!;
        Assert.Equal(50, snapshot.CurrentTps, precision: 1);
        Assert.Equal(62, snapshot.LastTurnDurationSeconds, precision: 1);
        var composer = controller.State.Composer;
        Assert.Equal("50 tok/s", composer.FooterTelemetryText);
        Assert.Empty(composer.TelemetryAverageTpsText);

        // Without a prompt result the count is an estimate from the text, which shows whose text was counted.
        transport.OnPrompt = (_, _, _, _) =>
        {
            transport.Emit(new AcpTextDeltaEvent("message", new string('m', 400), null));
            transport.Emit(new AcpTextDeltaEvent("message", new string('s', 40_000), null) { SessionId = "subagent" });
            clock.Advance(TimeSpan.FromSeconds(3));
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        };
        await controller.SendPromptAsync("again", cancellationToken: ct);
        Assert.Equal(100, telemetry.Get("s1")!.LastOutputTokens);
        Assert.Equal("~33.3 tok/s", composer.TelemetrySpeedText);
        Assert.Equal("40 tok/s", composer.TelemetryAverageTpsText);
    }

    [Fact]
    public async Task A_turn_the_agent_starts_by_itself_is_counted_and_closed()
    {
        var ct = TestContext.Current.CancellationToken;
        using var telemetry = new SessionTelemetryService();
        var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport { ProtocolVersion = 2 };
        await using var controller = CreateController(transport, telemetry);
        await controller.StartAsync(cancellationToken: ct);

        transport.Emit(new AcpSessionStateEvent("running", null));
        transport.Emit(new AcpTextDeltaEvent("message", new string('m', 400), null));
        Assert.True(telemetry.Get("s1")!.IsStreaming);

        transport.Emit(new AcpSessionStateEvent("idle", "end_turn"));
        Assert.False(telemetry.Get("s1")!.IsStreaming);
        Assert.Equal(1, telemetry.Get("s1")!.TurnCount);
    }

    [Fact]
    public async Task A_fresh_session_starts_from_zero_and_a_closed_one_is_forgotten()
    {
        var ct = TestContext.Current.CancellationToken;
        using var telemetry = new SessionTelemetryService();
        var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport
        {
            OnPrompt = static (_, _, _, _) => Task.FromResult(new AcpPromptResult
            {
                StopReason = "end_turn",
                Usage = new AcpUsage { InputTokens = 10, OutputTokens = 5, TotalTokens = 15 },
            }),
        };
        var controller = CreateController(transport, telemetry);
        await controller.StartAsync(cancellationToken: ct);
        await controller.SendPromptAsync("hi", cancellationToken: ct);
        Assert.Equal(15, telemetry.Get("s1")?.TotalTokens);

        await controller.ResetForFreshSessionAsync(ct);
        Assert.Equal(0, telemetry.Get("s1")?.TotalTokens ?? 0);
        Assert.Empty(controller.State.Composer.TelemetrySpeedText);
        Assert.Empty(controller.State.Composer.TelemetryAverageTpsText);

        await controller.StartAsync(cancellationToken: ct);
        Assert.NotNull(telemetry.Get("s1"));
        await controller.DisposeAsync();
        Assert.Null(telemetry.Get("s1"));
    }

    [Fact]
    public async Task DeepSeek_inclusive_usage_reports_accurate_cache_hit_rate_in_composer_and_telemetry()
    {
        var ct = TestContext.Current.CancellationToken;
        using var telemetry = new SessionTelemetryService();
        var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport();
        var state = new AwAgentGuiTabState { AgentId = "deepseek-harness", AgentName = "DeepSeek Harness" };
        await using var controller = new AwAcpSessionController(state, transport, itemId: "dsh-1") { Telemetry = telemetry };

        var turn = 0;
        transport.OnPrompt = (_, _, _, _) =>
        {
            turn++;
            return Task.FromResult(new AcpPromptResult
            {
                StopReason = "end_turn",
                Usage = turn == 1
                    ? new AcpUsage { InputTokens = 10_000, CachedReadTokens = 0, OutputTokens = 200, TotalTokens = 10_200 }
                    : new AcpUsage { InputTokens = 660_900, CachedReadTokens = 660_100, OutputTokens = 201, TotalTokens = 661_101 },
            });
        };

        await controller.StartAsync(cancellationToken: ct);
        await controller.SendPromptAsync("first turn", cancellationToken: ct);

        Assert.Equal("0%", state.Composer.TelemetryCacheHitText);
        Assert.Equal(string.Empty, state.Composer.TelemetrySessionCacheHitText);

        await controller.SendPromptAsync("second turn", cancellationToken: ct);

        // Issue #520 regression: must report 99.9% (660.1k / 660.9k), never 50% (660.1k / (660.9k + 660.1k)).
        Assert.Equal("99.9%", state.Composer.TelemetryCacheHitText);
        Assert.Equal("98.4%", state.Composer.TelemetrySessionCacheHitText);
        Assert.Equal("670.9k tok / 660.9k tok", state.Composer.TelemetryInputTokensText);
        Assert.Equal("660.1k tok / 660.1k tok", state.Composer.TelemetryCacheReadText);
        Assert.Equal("401 tok / 201 tok", state.Composer.TelemetryOutputTokensText);
        Assert.Equal("661.1k tok", state.ContextUsageLabel);

        var snapshot = telemetry.Get("dsh-1")!;
        Assert.InRange(snapshot.CacheHitRate!.Value, 0.9987, 0.9989);
        Assert.InRange(snapshot.SessionCacheHitRate!.Value, 660_100.0 / 670_900.0 - 0.0001, 660_100.0 / 670_900.0 + 0.0001);
    }

    [Fact]
    public async Task Anthropic_exclusive_usage_includes_cache_write_and_tracks_cold_to_warm_turns()
    {
        var ct = TestContext.Current.CancellationToken;
        using var telemetry = new SessionTelemetryService();
        var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport();
        var state = new AwAgentGuiTabState { AgentId = "claude", AgentName = "Claude Code" };
        await using var controller = new AwAcpSessionController(state, transport, itemId: "claude-1") { Telemetry = telemetry };

        var turn = 0;
        transport.OnPrompt = (_, _, _, _) =>
        {
            turn++;
            return Task.FromResult(new AcpPromptResult
            {
                StopReason = "end_turn",
                Usage = turn == 1
                    ? new AcpUsage { InputTokens = 100, CachedReadTokens = 0, CachedWriteTokens = 50_000, OutputTokens = 500, TotalTokens = 50_600 }
                    : new AcpUsage { InputTokens = 500, CachedReadTokens = 50_000, CachedWriteTokens = 1_000, OutputTokens = 300, TotalTokens = 51_800 },
            });
        };

        await controller.StartAsync(cancellationToken: ct);
        await controller.SendPromptAsync("cold", cancellationToken: ct);
        Assert.Equal("0%", state.Composer.TelemetryCacheHitText);

        await controller.SendPromptAsync("warm", cancellationToken: ct);
        Assert.Equal("97.1%", state.Composer.TelemetryCacheHitText);
        Assert.Equal("49.2%", state.Composer.TelemetrySessionCacheHitText);
    }

    [Fact]
    public async Task Cumulative_usage_events_report_per_turn_delta_separately_from_session_average()
    {
        var ct = TestContext.Current.CancellationToken;
        using var telemetry = new SessionTelemetryService();
        var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport();
        var state = new AwAgentGuiTabState { AgentId = "devin", AgentName = "Devin" };
        await using var controller = new AwAcpSessionController(state, transport, itemId: "devin-1") { Telemetry = telemetry };

        var turn = 0;
        transport.OnPrompt = (_, _, _, _) =>
        {
            turn++;
            if (turn == 1)
            {
                transport.Emit(new AcpCumulativeUsageEvent(new AcpUsage
                {
                    InputTokens = 4_000,
                    CachedReadTokens = 0,
                    OutputTokens = 500,
                    TotalTokens = 4_500,
                }));
            }
            else
            {
                transport.Emit(new AcpCumulativeUsageEvent(new AcpUsage
                {
                    InputTokens = 5_000,
                    CachedReadTokens = 9_000,
                    OutputTokens = 800,
                    TotalTokens = 14_800,
                }));
            }

            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        };

        await controller.StartAsync(cancellationToken: ct);
        await controller.SendPromptAsync("turn 1", cancellationToken: ct);
        Assert.Equal("0%", state.Composer.TelemetryCacheHitText);

        await controller.SendPromptAsync("turn 2", cancellationToken: ct);
        // Turn 2 delta: 1,000 uncached + 9,000 cachedRead -> 90%; cumulative session avg: 9,000 / 14,000 = 64.3%.
        Assert.Equal("90%", state.Composer.TelemetryCacheHitText);
        Assert.Equal("64.3%", state.Composer.TelemetrySessionCacheHitText);
    }

    [Fact]
    public async Task SessionTelemetry_plugin_popover_does_not_double_count_inclusive_cache_tokens()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await LiveRuntimeTestHost.StartAsync(
            ct,
            static services => services.Replace(ServiceDescriptor.Singleton<IAwAgentTransportFactory>(new DeepSeekTransportFactory())));
        await host.AddGitProjectAsync("telemetry-deepseek", ct);
        var runtime = host.Runtime;
        var tab = runtime.OpenAgentTab("deepseek-harness")!;
        var controller = runtime.FindAgentSession(tab.Id)!;
        await controller.EnsureStartedAsync(cancellationToken: ct);
        await controller.SendPromptAsync("hello", cancellationToken: ct);

        string BarText() => runtime.PluginHost!.StatusBar.VisibleItems.FirstOrDefault(static i => i.Id == BarItemId)?.Text ?? string.Empty;
        WaitUntil(() => BarText().Contains("100%", StringComparison.Ordinal), BarText);
        Assert.DoesNotContain("50%", BarText(), StringComparison.Ordinal);

        await using var popover = await runtime.PluginHost!.StatusBar.ClickStatusBarItemAsync(BarItemId, ct);
        Assert.NotNull(popover);
        Assert.NotNull(popover!.Tree);
        var renderedJson = popover.Tree!.ToJsonString();
        Assert.Contains("661.1k tok", renderedJson, StringComparison.Ordinal);
        Assert.DoesNotContain("1.32M tok", renderedJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeepSeek_inclusive_usage_without_telemetry_service_still_computes_accurate_cache_hit_rate()
    {
        var ct = TestContext.Current.CancellationToken;
        var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport
        {
            OnPrompt = static (_, _, _, _) => Task.FromResult(new AcpPromptResult
            {
                StopReason = "end_turn",
                Usage = new AcpUsage { InputTokens = 660_900, CachedReadTokens = 660_100, OutputTokens = 201, TotalTokens = 0 },
            }),
        };
        var state = new AwAgentGuiTabState { AgentId = "deepseek-harness", AgentName = "DeepSeek Harness" };
        await using var controller = new AwAcpSessionController(state, transport, itemId: "dsh-no-telemetry");

        await controller.StartAsync(cancellationToken: ct);
        await controller.SendPromptAsync("hello", cancellationToken: ct);

        Assert.Equal("99.9%", state.Composer.TelemetryCacheHitText);
        Assert.Equal("661.1k tok", state.ContextUsageLabel);
    }

    private static AwAcpSessionController CreateController(
        IAwAgentTransport transport, ISessionTelemetryService telemetry, TimeProvider? clock = null) =>
        new(new AwAgentGuiTabState { AgentId = "claude", AgentName = "Claude" }, transport, timeProvider: clock, itemId: "s1")
        {
            Telemetry = telemetry,
        };

    private static void WaitUntil(Func<bool> condition, Func<string> describe) =>
        Assert.True(SpinWait.SpinUntil(condition, TimeSpan.FromSeconds(10)), $"Status bar text: '{describe()}'");

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks = TimeSpan.TicksPerDay;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    /// <summary>Every agent answers with the number in the prompt as its cached share of 1000 input tokens.</summary>
    private sealed class AnsweringTransportFactory : IAwAgentTransportFactory
    {
        public IAwAgentTransport Create(string agentId)
        {
            var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport();
            transport.OnPrompt = (text, _, _, _) =>
            {
                var cached = text.Contains("cached 750", StringComparison.Ordinal) ? 750 : 400;
                transport.Emit(new AcpTextDeltaEvent("message", new string('m', 400), null));
                return Task.FromResult(new AcpPromptResult
                {
                    StopReason = "end_turn",
                    Usage = new AcpUsage { InputTokens = 1_000, CachedReadTokens = cached, OutputTokens = 100, TotalTokens = 1_100 },
                });
            };
            return transport;
        }
    }

    /// <summary>Simulates DeepSeek inclusive usage from Issue #520 (660.9k total input, 660.1k cache read, 201 output).</summary>
    private sealed class DeepSeekTransportFactory : IAwAgentTransportFactory
    {
        public IAwAgentTransport Create(string agentId)
        {
            var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport();
            transport.OnPrompt = (_, _, _, _) =>
            {
                transport.Emit(new AcpTextDeltaEvent("message", new string('m', 400), null));
                return Task.FromResult(new AcpPromptResult
                {
                    StopReason = "end_turn",
                    Usage = new AcpUsage { InputTokens = 660_900, CachedReadTokens = 660_100, OutputTokens = 201, TotalTokens = 661_101 },
                });
            };
            return transport;
        }
    }
}
