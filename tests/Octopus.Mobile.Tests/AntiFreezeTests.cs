using System.Collections.ObjectModel;
using System.Collections.Specialized;
using AwA.Arc;
using Octopus.Mobile.Account;
using Octopus.Mobile.Common;
using Octopus.Mobile.Conversations;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Settings;
using Octopus.Mobile.Terminals;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using Octopus.Remote.Tests;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// Regression tests for the mobile background/foreground anti-freeze architecture and Me -> Settings Center navigation:
/// minimal-diff collection sync, streaming Markdown throttling + prefix reuse, lazy single-tab mounting,
/// background stream suspension + single-snapshot recovery, and Settings Center controls.
/// </summary>
public class AntiFreezeTests
{
    [Fact]
    public void Collection_diff_sync_avoids_clear_and_add_storms_for_unchanged_and_incremental_updates()
    {
        var a = new object();
        var b = new object();
        var c = new object();
        var d = new object();
        var collection = new ObservableCollection<object> { a, b, c };
        var events = new List<NotifyCollectionChangedAction>();
        collection.CollectionChanged += (_, e) => events.Add(e.Action);

        // Identical list -> zero events!
        Assert.False(MobileCollectionSync.SyncByReference(collection, [a, b, c]));
        Assert.Empty(events);

        // Adding 1 item at end -> single Add, never Reset!
        Assert.True(MobileCollectionSync.SyncByReference(collection, [a, b, c, d]));
        Assert.Equal([NotifyCollectionChangedAction.Add], events);
        Assert.Equal([a, b, c, d], collection);

        // Removing 1 item -> single Remove, never Reset!
        events.Clear();
        Assert.True(MobileCollectionSync.SyncByReference(collection, [a, c, d]));
        Assert.Equal([NotifyCollectionChangedAction.Remove], events);
        Assert.Equal([a, c, d], collection);

        // Reordering -> Move, never Reset!
        events.Clear();
        Assert.True(MobileCollectionSync.SyncByReference(collection, [c, a, d]));
        Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, events);
        Assert.Equal([c, a, d], collection);
    }

    [Fact]
    public void Markdown_view_throttles_streaming_bursts_reuses_unchanged_prefix_blocks_and_flushes_on_completion()
    {
        var text = "# Heading\n\nFirst paragraph.\n\nStreaming start";
        var isStreaming = true;
        var stage = new Stage(() => new MobileMarkdownView { IsStreaming = isStreaming, Markdown = text });

        // First non-empty render happens immediately so UI isn't blank.
        using var screen = new Screen(stage);
        var view = Assert.Single(screen.Components<MobileMarkdownView>());
        Assert.True(screen.ShowsMarkdown("Streaming start"));
        Assert.Equal((1, 0), (view.RestartCount, view.AppendCount));

        // Burst of 25 rapid streaming deltas within <120ms: must be coalesced instead of 25 full rebuilds!
        for (var i = 1; i <= 25; i++)
        {
            text = $"# Heading\n\nFirst paragraph.\n\nStreaming start and token {i}";
            stage.Refresh();
        }
        Assert.InRange(view.AppendCount, 0, 5);

        // Ending streaming flushes the final text at once.
        isStreaming = false;
        stage.Refresh();
        Assert.False(view.IsStreamOpen);
        Assert.True(Phone.Until(() => screen.ShowsMarkdown("token 25")));
        Assert.True(screen.ShowsMarkdown("Heading"));
    }

    [Fact]
    public void Terminal_paste_confirm_preference_guards_multiline_sends_and_allows_single_line()
    {
        MobilePreferences.Current.ResetToDefaults();
        try
        {
            using var phone = new Phone();
            var session = phone.Workspace.Hosts[0].Projects[0].Sessions[1];
            phone.Shell.ShowHost(session.Project.Host);
            phone.Shell.ShowSession(session);
            Assert.True(Phone.Until(() => phone.Top<TerminalPage>().ReadScreenText().Trim().Length > 0));
            var terminal = (TerminalViewModel)phone.Top<TerminalPage>().Model();
            terminal.FitCommand.Execute(null);
            Phone.Pump();

            // Multi-line composer text prompts for confirmation when TerminalPasteConfirm is enabled.
            Assert.True(MobilePreferences.Current.TerminalPasteConfirm);
            terminal.ComposeText = "echo first\necho second";
            terminal.SendCommand.Execute(null);
            Assert.True(terminal.IsPasteConfirmOpen);
            Assert.Equal("echo first\necho second", terminal.ComposeText);

            // Cancelling leaves terminal untouched.
            terminal.CancelPasteCommand.Execute(null);
            Assert.False(terminal.IsPasteConfirmOpen);
            Assert.Equal("", phone.Workspace.ConnectionOf(session)!.Received);

            // Re-sending and confirming transmits the payload and clears the composer.
            terminal.SendCommand.Execute(null);
            Assert.True(terminal.IsPasteConfirmOpen);
            terminal.ConfirmPasteCommand.Execute(null);
            Assert.False(terminal.IsPasteConfirmOpen);
            Assert.Equal("", terminal.ComposeText);
            Assert.True(Phone.Until(() => phone.Workspace.ConnectionOf(session)!.Received == "echo first\necho second\r"));

            // Disabling TerminalPasteConfirm sends multi-line text directly without confirmation.
            MobilePreferences.Current.TerminalPasteConfirm = false;
            terminal.ComposeText = "ls\npwd";
            terminal.SendCommand.Execute(null);
            Assert.False(terminal.IsPasteConfirmOpen);
            Assert.True(Phone.Until(() => phone.Workspace.ConnectionOf(session)!.Received.EndsWith("ls\npwd\r", StringComparison.Ordinal)));
        }
        finally
        {
            MobilePreferences.Current.ResetToDefaults();
        }
    }

    [Fact]
    public async Task Background_dirty_host_reloads_cleanly_on_foreground_without_stale_projects()
    {
        MobilePreferences.Current.ResetToDefaults();
        await using var relay = new FakeRelay();
        await using var studio = await Computer.StartAsync(relay);
        studio.Workspace.AddProject("Octopus", "/home/ada/code/Octopus");

        using var phone = new RealPhone(relay);
        phone.SignIn(relay);
        phone.Pair(studio);

        var host = phone.Remote.Workspace.Hosts.Single(h => h.Id == studio.Identity.Id);
        Assert.True(Phone.Until(() => host.Projects.Count == 1));

        try
        {
            // Background the phone and add a project on Desktop while backgrounded (workspace event suppressed while asleep).
            MobileHost.NotifyBackgrounded();
            phone.Remote.Workspace.OnAppBackgrounded();
            studio.Workspace.AddProject("Octopus-New", "/home/ada/code/Octopus-New");
            Phone.Settle(120);
            Assert.Single(host.Projects);

            // Returning to foreground automatically reloads dirty connected hosts so no stale project list persists.
            MobileHost.NotifyForegrounded();
            phone.Remote.Workspace.OnAppForegrounded();
            Assert.True(Phone.Until(() => host.Projects.Any(p => p.Name == "Octopus-New"), 8_000),
                "Dirty connected host did not reload new projects after returning from background.");
        }
        finally
        {
            MobileHost.NotifyForegrounded();
            MobilePreferences.Current.ResetToDefaults();
        }
    }

    [Fact]
    public async Task Background_stream_suspension_drops_background_bursts_and_resyncs_with_single_snapshot_on_foreground()
    {
        MobilePreferences.Current.ResetToDefaults();
        await using var relay = new FakeRelay();
        await using var studio = await Computer.StartAsync(relay);
        var project = studio.Workspace.AddProject("Octopus", "/home/ada/code/Octopus");
        var gui = studio.Workspace.AddItem(project, "流式防卡死验证", "claude", surface: ItemSurfaces.Gui);

        using var phone = new RealPhone(relay);
        phone.SignIn(relay);
        phone.Pair(studio);

        var host = phone.Remote.Workspace.Hosts.Single(h => h.Id == studio.Identity.Id);
        Assert.True(Phone.Until(() => host.Projects.Count == 1 && host.Projects[0].Sessions.Count == 1));
        phone.Shell.ShowSession(host.Projects[0].Sessions[0]);
        Assert.True(Phone.Until(() => phone.Shell.Top is ConversationPage));
        var convVm = phone.Model<ConversationViewModel>();
        Assert.True(Phone.Until(() => convVm.IsLoaded));

        try
        {
            MobileHost.NotifyBackgrounded();
            phone.Remote.Workspace.OnAppBackgrounded();

            // Simulate a burst of prompts/updates happening on the host while the phone is backgrounded.
            var fakeConv = studio.Workspace.ConversationOf(gui.Id);
            for (var i = 1; i <= 15; i++)
            {
                fakeConv.Prompt(new AcpPromptMessage { ItemId = gui.Id, Text = $"后台消息 {i}" });
            }

            // Return to foreground: recovers via single fresh snapshot without hanging and shows the latest state.
            MobileHost.NotifyForegrounded();
            phone.Remote.Workspace.OnAppForegrounded();

            Assert.True(Phone.Until(() =>
                convVm.IsLoaded
                && !convVm.HasError
                && convVm.Entries.OfType<ConversationUserEntry>().Any(e => e.Text == "后台消息 15"), 10_000),
                $"Conversation did not resync to latest entry after foreground resume. Entries={convVm.Entries.Count}, Error={convVm.ErrorText}");
        }
        finally
        {
            MobileHost.NotifyForegrounded();
            MobilePreferences.Current.ResetToDefaults();
        }
    }

    [Fact]
    public async Task Conversation_mounts_windowed_tail_entries_on_entry_and_expands_earlier_on_demand()
    {
        await using var relay = new FakeRelay();
        await using var studio = await Computer.StartAsync(relay);
        var project = studio.Workspace.AddProject("Octopus", "/home/ada/code/Octopus");
        var gui = studio.Workspace.AddItem(project, "长对话窗口化测试", "claude", surface: ItemSurfaces.Gui);
        var fakeConv = studio.Workspace.ConversationOf(gui.Id);
        for (var i = 1; i <= 40; i++)
        {
            fakeConv.Prompt(new AcpPromptMessage { ItemId = gui.Id, Text = $"历史消息 {i}" });
        }

        using var phone = new RealPhone(relay);
        phone.SignIn(relay);
        phone.Pair(studio);

        var host = phone.Remote.Workspace.Hosts.Single(h => h.Id == studio.Identity.Id);
        Assert.True(Phone.Until(() => host.Projects.Count == 1 && host.Projects[0].Sessions.Count == 1));
        phone.Shell.ShowSession(host.Projects[0].Sessions[0]);
        Assert.True(Phone.Until(() => phone.Shell.Top is ConversationPage));
        var convVm = phone.Model<ConversationViewModel>();
        Assert.True(Phone.Until(() => convVm.IsLoaded && convVm.Entries.Count >= 40));

        // Initial mount renders only the latest window (18 entries) so opening long sessions stays fluid.
        Assert.Equal(ConversationViewModel.InitialVisibleEntries, convVm.DisplayedEntries.Count);
        Assert.True(convVm.HasHiddenEarlier);
        Assert.Equal(convVm.Entries.Count - ConversationViewModel.InitialVisibleEntries, convVm.HiddenEarlierCount);
        Assert.Same(convVm.Entries[^1], convVm.DisplayedEntries[^1]);

        // Expanding earlier entries reveals the next batch without dropping the tail.
        convVm.LoadEarlierVisibleCommand.Execute(null);
        Assert.True(convVm.DisplayedEntries.Count > ConversationViewModel.InitialVisibleEntries);
        Assert.Same(convVm.Entries[^1], convVm.DisplayedEntries[^1]);

        while (convVm.HasHiddenEarlier) convVm.LoadEarlierVisibleCommand.Execute(null);
        Assert.Equal(convVm.Entries.Count, convVm.DisplayedEntries.Count);
        Assert.False(convVm.HasHiddenEarlier);
    }

    [Fact]
    public void SessionLoadingView_animates_only_while_visible_and_attached()
    {
        SessionLoadingMode? mode = SessionLoadingMode.Conversation;
        var stage = new Stage(() => mode is { } shown
            ? new SessionLoadingView { Mode = shown, StatusText = "正在同步对话时间线…", LocationText = "Octopus · Mac · 局域网" }
            : null);
        using var screen = new Screen(stage, 390, 640);

        Assert.NotNull(screen.Find("ConversationSkeleton"));
        Assert.True(screen.Shows("正在同步对话时间线…"));
        Assert.True(screen.Host.Pipeline.HasRunningAnimations);

        // Once the session is there, nothing keeps drawing frames.
        mode = null;
        stage.Refresh();
        Assert.True(Phone.Until(() => !screen.Host.Pipeline.HasRunningAnimations));

        mode = SessionLoadingMode.Terminal;
        stage.Refresh();
        Assert.NotNull(screen.Find("TerminalSkeleton"));
        Assert.True(screen.Host.Pipeline.HasRunningAnimations);
    }

    [Fact]
    public void Hosts_page_uses_SchemeA_without_legacy_tabs_and_opens_settings_from_account_page()
    {
        MobilePreferences.Current.ResetToDefaults();
        try
        {
            using var phone = new Phone();
            phone.Top<HostsPage>();

            // Scheme A removes the legacy 4-tab bottom dock and opens directly into the Liquid Glass Devices hub.
            Assert.Null(phone.Screen.Find("HomeBottomDock"));
            Assert.Null(phone.Screen.Find("MainTabbar"));
            Assert.NotNull(phone.Screen.Find("DevicesPageTitle"));
            Assert.NotNull(phone.Screen.Find("NavSearchButton"));
            Assert.NotNull(phone.Screen.Find("NavAddHostButton"));

            // Dedicated Liquid Glass AccountPage exposes Settings & Diagnostics rows cleanly.
            phone.Shell.ShowAccount();
            Phone.Settle();
            var account = phone.Top<AccountPage>().Vm;
            Assert.NotNull(phone.Screen.Find("MeSettingsRow"));
            Assert.NotNull(phone.Screen.Find("MeDiagnosticsRow"));

            // Settings from AccountPage pushes focused SettingsPage.
            phone.Screen.Press("MeSettingsRow");
            Phone.Settle();
            var settings = phone.Top<SettingsPage>().Vm;

            settings.SelectedThemeIndex = (int)MobileThemeMode.Dark;
            Phone.Pump();
            Assert.Equal(MobileThemeMode.Dark, MobilePreferences.Current.ThemeMode);
            Assert.Equal(ArcAppearance.Dark, ArcThemeManager.Appearance);

            settings.SelectedThemeIndex = (int)MobileThemeMode.Light;
            Phone.Pump();
            Assert.Equal(MobileThemeMode.Light, MobilePreferences.Current.ThemeMode);
            Assert.Equal(ArcAppearance.Light, ArcThemeManager.Appearance);

            // Unified anti-freeze toggle keeps both underlying background flags in sync.
            settings.BackgroundAntiFreezeProtection = false;
            Assert.False(MobilePreferences.Current.SuspendStreamInBackground);
            Assert.False(MobilePreferences.Current.SnapshotResyncOnResume);
            settings.BackgroundAntiFreezeProtection = true;
            Assert.True(MobilePreferences.Current.SuspendStreamInBackground);
            Assert.True(MobilePreferences.Current.SnapshotResyncOnResume);

            var beforeFont = settings.TerminalFontSize;
            settings.LargerFontCommand.Execute(null);
            Assert.Equal(beforeFont + 1, settings.TerminalFontSize);

            // The density switch works on the whole app at once.
            settings.CompactDensity = true;
            Phone.Pump();
            Assert.Single(phone.Screen.Root.WithClass("m-shell"), static shell => shell.HasClass("compact"));
            settings.ResetDefaultsCommand.Execute(null);
            Phone.Pump();
            Assert.Equal(MobileThemeMode.System, MobilePreferences.Current.ThemeMode);
            Assert.False(MobilePreferences.Current.CompactDensity);
            Assert.DoesNotContain(phone.Screen.Root.WithClass("m-shell"), static shell => shell.HasClass("compact"));
            Assert.Equal(12, settings.TerminalFontSize);

            settings.BackCommand.Execute(null);
            Phone.Settle();
            phone.Top<AccountPage>();
            account.BackCommand.Execute(null);
            Phone.Settle();
            phone.Top<HostsPage>();
        }
        finally
        {
            MobilePreferences.Current.ResetToDefaults();
        }
    }
}
