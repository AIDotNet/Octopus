using AwAUI;
using AwAUI.UI;
using Octopus.App.Collab;
using Octopus.App.Dialogs;
using Octopus.App.Explorer;
using Octopus.App.Runtime;
using Octopus.Git;
using Octopus.Platform;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CoordinatorGuardrailsTests : IDisposable
{
    private readonly TempAppPaths _paths = new();
    private readonly IExecutableLocator _locator = new TestExecutableLocator();
    private readonly string? _gitExe;
    private readonly string _repo;
    private readonly string _worktreesRoot;

    public CoordinatorGuardrailsTests()
    {
        _gitExe = _locator.FindAll("git", Environment.GetEnvironmentVariable("PATH")).FirstOrDefault();
        _repo = Path.Combine(_paths.Root, "repo");
        _worktreesRoot = Path.Combine(_paths.Root, "repo-worktrees");
        Directory.CreateDirectory(_repo);
        Directory.CreateDirectory(_worktreesRoot);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _paths.Dispose();

    [Fact]
    public void Scope_checker_enforces_allowed_forbidden_precedence_and_path_normalization()
    {
        var brief = new LaneBrief
        {
            Goal = "Update parser",
            BaseCommit = "abc1234",
            AllowedPaths = ["src/parser/**", "tests/parser/*.cs"],
            ForbiddenPaths = ["src/parser/generated/**"],
        };

        var passed = LaneScopeChecker.EvaluatePaths(brief, [@".\src\parser\Lexer.cs", "tests/parser/LexerTests.cs"]);
        Assert.True(passed.Passed);
        Assert.Empty(passed.OutOfScopeFiles);
        Assert.Empty(passed.ForbiddenHits);

        var violated = LaneScopeChecker.EvaluatePaths(brief, [
            "src/parser/Lexer.cs",
            "src/parser/generated/Tokens.g.cs",
            "README.md",
        ]);
        Assert.False(violated.Passed);
        Assert.Equal(["src/parser/generated/Tokens.g.cs"], violated.ForbiddenHits);
        Assert.Equal(["README.md"], violated.OutOfScopeFiles);
    }

    [Fact]
    public async Task Scope_checker_fails_closed_when_base_commit_is_blank()
    {
        var git = CreateGitService();
        var brief = new LaneBrief { Goal = "Missing base", BaseCommit = "  " };
        var audit = await LaneScopeChecker.CheckWorktreeAsync(git, _repo, _repo, "HEAD", brief, Ct);
        Assert.False(audit.Passed);
        Assert.NotNull(audit.Error);
    }

    [Fact]
    public void Ledger_preserves_legacy_batch_fields_and_reconciles_interrupted_lanes()
    {
        var store = new CollabLedgerStore(_paths);
        var legacyJson = """
            {"version":1,"event_seq":42,"batches":[{"batch_id":"b-legacy","caller":"lead","title":"Legacy","state":"sealed"}],"tasks":[],"idempotency":[],"events":[]}
            """;
        var collabDir = Path.Combine(_paths.DataDirectory, "collab");
        Directory.CreateDirectory(collabDir);
        File.WriteAllText(Path.Combine(collabDir, "state.json"), legacyJson);

        var loaded = store.TryLoad();
        Assert.NotNull(loaded);
        Assert.Equal(42, loaded.EventSeq);
        Assert.Single(loaded.Batches);
        Assert.Empty(loaded.CoordinatorRuns);

        var git = CreateGitService();
        var service = new CoordinatorService(git, _paths);
        var run = service.RegisterRun(_repo, "main", "deadbeef", "Wave 1", batchId: "b-legacy", runId: "run-1");
        service.RegisterLane(run.RunId, "lane-a", _repo, "feat/a", new LaneBrief { Goal = "A", BaseCommit = "deadbeef" });

        // Simulate a crash while Checking by rewriting persisted lane state directly.
        Assert.True(store.TryUpdate(doc =>
        {
            doc.CoordinatorRuns[0].Lanes[0].State = "checking";
        }));

        var reloaded = new CoordinatorService(git, _paths);
        var afterRestart = reloaded.GetRun("run-1");
        Assert.NotNull(afterRestart);
        Assert.Equal(CoordinatorLaneState.Failed, afterRestart.Lanes[0].State);
        Assert.Contains("Interrupted", afterRestart.Lanes[0].Summary, StringComparison.Ordinal);

        // Legacy batch state must remain intact.
        var docAfter = store.TryLoad();
        Assert.NotNull(docAfter);
        Assert.Equal(42, docAfter.EventSeq);
        Assert.Equal("b-legacy", Assert.Single(docAfter.Batches).BatchId);
    }

    [Fact]
    public async Task Verify_lane_passes_scoped_commit_blocks_out_of_scope_and_skips_checks_on_violation()
    {
        var baseCommit = InitRepo();
        var git = CreateGitService();

        var goodWt = AddWorktree("lane-good", "feat/good", baseCommit);
        File.WriteAllText(Path.Combine(goodWt, "src", "good.txt"), "updated\n");
        CommitAll(goodWt, "good change");

        var badWt = AddWorktree("lane-bad", "feat/bad", baseCommit);
        File.WriteAllText(Path.Combine(badWt, "src", "ok.txt"), "ok\n");
        File.WriteAllText(Path.Combine(badWt, "README.md"), "oops\n");
        CommitAll(badWt, "out of scope change");

        var checkInvocations = new List<string>();
        var fakeRunner = new FakeCheckRunner((cwd, spec) =>
        {
            checkInvocations.Add($"{Path.GetFileName(cwd)}:{spec.Name}");
            return new LaneCheckResult(spec.Name, spec.Command, 0, 5, "ok", Passed: true);
        });

        var service = new CoordinatorService(git, _paths, checkRunner: fakeRunner);
        var run = service.RegisterRun(_repo, "main", baseCommit, "Lane verification");
        service.RegisterLane(run.RunId, "good", goodWt, "feat/good", new LaneBrief
        {
            Goal = "Touch only src",
            BaseCommit = baseCommit,
            AllowedPaths = ["src/**"],
            Checks = [new LaneCheckSpec("unit", "echo ok")],
        });
        service.RegisterLane(run.RunId, "bad", badWt, "feat/bad", new LaneBrief
        {
            Goal = "Touch only src",
            BaseCommit = baseCommit,
            AllowedPaths = ["src/**"],
            Checks = [new LaneCheckSpec("unit", "echo should-not-run")],
        });

        var goodResult = await service.VerifyLaneAsync(run.RunId, "good", Ct);
        Assert.Equal(CoordinatorLaneState.Passed, goodResult.State);
        Assert.NotNull(goodResult.ScopeAudit);
        Assert.True(goodResult.ScopeAudit.Passed);
        Assert.Single(goodResult.CheckResults);

        var badResult = await service.VerifyLaneAsync(run.RunId, "bad", Ct);
        Assert.Equal(CoordinatorLaneState.ScopeViolated, badResult.State);
        Assert.NotNull(badResult.ScopeAudit);
        Assert.Equal(["README.md"], badResult.ScopeAudit.OutOfScopeFiles);
        Assert.DoesNotContain(checkInvocations, static entry => entry.StartsWith("lane-bad:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Verify_lane_detects_dirty_worktree_and_rename_out_of_forbidden_path()
    {
        var baseCommit = InitRepo();
        var git = CreateGitService();

        var dirtyWt = AddWorktree("lane-dirty", "feat/dirty", baseCommit);
        File.WriteAllText(Path.Combine(dirtyWt, "src", "app.txt"), "uncommitted\n");

        var renameWt = AddWorktree("lane-rename", "feat/rename", baseCommit);
        Git(renameWt, "mv", "secret/key.txt", "src/key.txt");
        CommitAll(renameWt, "moved forbidden file");

        var service = new CoordinatorService(git, _paths, checkRunner: new FakeCheckRunner((_, s) =>
            new LaneCheckResult(s.Name, s.Command, 0, 1, "ok", Passed: true)));
        var run = service.RegisterRun(_repo, "main", baseCommit, "Guards");
        service.RegisterLane(run.RunId, "dirty", dirtyWt, "feat/dirty", new LaneBrief
        {
            Goal = "Clean only",
            BaseCommit = baseCommit,
            AllowedPaths = ["src/**"],
            RequireCleanWorkingTree = true,
        });
        service.RegisterLane(run.RunId, "rename", renameWt, "feat/rename", new LaneBrief
        {
            Goal = "No secret moves",
            BaseCommit = baseCommit,
            AllowedPaths = ["src/**"],
            ForbiddenPaths = ["secret/**"],
        });

        var dirtyResult = await service.VerifyLaneAsync(run.RunId, "dirty", Ct);
        Assert.Equal(CoordinatorLaneState.ScopeViolated, dirtyResult.State);
        Assert.Contains("uncommitted", dirtyResult.Summary, StringComparison.OrdinalIgnoreCase);

        var renameResult = await service.VerifyLaneAsync(run.RunId, "rename", Ct);
        Assert.Equal(CoordinatorLaneState.ScopeViolated, renameResult.State);
        Assert.Contains("secret/key.txt", renameResult.ScopeAudit!.ForbiddenHits);
    }

    [Fact]
    public async Task Verify_lane_records_check_failure_and_timeout()
    {
        var baseCommit = InitRepo();
        var git = CreateGitService();

        var wt = AddWorktree("lane-check", "feat/check", baseCommit);
        File.WriteAllText(Path.Combine(wt, "src", "app.txt"), "changed\n");
        CommitAll(wt, "change app");

        var service = new CoordinatorService(git, _paths);
        var run = service.RegisterRun(_repo, "main", baseCommit, "Checks");
        service.RegisterLane(run.RunId, "fail", wt, "feat/check", new LaneBrief
        {
            Goal = "Failing check",
            BaseCommit = baseCommit,
            AllowedPaths = ["src/**"],
            Checks =
            [
                new LaneCheckSpec("fail-fast", OperatingSystem.IsWindows() ? "exit /b 3" : "echo boom >&2 && exit 3"),
            ],
        });

        var failed = await service.VerifyLaneAsync(run.RunId, "fail", Ct);
        Assert.Equal(CoordinatorLaneState.CheckFailed, failed.State);
        var check = Assert.Single(failed.CheckResults);
        Assert.False(check.Passed);
        Assert.Equal(3, check.ExitCode);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Contains("boom", check.Summary, StringComparison.Ordinal);
        }

        if (!OperatingSystem.IsWindows())
        {
            service.RegisterLane(run.RunId, "timeout", wt, "feat/check", new LaneBrief
            {
                Goal = "Timeout check",
                BaseCommit = baseCommit,
                AllowedPaths = ["src/**"],
                Checks = [new LaneCheckSpec("slow", "sleep 5", TimeoutSeconds: 1)],
            });

            var timedOut = await service.VerifyLaneAsync(run.RunId, "timeout", Ct);
            Assert.Equal(CoordinatorLaneState.CheckFailed, timedOut.State);
            Assert.True(Assert.Single(timedOut.CheckResults).TimedOut);
        }
    }

    [Fact]
    public async Task Verify_integration_succeeds_without_mutating_target_branch_and_cleans_temp_artifacts()
    {
        var baseCommit = InitRepo();
        var git = CreateGitService();

        var wtA = AddWorktree("lane-a", "feat/a", baseCommit);
        File.WriteAllText(Path.Combine(wtA, "src", "a.txt"), "lane a\n");
        CommitAll(wtA, "add a");

        var wtB = AddWorktree("lane-b", "feat/b", baseCommit);
        File.WriteAllText(Path.Combine(wtB, "src", "b.txt"), "lane b\n");
        CommitAll(wtB, "add b");

        var service = new CoordinatorService(git, _paths, checkRunner: new FakeCheckRunner((cwd, spec) =>
        {
            var bothPresent = File.Exists(Path.Combine(cwd, "src", "a.txt")) && File.Exists(Path.Combine(cwd, "src", "b.txt"));
            return new LaneCheckResult(spec.Name, spec.Command, bothPresent ? 0 : 1, 10, bothPresent ? "both present" : "missing", bothPresent);
        }));

        var run = service.RegisterRun(_repo, "main", baseCommit, "Integrate A+B");
        service.RegisterLane(run.RunId, "a", wtA, "feat/a", new LaneBrief { Goal = "A", BaseCommit = baseCommit, AllowedPaths = ["src/**"] });
        service.RegisterLane(run.RunId, "b", wtB, "feat/b", new LaneBrief { Goal = "B", BaseCommit = baseCommit, AllowedPaths = ["src/**"] });

        Assert.Equal(CoordinatorLaneState.Passed, (await service.VerifyLaneAsync(run.RunId, "a", Ct)).State);
        Assert.Equal(CoordinatorLaneState.Passed, (await service.VerifyLaneAsync(run.RunId, "b", Ct)).State);

        var result = await service.VerifyIntegrationAsync(
            run.RunId,
            ["a", "b"],
            "main",
            [new LaneCheckSpec("e2e", "check-both")],
            Ct);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(["a", "b"], result.MergedLaneIds);
        Assert.Empty(result.ConflictedPaths);
        Assert.NotNull(result.VerifiedAt);
        Assert.Equal(CoordinatorLaneState.Verified, service.GetRun(run.RunId)!.Lanes[0].State);
        Assert.Equal(CoordinatorLaneState.Verified, service.GetRun(run.RunId)!.Lanes[1].State);

        // Target branch MUST remain at baseCommit and temp branch/worktree MUST be cleaned up.
        Assert.Equal(baseCommit, Git(_repo, "rev-parse", "main"));
        var branches = Git(_repo, "branch", "--list", "coordinator/*");
        Assert.True(string.IsNullOrWhiteSpace(branches), $"Unexpected temp branch left behind: {branches}");
    }

    [Fact]
    public async Task Verify_integration_reports_conflicts_and_e2e_failure_and_blocks_violated_lanes()
    {
        var baseCommit = InitRepo();
        var git = CreateGitService();

        var wtA = AddWorktree("lane-c1", "feat/c1", baseCommit);
        File.WriteAllText(Path.Combine(wtA, "src", "app.txt"), "version A\n");
        CommitAll(wtA, "c1");

        var wtB = AddWorktree("lane-c2", "feat/c2", baseCommit);
        File.WriteAllText(Path.Combine(wtB, "src", "app.txt"), "version B\n");
        CommitAll(wtB, "c2");

        var wtBad = AddWorktree("lane-violated", "feat/violated", baseCommit);
        File.WriteAllText(Path.Combine(wtBad, "README.md"), "forbidden\n");
        CommitAll(wtBad, "violated");

        var e2eShouldFail = true;
        var service = new CoordinatorService(git, _paths, checkRunner: new FakeCheckRunner((_, spec) =>
            new LaneCheckResult(spec.Name, spec.Command, e2eShouldFail ? 1 : 0, 5, e2eShouldFail ? "e2e red" : "ok", !e2eShouldFail)));

        var run = service.RegisterRun(_repo, "main", baseCommit, "Conflicts");
        service.RegisterLane(run.RunId, "c1", wtA, "feat/c1", new LaneBrief { Goal = "C1", BaseCommit = baseCommit, AllowedPaths = ["src/**"] });
        service.RegisterLane(run.RunId, "c2", wtB, "feat/c2", new LaneBrief { Goal = "C2", BaseCommit = baseCommit, AllowedPaths = ["src/**"] });
        service.RegisterLane(run.RunId, "bad", wtBad, "feat/violated", new LaneBrief { Goal = "Bad", BaseCommit = baseCommit, AllowedPaths = ["src/**"] });

        Assert.Equal(CoordinatorLaneState.Passed, (await service.VerifyLaneAsync(run.RunId, "c1", Ct)).State);
        Assert.Equal(CoordinatorLaneState.Passed, (await service.VerifyLaneAsync(run.RunId, "c2", Ct)).State);
        Assert.Equal(CoordinatorLaneState.ScopeViolated, (await service.VerifyLaneAsync(run.RunId, "bad", Ct)).State);

        var blocked = await service.VerifyIntegrationAsync(run.RunId, ["bad"], "main", cancellationToken: Ct);
        Assert.False(blocked.Succeeded);
        Assert.Contains("ScopeViolated", blocked.Error, StringComparison.Ordinal);

        var conflict = await service.VerifyIntegrationAsync(run.RunId, ["c1", "c2"], "main", cancellationToken: Ct);
        Assert.False(conflict.Succeeded);
        Assert.Contains("src/app.txt", conflict.ConflictedPaths);
        Assert.Equal(CoordinatorLaneState.Conflict, service.GetRun(run.RunId)!.Lanes[0].State);
        Assert.Equal(baseCommit, Git(_repo, "rev-parse", "main"));

        // Re-verify c1 alone and fail the integration check.
        Assert.Equal(CoordinatorLaneState.Passed, (await service.VerifyLaneAsync(run.RunId, "c1", Ct)).State);
        var e2eFail = await service.VerifyIntegrationAsync(
            run.RunId,
            ["c1"],
            "main",
            [new LaneCheckSpec("e2e", "fail")],
            Ct);
        Assert.False(e2eFail.Succeeded);
        Assert.Equal(CoordinatorLaneState.IntegrationFailed, service.GetRun(run.RunId)!.Lanes[0].State);
        Assert.Equal(baseCommit, Git(_repo, "rev-parse", "main"));
        Assert.True(string.IsNullOrWhiteSpace(Git(_repo, "branch", "--list", "coordinator/*")));
    }

    [Fact]
    public void Collab_panel_renders_verification_badges_and_scope_summary()
    {
        using var session = AwTestApp.Fresh();
        var (verifiedLabel, verifiedKind) = AwCollabVerificationBadge.FromLaneState(CoordinatorLaneState.Verified);
        var (violatedLabel, violatedKind) = AwCollabVerificationBadge.FromLaneState(CoordinatorLaneState.ScopeViolated);

        var state = new AwCollabPanelState { ActiveTaskCount = 2 };
        state.Batches.Add(new AwCollabBatchRow(
            BatchId: "b-1",
            Title: "Wave 1",
            StateLabel: "Running",
            ProgressText: "1/2 settled",
            JoinPolicyText: "all",
            VerificationStatusLabel: verifiedLabel,
            VerificationBadgeKind: verifiedKind,
            Members:
            [
                new AwCollabTaskRow(
                    TaskId: "t-1",
                    Title: "Lane A",
                    AgentId: "codex",
                    StatusLabel: "Completed",
                    VerificationStatusLabel: verifiedLabel,
                    VerificationBadgeKind: verifiedKind),
                new AwCollabTaskRow(
                    TaskId: "t-2",
                    Title: "Lane B",
                    AgentId: "claude",
                    StatusLabel: "Completed",
                    VerificationStatusLabel: violatedLabel,
                    VerificationBadgeKind: violatedKind,
                    VerificationSummary: "Out of scope: README.md"),
            ]));

        var view = new AwCollabPanelView { State = state };
        using var mounted = session.MountNode(view, new Size(360, 720));
        session.PumpFrames(2);

        var batchBadge = FindBySlot(mounted.Root.RootElement, "collab-batch-verification-badge");
        Assert.NotNull(batchBadge);
        Assert.Contains("ok", batchBadge.GetAttribute("class") ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains(verifiedLabel, batchBadge.TextContent ?? string.Empty, StringComparison.Ordinal);

        var taskBadges = FindAllBySlot(mounted.Root.RootElement, "collab-task-verification-badge");
        Assert.Equal(2, taskBadges.Count);
        Assert.Contains("ok", taskBadges[0].GetAttribute("class") ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("error", taskBadges[1].GetAttribute("class") ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains(violatedLabel, taskBadges[1].TextContent ?? string.Empty, StringComparison.Ordinal);

        var summary = FindBySlot(mounted.Root.RootElement, "collab-task-verification-summary");
        Assert.NotNull(summary);
        Assert.Contains("Out of scope: README.md", summary.TextContent ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public void FanOutDispatchDialog_guardrails_section_starts_collapsed_and_emits_parsed_constraints()
    {
        using var session = AwTestApp.Fresh();
        AwFanOutDispatchResult? submitted = null;

        var dialog = new AwFanOutDispatchDialogView
        {
            Request = new AwFanOutDispatchRequest(
                Agents:
                [
                    new AwFanOutAgentOption("claude", "Claude Code", Preselected: true),
                ],
                DefaultCreateWorktrees: true,
                ProjectName: "Octopus"),
            OnSubmit = r => submitted = r,
        };

        using var mounted = session.MountNode(dialog, new Size(580, 720));
        session.PumpFrames(2);

        // Collapsed by default: no constraint inputs rendered.
        Assert.NotNull(FindByAttr(mounted.Root.RootElement, "data-dialog-toggle", "fanout-guardrails"));
        Assert.Null(FindByAttr(mounted.Root.RootElement, "data-dialog-input", "fanout-allowed-paths"));

        // Expand and fill multiline constraints.
        dialog.SetGuardrailsExpanded(true);
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(mounted.Root.RootElement, "data-dialog-input", "fanout-allowed-paths"));
        Assert.NotNull(FindByAttr(mounted.Root.RootElement, "data-dialog-input", "fanout-forbidden-paths"));
        Assert.NotNull(FindByAttr(mounted.Root.RootElement, "data-dialog-input", "fanout-checks"));

        dialog.SetPrompt("Implement feature safely");
        dialog.SetAllowedPaths("  src/feature/** \n\n tests/feature/*.cs  ");
        dialog.SetForbiddenPaths("src/generated/**");
        dialog.SetChecks("dotnet build\n  dotnet test  ");

        Assert.True(dialog.TrySubmit());
        Assert.NotNull(submitted);
        Assert.Equal(["src/feature/**", "tests/feature/*.cs"], submitted.AllowedPaths);
        Assert.Equal(["src/generated/**"], submitted.ForbiddenPaths);
        Assert.Equal(["dotnet build", "dotnet test"], submitted.Checks);
    }

    [Fact]
    public void FanOut_coordinator_registration_is_strictly_opt_in()
    {
        Assert.False(AwWorkbenchRuntime.ShouldRegisterCoordinatorRun(null));
        Assert.False(AwWorkbenchRuntime.ShouldRegisterCoordinatorRun(new AwFanOutDispatchResult("plain", ["claude"], CreateWorktrees: true)));
        Assert.False(AwWorkbenchRuntime.ShouldRegisterCoordinatorRun(new AwFanOutDispatchResult("plain", ["claude"], CreateWorktrees: true, AllowedPaths: [], ForbiddenPaths: [], Checks: [])));
        Assert.False(AwWorkbenchRuntime.ShouldRegisterCoordinatorRun(new AwFanOutDispatchResult("no-wt", ["claude"], CreateWorktrees: false, AllowedPaths: ["src/**"])));
        Assert.True(AwWorkbenchRuntime.ShouldRegisterCoordinatorRun(new AwFanOutDispatchResult("scoped", ["claude"], CreateWorktrees: true, AllowedPaths: ["src/**"])));
        Assert.True(AwWorkbenchRuntime.ShouldRegisterCoordinatorRun(new AwFanOutDispatchResult("forbid", ["claude"], CreateWorktrees: true, ForbiddenPaths: ["secret/**"])));
        Assert.True(AwWorkbenchRuntime.ShouldRegisterCoordinatorRun(new AwFanOutDispatchResult("checked", ["claude"], CreateWorktrees: true, Checks: ["dotnet test"])));
    }

    [Fact]
    public void Collab_panel_renders_verify_and_trial_merge_buttons_and_invokes_callbacks()
    {
        using var session = AwTestApp.Fresh();
        AwCollabTaskRow? verifiedTask = null;
        AwCollabBatchRow? integratedBatch = null;

        var state = new AwCollabPanelState { ActiveTaskCount = 1 };
        state.Batches.Add(new AwCollabBatchRow(
            BatchId: "coord:run-1",
            Title: "Feature Wave",
            StateLabel: "main",
            ProgressText: "1/1",
            JoinPolicyText: "guardrails",
            CoordinatorRunId: "run-1",
            CanVerifyIntegration: true,
            IntegrableLaneIds: ["lane-1"],
            Members:
            [
                new AwCollabTaskRow(
                    TaskId: "t-1",
                    Title: "Lane 1",
                    AgentId: "codex",
                    StatusLabel: "Completed",
                    CanFocus: false,
                    CoordinatorRunId: "run-1",
                    CoordinatorLaneId: "lane-1",
                    CanVerifyLane: true),
            ]));

        var view = new AwCollabPanelView
        {
            State = state,
            OnVerifyLane = row => verifiedTask = row,
            OnVerifyIntegration = batch => integratedBatch = batch,
        };

        using var mounted = session.MountNode(view, new Size(360, 720));
        session.PumpFrames(2);

        var verifyBtn = FindBySlot(mounted.Root.RootElement, "collab-verify-lane-btn");
        var integrateBtn = FindBySlot(mounted.Root.RootElement, "collab-verify-integration-btn");
        Assert.NotNull(verifyBtn);
        Assert.NotNull(integrateBtn);

        view.OnVerifyLane?.Invoke(state.Batches[0].Members[0]);
        view.OnVerifyIntegration?.Invoke(state.Batches[0]);
        Assert.Equal("lane-1", verifiedTask?.CoordinatorLaneId);
        Assert.Equal("run-1", integratedBatch?.CoordinatorRunId);
    }

    private GitService CreateGitService() =>
        new(new ProcessRunner(), _locator, new PathEnvironment());

    private string InitRepo()
    {
        Assert.SkipWhen(_gitExe is null, "git is not installed");
        Directory.CreateDirectory(Path.Combine(_repo, "src"));
        Directory.CreateDirectory(Path.Combine(_repo, "secret"));
        File.WriteAllText(Path.Combine(_repo, "README.md"), "root\n");
        File.WriteAllText(Path.Combine(_repo, "src", "app.txt"), "base\n");
        File.WriteAllText(Path.Combine(_repo, "secret", "key.txt"), "secret\n");
        Git(_repo, "init", "-q", "-b", "main");
        Git(_repo, "add", ".");
        Git(_repo, "commit", "-q", "-m", "initial");
        return Git(_repo, "rev-parse", "HEAD");
    }

    private string AddWorktree(string folderName, string branch, string baseCommit)
    {
        var path = Path.Combine(_worktreesRoot, folderName);
        Git(_repo, "worktree", "add", "-q", "-b", branch, path, baseCommit);
        return path;
    }

    private void CommitAll(string directory, string message)
    {
        Git(directory, "add", "-A");
        Git(directory, "commit", "-q", "-m", message);
    }

    private string Git(string directory, params string[] args)
    {
        string[] settings =
        [
            "-C", directory, "-c", "commit.gpgsign=false", "-c", "core.hooksPath=/dev/null",
            "-c", "user.name=Tester", "-c", "user.email=t@example.com",
        ];
        var result = new ProcessRunner().RunAsync(_gitExe!, [.. settings, .. args], cancellationToken: Ct).GetAwaiter().GetResult();
        Assert.True(result.Succeeded, result.StandardError);
        return result.StandardOutput.Trim();
    }

    private static Element? FindByAttr(Element root, string attr, string value)
    {
        if (string.Equals(root.GetAttribute(attr), value, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindByAttr(child, attr, value) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static Element? FindBySlot(Element root, string slot)
    {
        if (string.Equals(root.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindBySlot(child, slot) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static List<Element> FindAllBySlot(Element root, string slot)
    {
        var results = new List<Element>();
        CollectBySlot(root, slot, results);
        return results;
    }

    private static void CollectBySlot(Element root, string slot, List<Element> results)
    {
        if (string.Equals(root.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            results.Add(root);
        }

        foreach (var child in root.Children)
        {
            CollectBySlot(child, slot, results);
        }
    }

    private sealed class FakeCheckRunner(Func<string, LaneCheckSpec, LaneCheckResult> run) : ICoordinatorCheckRunner
    {
        public Task<LaneCheckResult> RunAsync(string workingDirectory, LaneCheckSpec spec, CancellationToken cancellationToken = default) =>
            Task.FromResult(run(workingDirectory, spec));
    }

    private sealed class PathEnvironment : ILoginEnvironment
    {
        public Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(
                new Dictionary<string, string> { ["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? string.Empty });
    }

    private sealed class TestExecutableLocator : IExecutableLocator
    {
        public IReadOnlyList<string> FindAll(string name, string? searchPath)
        {
            var results = new List<string>();
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(searchPath))
            {
                return results;
            }

            string[] extensions = OperatingSystem.IsWindows() ? [".exe", ".cmd", ".bat", ""] : [""];
            foreach (var dir in searchPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                foreach (var ext in extensions)
                {
                    var candidate = Path.Combine(dir, name + ext);
                    if (File.Exists(candidate))
                    {
                        results.Add(candidate);
                    }
                }
            }

            return results;
        }
    }
}
