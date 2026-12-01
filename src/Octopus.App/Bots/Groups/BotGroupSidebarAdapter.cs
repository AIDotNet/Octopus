using System.Windows.Input;

namespace Octopus.App.Bots.Groups;

public sealed partial class BotGroupTreeNodeViewModel : IBotSidebarGroup
{
    public string SourceName => "本机";
    public bool HostOnline => true;
    IEnumerable<BotGroupRoomRowViewModel> IBotSidebarGroup.Rooms => Rooms;
    ICommand IBotSidebarGroup.ToggleCommand => ToggleCommand;
    ICommand IBotSidebarGroup.NewThreadCommand => NewThreadCommand;
}
