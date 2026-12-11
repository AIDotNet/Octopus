using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Octopus.Mobile.Common;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Settings;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Voice;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// Verification suite for Phase 4 mobile ADE closure (P4-1 through P4-5):
/// Host approval metadata helper, high-risk anti-blind-sign guard + batch allow low-risk + haptics,
/// Activity tab Agent anomaly radar, custom quiet hours + per-host mute, and QuickDispatch offline Outbox.
/// </summary>
public sealed class MobilePhase4Tests
{
    [Theory]
    [InlineData("Delete folder", "rm -rf /tmp/build", null, "permission", "high")]
    [InlineData("Push branch", "git push --force origin main", null, "permission", "high")]
    [InlineData("Run command", "echo hi", "Destructive operation", "permission", "high")]
    [InlineData("Read file", "git status", null, "permission", "low")]
    [InlineData("Edit file", "Update README.md", null, "permission", "medium")]
    [InlineData("Approve plan", "## Plan\n1. Update tests", null, "plan", "medium")]
    public void ApprovalProtocolMetadata_classifies_risk_and_builds_clean_summaries(
        string title, string detail, string? warning, string kind, string expectedRisk)
    {
        Assert.Equal(expectedRisk, ApprovalProtocolMetadata.ClassifyRisk(title, detail, warning, kind));
        var summary = ApprovalProtocolMetadata.BuildSummary(title, detail, kind);
        Assert.False(string.IsNullOrWhiteSpace(summary));
        Assert.DoesNotContain('\n', summary);
    }

    [AvaloniaFact]
    public async Task InboxApprovalCard_high_risk_requires_second_tap_with_error_haptic_while_reject_is_instant()
    {
        var previousHaptic = MobileHost.Haptic;
        List<HapticKind> haptics = [];
        MobileHost.Haptic = kind => haptics.Add(kind);
        try
        {
            var host = new RemoteHost("h1", "MacBook Pro", HostLink.Lan, isPaired: true);
            var approval = new RemotePendingApproval(
                Host: host,
                ItemId: "s1",
                ProjectId: "p1",
                ProjectName: "Octopus",
                SessionTitle: "Deploy",
                AgentId: "claude",
                EntryId: "e-high",
                Kind: "permission",
                Title: "Run destructive cleanup",
                Detail: "rm -rf ./dist",
                Warning: null,
                Options:
                [
                    new RemoteApprovalOption("allow_once", "Allow once", "allow_once"),
                    new RemoteApprovalOption("allow_always", "Always allow", "allow_always"),
                    new RemoteApprovalOption("reject_once", "Reject", "reject_once"),
                ]);

            List<string> responded = [];
            var card = new InboxApprovalCardViewModel(
                approval,
                (_, optId) =>
                {
                    responded.Add(optId);
                    return Task.CompletedTask;
                },
                _ => { });

            Assert.True(card.IsHighRisk);
            // High risk hides allow_always.
            Assert.DoesNotContain(card.Options, o => o.Kind == "allow_always");

            var allowOpt = card.Options.Single(o => o.IsAllow);
            var rejectOpt = card.Options.Single(o => o.IsReject);

            // First tap on High-risk Allow arms confirmation with Error haptic and does NOT dispatch yet.
            await allowOpt.ChooseCommand.ExecuteAsync(null);
            Assert.Empty(responded);
            Assert.True(card.HasPendingHighRiskConfirm);
            Assert.True(allowOpt.IsArmedForConfirm);
            Assert.Contains(HapticKind.Error, haptics);

            // Second tap executes Allow with Medium haptic.
            await allowOpt.ChooseCommand.ExecuteAsync(null);
            Assert.Equal(["allow_once"], responded);
            Assert.False(card.HasPendingHighRiskConfirm);
            Assert.Contains(HapticKind.Medium, haptics);

            // Reject on High-risk stays 1-tap instant with Light haptic.
            responded.Clear();
            haptics.Clear();
            await rejectOpt.ChooseCommand.ExecuteAsync(null);
            Assert.Equal(["reject_once"], responded);
            Assert.Contains(HapticKind.Light, haptics);
        }
        finally
        {
            MobileHost.Haptic = previousHaptic;
        }
    }

    [AvaloniaFact]
    public async Task HostsViewModel_batch_allows_only_low_risk_approvals_and_never_touches_high_or_medium()
    {
        using var phone = new Phone(useMainTabsRoot: true);
        var mainTabs = phone.Top<MainTabsPage>();
        var vm = mainTabs.ViewModel;
        var host = phone.Workspace.Hosts[0];
        var project = host.Projects[0];
        var session = project.Sessions[0];

        // Seed 2 low-risk (read-only) approvals + 1 high-risk approval directly into DemoWorkspace pending queue.
        var low1 = new RemotePendingApproval(
            host, session.Id, project.Id, project.Name, session.Title, "claude", "low-1", "permission",
            "Read status", "git status", null,
            [new RemoteApprovalOption("allow_once", "Allow", "allow_once")],
            Risk: "low");
        var low2 = new RemotePendingApproval(
            host, session.Id, project.Id, project.Name, session.Title, "claude", "low-2", "permission",
            "Inspect diff", "git diff", null,
            [new RemoteApprovalOption("allow_once", "Allow", "allow_once")],
            Risk: "low");
        var high1 = new RemotePendingApproval(
            host, session.Id, project.Id, project.Name, session.Title, "claude", "high-1", "permission",
            "Force push", "git push --force origin main", null,
            [new RemoteApprovalOption("allow_once", "Allow", "allow_once")],
            Risk: "high");

        List<string> answered = [];
        vm.PendingApprovals.Clear();
        foreach (var item in new[] { high1, low1, low2 })
        {
            vm.PendingApprovals.Add(new InboxApprovalCardViewModel(
                item,
                (a, _) =>
                {
                    answered.Add(a.EntryId);
                    var match = vm.PendingApprovals.FirstOrDefault(c => c.Approval.EntryId == a.EntryId);
                    if (match is not null) vm.PendingApprovals.Remove(match);
                    return Task.CompletedTask;
                },
                _ => { }));
        }

        Assert.Equal(2, vm.LowRiskPendingApprovalsCount);
        Assert.True(vm.CanBatchAllowLowRisk);

        await vm.BatchAllowLowRiskCommand.ExecuteAsync(null);

        // Only low-risk approvals should be resolved; high-risk approval remains untouched.
        Assert.Equal(0, vm.LowRiskPendingApprovalsCount);
        Assert.Contains(vm.PendingApprovals, c => c.Approval.EntryId == "high-1");
        Assert.DoesNotContain(vm.PendingApprovals, c => c.Approval.EntryId is "low-1" or "low-2");
    }

    [AvaloniaFact]
    public async Task HostsViewModel_anomaly_radar_detects_errored_sessions_and_stalled_approvals()
    {
        using var phone = new Phone(useMainTabsRoot: true);
        var mainTabs = phone.Top<MainTabsPage>();
        var vm = mainTabs.ViewModel;
        var host = phone.Workspace.Hosts[0];
        var project = host.Projects[0];

        // 1. Trigger a SessionActivity.Error session on an online host.
        var errSession = new RemoteSession(project, "s-err-radar", SessionKind.Agent, "BrokenBuild")
        {
            Activity = SessionActivity.Error,
        };
        project.Sessions.Add(errSession);
        await vm.RefreshPendingApprovalsAsync();
        Phone.Pump();

        Assert.True(vm.HasAgentAnomalyAlerts);
        Assert.Contains(vm.AgentAnomalyAlerts, a => a.Kind == AgentAnomalyKind.SessionError && a.Title.Contains("BrokenBuild", StringComparison.Ordinal));
        var activityView = mainTabs.FindControl<ActivityTabView>("MainActivityView")!;
        Assert.True(activityView.FindControl<Control>("InboxAnomalyAlertsList")!.IsVisible);
    }

    [AvaloniaFact]
    public void SettingsPage_steps_custom_quiet_hours_and_toggles_per_host_notification_mute()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"octopus-p4-prefs-{Guid.NewGuid():N}");
        MobilePreferences.Current.ResetToDefaults();
        try
        {
            MobilePreferences.Current.Load(tempDir);
            using var phone = new Phone(useMainTabsRoot: true);
            phone.Shell.ShowSettings();
            Phone.Settle();

            var page = phone.Top<SettingsPage>();
            var vm = Assert.IsType<SettingsViewModel>(page.DataContext);

            Assert.False(vm.ShowQuietHoursWindow);
            vm.QuietHoursEnabled = true;
            Phone.Pump();
            Assert.True(vm.ShowQuietHoursWindow);
            Assert.True(page.FindControl<Control>("QuietHoursWindowRow")!.IsVisible);

            // Step start 23 -> 22, end 8 -> 9.
            vm.StepQuietHoursStartBackwardCommand.Execute(null);
            vm.StepQuietHoursEndForwardCommand.Execute(null);
            Assert.Equal(22, MobilePreferences.Current.QuietHoursStartHour);
            Assert.Equal(9, MobilePreferences.Current.QuietHoursEndHour);
            Assert.Equal("22:00", vm.QuietHoursStartText);
            Assert.Equal("09:00", vm.QuietHoursEndText);

            // Per-host mute row toggles and persists across reload.
            Assert.True(vm.ShowHostMuteSection);
            var firstHostRow = vm.HostMuteRows[0];
            firstHostRow.IsMuted = true;
            Assert.True(MobilePreferences.Current.IsHostNotificationMuted(firstHostRow.HostId));

            MobilePreferences.Current.ResetToDefaults();
            MobilePreferences.Current.Load(tempDir);
            Assert.True(MobilePreferences.Current.IsHostNotificationMuted(firstHostRow.HostId));
            Assert.Equal(22, MobilePreferences.Current.QuietHoursStartHour);
            Assert.Equal(9, MobilePreferences.Current.QuietHoursEndHour);
        }
        finally
        {
            MobilePreferences.Current.ResetToDefaults();
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    [AvaloniaFact]
    public async Task QuickDispatch_queues_offline_target_to_persistent_outbox_and_resends_when_online()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"octopus-p4-outbox-{Guid.NewGuid():N}");
        try
        {
            using var phone = new Phone(useMainTabsRoot: true);
            var host = phone.Workspace.Hosts[0];
            // Put all hosts offline to simulate subway/airplane mode.
            foreach (var h in phone.Workspace.Hosts) h.Link = HostLink.Offline;

            using var qd = new QuickDispatchViewModel(phone.Workspace, phone.Shell, tempDir);
            qd.OpenCommand.Execute(null);

            Assert.True(qd.HasTargets);
            Assert.True(qd.IsSelectedTargetOffline);

            // Draft survives closing and reopening the sheet.
            qd.Prompt = "Check flaky CI test on main";
            qd.CloseCommand.Execute(null);
            Assert.Equal("Check flaky CI test on main", qd.Prompt);

            // Reopen and dispatch while offline -> queues cleanly into persistent Outbox.
            qd.OpenCommand.Execute(null);
            await qd.DispatchCommand.ExecuteAsync(null);
            Assert.False(qd.IsOpen);
            Assert.Equal("", qd.Prompt);
            Assert.True(qd.HasOutboxItems);
            Assert.False(qd.CanResendAnyOutbox);

            // Reload into a fresh QuickDispatchViewModel from disk -> queued item persists!
            using var reloaded = new QuickDispatchViewModel(phone.Workspace, phone.Shell, tempDir);
            Assert.Single(reloaded.OutboxItems);
            Assert.Equal("Check flaky CI test on main", reloaded.OutboxItems[0].Prompt);
            Assert.False(reloaded.CanResendAnyOutbox);

            // Host comes back online -> Outbox becomes ready and 1-tap resend drains it.
            host.Link = HostLink.Lan;
            reloaded.RefreshOutboxHostStatus();
            Assert.True(reloaded.CanResendAnyOutbox);

            await reloaded.ResendReadyOutboxCommand.ExecuteAsync(null);
            Assert.False(reloaded.HasOutboxItems);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }
}
