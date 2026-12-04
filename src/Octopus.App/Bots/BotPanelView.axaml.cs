using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Octopus.App.Bots.Remote;
using Octopus.App.Common;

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
        if (_model is { } model)
        {
            MenuFactory.Attach(NewGroupButton,
            [
                new("在当前主机新建群聊", model.NewGroupCommand),
                new("在本机新建群聊", model.NewLocalGroupCommand),
            ]);
        }
    }

    private void OnGroupRowDataContextChanged(object? sender, EventArgs e)
    {
        if (sender is Control control && control.DataContext is Groups.BotGroupTreeNodeViewModel node)
        {
            BotContextMenus.AttachGroupMenu(control, node);
        }
        else if (sender is Control remote && remote.DataContext is SharedBotGroupRowViewModel group)
        {
            BotContextMenus.AttachGroupMenu(remote, group);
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

    private void OnChatRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: BotChatRowViewModel row })
        {
            e.Handled = true;
            row.BeginRenameCommand.Execute(null);
        }
        else if (sender is Control { DataContext: SharedBotChatRowViewModel remote })
        {
            e.Handled = true;
            remote.RenameCommand.Execute(null);
        }
    }

    private void OnChatRenameInputDataContextChanged(object? sender, EventArgs e)
    {
        if (sender is TextBox box)
        {
            InlineRenameHelper.AttachAutoFocusOnVisible(box, dc => (dc as BotChatRowViewModel)?.Title);
        }
    }

    private void OnChatRenameKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is TextBox { DataContext: BotChatRowViewModel row } box)
        {
            InlineRenameHelper.HandleKeyDown(box, e, () => row.IsRenaming, row.CommitRename, row.CancelRename);
        }
    }

    private void OnChatRenameLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox { DataContext: BotChatRowViewModel row } box)
        {
            InlineRenameHelper.HandleLostFocus(box, () => row.IsRenaming, row.CommitRename);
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
