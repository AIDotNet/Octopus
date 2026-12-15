using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Voice;
using Octopus.Mobile.Workspace;
using TKCode.Arc;

namespace Octopus.Mobile.Hosts;

public enum QuickDispatchTargetKind
{
    Bot,
    Project,
}

public sealed class QuickDispatchTargetItem
{
    public QuickDispatchTargetItem(
        string key,
        QuickDispatchTargetKind kind,
        string label,
        string hostId,
        string hostName,
        string targetId,
        bool isCloud,
        bool isHostOnline,
        RemoteBot? bot,
        RemoteProject? project)
    {
        Key = key;
        Kind = kind;
        Label = label;
        HostId = hostId;
        HostName = hostName;
        TargetId = targetId;
        IsCloud = isCloud;
        IsHostOnline = isHostOnline;
        Bot = bot;
        Project = project;
        DisplayText = isHostOnline
            ? $"{label} · {hostName}"
            : $"{label} · {hostName} ({MobileLangResources.Get(MobileLangResourceKind.LinkOffline)})";
        Icon = kind == QuickDispatchTargetKind.Bot
            ? ArcIcons.MessageSquare
            : (isCloud ? ArcIcons.Cloud : ArcIcons.Monitor);
    }

    public string Key { get; }
    public QuickDispatchTargetKind Kind { get; }
    public string Label { get; }
    public string HostId { get; }
    public string HostName { get; }
    public string TargetId { get; }
    public bool IsCloud { get; }
    public bool IsHostOnline { get; }
    public RemoteBot? Bot { get; }
    public RemoteProject? Project { get; }
    public string DisplayText { get; }
    public Geometry Icon { get; }
}

/// <summary>Persisted offline dispatch record for the Phase 4 P4-5 Outbox queue (NativeAOT-safe JSON).</summary>
public sealed class PendingDispatchRecord
{
    public string Id { get; set; } = "";
    public string TargetKey { get; set; } = "";
    public string TargetKind { get; set; } = "project";
    public string HostId { get; set; } = "";
    public string HostName { get; set; } = "";
    public string TargetId { get; set; } = "";
    public string TargetLabel { get; set; } = "";
    public string Prompt { get; set; } = "";
    public long CreatedAtMs { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(List<PendingDispatchRecord>))]
internal sealed partial class QuickDispatchOutboxJsonContext : JsonSerializerContext;

/// <summary>One queued offline dispatch card shown in the Activity tab Outbox strip.</summary>
public sealed partial class PendingDispatchItemViewModel : ObservableObject
{
    private readonly Func<PendingDispatchItemViewModel, Task> _resend;
    private readonly Action<PendingDispatchItemViewModel> _discard;

    public PendingDispatchItemViewModel(
        PendingDispatchRecord record,
        bool isHostOnline,
        Func<PendingDispatchItemViewModel, Task> resend,
        Action<PendingDispatchItemViewModel> discard)
    {
        Record = record;
        IsHostOnline = isHostOnline;
        _resend = resend;
        _discard = discard;
    }

    public PendingDispatchRecord Record { get; }
    public string Id => Record.Id;
    public string TargetDisplay => $"{Record.TargetLabel} · {Record.HostName}";
    public string Prompt => Record.Prompt;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanResend), nameof(IsHostOffline))]
    public partial bool IsHostOnline { get; internal set; }

    public bool IsHostOffline => !IsHostOnline;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanResend))]
    public partial bool IsSending { get; internal set; }

    public bool CanResend => IsHostOnline && !IsSending;

    [RelayCommand]
    private Task ResendAsync() => _resend(this);

    [RelayCommand]
    private void Discard() => _discard(this);
}

/// <summary>
/// Phase 2 + Phase 4 global "Quick Dispatch" sheet &amp; offline Outbox state:
/// remembers target choice and unsent draft, respects mobile STT accuracy by filling transcribed text for user review
/// before sending, and queues tasks locally when the target host is offline or unreachable.
/// </summary>
public sealed partial class QuickDispatchViewModel : ObservableObject, IDisposable
{
    private const string OutboxFileName = "quick-dispatch-outbox.json";

    private readonly IRemoteWorkspace _workspace;
    private readonly INavigator _navigator;
    private readonly string? _outboxDirectoryOverride;
    private string? _lastTargetKey;

    public QuickDispatchViewModel(
        IRemoteWorkspace workspace,
        INavigator navigator,
        string? outboxDirectory = null)
    {
        _workspace = workspace;
        _navigator = navigator;
        _outboxDirectoryOverride = outboxDirectory;
        QuickPrompts =
        [
            MobileLangResources.Get(MobileLangResourceKind.QuickDispatchChipCi),
            MobileLangResources.Get(MobileLangResourceKind.QuickDispatchChipSummary),
            MobileLangResources.Get(MobileLangResourceKind.QuickDispatchChipTests),
        ];
        Voice = new VoiceComposerViewModel(
            MobileHost.Voice,
            fill: AppendDictatedText,
            // Respect mobile STT recognition accuracy: always land transcribed text into the visible prompt for user review instead of blind auto-send.
            send: text =>
            {
                AppendDictatedText(text);
                return Task.CompletedTask;
            },
            openSettings: () => _navigator.ShowSettings(),
            notice: msg => ErrorText = msg);

        LoadOutbox();
    }

    public ObservableCollection<QuickDispatchTargetItem> Targets { get; } = [];
    public ObservableCollection<PendingDispatchItemViewModel> OutboxItems { get; } = [];
    public IReadOnlyList<string> QuickPrompts { get; }
    public VoiceComposerViewModel Voice { get; }

    [ObservableProperty] public partial bool IsOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedTarget), nameof(IsSelectedTargetOffline), nameof(CanDispatch), nameof(CanSaveToOutbox), nameof(ShowSaveOfflineButton), nameof(SendButtonText))]
    public partial int SelectedTargetIndex { get; set; } = -1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDispatch), nameof(CanSaveToOutbox), nameof(ShowSaveOfflineButton))]
    public partial string Prompt { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDispatch), nameof(CanSaveToOutbox), nameof(ShowSaveOfflineButton), nameof(SendButtonText))]
    public partial bool IsSending { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError), nameof(ShowSaveOfflineButton))]
    public partial string? ErrorText { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanResendAnyOutbox))]
    public partial bool IsResendingOutbox { get; private set; }

    public bool HasTargets => Targets.Count > 0;
    public bool HasNoTargets => Targets.Count == 0;
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);
    public bool HasOutboxItems => OutboxItems.Count > 0;
    public string OutboxHeaderText => MobileLangResources.Format(MobileLangResourceKind.QuickDispatchOutboxHeader, OutboxItems.Count);
    public bool CanResendAnyOutbox => !IsResendingOutbox && OutboxItems.Any(i => i.CanResend);
    public QuickDispatchTargetItem? SelectedTarget => SelectedTargetIndex >= 0 && SelectedTargetIndex < Targets.Count ? Targets[SelectedTargetIndex] : null;
    public bool IsSelectedTargetOffline => SelectedTarget is { IsHostOnline: false };
    public bool CanDispatch => !IsSending && SelectedTarget is not null && !string.IsNullOrWhiteSpace(Prompt);
    public bool CanSaveToOutbox => !IsSending && SelectedTarget is not null && !string.IsNullOrWhiteSpace(Prompt);
    public bool ShowSaveOfflineButton => CanSaveToOutbox && HasError && !IsSelectedTargetOffline;
    public string SendButtonText => IsSending
        ? MobileLangResources.Get(MobileLangResourceKind.QuickDispatchSendingAction)
        : IsSelectedTargetOffline
            ? MobileLangResources.Get(MobileLangResourceKind.QuickDispatchSaveOfflineAction)
            : MobileLangResources.Get(MobileLangResourceKind.QuickDispatchSendAction);

    /// <summary>
    /// Opens QuickDispatch pre-filled with text received from the OS Share Sheet, Home Screen Widget, or Control Center
    /// (<c>octopus://dispatch?...</c>). Preserves any unsent draft and never blind auto-sends.
    /// </summary>
    public void OpenWithSharedDraft(string? text, string? title = null, string? preferredTargetKey = null, bool voiceMode = false)
    {
        RefreshTargets();
        if (!string.IsNullOrWhiteSpace(preferredTargetKey))
        {
            for (var i = 0; i < Targets.Count; i++)
            {
                if (string.Equals(Targets[i].Key, preferredTargetKey, StringComparison.Ordinal))
                {
                    SelectedTargetIndex = i;
                    break;
                }
            }
        }

        var formatted = Notifications.ShareDispatchDeepLink.FormatDraft(title, text);
        if (!string.IsNullOrWhiteSpace(formatted))
        {
            Prompt = string.IsNullOrWhiteSpace(Prompt)
                ? formatted
                : $"{Prompt.TrimEnd()}\n\n{formatted}";
        }

        if (voiceMode && Voice.IsSupported)
        {
            Voice.IsVoiceMode = true;
        }

        ErrorText = null;
        IsOpen = true;
    }

    public void RefreshTargets()
    {
        var previousKey = SelectedTarget?.Key ?? _lastTargetKey;
        Targets.Clear();

        // Online paired hosts first, then offline paired hosts (so subway/airplane users can still compose & queue).
        var orderedHosts = _workspace.Hosts
            .Where(h => h.IsPaired)
            .OrderByDescending(h => h.IsOnline)
            .ToList();

        foreach (var host in orderedHosts)
        {
            foreach (var bot in host.Bots)
            {
                Targets.Add(new QuickDispatchTargetItem(
                    $"bot:{host.Id}:{bot.Id}",
                    QuickDispatchTargetKind.Bot,
                    bot.Name,
                    host.Id,
                    host.Name,
                    bot.Id,
                    host.IsCloud,
                    host.IsOnline,
                    bot,
                    project: null));
            }
        }

        foreach (var host in orderedHosts)
        {
            foreach (var project in host.Projects)
            {
                Targets.Add(new QuickDispatchTargetItem(
                    $"proj:{host.Id}:{project.Id}",
                    QuickDispatchTargetKind.Project,
                    project.Name,
                    host.Id,
                    host.Name,
                    project.Id,
                    host.IsCloud,
                    host.IsOnline,
                    bot: null,
                    project));
            }
        }

        var idx = -1;
        if (!string.IsNullOrEmpty(previousKey))
        {
            for (var i = 0; i < Targets.Count; i++)
            {
                if (string.Equals(Targets[i].Key, previousKey, StringComparison.Ordinal))
                {
                    idx = i;
                    break;
                }
            }
        }
        if (idx < 0 && Targets.Count > 0) idx = 0;
        SelectedTargetIndex = idx;

        RefreshOutboxHostStatus();

        OnPropertyChanged(nameof(HasTargets));
        OnPropertyChanged(nameof(HasNoTargets));
        OnPropertyChanged(nameof(SelectedTarget));
        OnPropertyChanged(nameof(IsSelectedTargetOffline));
        OnPropertyChanged(nameof(CanDispatch));
        OnPropertyChanged(nameof(CanSaveToOutbox));
        OnPropertyChanged(nameof(ShowSaveOfflineButton));
        OnPropertyChanged(nameof(SendButtonText));
    }

    /// <summary>Updates online readiness of queued offline dispatches when host connectivity changes.</summary>
    public void RefreshOutboxHostStatus()
    {
        if (OutboxItems.Count == 0) return;
        foreach (var item in OutboxItems)
        {
            item.IsHostOnline = IsHostOnline(item.Record.HostId);
        }
        OnPropertyChanged(nameof(CanResendAnyOutbox));
    }

    [RelayCommand]
    private void Open()
    {
        ErrorText = null;
        RefreshTargets();
        IsOpen = true;
    }

    [RelayCommand]
    private void Close() => IsOpen = false;

    [RelayCommand]
    private void ApplyQuickPrompt(string? chip)
    {
        if (string.IsNullOrWhiteSpace(chip)) return;
        Prompt = chip.Trim();
        ErrorText = null;
    }

    [RelayCommand]
    private async Task DispatchAsync()
    {
        if (!CanDispatch) return;
        var target = SelectedTarget!;
        if (!target.IsHostOnline)
        {
            SaveToOutbox();
            return;
        }

        var text = Prompt.Trim();
        _lastTargetKey = target.Key;
        IsSending = true;
        ErrorText = null;
        try
        {
            if (target.Kind == QuickDispatchTargetKind.Bot && target.Bot is { } bot)
            {
                await DispatchToBotAsync(bot, text);
            }
            else if (target.Kind == QuickDispatchTargetKind.Project && target.Project is { } project)
            {
                await DispatchToProjectAsync(project, text);
            }

            Prompt = "";
            IsOpen = false;
            MobileHost.Haptic(HapticKind.Medium);
        }
        catch (IOException ex)
        {
            MobileHost.Haptic(HapticKind.Error);
            ErrorText = string.IsNullOrWhiteSpace(ex.Message)
                ? MobileLangResources.Get(MobileLangResourceKind.StatusError)
                : ex.Message;
        }
        finally
        {
            IsSending = false;
        }
    }

    /// <summary>Saves the current draft into the persistent offline Outbox queue and closes the sheet.</summary>
    [RelayCommand]
    private void SaveToOutbox()
    {
        if (!CanSaveToOutbox) return;
        var target = SelectedTarget!;
        var text = Prompt.Trim();
        _lastTargetKey = target.Key;

        var record = new PendingDispatchRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            TargetKey = target.Key,
            TargetKind = target.Kind == QuickDispatchTargetKind.Bot ? "bot" : "project",
            HostId = target.HostId,
            HostName = target.HostName,
            TargetId = target.TargetId,
            TargetLabel = target.Label,
            Prompt = text,
            CreatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        OutboxItems.Add(new PendingDispatchItemViewModel(record, target.IsHostOnline, ResendOutboxItemAsync, DiscardOutboxItem));
        SaveOutbox();
        NotifyOutboxChanged();

        Prompt = "";
        ErrorText = null;
        IsOpen = false;
        MobileHost.Haptic(HapticKind.Light);
    }

    [RelayCommand]
    private async Task ResendReadyOutboxAsync()
    {
        if (!CanResendAnyOutbox) return;
        IsResendingOutbox = true;
        try
        {
            var ready = OutboxItems.Where(i => i.CanResend).ToList();
            foreach (var item in ready)
            {
                await ResendOutboxItemAsync(item);
            }
        }
        finally
        {
            IsResendingOutbox = false;
            NotifyOutboxChanged();
        }
    }

    private async Task ResendOutboxItemAsync(PendingDispatchItemViewModel item)
    {
        if (!item.CanResend) return;
        var host = _workspace.Hosts.FirstOrDefault(h => string.Equals(h.Id, item.Record.HostId, StringComparison.Ordinal));
        if (host is null || !host.IsOnline)
        {
            item.IsHostOnline = false;
            NotifyOutboxChanged();
            return;
        }

        item.IsSending = true;
        try
        {
            if (string.Equals(item.Record.TargetKind, "bot", StringComparison.OrdinalIgnoreCase))
            {
                var bot = host.Bots.FirstOrDefault(b => string.Equals(b.Id, item.Record.TargetId, StringComparison.Ordinal));
                if (bot is null) return;
                await DispatchToBotAsync(bot, item.Record.Prompt);
            }
            else
            {
                var project = host.Projects.FirstOrDefault(p => string.Equals(p.Id, item.Record.TargetId, StringComparison.Ordinal));
                if (project is null) return;
                await DispatchToProjectAsync(project, item.Record.Prompt);
            }

            OutboxItems.Remove(item);
            SaveOutbox();
            NotifyOutboxChanged();
            MobileHost.Haptic(HapticKind.Medium);
        }
        catch (IOException ex)
        {
            MobileHost.Haptic(HapticKind.Error);
            ErrorText = string.IsNullOrWhiteSpace(ex.Message)
                ? MobileLangResources.Get(MobileLangResourceKind.StatusError)
                : ex.Message;
        }
        finally
        {
            item.IsSending = false;
            OnPropertyChanged(nameof(CanResendAnyOutbox));
        }
    }

    private void DiscardOutboxItem(PendingDispatchItemViewModel item)
    {
        if (OutboxItems.Remove(item))
        {
            SaveOutbox();
            NotifyOutboxChanged();
        }
    }

    private bool IsHostOnline(string hostId) =>
        _workspace.Hosts.Any(h => string.Equals(h.Id, hostId, StringComparison.Ordinal) && h.IsOnline);

    private string? ResolveOutboxPath()
    {
        var dir = _outboxDirectoryOverride ?? MobilePreferences.Current.DataDirectory;
        return string.IsNullOrWhiteSpace(dir) ? null : Path.Combine(dir, OutboxFileName);
    }

    private void LoadOutbox()
    {
        var path = ResolveOutboxPath();
        if (path is null || !File.Exists(path)) return;
        try
        {
            var json = File.ReadAllText(path);
            var records = JsonSerializer.Deserialize(json, QuickDispatchOutboxJsonContext.Default.ListPendingDispatchRecord);
            if (records is null || records.Count == 0) return;
            foreach (var rec in records)
            {
                if (string.IsNullOrWhiteSpace(rec.Prompt)) continue;
                OutboxItems.Add(new PendingDispatchItemViewModel(
                    rec,
                    IsHostOnline(rec.HostId),
                    ResendOutboxItemAsync,
                    DiscardOutboxItem));
            }
            NotifyOutboxChanged();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
    }

    private void SaveOutbox()
    {
        var path = ResolveOutboxPath();
        if (path is null) return;
        try
        {
            var dir = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(dir);
            var records = OutboxItems.Select(i => i.Record).ToList();
            var json = JsonSerializer.Serialize(records, QuickDispatchOutboxJsonContext.Default.ListPendingDispatchRecord);
            var temp = Path.Combine(dir, $"{OutboxFileName}.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(temp, json);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void NotifyOutboxChanged()
    {
        OnPropertyChanged(nameof(HasOutboxItems));
        OnPropertyChanged(nameof(OutboxHeaderText));
        OnPropertyChanged(nameof(CanResendAnyOutbox));
    }

    private async Task DispatchToBotAsync(RemoteBot bot, string prompt)
    {
        var chat = bot.Chats.FirstOrDefault(c => c.IsHome) ?? bot.Chats.FirstOrDefault();
        RemoteBotChat opened;
        if (chat is not null)
        {
            opened = await _workspace.OpenBotChatAsync(chat);
        }
        else
        {
            var agentId = bot.Host.Agents.FirstOrDefault()?.Id ?? bot.AgentId;
            var created = await _workspace.CreateBotChatAsync(bot, new CreateRemoteBotChatRequest(agentId, Title: null));
            opened = await _workspace.OpenBotChatAsync(created);
        }

        var session = opened.ToRemoteSession();
        if (session.IsGui && _workspace.SupportsConversations(bot.Host))
        {
            using var conv = await _workspace.OpenConversationAsync(session);
            await conv.SendAsync(prompt);
        }
        _navigator.ShowSession(session);
    }

    private async Task DispatchToProjectAsync(RemoteProject project, string prompt)
    {
        var agentId = project.Host.Agents.FirstOrDefault()?.Id
            ?? "claude";
        var session = await _workspace.CreateSessionAsync(
            project,
            new NewSessionRequest(agentId, Model: null, Effort: null, Prompt: prompt, LaunchAsGui: true));
        _navigator.ShowSession(session);
    }

    private void AppendDictatedText(string dictated)
    {
        if (string.IsNullOrWhiteSpace(dictated)) return;
        Prompt = string.IsNullOrWhiteSpace(Prompt)
            ? dictated.Trim()
            : $"{Prompt.TrimEnd()} {dictated.Trim()}";
    }

    public void Dispose() => Voice.Dispose();
}
