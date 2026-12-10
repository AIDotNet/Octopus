using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Hosts;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// Verification suite for the 4-Tab Mobile Phase 1 redesign (octopus-mobile-inbox-tab-spec.md):
/// extracted tab views (Activity / Bots / Devices / Me), MainTabsPage 4-tab shell,
/// risk heuristic, state matrix, and deep-link landing.
/// </summary>
public sealed class MobileFourTabsTests
{
    [AvaloniaFact]
    public void BotsTabView_renders_cross_host_bots_and_keeps_pending_items_read_only()
    {
        using var phone = new Phone();
        var hostsVm = (HostsViewModel)phone.Top<HostsPage>().DataContext!;
        var view = new BotsTabView { DataContext = hostsVm.Bots };
        var window = new Window { Width = MobileApp.PreviewWidth, Height = MobileApp.PreviewHeight, Content = view };
        try
        {
            window.Show();
            Phone.Pump();

            Assert.NotNull(view.FindControl<Control>("BotsTabContent"));
            Assert.NotNull(view.FindControl<Control>("BotGroupsSection"));
            Assert.NotNull(view.FindControl<Control>("BotAccordionList"));
            Assert.True(hostsVm.Bots.HasBots);

            // Actionable approvals live exclusively in Activity; BotsTabView keeps pending items read-only.
            var optionButtons = view.GetVisualDescendants()
                .OfType<Button>()
                .Where(b => b.Classes.Contains("botOptionBtn"))
                .ToList();
            Assert.Empty(optionButtons);
        }
        finally
        {
            window.Close();
        }
    }
}
