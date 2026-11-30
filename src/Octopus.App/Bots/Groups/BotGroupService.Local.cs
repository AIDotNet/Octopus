using Avalonia.Controls;
using Avalonia.Threading;
using Octopus.App.Collab;

namespace Octopus.App.Bots.Groups;

public sealed partial class BotGroupService
{
    private static Task<T> OnLocalUiAsync<T>(Func<Task<T>> action) =>
        Dispatcher.UIThread.CheckAccess() ? action() : Dispatcher.UIThread.InvokeAsync(action);

    private Task StopLocalMemberAsync(string chatId, string roomKey) => OnLocalUiAsync(async () =>
    {
        // Find returns a presentation-free ITabContent after a chat is detached. The wired model still owns that
        // running session, and must also receive Stop and queue withdrawal when no control is currently shown.
        var bridge = (_tabs()?.Find(chatId) as Control)?.DataContext as ICollabSessionBridge
            ?? _wiredTabs.GetValueOrDefault(chatId);
        if (bridge is not null)
        {
            bridge.CancelQueuedCollabPrompts(threadId: roomKey);
            await bridge.CancelActiveTurnAsync();
        }
        return true;
    });
}
