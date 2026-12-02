using System.ComponentModel;
using System.Windows.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.Bots;

/// <summary>The native sidebar's presentation contract. Commands retain their local or remote owner.</summary>
public interface IBotSidebarNode : INotifyPropertyChanged
{
    string Name { get; }
    string Initial { get; }
    IBrush AvatarBrush { get; }
    Bitmap? AvatarImage { get; }
    LucideIconKind AvatarIcon { get; }
    bool HasAvatarImage { get; }
    bool HasAvatarIcon { get; }
    bool ShowInitial { get; }
    bool HostOnline { get; }
    string HostStatus { get; }
    bool IsCurrent { get; }
    bool IsExpanded { get; }
    bool IsPaused { get; }
    bool ShowCollapsedNeeds { get; }
    bool ShowCollapsedWorking { get; }
    bool ShowUnreadDot { get; }
    string NeedsBadgeText { get; }
    IEnumerable<IBotSidebarChatRow> Chats { get; }
    ICommand ToggleCommand { get; }
    ICommand NewChatCommand { get; }
}

public interface IBotSidebarChatRow : INotifyPropertyChanged
{
    string Title { get; }
    string? Subtitle { get; }
    bool HasSubtitle { get; }
    LucideIconKind Icon { get; }
    bool HostOnline { get; }
    bool IsSelected { get; }
    bool NeedsYou { get; }
    bool IsWorking { get; }
    bool ShowTime { get; }
    string TimeText { get; }
    ICommand OpenCommand { get; }
}

public sealed partial class BotTreeNodeViewModel : IBotSidebarNode
{
    public bool HostOnline => true;
    public string HostStatus => "本机在线";
    IEnumerable<IBotSidebarChatRow> IBotSidebarNode.Chats => Chats;
    ICommand IBotSidebarNode.ToggleCommand => ToggleCommand;
    ICommand IBotSidebarNode.NewChatCommand => NewChatCommand;
}

public sealed partial class BotChatRowViewModel : IBotSidebarChatRow
{
    public bool HostOnline => true;
    ICommand IBotSidebarChatRow.OpenCommand => OpenCommand;
}
