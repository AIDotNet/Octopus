using System.Runtime.CompilerServices;
using Octopus.App.Bots.Channels;
using Octopus.Core.Bots;
using Octopus.Core.Bots.Channels;
using Octopus.Core.Plugins;
using Octopus.Remote.Protocol;

namespace Octopus.App.Bots.Remote;

/// <summary>Projects the host's wire snapshot into the same models the desktop panels display.</summary>
internal static class SharedBotSnapshot
{
    private static readonly ConditionalWeakTable<BotMessage, LegacyModel> LegacyModels = new();

    /// <summary>Original hosts expose the saved default through their share link, before Model existed in the DTO.</summary>
    public static string? ModelOf(BotMessage message) => message.SettingsVersion >= 1 || message.Model is not null
        ? message.Model
        : LegacyModels.GetValue(message, static snapshot => new LegacyModel(snapshot)).Value;

    private sealed class LegacyModel(BotMessage snapshot)
    {
        public string? Value { get; } = BotShareCodec.TryDecodeString(snapshot.ShareLink, out var payload, out _) && payload?.AgentId == snapshot.AgentId
            ? payload.Model : null;
    }

    public static BotDefinition ToDefinition(string hostId, BotMessage message) => new()
    {
        Id = message.Id,
        Name = message.Name,
        Slug = message.Slug,
        HostDeviceKey = "remote:" + hostId,
        Color = message.Color,
        Icon = message.Icon,
        Image = message.Image,
        AgentId = message.AgentId,
        Model = ModelOf(message),
        BackendRef = message.BackendRef,
        Soul = message.SoulSummary,
        IsPaused = message.IsPaused,
        LookAroundEnabled = message.LookAroundEnabled,
        LookAroundIntervalHours = message.LookAroundIntervalHours,
        TidyUpMemoryEnabled = message.TidyUpMemoryEnabled,
        StaleAfterDays = message.StaleAfterDays,
        PermissionMode = message.PermissionMode,
        WhoCanAsk = message.WhoCanAsk,
        NotifyNeedsPermission = message.NotifyNeedsPermission,
        NotifyTaskCompleted = message.NotifyTaskCompleted,
        NotifyUnableToComplete = message.NotifyUnableToComplete,
        HomeChatId = message.HomeChatId,
        Chats = message.Chats.Select(c => new BotChat
        {
            Id = c.Id,
            Title = c.Title,
            Subtitle = c.Subtitle,
            AgentId = c.AgentId,
            IsOpen = c.IsOpen,
            LastActivityAt = c.LastActivityAt,
            ClosedAt = c.ClosedAt,
            Kind = Enum.TryParse<BotChatKind>(c.Kind, true, out var kind) ? kind : BotChatKind.Chat,
            Status = c.Activity switch
            {
                ItemActivities.Working => BotChatStatus.Working,
                ItemActivities.Waiting => BotChatStatus.NeedsYou,
                _ => BotChatStatus.Idle,
            },
        }).ToList(),
        Items = message.Items.Select(i => new BotWorkItem
        {
            Id = i.Id,
            Number = i.Number,
            Title = i.Title,
            Question = i.Question,
            Options = i.Options,
            ChatId = i.ChatId,
            Meta = i.Meta,
            Status = BotWorkItemStatusFormatter.ParseWireValue(i.Status),
        }).ToList(),
        Connectors = message.Connectors.Select(c => new BotConnectorBinding
        {
            Id = c.Id,
            AppId = c.AppId,
            DisplayName = c.DisplayName,
            Url = c.Url,
            VariableValue = c.VariableValue,
            Description = c.Description,
            Transport = c.Transport,
            AuthMode = c.AuthMode,
            HasSecret = c.HasSecret,
            Enabled = c.Enabled,
        }).ToList(),
        Channels = message.Channels.Select(ToChannelBinding).ToList(),
    };

    public static BotChannelBinding ToChannelBinding(BotChannelMessage m) => new()
    {
        Id = m.Id,
        ProviderId = m.ProviderId,
        DisplayName = m.DisplayName,
        AccountId = m.AccountId,
        Enabled = m.Enabled,
        Permission = ChannelPermissions.Normalize(m.Permission),
        DailyTurnLimit = m.DailyTurnLimit,
        RefinedCapabilities = ToChannelCapabilities(m.Capabilities),
        Access = new ChannelAccess
        {
            GroupPolicy = ChannelGroupPolicies.Normalize(m.GroupPolicy),
            Owners = [.. m.Owners.Select(ToIdentity)],
            Allowed = [.. m.Allowed.Select(ToIdentity)],
            PendingRequests = [.. m.PendingRequests.Select(r => new ChannelPendingRequest
            {
                Code = r.Code,
                Sender = ToIdentity(r.Sender),
                ConversationKey = r.ConversationKey,
                SampleMessage = r.SampleMessage,
                CreatedAt = r.CreatedAt,
                ExpiresAt = r.ExpiresAt,
            })],
        },
        Delivery = new ChannelDelivery
        {
            StreamMode = ChannelStreamModes.Normalize(m.StreamMode),
            GroupStreamMode = ChannelStreamModes.Normalize(m.GroupStreamMode),
            Progress = ChannelProgressModes.Normalize(m.Progress),
            LongReplyAsFile = m.LongReplyAsFile,
            SyncDesktopReplies = m.SyncDesktopReplies,
        },
    };

    public static ChannelRuntimeStatus ToChannelStatus(string botId, BotChannelMessage m) => new(
        BindingId: m.Id,
        BotId: botId,
        State: m.State,
        Detail: null,
        LastError: m.LastError,
        TodayTurns: m.TodayTurns,
        ActiveConversations: m.ActiveConversations,
        ConnectedAt: null,
        UpdatedAt: DateTimeOffset.UtcNow,
        LowActivityHint: m.LowActivityHint);

    public static ChannelCapabilities ToChannelCapabilities(BotChannelCapabilitiesMessage c) => new()
    {
        Conversations = [.. c.Conversations],
        Ingress = c.Ingress,
        Text = new ChannelTextCapabilities { Format = c.TextFormat, MaxLength = c.TextMaxLength },
        Streaming = new ChannelStreamingCapabilities
        {
            Mode = c.StreamingMode,
            MinIntervalMs = c.StreamingMinIntervalMs,
            GroupMinIntervalMs = c.StreamingGroupMinIntervalMs,
        },
        Edit = c.Edit,
        ReplyTo = c.ReplyTo,
        Reactions = c.Reactions,
        Buttons = new ChannelButtonCapabilities { Callback = c.ButtonsCallback, MaxPerRow = c.ButtonsMaxPerRow },
        Media = new ChannelMediaCapabilities
        {
            Outbound = c.SupportsOutboundFiles ? ["file"] : [],
        },
        Proactive = c.Proactive,
        DeliveryReceipts = c.DeliveryReceipts,
    };

    public static ChannelProviderDescriptor ToChannelProvider(BotChannelProviderMessage p) => new(
        PluginId: p.PluginId,
        ChannelId: p.ChannelId,
        ProviderId: p.ProviderId,
        Title: p.Title,
        Icon: p.Icon,
        Description: p.Description,
        PluginName: p.PluginName,
        IsBuiltin: p.IsBuiltin,
        Auth: new ChannelAuthContribution(
            p.AuthKind,
            [.. p.AuthFields.Select(f => new ChannelAuthFieldContribution(
                f.Key, f.Type, f.Label, f.Placeholder, f.Help, f.HelpUrl, PluginLocalized.Empty))]),
        Settings: [],
        Capabilities: ToChannelCapabilities(p.Capabilities),
        Localized: PluginLocalized.Empty);

    private static ChannelIdentity ToIdentity(BotChannelIdentityMessage i) => new()
    {
        Id = i.Id,
        Name = i.Name,
        Handle = i.Handle,
        AddedAt = i.AddedAt,
    };
}
