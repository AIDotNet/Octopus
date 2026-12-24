using Octopus.Mobile.Common;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Files;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Notifications;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// Verification suite for Phase 5 Step 5C (Proof-First Changes review) and Step 5D (Share Sheet -> QuickDispatch +
/// zero-plaintext Home Screen Widget status bridge).
/// </summary>
public sealed class MobilePhase5ProofAndShareTests
{
    private sealed class CapturingNavigator : INavigator
    {
        public (RemoteProject Project, string Path, string? Location)? OpenedFile { get; private set; }
        public void ShowHost(RemoteHost host, string? initialProjectGroupKey = null, string? initialExpandedProjectId = null) { }
        public void ShowProject(RemoteProject project) { }
        public void ShowSession(RemoteSession session) { }
        public void ShowConversation(RemoteSession session) { }
        public void ShowSessionDetails(RemoteSession session) { }
        public void ShowFolderPicker(RemoteHost host, Action<RemoteProject>? created = null) { }
        public void ShowFirst() { }
        public void ShowFiles(RemoteProject project, string? folder = null) { }
        public void ShowFile(RemoteProject project, string path, string? location = null) => OpenedFile = (project, path, location);
        public void ShowChanges(RemoteProject project, string? workspacePath = null) { }
        public void ShowDiff(RemoteProject project, string? workspacePath, RemoteChange change) { }
        public void ShowPairing(RemoteHost host) { }
        public void ShowAccessPassword(RemoteHost host) { }
        public void ShowPairing(string hostName, PairingAttempt attempt) { }
        public void ShowAddHost() { }
        public void ShowSignIn() { }
        public void ShowCustomServer() { }
        public void ShowSettings() { }
        public void Back() { }
    }

    private sealed class RecordingLivePlatform : IMobileLiveStatusPlatform
    {
        public bool IsSupported => true;
        public void Update(MobileLiveStatusSnapshot snapshot) { }
        public void Clear() { }
    }

    [Fact]
    public void ChangeProofAnalyzer_extracts_dotnet_test_pass_intent_and_visual_artifacts()
    {
        var assistant = new ConversationAssistantEntry("a1")
        {
            Text = "## Summary\nRefactored mobile push sync and verified all suites.\n```csharp\nvar x = 1;\n```\nAll checks green.",
        };
        assistant.Tools.Add(new ConversationTool("t1")
        {
            Kind = "execute",
            Status = "completed",
            Command = "cd /repo && dotnet test tests/Octopus.Mobile.Tests --no-build",
            Output = "Passed!  - Failed:     0, Passed:   441, Skipped:     0, Total:   441",
        });

        IReadOnlyList<RemoteChange> changes =
        [
            new("src/App.cs", "/repo/src/App.cs", RemoteChangeKind.Modified, false, Added: 10, Removed: 2),
            new("docs/home-preview.png", "/repo/docs/home-preview.png", RemoteChangeKind.Added, false),
            new("docs/old-banner.png", "/repo/docs/old-banner.png", RemoteChangeKind.Deleted, false),
            new("assets/icon.webp", "/repo/assets/icon.webp", RemoteChangeKind.Modified, false),
        ];

        var evidence = ChangeProofAnalyzer.AnalyzeConversation([assistant], changes);

        Assert.Equal(ChangeVerificationStatus.Passed, evidence.Status);
        Assert.Equal("dotnet test tests/Octopus.Mobile.Tests --no-build"[..41] + "…", evidence.CommandLabel);
        Assert.Equal("441 passed · 0 failed", evidence.SummaryDetail);
        Assert.NotNull(evidence.AgentIntentSummary);
        Assert.Contains("Refactored mobile push sync", evidence.AgentIntentSummary, StringComparison.Ordinal);
        Assert.DoesNotContain("var x = 1", evidence.AgentIntentSummary, StringComparison.Ordinal);

        // Deleted images are excluded; newly added screenshots come first.
        Assert.Equal(2, evidence.VisualArtifacts.Count);
        Assert.Equal("home-preview.png", evidence.VisualArtifacts[0].Name);
        Assert.Equal("icon.webp", evidence.VisualArtifacts[1].Name);
    }

    [Fact]
    public void ChangeProofAnalyzer_detects_failed_and_running_verification_tools()
    {
        var failedAssistant = new ConversationAssistantEntry("a-fail");
        failedAssistant.Tools.Add(new ConversationTool("t-fail")
        {
            Kind = "execute",
            Status = "failed",
            Command = "pytest tests/",
            ExitCode = 1,
            Output = "2 failed, 18 passed in 1.42s",
        });

        var failed = ChangeProofAnalyzer.AnalyzeConversation([failedAssistant], []);
        Assert.Equal(ChangeVerificationStatus.Failed, failed.Status);
        Assert.Equal("18 passed · 2 failed", failed.SummaryDetail);

        var runningAssistant = new ConversationAssistantEntry("a-run");
        runningAssistant.Tools.Add(new ConversationTool("t-run")
        {
            Kind = "execute",
            Status = "in_progress",
            Command = "npm test",
        });

        var running = ChangeProofAnalyzer.AnalyzeConversation([runningAssistant], []);
        Assert.Equal(ChangeVerificationStatus.Running, running.Status);
        Assert.Equal("npm test", running.CommandLabel);
    }

    [Fact]
    public void ChangesViewModel_RequestRunTests_prefills_visible_feedback_without_blind_send()
    {
        var workspace = new DemoWorkspace();
        var project = workspace.Hosts.First().Projects.First();
        var nav = new CapturingNavigator();
        using var vm = new ChangesViewModel(project, workspacePath: null, workspace, nav);

        vm.RequestRunTestsCommand.Execute(null);

        Assert.True(vm.IsFeedbackOpen);
        Assert.False(string.IsNullOrWhiteSpace(vm.FeedbackText));
        Assert.False(vm.IsSendingFeedback);
    }

    [Fact]
    public void ShareDispatchDeepLink_roundtrips_and_QuickDispatch_preserves_existing_draft()
    {
        var uri = ShareDispatchDeepLink.BuildDispatchUri(
            "https://github.com/org/repo/issues/42\nFix null ref on reconnect",
            title: "Issue #42",
            targetKey: "bot:h1:b1");

        Assert.True(ShareDispatchDeepLink.TryParse(uri, out var text, out var title, out var targetKey));
        Assert.Equal("Issue #42", title);
        Assert.Contains("issues/42", text, StringComparison.Ordinal);
        Assert.Equal("bot:h1:b1", targetKey);

        var workspace = new DemoWorkspace();
        var nav = new CapturingNavigator();
        var tempDir = Path.Combine(Path.GetTempPath(), $"octopus-share-test-{Guid.NewGuid():N}");
        try
        {
            using var dispatch = new QuickDispatchViewModel(workspace, nav, outboxDirectory: tempDir);
            dispatch.Prompt = "Existing note";

            dispatch.OpenWithSharedDraft(text, title);

            Assert.True(dispatch.IsOpen);
            Assert.False(dispatch.IsSending);
            Assert.Contains("Existing note", dispatch.Prompt, StringComparison.Ordinal);
            Assert.Contains("Issue #42", dispatch.Prompt, StringComparison.Ordinal);
            Assert.Contains("issues/42", dispatch.Prompt, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void JsonMobileWidgetSnapshotStore_persists_sanitized_snapshots_from_LiveStatusCoordinator()
    {
        MobilePreferences.Current.ResetToDefaults();
        var tempDir = Path.Combine(Path.GetTempPath(), $"octopus-widget-test-{Guid.NewGuid():N}");
        var previousStore = MobileHost.WidgetSnapshot;
        try
        {
            List<MobileWidgetSnapshot> callbacks = [];
            var store = new JsonMobileWidgetSnapshotStore(tempDir, snap => callbacks.Add(snap));
            MobileHost.WidgetSnapshot = store;

            var workspace = new DemoWorkspace();
            foreach (var h in workspace.Hosts)
            {
                foreach (var p in h.Projects)
                {
                    foreach (var s in p.Sessions) s.Activity = SessionActivity.Idle;
                }
            }
            var host = workspace.Hosts.First();
            var session = host.Projects.First().Sessions.First();
            session.Activity = SessionActivity.Working;

            using var coordinator = new LiveStatusCoordinator(workspace, new RecordingLivePlatform(), completedLinger: TimeSpan.Zero);
            coordinator.RefreshFromWorkspace();

            var loaded = store.Load();
            Assert.NotNull(loaded);
            Assert.Equal("running", loaded!.Stage);
            Assert.True(loaded.RunningCount >= 1);
            Assert.Equal("octopus://dispatch", loaded.DispatchDeepLink);
            Assert.NotEmpty(callbacks);

            // Clearing notifications transitions widget cleanly to idle.
            MobilePreferences.Current.BackgroundNotificationsEnabled = false;
            coordinator.RefreshFromWorkspace();

            var idle = store.Load();
            Assert.NotNull(idle);
            Assert.Equal("idle", idle!.Stage);
            Assert.Equal(0, idle.RunningCount);
        }
        finally
        {
            MobileHost.WidgetSnapshot = previousStore;
            MobilePreferences.Current.ResetToDefaults();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
