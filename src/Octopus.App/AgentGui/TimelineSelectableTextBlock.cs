using Avalonia.Controls;
using Avalonia.Input;

namespace Octopus.App.AgentGui;

/// <summary>
/// <see cref="SelectableTextBlock"/> for timeline messages that preserves its visual selection across focus
/// transitions (cross-message drag selection, opening Arc's <see cref="TKCode.Arc.MenuSurface"/> context menu,
/// or focusing the timeline for <c>⌘C</c>/<c>Ctrl+C</c>), matching <see cref="StreamMark.Avalonia.MarkdownView"/>.
/// <see cref="AgentTimelineView"/> clears selections explicitly whenever a new click or selection starts elsewhere.
/// </summary>
public sealed class TimelineSelectableTextBlock : SelectableTextBlock
{
    protected override Type StyleKeyOverride => typeof(SelectableTextBlock);

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        var start = SelectionStart;
        var end = SelectionEnd;
        base.OnLostFocus(e);
        if (start != end && SelectionStart == SelectionEnd)
        {
            SelectionStart = start;
            SelectionEnd = end;
        }
    }
}
