using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Common;

namespace Octopus.App.Sidebar;

/// <summary>
/// A right-click menu, or a button's menu, whose items are built only when it opens: a list has one per row, and plugins
/// are asked for theirs each time.
/// </summary>
internal sealed class AwLazyMenu : Component
{
    private bool _isOpen;

    /// <summary>What the menu is about. The menu is rebuilt when it changes.</summary>
    public object? Subject { get; set; }

    public Func<IReadOnlyList<ArcMenuItem>>? BuildItems { get; set; }

    /// <summary>What is right-clicked, or the button that opens the menu.</summary>
    public Node? Child { get; set; }

    /// <summary>Opens on click below the child instead of on right-click at the pointer.</summary>
    public bool IsButton { get; set; }

    protected override void OnMount()
    {
        _ = AwMenuViewportClamper.Attach(Root);
    }

    protected override Node Build()
    {
        var items = _isOpen && BuildItems is not null ? BuildItems() : [];
        return IsButton
            ? new DropdownMenu { Items = items, OpenChanged = HandleOpenChanged, Trigger = Child }
            : new ContextMenu { Items = items, OpenChanged = HandleOpenChanged, Children = Child is not null ? [Child] : [] };
    }

    private void HandleOpenChanged(bool open)
    {
        if (_isOpen == open)
        {
            return;
        }

        _isOpen = open;
        if (open)
        {
            Invalidate();
        }
    }

    protected override bool PropsEqual(Component other) =>
        other is AwLazyMenu o
        && Equals(Subject, o.Subject)
        && IsButton == o.IsButton
        && ReferenceEquals(Child, o.Child);

    protected override void AdoptProps(Component other)
    {
        var o = (AwLazyMenu)other;
        Subject = o.Subject;
        BuildItems = o.BuildItems;
        IsButton = o.IsButton;
        Child = o.Child;
    }
}
