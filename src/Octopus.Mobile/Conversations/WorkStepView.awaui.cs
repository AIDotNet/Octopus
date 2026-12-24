using Component = AwAUI.UI.Component;

namespace Octopus.Mobile.Conversations;

/// <summary>One step of the work of an answer: a line, and its details while it is open.</summary>
public partial class WorkStepView
{
    private ConversationViewModel? _owner;

    /// <summary>The conversation the step belongs to.</summary>
    public ConversationViewModel Owner
    {
        get => _owner ?? throw new InvalidOperationException("The step has no conversation.");
        set => _owner = value;
    }

    /// <summary>What the step is called when a finger is held on it (<see cref="ConversationCopyText"/>).</summary>
    public string? HoldKey { get; set; }

    protected override bool PropsEqual(Component other) =>
        base.PropsEqual(other) && other is WorkStepView view && ReferenceEquals(view._owner, _owner) && view.HoldKey == HoldKey;

    protected override void AdoptProps(Component other)
    {
        base.AdoptProps(other);
        var view = (WorkStepView)other;
        _owner = view._owner;
        HoldKey = view.HoldKey;
    }
}
