using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Bots.Groups;
using Octopus.App.Common;
using Octopus.App.Remote;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;

namespace Octopus.App.Bots.Remote;

/// <summary>A host-owned multi-Bot room; no local Bot group service or agent is involved.</summary>
public sealed partial class RemoteBotGroupRoomViewModel : ObservableObject, IDisposable
{
    private readonly RemoteClientRuntime _runtime;
    private readonly DispatcherTimer _timer;
    private CancellationTokenSource _lifetime = new();
    private string? _hostId;
    private int _generation;
    private bool _disposed;
    private bool _refreshing;
    private bool _refreshAgain;
    private bool _creatingThread;
    private long? _loadedFloor;
    private string? _pendingSendText;
    private string? _pendingSendId;

    public RemoteBotGroupRoomViewModel(RemoteClientRuntime runtime)
    {
        _runtime = runtime;
        runtime.WorkspaceChanged += OnWorkspaceChanged;
        runtime.StateChanged += OnStateChanged;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += OnTick;
    }

    public ObservableCollection<RemoteGroupEntryViewModel> Entries { get; } = [];
    public event EventHandler<bool>? ScrollToBottomRequested;
    internal event Action? SnapshotChanged;
    public ObservableCollection<RemoteGroupThreadViewModel> Threads { get; } = [];
    public ObservableCollection<RemoteGroupApprovalViewModel> Approvals { get; } = [];
    [ObservableProperty] public partial BotGroupMessageDto? Group { get; private set; }
    [ObservableProperty] public partial string? ThreadId { get; private set; }
    [ObservableProperty] public partial string Title { get; private set; } = "";
    [ObservableProperty] public partial string MembersText { get; private set; } = "";
    [ObservableProperty] public partial string ReplyModeText { get; private set; } = "";
    [ObservableProperty] public partial string StatusText { get; private set; } = "";
    [ObservableProperty] public partial string ErrorText { get; private set; } = "";
    [ObservableProperty] public partial string InputText { get; set; } = "";
    [ObservableProperty] public partial bool IsConnected { get; private set; }
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial bool IsSending { get; private set; }
    [ObservableProperty] public partial bool HasEarlier { get; private set; }
    public bool CanSend => IsConnected && !IsSending && !string.IsNullOrWhiteSpace(InputText);
    partial void OnInputTextChanged(string value) => OnPropertyChanged(nameof(CanSend));
    partial void OnIsConnectedChanged(bool value) => OnPropertyChanged(nameof(CanSend));
    partial void OnIsSendingChanged(bool value) => OnPropertyChanged(nameof(CanSend));

    public async Task OpenAsync(string hostId, BotGroupMessageDto group, string? threadId = null)
    {
        if (_disposed) return;
        Clear();
        _hostId = hostId;
        Group = group;
        ThreadId = threadId;
        UpdateGroupDetails(group);
        UpdateConnection();
        _timer.Start();
        await RefreshAsync();
    }

    public void Clear()
    {
        ++_generation;
        _lifetime.Cancel();
        _lifetime.Dispose();
        _lifetime = new CancellationTokenSource();
        _timer.Stop();
        _hostId = null;
        _loadedFloor = null;
        _refreshing = _refreshAgain = false;
        _creatingThread = false;
        _pendingSendId = _pendingSendText = null;
        Group = null;
        ThreadId = null;
        Title = MembersText = ReplyModeText = StatusText = ErrorText = InputText = "";
        IsConnected = IsBusy = IsSending = HasEarlier = false;
        Entries.Clear();
        Threads.Clear();
        Approvals.Clear();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (Group?.IsWorking == true && IsConnected) _ = RefreshAsync();
    }

    private void OnWorkspaceChanged(string hostId) => UiContext.Run(() =>
    {
        if (!_disposed && hostId == _hostId) _ = RefreshAsync();
    });

    private void OnStateChanged(string hostId) => UiContext.Run(() =>
    {
        if (_disposed || hostId != _hostId) return;
        UpdateConnection();
        if (IsConnected) _ = RefreshAsync();
    });

    private void UpdateConnection()
    {
        IsConnected = _hostId is not null && _runtime.StateOf(_hostId) == RemoteHostState.Connected
            && _runtime.ClientOf(_hostId)?.SupportsBotGroups == true;
        StatusText = IsConnected ? "群聊在主机运行" : "主机离线，等待重新连接";
    }

    private bool Current(int generation) => !_disposed && generation == _generation;

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (_disposed || _hostId is not { } host || Group is not { } group) return;
        if (_refreshing) { _refreshAgain = true; return; }
        var client = _runtime.ClientOf(host);
        if (client?.SupportsBotGroups != true) { UpdateConnection(); return; }
        var generation = _generation;
        var threadId = ThreadId;
        var ct = _lifetime.Token;
        _refreshing = IsBusy = true;
        try
        {
            do
            {
                _refreshAgain = false;
                var floor = _loadedFloor;
                // Refresh through unfinished turns, or through the last seen entry after a disconnect.
                var overlap = Entries.FirstOrDefault(e => e.Message.PausedByHopLimit ||
                    e.Message.Turns.Any(t => t.Status is "queued" or "running")) ?? Entries.LastOrDefault();
                var page = await client.ReadBotGroupRoomAsync(new BotGroupRoomReadRequestMessage
                {
                    GroupId = group.Id,
                    ThreadId = threadId,
                    Limit = BotGroupRoomViewModel.HistoryPageSize,
                }, ct);
                if (!Current(generation) || !ReferenceEquals(client, _runtime.ClientOf(host))) return;
                var latest = page;
                var messages = page.Messages.ToDictionary(m => m.Id, StringComparer.Ordinal);
                while (overlap is not null && page.HasEarlier && page.Messages.Count > 0 && page.Messages.Min(m => m.Sequence) > overlap.Message.Sequence)
                {
                    var before = page.Messages.Min(m => m.Sequence);
                    page = await client.ReadBotGroupRoomAsync(new BotGroupRoomReadRequestMessage
                    {
                        GroupId = group.Id,
                        ThreadId = threadId,
                        BeforeSequence = before,
                        Limit = BotGroupRoomViewModel.HistoryPageSize,
                    }, ct);
                    if (!Current(generation) || !ReferenceEquals(client, _runtime.ClientOf(host))) return;
                    foreach (var message in page.Messages) messages.TryAdd(message.Id, message);
                    if (page.Messages.Count == 0 || page.Messages.Min(m => m.Sequence) >= before) break;
                }
                if (!Current(generation)) return;
                var firstLoad = _loadedFloor is null;
                UpdateGroupDetails(latest.Group);
                // The boundary page can overlap unopened history. A concurrent upward read may also
                // have extended the cache while this refresh was waiting for the host.
                var received = messages.Values.Where(m => floor is null || m.Sequence >= floor).ToList();
                if (received.Count > 0)
                {
                    var firstReceived = received.Min(m => m.Sequence);
                    received.AddRange(Entries.Select(e => e.Message).Where(m => m.Sequence < firstReceived));
                }
                ReplaceEntries(received.OrderBy(m => m.Sequence), generation);
                if (_loadedFloor is null || messages.Count == 0)
                    HasEarlier = page.HasEarlier;
                else if (messages.Values.Min(m => m.Sequence) <= _loadedFloor)
                    HasEarlier = page.HasEarlier || messages.Values.Any(m => m.Sequence < _loadedFloor);
                _loadedFloor = Entries.Count == 0 ? null : Entries.Min(e => e.Message.Sequence);
                Approvals.Clear();
                foreach (var approval in latest.Approvals)
                {
                    Approvals.Add(new RemoteGroupApprovalViewModel(approval, option => Current(generation)
                        ? MutateAsync((c, _, _, token) => c.RespondBotGroupApprovalAsync(new BotGroupApprovalRespondMessage { ApprovalId = approval.ApprovalId, OptionId = option }, token))
                        : Task.CompletedTask));
                }
                UpdateConnection();
                ErrorText = "";
                SnapshotChanged?.Invoke();
                ScrollToBottomRequested?.Invoke(this, firstLoad);
            } while (_refreshAgain && Current(generation));
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
            if (Current(generation)) { ErrorText = e.Message; UpdateConnection(); }
        }
        finally
        {
            if (Current(generation)) _refreshing = IsBusy = false;
        }
    }

    private void ReplaceEntries(IEnumerable<BotGroupEntryDto> messages, int generation)
    {
        var existingById = new Dictionary<string, RemoteGroupEntryViewModel>(Entries.Count, StringComparer.Ordinal);
        for (var i = 0; i < Entries.Count; i++)
        {
            existingById.TryAdd(Entries[i].Id, Entries[i]);
        }

        List<RemoteGroupEntryViewModel> desired = [];
        HashSet<string> desiredIds = [with(StringComparer.Ordinal)];
        foreach (var message in messages)
        {
            desiredIds.Add(message.Id);
            if (existingById.TryGetValue(message.Id, out var existing) && SameEntry(existing.Message, message))
            {
                desired.Add(existing);
            }
            else
            {
                var messageId = message.Id;
                desired.Add(new RemoteGroupEntryViewModel(message, () => Current(generation)
                    ? MutateAsync((client, group, _, ct) => client.ContinueBotGroupHandoffAsync(
                        new BotGroupContinueHandoffMessage { GroupId = group.Id, MessageId = messageId }, ct))
                    : Task.CompletedTask));
            }
        }

        for (var i = Entries.Count - 1; i >= 0; i--)
        {
            if (!desiredIds.Contains(Entries[i].Id))
            {
                Entries.RemoveAt(i);
            }
        }

        for (var i = 0; i < desired.Count; i++)
        {
            var next = desired[i];
            if (i < Entries.Count && ReferenceEquals(Entries[i], next)) continue;
            if (i < Entries.Count && string.Equals(Entries[i].Id, next.Id, StringComparison.Ordinal))
            {
                Entries[i] = next;
                continue;
            }
            var oldIndex = -1;
            for (var j = i + 1; j < Entries.Count; j++)
            {
                if (string.Equals(Entries[j].Id, next.Id, StringComparison.Ordinal))
                {
                    oldIndex = j;
                    break;
                }
            }
            if (oldIndex >= 0)
            {
                Entries.Move(oldIndex, i);
                if (!ReferenceEquals(Entries[i], next))
                {
                    Entries[i] = next;
                }
            }
            else
            {
                Entries.Insert(i, next);
            }
        }

        while (Entries.Count > desired.Count)
        {
            Entries.RemoveAt(Entries.Count - 1);
        }
    }

    private static bool SameEntry(BotGroupEntryDto a, BotGroupEntryDto b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (!string.Equals(a.Id, b.Id, StringComparison.Ordinal)
            || a.Sequence != b.Sequence
            || a.IsOwner != b.IsOwner
            || !string.Equals(a.AuthorBotName, b.AuthorBotName, StringComparison.Ordinal)
            || a.CreatedAt != b.CreatedAt
            || !string.Equals(a.Text, b.Text, StringComparison.Ordinal)
            || a.PausedByHopLimit != b.PausedByHopLimit
            || a.Turns.Count != b.Turns.Count)
        {
            return false;
        }
        for (var i = 0; i < a.Turns.Count; i++)
        {
            var ta = a.Turns[i];
            var tb = b.Turns[i];
            if (!string.Equals(ta.BotName, tb.BotName, StringComparison.Ordinal)
                || !string.Equals(ta.Status, tb.Status, StringComparison.Ordinal)
                || !string.Equals(ta.StreamingPreview, tb.StreamingPreview, StringComparison.Ordinal)
                || !string.Equals(ta.Reply, tb.Reply, StringComparison.Ordinal)
                || !string.Equals(ta.Error, tb.Error, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    private void UpdateGroupDetails(BotGroupMessageDto group)
    {
        Group = group;
        Title = ThreadId is null ? group.Name : group.Name + " · " + (group.Threads.FirstOrDefault(t => t.Id == ThreadId)?.Title ?? "话题");
        MembersText = string.Join("、", (ThreadId is null ? group.Members : group.Threads.FirstOrDefault(t => t.Id == ThreadId)?.Members ?? group.Members).Select(m => m.BotName));
        ReplyModeText = group.ReplyModeKind switch
        {
            "all" => "所有 Bot 回复",
            "bot" => "回复者：" + (group.Members.FirstOrDefault(m => m.BotId == group.ReplyModeBotId)?.BotName ?? "指定 Bot"),
            _ => "使用 @Bot名称 指定回复者",
        };
        var generation = _generation;
        Threads.Clear();
        Threads.Add(new RemoteGroupThreadViewModel(null, "主群聊", ThreadId is null, () => SelectThreadAsync(null, generation)));
        foreach (var thread in group.Threads)
        {
            Threads.Add(new RemoteGroupThreadViewModel(thread.Id, thread.Title ?? "话题", ThreadId == thread.Id, () => SelectThreadAsync(thread.Id, generation)));
        }
    }

    private Task SelectThreadAsync(string? threadId, int generation) => Current(generation) && _hostId is { } host && Group is { } group
        ? OpenAsync(host, group, threadId) : Task.CompletedTask;

    internal async Task LoadBeforeAsync(long beforeSequence, int limit)
    {
        if (!HasEarlier || _loadedFloor is not { } before || _hostId is not { } host || Group is not { } group) return;
        var remaining = limit - Entries.Count(e => e.Message.Sequence < beforeSequence);
        if (remaining <= 0) return;
        var client = _runtime.ClientOf(host);
        if (client?.SupportsBotGroups != true) return;
        var generation = _generation;
        try
        {
            var page = await client.ReadBotGroupRoomAsync(new BotGroupRoomReadRequestMessage
            {
                GroupId = group.Id,
                ThreadId = ThreadId,
                BeforeSequence = before,
                Limit = remaining,
            }, _lifetime.Token);
            if (!Current(generation) || !ReferenceEquals(client, _runtime.ClientOf(host)) || _loadedFloor != before) return;
            var entries = Entries.Select(e => e.Message).ToDictionary(e => e.Id, StringComparer.Ordinal);
            foreach (var message in page.Messages) entries.TryAdd(message.Id, message);
            ReplaceEntries(entries.Values.OrderBy(m => m.Sequence), generation);
            _loadedFloor = Entries.Count == 0 ? null : Entries.Min(e => e.Message.Sequence);
            HasEarlier = page.HasEarlier;
            SnapshotChanged?.Invoke();
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
            if (Current(generation)) ErrorText = e.Message;
        }
    }

    [RelayCommand]
    private async Task SendAsync()
    {
        if (!CanSend) return;
        var text = InputText;
        if (_pendingSendText != text) { _pendingSendText = text; _pendingSendId = Guid.NewGuid().ToString("N"); }
        var messageId = _pendingSendId!;
        var generation = _generation;
        IsSending = true;
        try
        {
            var sent = await MutateAsync((client, group, thread, ct) => client.SendBotGroupMessageAsync(new BotGroupSendMessage
            {
                GroupId = group.Id,
                ThreadId = thread,
                Revision = group.Revision,
                MessageId = messageId,
                Text = text,
            }, ct));
            if (sent && Current(generation))
            {
                if (InputText == text) { InputText = ""; _pendingSendText = _pendingSendId = null; }
                ScrollToBottomRequested?.Invoke(this, true);
            }
        }
        finally { if (Current(generation)) IsSending = false; }
    }

    [RelayCommand]
    private Task StopAsync() => MutateAsync((client, group, thread, ct) => client.StopBotGroupAsync(new BotGroupStopMessage { GroupId = group.Id, ThreadId = thread }, ct));

    [RelayCommand]
    private async Task NewThreadAsync()
    {
        if (!IsConnected || _creatingThread || _hostId is not { } host || Group is not { } group || _runtime.ClientOf(host) is not { } client) return;
        var generation = _generation;
        _creatingThread = true;
        IsBusy = true;
        try
        {
            var thread = await client.CreateBotGroupThreadAsync(group.Id, _lifetime.Token);
            if (Current(generation)) await OpenAsync(host, Group ?? group, thread.Id);
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
            if (Current(generation)) ErrorText = e.Message;
        }
        finally
        {
            if (Current(generation)) { _creatingThread = false; IsBusy = false; }
        }
    }

    private async Task<bool> MutateAsync(Func<RemoteHostClient, BotGroupMessageDto, string?, CancellationToken, Task> operation)
    {
        if (_disposed || !IsConnected || _hostId is not { } host || Group is not { } group || _runtime.ClientOf(host) is not { } client) return false;
        var generation = _generation;
        try
        {
            await operation(client, group, ThreadId, _lifetime.Token);
            if (!Current(generation)) return false;
            await RefreshAsync();
            return true;
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
            if (Current(generation))
            {
                await RefreshAsync();
                if (Current(generation)) ErrorText = e.Message;
            }
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _runtime.WorkspaceChanged -= OnWorkspaceChanged;
        _runtime.StateChanged -= OnStateChanged;
        _timer.Tick -= OnTick;
        Clear();
        _lifetime.Dispose();
    }
}

public sealed record RemoteGroupTurnViewModel(BotGroupTurnDto Message)
{
    public string Header => Message.BotName + " · " + (Message.Status switch { "running" => "正在回复", "queued" => "等待中", "completed" => "已完成", "stopped" => "已停止", _ => "失败" });
    public string Body => !string.IsNullOrWhiteSpace(Message.StreamingPreview) && Message.Status == "running" ? Message.StreamingPreview : Message.Reply ?? "";
    public string Error => Message.Error ?? "";
}

public sealed class RemoteGroupEntryViewModel(BotGroupEntryDto message, Func<Task> continueHandoff)
{
    public BotGroupEntryDto Message { get; } = message;
    public string Id => Message.Id;
    public string Heading => (Message.IsOwner ? "你" : Message.AuthorBotName ?? "Bot") + " · " + Message.CreatedAt.ToLocalTime().ToString("MM-dd HH:mm");
    public string Text => Message.Text;
    public bool PausedByHopLimit => Message.PausedByHopLimit;
    public IReadOnlyList<RemoteGroupTurnViewModel> Turns { get; } = message.Turns.Select(t => new RemoteGroupTurnViewModel(t)).ToArray();
    public IAsyncRelayCommand ContinueCommand { get; } = new AsyncRelayCommand(continueHandoff);
}

public sealed class RemoteGroupThreadViewModel(string? id, string title, bool selected, Func<Task> select)
{
    public string? Id { get; } = id;
    public string Title { get; } = title;
    public bool IsSelected { get; } = selected;
    public IAsyncRelayCommand SelectCommand { get; } = new AsyncRelayCommand(select);
}

public sealed class RemoteGroupApprovalViewModel(BotGroupApprovalDto message, Func<string?, Task> respond)
{
    public BotGroupApprovalDto Message => message;
    public string Title => message.BotName + " · " + message.Title;
    public string Detail => message.Detail ?? "";
    public string Warning => message.WarningMessage ?? "";
    public IReadOnlyList<RemoteGroupApprovalAction> Actions { get; } = message.Options.Select(o => new RemoteGroupApprovalAction(o.Label, () => respond(o.Id))).ToArray();
}

public sealed class RemoteGroupApprovalAction(string label, Func<Task> choose)
{
    public string Label { get; } = label;
    public IAsyncRelayCommand ChooseCommand { get; } = new AsyncRelayCommand(choose);
}
