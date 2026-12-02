using System.Windows.Input;

namespace Octopus.App.Bots.Remote;

public sealed partial class SharedBotRowViewModel : IBotSidebarNode
{
    public bool IsCurrent => IsSelected;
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
    ICommand IBotSidebarChatRow.OpenCommand => OpenCommand;
}
