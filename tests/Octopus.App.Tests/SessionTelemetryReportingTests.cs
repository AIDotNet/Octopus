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

        // Without a prompt result the count is an estimate from the text, which shows whose text was counted.
        transport.OnPrompt = (_, _, _, _) =>
        {
            transport.Emit(new AcpTextDeltaEvent("message", new string('m', 400), null));
            transport.Emit(new AcpTextDeltaEvent("message", new string('s', 40_000), null) { SessionId = "subagent" });
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        };
        await controller.SendPromptAsync("again", cancellationToken: ct);
        Assert.Equal(100, telemetry.Get("s1")!.LastOutputTokens);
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

        await controller.StartAsync(cancellationToken: ct);
        Assert.NotNull(telemetry.Get("s1"));
        await controller.DisposeAsync();
        Assert.Null(telemetry.Get("s1"));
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
}
