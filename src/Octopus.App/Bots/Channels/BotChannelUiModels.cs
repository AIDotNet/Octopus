using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Localization;
using Octopus.Core.Bots;
using Octopus.Core.Bots.Channels;
using Octopus.Remote.Protocol;
using Octopus.Storage;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.Bots.Channels;

public sealed record BotChannelCapabilityRow(string Name, string Value);

public sealed record BotChannelConversationRow(string Key, string Title, string Type, string ChatId, string TimeText, IRelayCommand OpenCommand);

public sealed partial class BotChannelPendingRequestViewModel(
    ChannelPendingRequest request,
    Action<string, bool> approve,
    Action<string> reject) : ObservableObject
{
    public string Code { get; } = request.Code;
    public string SenderLabel { get; } = request.Sender.DisplayLabel;
    public string? SampleMessage { get; } = request.SampleMessage;
    public bool HasSample => !string.IsNullOrWhiteSpace(request.SampleMessage);
    public string ExpiresText { get; } = request.ExpiresAt.ToLocalTime().ToString("HH:mm");

    [RelayCommand] private void Approve() => approve(Code, false);
    [RelayCommand] private void ApproveAsOwner() => approve(Code, true);
    [RelayCommand] private void Reject() => reject(Code);
}

public sealed record BotChannelAuditRowViewModel(string TimeText, string Kind, string Summary, bool IsError);

public sealed partial class BotChannelCardViewModel : ObservableObject
{
    private readonly Action<string, bool> _setEnabled;
    private readonly Action<string> _openDetail;
    private readonly Action<string> _reconnect;
    private readonly bool _hydrating;

    public BotChannelCardViewModel(
        BotDefinition bot,
        BotChannelBinding binding,
        ChannelRuntimeStatus status,
        ChannelProviderDescriptor? provider,
        ChannelCapabilities caps,
        Action<string, bool> setEnabled,
        Action<string> openDetail,
        Action<string> reconnect,
        bool canOperate = true)
    {
        _setEnabled = setEnabled;
        _openDetail = openDetail;
        _reconnect = reconnect;
        CanOperate = canOperate;

        BindingId = binding.Id;
        DisplayName = string.IsNullOrWhiteSpace(binding.DisplayName) ? (provider?.Title ?? binding.ProviderId) : binding.DisplayName;
        AccountLabel = !string.IsNullOrWhiteSpace(binding.AccountId) ? binding.AccountId! : (provider?.Title ?? binding.ProviderId);
        Icon = ResolveIcon(provider?.Icon, binding.ProviderId);
        State = status.State;
        StateLabel = FormatStateLabel(status.State);
        StateBrush = ResolveStateBrush(status.State);
        var hostLabel = string.Equals(bot.HostDeviceKey, "local", StringComparison.OrdinalIgnoreCase) ? "Local" : bot.HostDeviceKey;
        MetaLine = AppLangResources.Format(AppLangResourceKind.BotChannelCardMeta, hostLabel, status.TodayTurns, status.ActiveConversations);

        var now = DateTimeOffset.UtcNow;
        PendingPairingCount = binding.Access.PendingRequests.Count(r => r.ExpiresAt > now);
        HasPendingPairing = PendingPairingCount > 0;
        PendingPairingText = HasPendingPairing
            ? AppLangResources.Format(AppLangResourceKind.BotChannelPendingPairingBanner, PendingPairingCount)
            : "";

        NeedsRelogin = status.State is ChannelConnectionStates.NeedsLogin or ChannelConnectionStates.Conflict or ChannelConnectionStates.Error;
        ReloginBannerText = !string.IsNullOrWhiteSpace(status.LastError)
            ? status.LastError!
            : AppLangResources.Get(AppLangResourceKind.BotChannelNeedsReloginBanner);

        var chips = new List<string>();
        if (caps.Streaming.Mode is not ("none" or "")) chips.Add(caps.Streaming.Mode);
        if (caps.Buttons.Callback) chips.Add("Buttons");
        if (caps.Media.SupportsOutboundFiles) chips.Add("Files");
        if (caps.Conversations.Contains("group", StringComparer.OrdinalIgnoreCase)) chips.Add("Groups");
        CapabilityChips = chips;

        _hydrating = true;
        IsEnabled = binding.Enabled;
        _hydrating = false;
    }

    public string BindingId { get; }
    public string DisplayName { get; }
    public string AccountLabel { get; }
    public LucideIconKind Icon { get; }
    public string State { get; }
    public string StateLabel { get; }
    public IBrush StateBrush { get; }
    public string MetaLine { get; }
    public int PendingPairingCount { get; }
    public bool HasPendingPairing { get; }
    public string PendingPairingText { get; }
    public bool NeedsRelogin { get; }
    public string ReloginBannerText { get; }
    public IReadOnlyList<string> CapabilityChips { get; }
    public bool CanOperate { get; }

    [ObservableProperty] public partial bool IsEnabled { get; set; }

    partial void OnIsEnabledChanged(bool value)
    {
        if (!_hydrating) _setEnabled(BindingId, value);
    }

    [RelayCommand] private void OpenDetail() => _openDetail(BindingId);
    [RelayCommand] private void Reconnect() => _reconnect(BindingId);

    public static LucideIconKind ResolveIcon(string? manifestIcon, string? providerId)
    {
        if (!string.IsNullOrWhiteSpace(providerId))
        {
            if (providerId.Contains("telegram", StringComparison.OrdinalIgnoreCase)) return LucideIconKind.Send;
            if (providerId.Contains("feishu", StringComparison.OrdinalIgnoreCase) || providerId.Contains("lark", StringComparison.OrdinalIgnoreCase)) return LucideIconKind.Feather;
            if (providerId.Contains("dingtalk", StringComparison.OrdinalIgnoreCase)) return LucideIconKind.MessageSquareDot;
            if (providerId.Contains("wecom", StringComparison.OrdinalIgnoreCase)) return LucideIconKind.Building2;
            if (providerId.Contains("weixin", StringComparison.OrdinalIgnoreCase) || providerId.Contains("wechat", StringComparison.OrdinalIgnoreCase)) return LucideIconKind.MessageCircle;
            if (providerId.Contains("slack", StringComparison.OrdinalIgnoreCase)) return LucideIconKind.Hash;
            if (providerId.Contains("discord", StringComparison.OrdinalIgnoreCase)) return LucideIconKind.Gamepad2;
            if (providerId.Contains("qq", StringComparison.OrdinalIgnoreCase)) return LucideIconKind.Bot;
            if (providerId.Contains("bridge", StringComparison.OrdinalIgnoreCase)) return LucideIconKind.Cable;
        }
        return LucideIconKind.Radio;
    }

    public static string FormatStateLabel(string state) => state switch
    {
        ChannelConnectionStates.Online => AppLangResources.Get(AppLangResourceKind.BotChannelStateOnline),
        ChannelConnectionStates.Connecting => AppLangResources.Get(AppLangResourceKind.BotChannelStateConnecting),
        ChannelConnectionStates.NeedsLogin => AppLangResources.Get(AppLangResourceKind.BotChannelStateNeedsLogin),
        ChannelConnectionStates.Conflict => AppLangResources.Get(AppLangResourceKind.BotChannelStateConflict),
        ChannelConnectionStates.Error => AppLangResources.Get(AppLangResourceKind.BotChannelStateError),
        ChannelConnectionStates.Paused => AppLangResources.Get(AppLangResourceKind.BotChannelStatePaused),
        ChannelConnectionStates.DeviceOffline => AppLangResources.Get(AppLangResourceKind.BotChannelStateDeviceOffline),
        _ => state,
    };

    public static IBrush ResolveStateBrush(string state) => state switch
    {
        ChannelConnectionStates.Online => SolidColorBrush.Parse("#22c55e"),
        ChannelConnectionStates.Connecting => SolidColorBrush.Parse("#3b82f6"),
        ChannelConnectionStates.NeedsLogin or ChannelConnectionStates.Conflict or ChannelConnectionStates.Error => SolidColorBrush.Parse("#ef4444"),
        ChannelConnectionStates.Paused or ChannelConnectionStates.DeviceOffline => SolidColorBrush.Parse("#9ca3af"),
        _ => SolidColorBrush.Parse("#f59e0b"),
    };
}

public sealed partial class BotChannelDetailViewModel : ObservableObject, IDisposable
{
    private readonly IBotChannelBackend _backend;
    private readonly bool _ownsBackend;
    private readonly Action _goBack;
    private readonly Action<string> _copyToClipboard;
    private readonly Func<string, Task> _removeChannel;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private BotChannelBinding _binding;
    private ChannelRuntimeStatus _status;
    private ChannelCapabilities _caps;
    private string _pluginName;
    private IReadOnlyList<ChannelAuditEntry> _auditLog = [];
    private string _diagnosticsText = "";
    private bool _hydrating;

    public BotChannelDetailViewModel(
        string botId,
        string bindingId,
        IBotService bots,
        IBotChannelStore store,
        BotChannelRuntime runtime,
        Action goBack,
        Action<string> copyToClipboard,
        Func<string, Task> removeChannel)
        : this(
            new LocalBotChannelBackend(
                bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal)) ?? new BotDefinition { Id = botId },
                bots,
                runtime,
                store),
            bindingId,
            bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal))
                ?.Channels.FirstOrDefault(c => string.Equals(c.Id, bindingId, StringComparison.Ordinal))
                ?? new BotChannelBinding { Id = bindingId },
            runtime.GetStatus(bindingId),
            runtime.ResolveCapabilities(bindingId),
            runtime.FindProvider(bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal))
                ?.Channels.FirstOrDefault(c => string.Equals(c.Id, bindingId, StringComparison.Ordinal))?.ProviderId)?.PluginName ?? "",
            goBack,
            copyToClipboard,
            removeChannel,
            canOperate: true,
            ownsBackend: true)
    {
    }

    internal BotChannelDetailViewModel(
        IBotChannelBackend backend,
        string bindingId,
        BotChannelBinding initialBinding,
        ChannelRuntimeStatus initialStatus,
        ChannelCapabilities initialCapabilities,
        string pluginName,
        Action goBack,
        Action<string> copyToClipboard,
        Func<string, Task> removeChannel,
        bool canOperate = true,
        bool ownsBackend = false)
    {
        _backend = backend;
        _ownsBackend = ownsBackend;
        BotId = backend.BotId;
        BindingId = bindingId;
        _binding = initialBinding;
        _status = initialStatus;
        _caps = initialCapabilities;
        _pluginName = string.IsNullOrWhiteSpace(pluginName) ? initialBinding.ProviderId : pluginName;
        _goBack = goBack;
        _copyToClipboard = copyToClipboard;
        _removeChannel = removeChannel;
        CanOperate = canOperate;

        GroupPolicyOptions =
        [
            new SelectOption(ChannelGroupPolicies.Mention, AppLangResources.Get(AppLangResourceKind.BotChannelDetailGroupPolicyMention)),
            new SelectOption(ChannelGroupPolicies.All, AppLangResources.Get(AppLangResourceKind.BotChannelDetailGroupPolicyAll)),
            new SelectOption(ChannelGroupPolicies.Off, AppLangResources.Get(AppLangResourceKind.BotChannelDetailGroupPolicyOff)),
        ];
        PermissionOptions =
        [
            new SelectOption(ChannelPermissions.Ask, AppLangResources.Get(AppLangResourceKind.BotSettingsPermissionAsk)),
            new SelectOption(ChannelPermissions.ReadOnly, AppLangResources.Get(AppLangResourceKind.BotSettingsPermissionReadOnly)),
            new SelectOption(ChannelPermissions.Auto, AppLangResources.Get(AppLangResourceKind.BotSettingsPermissionAuto)),
        ];
        ProgressOptions =
        [
            new SelectOption(ChannelProgressModes.Quiet, "Quiet"),
            new SelectOption(ChannelProgressModes.Status, "Status"),
            new SelectOption(ChannelProgressModes.Verbose, "Verbose"),
        ];

        ApplySnapshot(_binding, _status, _caps, _pluginName, [], [], "");
        Refresh();
    }

    public string BotId { get; }
    public string BindingId { get; }
    public bool CanOperate { get; }
    public ObservableCollection<SelectOption> GroupPolicyOptions { get; }
    public ObservableCollection<SelectOption> PermissionOptions { get; }
    public ObservableCollection<SelectOption> ProgressOptions { get; }
    public ObservableCollection<SelectOption> StreamModeOptions { get; } = [];
    public ObservableCollection<SelectOption> GroupStreamModeOptions { get; } = [];
    public ObservableCollection<string> Owners { get; } = [];
    public ObservableCollection<string> AllowedUsers { get; } = [];
    public ObservableCollection<BotChannelPendingRequestViewModel> PendingRequests { get; } = [];
    public ObservableCollection<BotChannelConversationRow> Conversations { get; } = [];
    public ObservableCollection<BotChannelCapabilityRow> CapabilityRows { get; } = [];
    public ObservableCollection<BotChannelAuditRowViewModel> AuditRows { get; } = [];

    [ObservableProperty] public partial string DisplayName { get; private set; } = "";
    [ObservableProperty] public partial string AccountLabel { get; private set; } = "";
    [ObservableProperty] public partial string StateLabel { get; private set; } = "";
    [ObservableProperty] public partial IBrush StateBrush { get; private set; } = Brushes.Gray;
    [ObservableProperty] public partial string RunningDeviceLabel { get; private set; } = "Local";
    [ObservableProperty] public partial string ProvidedByLabel { get; private set; } = "";
    [ObservableProperty] public partial bool ShowLowActivityHint { get; private set; }
    [ObservableProperty] public partial bool HasOwners { get; private set; }
    [ObservableProperty] public partial bool HasAllowedUsers { get; private set; }
    [ObservableProperty] public partial bool HasPendingRequests { get; private set; }
    [ObservableProperty] public partial bool HasConversations { get; private set; }
    [ObservableProperty] public partial string SelectedGroupPolicy { get; set; } = ChannelGroupPolicies.Mention;
    [ObservableProperty] public partial string SelectedStreamMode { get; set; } = ChannelStreamModes.Auto;
    [ObservableProperty] public partial string SelectedGroupStreamMode { get; set; } = ChannelStreamModes.Auto;
    [ObservableProperty] public partial string SelectedProgressMode { get; set; } = ChannelProgressModes.Status;
    [ObservableProperty] public partial string SelectedPermission { get; set; } = ChannelPermissions.Ask;
    [ObservableProperty] public partial bool LongReplyAsFile { get; set; } = true;
    [ObservableProperty] public partial bool SyncDesktopReplies { get; set; }
    [ObservableProperty] public partial int DailyTurnLimit { get; set; } = 200;
    [ObservableProperty] public partial bool ErrorsOnly { get; set; }
    [ObservableProperty] public partial string DiagnosticsCopiedMessage { get; private set; } = "";

    public void Refresh() => _ = RefreshAsync();

    public async Task RefreshAsync()
    {
        try
        {
            var detail = await _backend.GetDetailAsync(BindingId, _lifetimeCts.Token);
            if (detail is null || _lifetimeCts.IsCancellationRequested) return;
            ApplySnapshot(
                detail.Binding,
                detail.Status,
                detail.Capabilities,
                detail.PluginName,
                detail.Conversations,
                detail.AuditLog,
                detail.Diagnostics);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested) { }
        catch { }
    }

    private void ApplySnapshot(
        BotChannelBinding binding,
        ChannelRuntimeStatus status,
        ChannelCapabilities caps,
        string pluginName,
        IReadOnlyList<ChannelConversation> conversations,
        IReadOnlyList<ChannelAuditEntry> auditLog,
        string diagnostics)
    {
        _binding = binding;
        _status = status;
        _caps = caps;
        _pluginName = pluginName;
        _auditLog = auditLog;
        _diagnosticsText = diagnostics;

        _hydrating = true;
        try
        {
            DisplayName = string.IsNullOrWhiteSpace(binding.DisplayName) ? binding.ProviderId : binding.DisplayName;
            AccountLabel = binding.AccountId ?? binding.ProviderId;
            StateLabel = BotChannelCardViewModel.FormatStateLabel(status.State);
            StateBrush = BotChannelCardViewModel.ResolveStateBrush(status.State);
            RunningDeviceLabel = _backend.HostLabel;
            ProvidedByLabel = AppLangResources.Format(AppLangResourceKind.BotChannelDetailProvidedBy, string.IsNullOrWhiteSpace(pluginName) ? binding.ProviderId : pluginName);
            ShowLowActivityHint = status.LowActivityHint;

            SelectedGroupPolicy = ChannelGroupPolicies.Normalize(binding.Access.GroupPolicy);
            SelectedStreamMode = ChannelStreamModes.Normalize(binding.Delivery.StreamMode);
            SelectedGroupStreamMode = ChannelStreamModes.Normalize(binding.Delivery.GroupStreamMode);
            SelectedProgressMode = ChannelProgressModes.Normalize(binding.Delivery.Progress);
            SelectedPermission = ChannelPermissions.Normalize(binding.Permission);
            LongReplyAsFile = binding.Delivery.LongReplyAsFile;
            SyncDesktopReplies = binding.Delivery.SyncDesktopReplies;
            DailyTurnLimit = binding.DailyTurnLimit;

            StreamModeOptions.Clear();
            StreamModeOptions.Add(new SelectOption(ChannelStreamModes.Auto, "Auto"));
            foreach (var opt in ChannelDeliveryPlanner.GetOptions(caps, isGroup: false).Where(o => o.Supported))
            {
                StreamModeOptions.Add(new SelectOption(opt.Mode, opt.Recommended ? $"{opt.Mode} ({AppLangResources.Get(AppLangResourceKind.BotChannelWizardRecommended)})" : opt.Mode));
            }

            GroupStreamModeOptions.Clear();
            GroupStreamModeOptions.Add(new SelectOption(ChannelStreamModes.Auto, "Auto"));
            foreach (var opt in ChannelDeliveryPlanner.GetOptions(caps, isGroup: true).Where(o => o.Supported))
            {
                GroupStreamModeOptions.Add(new SelectOption(opt.Mode, opt.Recommended ? $"{opt.Mode} ({AppLangResources.Get(AppLangResourceKind.BotChannelWizardRecommended)})" : opt.Mode));
            }

            Owners.Clear();
            foreach (var o in binding.Access.Owners) Owners.Add($"{o.DisplayLabel} ({o.Id})");
            HasOwners = Owners.Count > 0;
            AllowedUsers.Clear();
            foreach (var a in binding.Access.Allowed) AllowedUsers.Add($"{a.DisplayLabel} ({a.Id})");
            HasAllowedUsers = AllowedUsers.Count > 0;

            PendingRequests.Clear();
            var now = DateTimeOffset.UtcNow;
            foreach (var req in binding.Access.PendingRequests.Where(r => r.ExpiresAt > now))
            {
                PendingRequests.Add(new BotChannelPendingRequestViewModel(
                    req,
                    (code, asOwner) => _ = DecidePairingAsync(code, true, asOwner),
                    code => _ = DecidePairingAsync(code, false, false)));
            }
            HasPendingRequests = PendingRequests.Count > 0;

            Conversations.Clear();
            foreach (var conv in conversations)
            {
                var chatId = conv.ChatId;
                Conversations.Add(new BotChannelConversationRow(
                    conv.Key,
                    conv.Title,
                    conv.Type,
                    chatId,
                    conv.LastInboundAt.ToLocalTime().ToString("MM-dd HH:mm"),
                    new RelayCommand(() =>
                    {
                        if (string.IsNullOrWhiteSpace(chatId)) return;
                        if (_backend.IsLocal
                            && Composition.AppHost.Services.GetService(typeof(Windows.IDetachedWindowService)) is Windows.IDetachedWindowService detached
                            && detached.FocusIfOpen(Windows.DetachedWindowKeys.ForItem(chatId)))
                        {
                            return;
                        }
                        _backend.OpenChat(chatId);
                    })));
            }
            HasConversations = Conversations.Count > 0;

            CapabilityRows.Clear();
            CapabilityRows.Add(new BotChannelCapabilityRow("Ingress", caps.Ingress));
            CapabilityRows.Add(new BotChannelCapabilityRow("Text", $"{caps.Text.Format} (max {caps.Text.MaxLength})"));
            CapabilityRows.Add(new BotChannelCapabilityRow("Streaming", $"{caps.Streaming.Mode} ({caps.Streaming.MinIntervalMs}ms / grp {caps.Streaming.GroupMinIntervalMs}ms)"));
            CapabilityRows.Add(new BotChannelCapabilityRow("Buttons", caps.Buttons.Callback ? $"Yes (max {caps.Buttons.MaxPerRow}/row)" : "No"));
            CapabilityRows.Add(new BotChannelCapabilityRow("Edit / Reply / React", $"{caps.Edit} / {caps.ReplyTo} / {caps.Reactions}"));
            CapabilityRows.Add(new BotChannelCapabilityRow("Proactive", caps.Proactive));
            CapabilityRows.Add(new BotChannelCapabilityRow("Receipts", caps.DeliveryReceipts));

            RebuildAuditRows();
        }
        finally
        {
            _hydrating = false;
        }
    }

    private async Task DecidePairingAsync(string code, bool approve, bool asOwner)
    {
        try
        {
            await _backend.DecidePairingAsync(BindingId, code, approve, asOwner, _lifetimeCts.Token);
            await RefreshAsync();
        }
        catch { }
    }

    private void RebuildAuditRows()
    {
        AuditRows.Clear();
        var filtered = ErrorsOnly ? _auditLog.Where(a => a.IsError) : _auditLog;
        foreach (var entry in filtered.TakeLast(100).Reverse())
        {
            AuditRows.Add(new BotChannelAuditRowViewModel(
                entry.Timestamp.ToLocalTime().ToString("HH:mm:ss"),
                entry.Kind,
                entry.Summary,
                entry.IsError));
        }
    }

    partial void OnErrorsOnlyChanged(bool value) => RebuildAuditRows();
    partial void OnSelectedGroupPolicyChanged(string value) => SendUpdate(u => u.GroupPolicy = ChannelGroupPolicies.Normalize(value));
    partial void OnSelectedStreamModeChanged(string value) => SendUpdate(u => u.StreamMode = ChannelStreamModes.Normalize(value));
    partial void OnSelectedGroupStreamModeChanged(string value) => SendUpdate(u => u.GroupStreamMode = ChannelStreamModes.Normalize(value));
    partial void OnSelectedProgressModeChanged(string value) => SendUpdate(u => u.Progress = ChannelProgressModes.Normalize(value));
    partial void OnSelectedPermissionChanged(string value) => SendUpdate(u => u.Permission = ChannelPermissions.Normalize(value));
    partial void OnLongReplyAsFileChanged(bool value) => SendUpdate(u => u.LongReplyAsFile = value);
    partial void OnSyncDesktopRepliesChanged(bool value) => SendUpdate(u => u.SyncDesktopReplies = value);
    partial void OnDailyTurnLimitChanged(int value) => SendUpdate(u => u.DailyTurnLimit = Math.Clamp(value, 1, 100_000));

    private void SendUpdate(Action<UpdateBotChannelMessage> fill)
    {
        if (_hydrating || !CanOperate) return;
        var msg = new UpdateBotChannelMessage { BotId = BotId, BindingId = BindingId };
        fill(msg);
        _ = _backend.UpdateAsync(msg, _lifetimeCts.Token);
    }

    [RelayCommand]
    private void Back() => _goBack();

    [RelayCommand]
    private async Task ReconnectAsync()
    {
        if (!CanOperate) return;
        try { await _backend.ReconnectAsync(BindingId, _lifetimeCts.Token); }
        catch { }
    }

    [RelayCommand]
    private void CopyDiagnostics()
    {
        if (string.IsNullOrWhiteSpace(_diagnosticsText)) return;
        _copyToClipboard(_diagnosticsText);
        DiagnosticsCopiedMessage = AppLangResources.Get(AppLangResourceKind.BotShareCopied);
    }

    [RelayCommand]
    private Task RemoveAsync() => CanOperate ? _removeChannel(BindingId) : Task.CompletedTask;

    public void Dispose()
    {
        if (_ownsBackend) _backend.Dispose();
        try { _lifetimeCts.Cancel(); } catch { }
        _lifetimeCts.Dispose();
    }
}
