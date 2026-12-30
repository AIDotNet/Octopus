using AwA.Arc;
using AwAUI;
using AwAUI.UI;
using Octopus.App.Localization;
using Octopus.App.Settings;
using Xunit;

namespace Octopus.App.Tests;

public sealed class SettingsSearchTests
{
    [Theory]
    [InlineData("general", "idle timeout", AppLangResourceKind.SettingsAutoDisconnectIdleAgents)]
    [InlineData("sandboxes", "  内存   沙盒  ", AppLangResourceKind.SettingsSandboxMemoryLimit)]
    [InlineData("budget", "MODEL  fallback", AppLangResourceKind.SettingsBudgetFallbackModel)]
    [InlineData("appearance", "界面 font size", AppLangResourceKind.SettingsUiFontSize)]
    [InlineData("experiments", "补全 延迟", AppLangResourceKind.SettingsInlineCompletionDebounce)]
    public void Search_matches_all_words_in_any_order_and_returns_localized_help(string section, string query, AppLangResourceKind title)
    {
        using var session = AwTestApp.Fresh();
        var hit = Assert.Single(AwSettingsSearchCatalog.Search(query, [Page(section)]), result => result.IsOption);
        Assert.Equal(AppLangResources.Get(title), hit.Title);
        Assert.False(string.IsNullOrWhiteSpace(hit.Description));
        Assert.Empty(AwSettingsSearchCatalog.Search(query, []));
        Assert.Empty(AwSettingsSearchCatalog.Search(query + " missing-term", [Page(section)]));
    }

    [Fact]
    public void Selecting_a_search_result_reveals_the_setting_in_a_short_viewport()
    {
        using var session = AwTestApp.Fresh();
        var view = new AwSettingsView { Settings = session.Settings, ThemeService = session.ThemeService };
        using var handle = session.MountNode(view, new Size(1050, 300));
        session.PumpFrames(4);
        var hit = Assert.Single(AwSettingsSearchCatalog.Search("paste confirm", [Page("terminal")]), result => result.IsOption);
        view.ActivateSearchHit(hit);
        session.PumpFrames(5);
        Assert.Equal("terminal", view.ActiveSectionKey);
        var row = FindRow(handle.Root.RootElement, hit.Title);
        Assert.NotNull(row);
        var pane = row.GetScrollContainer();
        Assert.NotNull(pane);
        // Smooth scrolling uses elapsed time. Pumping frames without a pause can finish before the animation.
        var visible = session.PumpUntil(() =>
        {
            if (pane.OffsetY > 0 && row.GetBoundingClientRect().Bottom <= pane.ViewportSize.Height) return true;
            Thread.Sleep(16);
            return false;
        }, 100);
        Assert.True(visible, $"Offset {pane.OffsetY}/{pane.MaxOffset.Y}, row {row.GetBoundingClientRect()}, viewport {pane.ViewportSize}");
    }

    private static AwSettingsNavItem Page(string key) => new(key, () => key, ArcIcons.Settings, true, "");

    private static Element? FindRow(Element node, string title)
    {
        if (node.GetAttribute("data-setting-title") == title) return node;
        foreach (var child in node.Children)
        {
            if (FindRow(child, title) is { } row) return row;
        }
        return null;
    }
}
