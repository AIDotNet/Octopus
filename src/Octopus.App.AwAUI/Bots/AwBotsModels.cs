using Octopus.Core.Bots;

namespace Octopus.App.AwAUI.Bots;

/// <summary>Authorized root directory entry granted to a local or remote Bot.</summary>
public sealed record AwBotAuthorizedRoot(string Path, string Scope, bool ReadOnly, bool Exists);

/// <summary>IM messaging channel binding summary displayed in Bot Channels &amp; #406 setup flows.</summary>
public sealed record AwBotChannelEntry(
    string Id,
    string Platform,
    string DisplayName,
    string DeliveryMode,
    string GroupPolicy,
    string PermissionMode,
    bool IsConnected,
    bool IsRemoteHost,
    string StatusText);

/// <summary>Multi-bot group room summary.</summary>
public sealed record AwBotGroupEntry(
    string Id,
    string Name,
    string HostDeviceKey,
    IReadOnlyList<string> MemberBotIds,
    string SharedDirectory,
    int PendingApprovals);

/// <summary>One message bubble rendered in Bot or Group conversation views.</summary>
public sealed record AwBotMessageItem(
    string Id,
    string SenderName,
    string Role,
    string Content,
    string Timestamp);

/// <summary>Deterministic starter Bot ecosystem dataset used when no external store is injected.</summary>
public static class AwBotSampleData
{
    public static List<BotDefinition> CreateDefaultBots()
    {
        var now = DateTimeOffset.UtcNow;
        var localBot = new BotDefinition
        {
            Id = "bot-pr-guardian",
            Name = "PR Guardian",
            Slug = "pr-guardian",
            AgentId = "claude",
            HostDeviceKey = "local",
            WorkingDirectory = "~/code/Octopus",
            Group = "Engineering",
            Color = "#5B5BD6",
            Soul = "Reviews pull requests, checks strict analyzer rules, and monitors CI regressions.",
            Chats =
            [
                new BotChat { Id = "chat-home-1", Kind = BotChatKind.Home, Title = "Home", Status = BotChatStatus.Idle },
                new BotChat { Id = "chat-pr-42", Kind = BotChatKind.Chat, Title = "Wave 2 AwAUI Review", Status = BotChatStatus.Working },
            ],
            Items =
            [
                new BotWorkItem
                {
                    Id = "wi-1",
                    Number = 101,
                    Title = "Verify Settings & Bots AwAUI migration",
                    Status = BotWorkItemStatus.Working,
                    Priority = BotWorkItemPriority.High,
                    StartAt = now.AddHours(-4),
                    DueAt = now.AddHours(18),
                    Progress = 65,
                },
                new BotWorkItem
                {
                    Id = "wi-2",
                    Number = 102,
                    Title = "Audit NativeAOT trimming warnings",
                    Status = BotWorkItemStatus.Planned,
                    Priority = BotWorkItemPriority.Normal,
                    StartAt = now.AddDays(1),
                    DueAt = now.AddDays(3),
                    Progress = 10,
                },
            ],
            Schedules =
            [
                new BotSchedule
                {
                    Id = "sch-1",
                    Title = "Morning CI Digest",
                    Prompt = "Summarize overnight CI status and flaky tests.",
                    Cron = "0 9 * * 1-5",
                    Enabled = true,
                    Kind = BotScheduleKinds.Custom,
                },
            ],
        };

        var cloudBot = new BotDefinition
        {
            Id = "bot-cloud-ops",
            Name = "Cloud Ops Bot",
            Slug = "cloud-ops",
            AgentId = "codex",
            HostDeviceKey = "remote:cloud-hk-01",
            WorkingDirectory = "/workspace/ops",
            Group = "Cloud",
            Color = "#0284C7",
            Soul = "Monitors cloud nodes hk-free-01..03 and posts alerts to Telegram/Feishu channels.",
            Chats =
            [
                new BotChat { Id = "chat-cloud-1", Kind = BotChatKind.Home, Title = "Home", Status = BotChatStatus.Idle },
            ],
            Items =
            [
                new BotWorkItem
                {
                    Id = "wi-3",
                    Number = 201,
                    Title = "Check residential egress metering",
                    Status = BotWorkItemStatus.NeedsYou,
                    Priority = BotWorkItemPriority.High,
                    StartAt = now.AddHours(-1),
                    DueAt = now.AddHours(6),
                    Progress = 40,
                },
            ],
            Schedules =
            [
                new BotSchedule
                {
                    Id = "sch-2",
                    Title = "Hourly Node Health Check",
                    Prompt = "Verify osb-egress-agent and disk space.",
                    Cron = "0 * * * *",
                    Enabled = true,
                    Kind = BotScheduleKinds.LookAround,
                },
            ],
        };

        return [localBot, cloudBot];
    }

    public static List<AwBotGroupEntry> CreateDefaultGroups() =>
    [
        new("grp-release", "Release War Room", "local", ["bot-pr-guardian", "bot-cloud-ops"], "~/code/Octopus", PendingApprovals: 1),
    ];

    public static List<AwBotChannelEntry> CreateDefaultChannels() =>
    [
        new("ch-tg-1", "telegram", "Telegram · @octopus_ops_bot", "stream_edit", "mention_only", "ask", IsConnected: true, IsRemoteHost: false, "Connected (polling)"),
        new("ch-feishu-1", "feishu", "Feishu · Engineering Group", "final_only", "mention_only", "read_only", IsConnected: true, IsRemoteHost: true, "Connected via Remote Host"),
    ];

    public static List<AwBotAuthorizedRoot> CreateDefaultAuthorizedRoots() =>
    [
        new("~/code/Octopus", "Local", ReadOnly: false, Exists: true),
        new("/workspace/ops", "Cloud (hk-free-01)", ReadOnly: true, Exists: true),
    ];
}
