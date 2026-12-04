using System.Windows.Input;
using Octopus.App.Bots.Groups;

namespace Octopus.App.Bots.Remote;

public sealed partial class SharedBotRowViewModel : IBotSidebarNode
{
    public bool IsCurrent => IsSelected;
    public bool HasChannelError => false;
    public string HostStatus => HostOnline ? "主机在线" : "主机离线";
    public bool ShowCollapsedNeeds => !IsExpanded && Chats.Any(c => c.NeedsYou);
    public bool ShowCollapsedWorking => !IsExpanded && !ShowCollapsedNeeds && Chats.Any(c => c.IsWorking);
    public bool ShowUnreadDot => false;
    public string NeedsBadgeText
    {
        get
        {
            var count = Chats.Count(c => c.NeedsYou);
            return count > 99 ? "99+" : count.ToString();
        }
    }
    IEnumerable<IBotSidebarChatRow> IBotSidebarNode.Chats => Chats;
    ICommand IBotSidebarNode.ToggleCommand => SelectCommand;
    ICommand IBotSidebarNode.NewChatCommand => NewChatCommand;
}

public sealed partial class SharedBotChatRowViewModel : IBotSidebarChatRow
{
    public bool IsRenaming => false;
    ICommand IBotSidebarChatRow.OpenCommand => OpenCommand;
}

public sealed partial class SharedBotGroupRowViewModel : IBotSidebarGroup
{
    public string SourceName => _host.Name;
    public DateTimeOffset SortAt => Message.LatestAt ?? Message.CreatedAt;
    public bool IsCurrent => IsSelected;
    public bool HasPreview => !string.IsNullOrWhiteSpace(PreviewText);
    public bool ShowPendingBadge => Message.PendingApprovalCount > 0;
    public bool ShowWorkingSpinner => !ShowPendingBadge && Message.IsWorking;
    public bool ShowUnreadDot => false;
    public string PendingBadgeText => Message.PendingApprovalCount > 99 ? "99+" : Message.PendingApprovalCount.ToString();
    IEnumerable<BotGroupRoomRowViewModel> IBotSidebarGroup.Rooms => Rooms;
    ICommand IBotSidebarGroup.ToggleCommand => SelectCommand;
    ICommand IBotSidebarGroup.NewThreadCommand => NewThreadCommand;
    partial void OnIsSelectedChanged(bool value) => OnPropertyChanged(nameof(IsCurrent));
}
