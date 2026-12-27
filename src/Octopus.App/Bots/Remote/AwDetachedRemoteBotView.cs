using AwAUI.UI;
using Octopus.App.Runtime;

namespace Octopus.App.Bots.Remote;

/// <summary>
/// A conversation of a Bot on another device in a window of its own. Nothing renders that window from outside, so this
/// follows the Bot and the connection to its device, which a reconnect replaces.
/// </summary>
public sealed partial class AwDetachedRemoteBotView : Component
{
    public AwWorkbenchRuntime? Runtime { get; set; }

    /// <summary>Null when the Bot is gone.</summary>
    public Func<AwRemoteBotConversationView?>? BuildConversation { get; set; }

    protected override void OnMount() => Runtime?.StateChanged += OnRuntimeStateChanged;

    protected override void OnUnmount() => Runtime?.StateChanged -= OnRuntimeStateChanged;

    protected override Node Build()
    {
        var root = new Div
        {
            Style = "display:flex;flex-direction:column;width:100%;height:100%;min-width:0;min-height:0;",
            Children = [BuildConversation?.Invoke() ?? new AwRemoteBotConversationView()],
        };
        root.Attributes["data-slot"] = "detached-remote-bot";
        return root;
    }

    private void OnRuntimeStateChanged(object? sender, EventArgs e)
    {
        if (Root?.Host?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.Post(Invalidate);
        }
        else
        {
            Invalidate();
        }
    }
}
