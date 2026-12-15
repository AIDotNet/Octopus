using System.Text.Json;
using Octopus.App.Bots;
using Octopus.App.Bots.Remote;
using Octopus.Core.Bots;
using Octopus.Remote.Protocol;
using Xunit;

namespace Octopus.App.Tests;

public class RemoteBotParityTests
{
    [Fact]
    public void Timeline_retains_telemetry_and_session_action_capabilities_across_snapshots_and_updates()
    {
        var timeline = new RemoteBotTimeline();
        timeline.ApplySnapshot(new AcpSnapshotMessage
        {
            Sequence = 1,
            CanFork = true,
            CanListSessions = true,
            Telemetry = new AcpTelemetryMessage
            {
                ModelId = "claude-sonnet-4",
                ContextUsed = 12_000,
                ContextSize = 200_000,
                TotalTokens = 15_000,
                InputTokens = 10_000,
                OutputTokens = 5_000,
                AverageTps = 42.5,
                CostAmount = 0.0125m,
                CostCurrency = "$",
            },
        });

        Assert.True(timeline.CanFork);
        Assert.True(timeline.CanListSessions);
        Assert.NotNull(timeline.Telemetry);
        Assert.Equal(12_000, timeline.Telemetry!.ContextUsed);
        Assert.Equal(200_000, timeline.Telemetry.ContextSize);

        Assert.True(timeline.Apply(new AcpUpdateMessage
        {
            Sequence = 2,
            Telemetry = new AcpTelemetryMessage
            {
                ModelId = "claude-sonnet-4",
                ContextUsed = 24_000,
                ContextSize = 200_000,
                TotalTokens = 30_000,
                CurrentTps = 55.0,
            },
        }));

        Assert.Equal(24_000, timeline.Telemetry!.ContextUsed);
        Assert.Equal(30_000, timeline.Telemetry.TotalTokens);
        Assert.Equal(55.0, timeline.Telemetry.CurrentTps);
    }

    [Theory]
    [InlineData("/home/octo/.octopus/bots/dev", "/home/octo/.octopus/bots/dev/skills/review.md", true)]
    [InlineData("/home/octo/.octopus/bots/dev", "/home/octo/.octopus/bots/dev/skills/nested/helper.md", true)]
    [InlineData("/home/octo/.octopus/bots/dev", "/home/octo/.octopus/bots/dev/SOUL.md", false)]
    [InlineData("/home/octo/.octopus/bots/dev", "/home/octo/.octopus/bots/other/skills/review.md", false)]
    [InlineData(@"C:\Users\octo\.octopus\bots\dev", @"C:\Users\octo\.octopus\bots\dev\skills\deploy.md", true)]
    public void IsBotSkillFile_identifies_files_inside_bot_skills_directory(string home, string path, bool expected)
    {
        Assert.Equal(expected, SharedBotsViewModel.IsBotSkillFile(home, path));
    }

    [Fact]
    public async Task Remote_connector_item_supports_configure_clear_token_and_probe()
    {
        var configured = new List<(string Id, string? Url, string Transport, string? Token, bool ClearToken)>();
        var probed = new List<string>();
        var binding = new BotConnectorBinding
        {
            Id = "conn-1",
            AppId = "custom-url",
            DisplayName = "Docs MCP",
            Url = "https://mcp.example.com",
            Transport = "http",
            AuthMode = "bearer",
            HasSecret = true,
            Enabled = true,
        };
        var ops = new RemoteBotConnectorOperations(
            ConfigureAsync: (id, url, transport, _, token, clearToken, _) =>
            {
                configured.Add((id, url, transport, token, clearToken));
                return Task.CompletedTask;
            },
            ProbeAsync: (id, _, _, _, _) =>
            {
                probed.Add(id);
                return Task.FromResult(new ProbeBotConnectorResultMessage
                {
                    Ok = true,
                    Status = "reachable",
                    Message = "HTTP 200",
                });
            });

        using var item = new BotConnectorItemViewModel(
            "bot-1",
            binding,
            bots: null,
            setEnabled: (_, _) => { },
            remove: _ => { },
            remoteOps: ops);

        Assert.True(item.CanConfigure);
        item.EditUrl = "https://mcp.example.com/v2";
        item.EditBearerToken = "tok-123";
        await item.SaveConfigCommand.ExecuteAsync(null);
        await item.ClearTokenCommand.ExecuteAsync(null);
        await item.TestCommand.ExecuteAsync(null);

        Assert.Equal(2, configured.Count);
        Assert.Equal(("conn-1", "https://mcp.example.com/v2", "http", "tok-123", false), configured[0]);
        Assert.True(configured[1].ClearToken);
        Assert.Single(probed, "conn-1");
        Assert.True(item.IsProbeSuccess);
    }

    [Fact]
    public void Remote_bot_parity_protocol_messages_roundtrip_via_source_generated_context()
    {
        var fork = new AcpForkResponseMessage
        {
            ItemId = "chat-2",
            Title = "Forked Chat",
            BotId = "bot-1",
            BotChat = new BotChatMessage { Id = "chat-2", BotId = "bot-1", Title = "Forked Chat", Surface = ItemSurfaces.Gui },
        };
        var forkJson = JsonSerializer.Serialize(fork, RemoteJsonContext.Default.AcpForkResponseMessage);
        var forkBack = JsonSerializer.Deserialize(forkJson, RemoteJsonContext.Default.AcpForkResponseMessage);
        Assert.NotNull(forkBack);
        Assert.Equal("chat-2", forkBack!.ItemId);
        Assert.Equal("bot-1", forkBack.BotId);
        Assert.Equal("Forked Chat", forkBack.BotChat?.Title);

        var sessions = new AcpSessionListMessage
        {
            Supported = true,
            Sessions = [new AcpSessionSummaryMessage { SessionId = "s1", Title = "History 1", IsCurrent = true }],
        };
        var sessionsJson = JsonSerializer.Serialize(sessions, RemoteJsonContext.Default.AcpSessionListMessage);
        var sessionsBack = JsonSerializer.Deserialize(sessionsJson, RemoteJsonContext.Default.AcpSessionListMessage);
        Assert.NotNull(sessionsBack);
        Assert.True(sessionsBack!.Supported);
        Assert.Single(sessionsBack.Sessions);
        Assert.Equal("s1", sessionsBack.Sessions[0].SessionId);

        var probe = new ProbeBotConnectorResultMessage { Ok = true, Status = "reachable", HttpStatusCode = 200, Message = "OK" };
        var probeJson = JsonSerializer.Serialize(probe, RemoteJsonContext.Default.ProbeBotConnectorResultMessage);
        var probeBack = JsonSerializer.Deserialize(probeJson, RemoteJsonContext.Default.ProbeBotConnectorResultMessage);
        Assert.NotNull(probeBack);
        Assert.True(probeBack!.Ok);
        Assert.Equal(200, probeBack.HttpStatusCode);
    }
}
