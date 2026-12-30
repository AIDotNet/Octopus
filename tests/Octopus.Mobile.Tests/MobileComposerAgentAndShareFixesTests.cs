using AwAUI;
using Octopus.App.AgentGui;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Conversations;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// Regression tests for mobile composer reasoning effort touch drag, mid-session agent switching,
/// horizontal swipe theme switching on the Bot virtual persona share card, and edge swipe-back coexistence.
/// </summary>
public sealed class MobileComposerAgentAndShareFixesTests
{
    [Fact]
    public void Effort_slider_inside_composer_sheet_supports_touch_drag()
    {
        using var phone = new Phone();
        var station = phone.Workspace.Hosts.Single(host => host.Id == "station");
        var gui = station.Projects[0].Sessions.Single(session => session.IsGui);
        phone.Shell.ShowHost(station);
        phone.Shell.ShowSession(gui);
        Assert.True(Phone.Until(() => phone.Top<ConversationPage>().Model() is ConversationViewModel { IsLoaded: true }));

        var vm = (ConversationViewModel)phone.Top<ConversationPage>().Model();
        vm.OpenComposerSettingsCommand.Execute(null);
        Phone.Settle();

        Assert.True(vm.IsComposerSettingsOpen);
        var slider = Assert.Single(phone.Screen.Components<AwSteppedPillSlider>());
        var track = phone.Screen.Elements().First(e => e.GetAttribute("data-slot") == "stepped-slider-track");
        var box = track.BoundingRect;
        Assert.True(box.Width > 40);

        // Start from the rightmost step ("high") and touch-drag horizontally to the leftmost step ("low").
        Assert.Equal(vm.EffortStepLabels.Count - 1, vm.EffortSliderIndex);
        var from = new Point(box.Right - 14, box.Top + (box.Height / 2));
        var to = new Point(box.Left + 14, box.Top + (box.Height / 2));
        phone.Screen.Swipe(from, to);
        Phone.Settle();

        Assert.Equal(0, slider.SelectedIndex);
        Assert.Equal(0, vm.EffortSliderIndex);
        Assert.Equal("low", vm.Composer.Effort);

        // Dragging back right should also follow smoothly to the maximum step.
        phone.Screen.Swipe(to, from);
        Phone.Settle();
        Assert.Equal(vm.EffortStepLabels.Count - 1, slider.SelectedIndex);
        Assert.Equal(vm.EffortStepLabels.Count - 1, vm.EffortSliderIndex);
    }

    [Fact]
    public void Composer_settings_sheet_previews_and_switches_agent_and_model_mid_session()
    {
        using var phone = new Phone();
        var station = phone.Workspace.Hosts.Single(host => host.Id == "station");
        var gui = station.Projects[0].Sessions.Single(session => session.IsGui);
        phone.Shell.ShowHost(station);
        phone.Shell.ShowSession(gui);
        Assert.True(Phone.Until(() => phone.Top<ConversationPage>().Model() is ConversationViewModel { IsLoaded: true }));

        var vm = (ConversationViewModel)phone.Top<ConversationPage>().Model();
        vm.OpenComposerSettingsCommand.Execute(null);
        Phone.Settle();

        Assert.True(vm.CanSwitchAgent);
        Assert.Equal(2, vm.SwitchableAgentTabs.Count);
        var otherTab = Assert.Single(vm.SwitchableAgentTabs, tab => !tab.IsRunning);

        // Selecting another agent tab previews that agent's models without immediately discarding the sheet.
        vm.SelectAgentTabCommand.Execute(otherTab);
        Phone.Settle();
        Assert.True(vm.IsPreviewingOtherAgent);
        Assert.Equal(otherTab.Id, vm.ViewingAgentId);
        Assert.NotEmpty(vm.FilteredModelItems);

        // Selecting a model under the previewed agent switches both agent and model in one step.
        var targetModel = vm.FilteredModelItems.Last();
        vm.SelectModelRowCommand.Execute(targetModel);
        Assert.True(Phone.Until(() => string.Equals(vm.EffectiveAgentId, otherTab.Id, StringComparison.OrdinalIgnoreCase)));
        Phone.Settle();

        Assert.False(vm.IsComposerSettingsOpen);
        Assert.Equal(targetModel.Id, vm.Composer.Model);
        Assert.Contains(vm.Entries, entry => entry is ConversationAgentSwitchEntry);
    }

    [Fact]
    public void Bot_share_poster_card_switches_themes_on_horizontal_swipe()
    {
        using var phone = new Phone();
        var host = phone.Workspace.Hosts.First(h => h.Bots.Count > 0);
        var bot = host.Bots[0];
        phone.Shell.ShowBot(bot);
        Phone.Settle();

        var detail = (BotDetailViewModel)phone.Top<BotDetailPage>().Model();
        detail.OpenShareCardCommand.Execute(null);
        Phone.Settle();

        Assert.True(detail.IsShareCardOpen);
        Assert.Equal(0, detail.ShareCardThemeIndex);

        var card = phone.Screen.Get("SharePosterCard");
        var box = card.BoundingRect;
        var y = box.Top + (box.Height / 2);

        // Swipe left -> advances from theme 0 to 1.
        phone.Screen.Swipe(new Point(box.Right - 30, y), new Point(box.Left + 30, y));
        Phone.Settle();
        Assert.Equal(1, detail.ShareCardThemeIndex);

        // Swipe right -> goes back from theme 1 to 0, and once more wraps to 3.
        phone.Screen.Swipe(new Point(box.Left + 30, y), new Point(box.Right - 30, y));
        Phone.Settle();
        Assert.Equal(0, detail.ShareCardThemeIndex);

        phone.Screen.Swipe(new Point(box.Left + 30, y), new Point(box.Right - 30, y));
        Phone.Settle();
        Assert.Equal(3, detail.ShareCardThemeIndex);
    }

    [Fact]
    public void Left_edge_swipe_back_still_pops_page_when_no_overlay_is_open()
    {
        using var phone = new Phone();
        var host = phone.Workspace.Hosts.First(h => h.Bots.Count > 0);
        phone.Shell.ShowBot(host.Bots[0]);
        Phone.Settle();

        var stack = Assert.IsType<MobileNavigationStack>(phone.Shell.Stack);
        var depthBefore = stack.Depth;
        Assert.True(depthBefore >= 2);

        // Swiping from the left edge across most of the screen pops the top page.
        phone.Screen.Swipe(new Point(8, 300), new Point(320, 300));
        Assert.True(Phone.Until(() => stack.Depth == depthBefore - 1));
    }
}
