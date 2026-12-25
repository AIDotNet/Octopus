using AwAUI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Conversations;
using Octopus.Mobile.Terminals;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>The menu at the top right of a conversation and a terminal, touched with a finger.</summary>
public sealed class SessionPopoverTests
{
    [Theory]
    [InlineData(true, "beside")]
    [InlineData(true, "below")]
    [InlineData(false, "beside")]
    [InlineData(false, "below")]
    public void A_tap_anywhere_outside_the_menu_closes_it(bool isConversation, string where)
    {
        using var phone = OpenMenu(isConversation, out var menu);
        var box = phone.Screen.Get("PopoverMenu").BoundingRect;

        phone.Screen.Tap(where == "beside" ? new Point(box.Left / 2, box.Top + (box.Height / 2)) : new Point(box.Left + (box.Width / 2), box.Bottom + 40));

        Assert.False(menu.IsPopoverOpen);
    }

    [Fact]
    public void A_tap_on_the_menu_itself_does_not_close_it_and_its_rows_still_work()
    {
        using var phone = OpenMenu(isConversation: true, out var menu);
        var box = phone.Screen.Get("PopoverMenu").BoundingRect;

        phone.Screen.Tap(new Point(box.Left + 3, box.Top + (box.Height / 2)));
        Assert.True(menu.IsPopoverOpen);

        phone.Screen.Tap("MenuSessionsButton");
        Assert.False(menu.IsPopoverOpen);
        Assert.True(menu.IsSessionsSheetOpen);
    }

    private static Phone OpenMenu(bool isConversation, out SessionWorkspaceViewModel menu)
    {
        var phone = new Phone();
        var session = phone.Workspace.Hosts.SelectMany(static host => host.Projects).SelectMany(static project => project.Sessions).First(session => session.IsGui == isConversation);
        phone.Shell.ShowSession(session);
        Phone.Settle(400);
        menu = isConversation ? phone.Model<ConversationViewModel>().WorkspaceMenu : ((TerminalViewModel)phone.Top<TerminalPage>().Model()).WorkspaceMenu;
        menu.ToggleMenuCommand.Execute(null);
        Phone.Settle(300);
        Assert.True(menu.IsPopoverOpen);
        return phone;
    }
}
