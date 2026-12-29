using AwAUI.Platform;
using Octopus.Core.Bots;

namespace Octopus.App.Bots.Groups;

public sealed class AwGroupDraft
{
    public string Text { get; set; } = "";
}

internal sealed record GroupInspection(string GroupId, string? ThreadId, BotGroupMessage Message, BotGroupTurn Turn);

// The room and its optional shell sidebar mount independently. Keep the selection while the panel opens.
public sealed class AwBotGroupPanelActions
{
    internal event Action<BotDefinition>? MentionRequested;
    internal event Action? SelectionChanged;
    internal event Action? FocusRequested;
    internal GroupInspection? Selection { get; private set; }

    internal static void Activate(global::AwAUI.UI.KeyEvent e, Action action)
    {
        if (e.PhysicalKey is not (PhysicalKey.Enter or PhysicalKey.NumpadEnter or PhysicalKey.Space)
            && e.Key is not ("Enter" or " "))
        {
            return;
        }

        e.PreventDefault();
        e.StopPropagation();
        action();
    }

    internal void Mention(BotDefinition member) => MentionRequested?.Invoke(member);

    internal void CloseDetails()
    {
        Select(null);
        FocusRequested?.Invoke();
    }

    internal void Select(GroupInspection? selection)
    {
        if (Selection == selection) return;
        Selection = selection;
        SelectionChanged?.Invoke();
    }
}
