
namespace Octopus.Mobile.Hosts;

/// <summary>What waits for an answer, what runs and what was finished, on all computers.</summary>
public partial class ActivityTabView
{
    /// <summary>Whether it says so when nothing is going on, or no computer is there.</summary>
    public bool ShowEmptyStates { get; set; }

    protected override bool PropsEqual(AwAUI.UI.Component other) =>
        base.PropsEqual(other) && other is ActivityTabView view && view.ShowEmptyStates == ShowEmptyStates;

    protected override void AdoptProps(AwAUI.UI.Component other)
    {
        base.AdoptProps(other);
        ShowEmptyStates = ((ActivityTabView)other).ShowEmptyStates;
    }
}
