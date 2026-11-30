using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Common;
using Octopus.Core.Bots;
using Octopus.App.Bots.Groups;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;

namespace Octopus.App.Bots.Remote;

public sealed partial class SharedBotGroupRowViewModel : ObservableObject, IDisposable
{
    private readonly SharedBotHostViewModel _host;
    private readonly List<SharedBotRowViewModel> _avatarBots = [];
    public SharedBotGroupRowViewModel(SharedBotHostViewModel host, BotGroupMessageDto message, Action<SharedBotGroupRowViewModel> select,
        Action<SharedBotGroupRowViewModel, string?> openRoom, Func<SharedBotGroupRowViewModel, Task> newThread)
    {
        _host = host;
        HostId = host.HostId;
        Message = message;
        SelectCommand = new RelayCommand(() => select(this));
        NewThreadCommand = new AsyncRelayCommand(() => newThread(this));
        Rooms.Add(new BotGroupRoomRowViewModel(Id, null, "主群聊", true, false, message.PendingApprovalCount, room => openRoom(this, room.ThreadId)));
        foreach (var thread in message.Threads)
        {
            Rooms.Add(new BotGroupRoomRowViewModel(Id, thread.Id, thread.Title ?? "话题", false, false, 0, room => openRoom(this, room.ThreadId)));
        }
        host.Bots.CollectionChanged += OnBotsChanged;
        BindAvatars();
    }

    public string HostId { get; }
    public string Id => Message.Id;
    public string Key => HostId + ":group:" + Id;
    public string Name => Message.Name;
    public BotGroupMessageDto Message { get; }
    public string MembersLabel => string.Join("、", Message.Members.Select(m => m.BotName));
    public string Detail => $"{Message.Members.Count} 个 Bot · {Message.Threads.Count} 个话题" + (Message.IsWorking ? " · 正在回复" : "");
    public IRelayCommand SelectCommand { get; }
    public IAsyncRelayCommand NewThreadCommand { get; }
    public ObservableCollection<BotGroupRoomRowViewModel> Rooms { get; } = [];
    public IReadOnlyList<BotGroupAvatarTile> Avatars { get; private set; } = [];
    public BotGroupAvatarTile? SingleAvatar => Avatars.FirstOrDefault();
    public bool HasSingleAvatar => Avatars.Count == 1;
    public bool HasMultiAvatar => Avatars.Count > 1;
    public string PreviewText => Message.LatestText ?? MembersLabel;
    [ObservableProperty] public partial bool IsExpanded { get; set; }
    [ObservableProperty] public partial bool HostOnline { get; set; }
    [ObservableProperty] public partial bool IsSelected { get; set; }

    private void OnBotsChanged(object? sender, NotifyCollectionChangedEventArgs e) => BindAvatars();
    private void OnAvatarChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SharedBotRowViewModel.AvatarImage)) RefreshAvatars();
    }
    private void BindAvatars()
    {
        foreach (var bot in _avatarBots) bot.PropertyChanged -= OnAvatarChanged;
        _avatarBots.Clear();
        _avatarBots.AddRange(_host.Bots.Where(b => Message.Members.Any(m => m.BotId == b.Id)));
        foreach (var bot in _avatarBots) bot.PropertyChanged += OnAvatarChanged;
        RefreshAvatars();
    }
    private void RefreshAvatars()
    {
        Avatars = Message.Members.Take(4).Select(member =>
        {
            var bot = _avatarBots.FirstOrDefault(b => b.Id == member.BotId);
            return bot is not null
                ? new BotGroupAvatarTile(bot.Id, bot.Name, bot.Initial, bot.AvatarBrush, bot.AvatarImage, bot.AvatarIcon, bot.HasAvatarIcon)
                : BotGroupUiHelpers.BuildBotAvatar(member.BotId, member.BotName, member.BotColor, member.BotIcon, null, null);
        }).ToArray();
        OnPropertyChanged(nameof(Avatars));
        OnPropertyChanged(nameof(SingleAvatar));
        OnPropertyChanged(nameof(HasSingleAvatar));
        OnPropertyChanged(nameof(HasMultiAvatar));
    }
    public void Dispose()
    {
        _host.Bots.CollectionChanged -= OnBotsChanged;
        foreach (var bot in _avatarBots) bot.PropertyChanged -= OnAvatarChanged;
        _avatarBots.Clear();
    }
}

public sealed partial class SharedBotHostViewModel
{
    public ObservableCollection<SharedBotGroupRowViewModel> Groups { get; } = [];
    public ObservableCollection<SharedBotGroupRowViewModel> VisibleGroups { get; } = [];
    public bool HasGroups => Groups.Count > 0;
    [ObservableProperty] public partial string GroupStatus { get; set; } = "";
    internal void NotifyGroupsChanged()
    {
        ApplyGroupFilter();
        OnPropertyChanged(nameof(HasGroups));
    }
    public void ApplyGroupFilter()
    {
        var query = SearchQuery.Trim();
        VisibleGroups.Clear();
        foreach (var group in Groups.Where(g => query.Length == 0 || g.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
            || g.MembersLabel.Contains(query, StringComparison.OrdinalIgnoreCase)
            || g.Message.Threads.Any(t => t.Title?.Contains(query, StringComparison.OrdinalIgnoreCase) == true)))
        {
            if (query.Length > 0) group.IsExpanded = true;
            VisibleGroups.Add(group);
        }
    }
}

public sealed partial class SharedBotsViewModel
{
    private readonly Dictionary<string, int> _groupRefreshVersions = new(StringComparer.Ordinal);
    private Task _openingGroup = Task.CompletedTask;
    private RemoteNativeBotGroupSession? _nativeGroupSession;
    public RemoteBotGroupRoomViewModel GroupRoom { get; private set; } = null!;
    public BotGroupRoomViewModel? NativeGroupRoom => _nativeGroupSession?.Room;
    public BotGroupRightPanelViewModel? NativeGroupRightPanel => _nativeGroupSession?.RightPanel;
    [ObservableProperty] public partial SharedBotGroupRowViewModel? SelectedGroup { get; private set; }
    public bool HasSelectedGroup => SelectedGroup is not null;
    public bool HasRemoteSelection => HasSelectedBot || HasSelectedGroup;
    public string? SelectedRemoteHostId => SelectedBot?.HostId ?? SelectedGroup?.HostId;

    private void InitializeGroups()
    {
        GroupRoom = new RemoteBotGroupRoomViewModel(_runtime);
        GroupRoom.PropertyChanged += OnGroupRoomChanged;
        _runtime.StateChanged += OnGroupHostStateChanged;
        _runtime.WorkspaceChanged += OnGroupHostWorkspaceChanged;
        Hosts.CollectionChanged += OnGroupHostsChanged;
        SyncGroupHosts();
        foreach (var host in Hosts) _ = RefreshHostGroupsAsync(host.HostId);
    }

    partial void OnSelectedGroupChanged(SharedBotGroupRowViewModel? value)
    {
        OnPropertyChanged(nameof(HasSelectedGroup));
        OnPropertyChanged(nameof(HasRemoteSelection));
    }

    private void OnGroupRoomChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(RemoteBotGroupRoomViewModel.ThreadId) || SelectedGroup is not { } group) return;
        foreach (var room in group.Rooms) room.IsSelected = room.ThreadId == GroupRoom.ThreadId;
    }

    private void OnGroupHostsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
        {
            foreach (SharedBotHostViewModel host in e.OldItems)
            {
                foreach (var group in host.Groups) group.Dispose();
            }
        }
        SyncGroupHosts();
        if (e.NewItems is not null)
        {
            foreach (SharedBotHostViewModel host in e.NewItems) _ = RefreshHostGroupsAsync(host.HostId);
        }
    }

    private void SyncGroupHosts()
    {
        if (_disposed) return;
        foreach (var id in _groupRefreshVersions.Keys.Where(id => Hosts.All(h => h.HostId != id)).ToArray()) _groupRefreshVersions.Remove(id);
        if (SelectedGroup is { } selected && Hosts.All(h => h.HostId != selected.HostId)) ClearGroupSelection();
        foreach (var host in Hosts)
        {
            foreach (var row in host.Groups) row.HostOnline = host.IsConnected;
        }
    }

    private void OnGroupHostStateChanged(string id) => UiContext.Run(() =>
    {
        if (_disposed) return;
        SyncGroupHosts();
        _groupRefreshVersions[id] = _groupRefreshVersions.GetValueOrDefault(id) + 1;
        if (_runtime.StateOf(id) == RemoteHostState.Connected) _ = RefreshHostGroupsAsync(id);
    });

    private void OnGroupHostWorkspaceChanged(string id) => UiContext.Run(() => _ = RefreshHostGroupsAsync(id));

    private async Task RefreshHostGroupsAsync(string hostId)
    {
        if (_disposed || Hosts.FirstOrDefault(h => h.HostId == hostId) is not { } host) return;
        var client = _runtime.ClientOf(hostId);
        if (client is null) return;
        var version = _groupRefreshVersions.GetValueOrDefault(hostId) + 1;
        _groupRefreshVersions[hostId] = version;
        bool CurrentGroupRefresh() => !_disposed && _groupRefreshVersions.GetValueOrDefault(hostId) == version
            && ReferenceEquals(client, _runtime.ClientOf(hostId)) && Hosts.Contains(host);
        try
        {
            // The existing negotiated capability distinguishes genuine multi-Bot rooms from individual Bot chats.
            var groups = client.SupportsBotGroups ? await client.ListBotGroupsAsync(_refreshLifetime.Token) : [];
            if (!CurrentGroupRefresh()) return;
            var selectedId = SelectedGroup?.HostId == hostId ? SelectedGroup.Id : null;
            var expanded = host.Groups.Where(g => g.IsExpanded).Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var old in host.Groups) old.Dispose();
            host.Groups.Clear();
            foreach (var group in groups)
            {
                var row = new SharedBotGroupRowViewModel(host, group, SelectGroup, OpenGroupRoom, CreateGroupThreadAsync)
                {
                    HostOnline = host.IsConnected,
                    IsSelected = group.Id == selectedId,
                    IsExpanded = expanded.Contains(group.Id),
                };
                foreach (var room in row.Rooms) room.IsSelected = row.IsSelected && room.ThreadId == GroupRoom.ThreadId;
                host.Groups.Add(row);
            }
            host.GroupStatus = "";
            host.NotifyGroupsChanged();
            if (selectedId is not null)
            {
                SelectedGroup = host.Groups.FirstOrDefault(g => g.Id == selectedId);
                if (SelectedGroup is null) ClearGroupSelection();
            }
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
            if (CurrentGroupRefresh()) host.GroupStatus = e.Message;
        }
    }

    private void SelectGroup(SharedBotGroupRowViewModel row)
    {
        if (_disposed || !row.HostOnline) return;
        if (SelectedGroup?.Key == row.Key) { row.IsExpanded = !row.IsExpanded; return; }
        OpenGroupRoom(row, null);
    }

    private void OpenGroupRoom(SharedBotGroupRowViewModel row, string? threadId)
    {
        if (_disposed || !row.HostOnline) return;
        ClearRemoteSelection();
        SetTargetHost(row.HostId);
        SelectedGroup = row;
        row.IsSelected = true;
        row.IsExpanded = true;
        foreach (var room in row.Rooms) room.IsSelected = room.ThreadId == threadId;
        _bots.SetBotMode(true);
        _openingGroup = GroupRoom.OpenAsync(row.HostId, row.Message, threadId);
        if (Hosts.FirstOrDefault(h => h.HostId == row.HostId) is { } host)
        {
            _nativeGroupSession = new RemoteNativeBotGroupSession(_runtime, host, row.Id, GroupRoom, _dialogs,
                (botId, chatId) => OpenGroupMember(row.HostId, botId, chatId));
            OnPropertyChanged(nameof(NativeGroupRoom));
            OnPropertyChanged(nameof(NativeGroupRightPanel));
        }
    }

    private void OpenGroupMember(string hostId, string botId, string? chatId)
    {
        if (BotGroupMemberIdentity.TryParse(botId, out var sourceHost, out var sourceBot))
        {
            if (chatId is not null)
            {
                var group = GroupRoom.Group;
                var member = group?.Members.Concat(group.Threads.SelectMany(t => t.Members)).FirstOrDefault(m => m.BotId == botId && m.ChatId == chatId);
                if (member?.SourceChatId is not { Length: > 0 } actualChat)
                {
                    _ = ShowRemoteCreationErrorAsync("该成员还没有可打开的群会话。");
                    return;
                }
                chatId = actualChat;
            }
            if (sourceHost == _runtime.LocalDeviceId)
            {
                if (_bots.Bots.Any(b => b.Id == sourceBot))
                {
                    ClearRemoteSelection();
                    _bots.SelectBot(sourceBot);
                    if (chatId is not null) _bots.OpenChat(sourceBot, chatId);
                }
                return;
            }
            if (!Hosts.Any(h => h.HostId == sourceHost && h.IsConnected && h.Bots.Any(b => b.Id == sourceBot)))
            {
                _ = ShowRemoteCreationErrorAsync("要打开成员的独立会话，请先连接该成员所在的主机。");
                return;
            }
            hostId = sourceHost;
            botId = sourceBot;
        }
        var bot = Hosts.FirstOrDefault(h => h.HostId == hostId)?.Bots.FirstOrDefault(b => b.Id == botId);
        if (bot is null) return;
        if (chatId is not null)
        {
            var message = bot.Message.Chats.FirstOrDefault(c => c.Id == chatId);
            if (message is null)
            {
                message = new BotChatMessage { Id = chatId, BotId = botId, Title = "群成员会话", Kind = "groupMember", Surface = ItemSurfaces.Gui };
                bot.Message.Chats.Add(message);
            }
            if (bot.Chats.All(c => c.Id != chatId)) bot.Chats.Add(CreateChatRow(bot, message));
        }
        SelectedBot = bot;
        bot.IsExpanded = true;
        if (chatId is not null)
        {
            PopulateChats(null);
            SelectedChat = Chats.FirstOrDefault(c => c.Id == chatId);
        }
    }

    private async Task CreateGroupThreadAsync(SharedBotGroupRowViewModel row)
    {
        if (_disposed || !row.HostOnline) return;
        if (SelectedGroup?.Key != row.Key)
        {
            OpenGroupRoom(row, null);
        }
        await _openingGroup;
        if (SelectedGroup?.Key == row.Key) await GroupRoom.NewThreadCommand.ExecuteAsync(null);
    }

    private void ClearGroupSelection()
    {
        _nativeGroupSession?.Dispose();
        _nativeGroupSession = null;
        OnPropertyChanged(nameof(NativeGroupRoom));
        OnPropertyChanged(nameof(NativeGroupRightPanel));
        SelectedGroup = null;
        foreach (var host in Hosts)
        {
            foreach (var row in host.Groups)
            {
                row.IsSelected = false;
                foreach (var room in row.Rooms) room.IsSelected = false;
            }
        }
        GroupRoom?.Clear();
    }

    private void DisposeGroups()
    {
        _nativeGroupSession?.Dispose();
        _nativeGroupSession = null;
        _runtime.StateChanged -= OnGroupHostStateChanged;
        _runtime.WorkspaceChanged -= OnGroupHostWorkspaceChanged;
        Hosts.CollectionChanged -= OnGroupHostsChanged;
        GroupRoom.PropertyChanged -= OnGroupRoomChanged;
        foreach (var host in Hosts)
        {
            foreach (var group in host.Groups) group.Dispose();
        }
        GroupRoom?.Dispose();
    }
}
