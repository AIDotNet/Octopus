using Avalonia.Controls;
using Avalonia.Input.Platform;
using Octopus.App.Bots.Remote;

namespace Octopus.App.Bots;

public partial class BotPanelView : UserControl
{
    private BotPanelViewModel? _model;

    public BotPanelView()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _model?.CopyRequested -= OnCopyRequested;
        _model = DataContext as BotPanelViewModel;
        _model?.CopyRequested += OnCopyRequested;
    }

    private void OnGroupRowDataContextChanged(object? sender, EventArgs e)
    {
        if (sender is Control control && control.DataContext is Groups.BotGroupTreeNodeViewModel node)
        {
            BotContextMenus.AttachGroupMenu(control, node);
        }
    }

    private void OnGroupRoomRowDataContextChanged(object? sender, EventArgs e)
    {
        if (sender is Control control && control.DataContext is Groups.BotGroupRoomRowViewModel row)
        {
            BotContextMenus.AttachGroupRoomMenu(control, row);
        }
    }

    private void OnBotRowDataContextChanged(object? sender, EventArgs e)
    {
        if (sender is Control control && control.DataContext is BotTreeNodeViewModel node)
        {
            BotContextMenus.AttachBotMenu(control, node);
        }
        else if (sender is Control remote && remote.DataContext is SharedBotRowViewModel bot)
        {
            BotContextMenus.AttachBotMenu(remote, bot);
        }
    }

    private void OnChatRowDataContextChanged(object? sender, EventArgs e)
    {
        if (sender is Control control && control.DataContext is BotChatRowViewModel row)
        {
            BotContextMenus.AttachChatMenu(control, row);
        }
        else if (sender is Control remote && remote.DataContext is SharedBotChatRowViewModel chat)
        {
            BotContextMenus.AttachChatMenu(remote, chat);
        }
    }

    private async void OnCopyRequested(object? sender, string text)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
        }
    }
}
