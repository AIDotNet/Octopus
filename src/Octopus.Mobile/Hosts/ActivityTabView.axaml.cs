using Avalonia.Controls;

namespace Octopus.Mobile.Hosts;

/// <summary>
/// Cross-host "needs you" and recent-activity cards of the Devices feed (design: octopus-mobile-inbox-tab-spec.md).
/// Bound to <see cref="HostsViewModel"/>; hosted by <see cref="HostsPage"/> for now.
/// </summary>
public sealed partial class ActivityTabView : UserControl
{
    public ActivityTabView()
    {
        InitializeComponent();
    }
}
