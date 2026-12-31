using System.Text.RegularExpressions;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui.Live;
using Octopus.App.Collab;
using Octopus.App.Dialogs;
using Octopus.App.Explorer;
using Octopus.App.Localization;
using Octopus.App.Runtime;
using Octopus.Core.Agents;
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
    public void Coordinator_ledger_is_decoupled_from_collab_state_reconciles_interrupted_lanes_and_preserves_corrupt_file()
    {
        var collabStore = new CollabLedgerStore(_paths);
        var collabDir = Path.Combine(_paths.DataDirectory, "collab");
        Directory.CreateDirectory(collabDir);
        var legacyDoc = new CollabLedgerDocument
        {
            EventSeq = 42,
            Batches = [new CollabBatchDocument { BatchId = "b-legacy", Caller = "lead", Title = "Legacy", State = "sealed" }],
        };
        Assert.True(collabStore.TrySave(legacyDoc));

        var git = CreateGitService();
        var service = new CoordinatorService(git, _paths);
        var run = service.RegisterRun(_repo, "main", "deadbeef", "Wave 1", batchId: "b-legacy", runId: "run-1");
        service.RegisterLane(run.RunId, "lane-a", _repo, "feat/a", new LaneBrief { Goal = "A", BaseCommit = "deadbeef" });

        // Saving collab state.json (as HeadlessCollabHandler does) must NEVER wipe coordinator.json.
        Assert.True(collabStore.TrySave(new CollabLedgerDocument
        {
            EventSeq = 43,
            Batches = [new CollabBatchDocument { BatchId = "b-legacy", Caller = "lead", Title = "Legacy", State = "settled" }],
        }));

        var coordStore = new CoordinatorLedgerStore(_paths);
        var loadedCoord = coordStore.TryLoad();
        Assert.Equal(CoordinatorLedgerLoadStatus.Loaded, loadedCoord.Status);
        Assert.NotNull(loadedCoord.Document);
        var persistedRun = Assert.Single(loadedCoord.Document.Runs);
        Assert.Equal("run-1", persistedRun.RunId);

        // Simulate a crash while Checking by rewriting persisted lane state directly in coordinator.json.
        persistedRun.Lanes[0].State = "checking";
        Assert.True(coordStore.TrySave(loadedCoord.Document));

        var reloaded = new CoordinatorService(git, _paths);
        var afterRestart = reloaded.GetRun("run-1");
        Assert.NotNull(afterRestart);
        Assert.Equal(CoordinatorLaneState.Failed, afterRestart.Lanes[0].State);
        Assert.Contains("Interrupted", afterRestart.Lanes[0].Summary, StringComparison.Ordinal);

        // Collab state.json must remain intact and independent.
        var collabAfter = collabStore.TryLoad();
        Assert.NotNull(collabAfter);
        Assert.Equal(43, collabAfter.EventSeq);
        Assert.Equal("settled", Assert.Single(collabAfter.Batches).State);

        // Corrupted coordinator.json must NOT be silently overwritten when a new service starts up and writes.
        var coordFile = Path.Combine(collabDir, "coordinator.json");
        var corruptPayload = "{ not valid json !!!";
        File.WriteAllText(coordFile, corruptPayload);

        var corruptService = new CoordinatorService(git, _paths);
        Assert.Empty(corruptService.ListRuns());
        _ = corruptService.RegisterRun(_repo, "main", "deadbeef", "Should not clobber", runId: "run-2");
        Assert.Equal(corruptPayload, File.ReadAllText(coordFile));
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

        var wtC = AddWorktree("lane-c3", "feat/c3", baseCommit);
        File.WriteAllText(Path.Combine(wtC, "src", "untouched.txt"), "version C\n");
        CommitAll(wtC, "c3");

        var wtBad = AddWorktree("lane-violated", "feat/violated", baseCommit);
        File.WriteAllText(Path.Combine(wtBad, "README.md"), "forbidden\n");
        CommitAll(wtBad, "violated");

        var e2eShouldFail = true;
        var service = new CoordinatorService(git, _paths, checkRunner: new FakeCheckRunner((_, spec) =>
            new LaneCheckResult(spec.Name, spec.Command, e2eShouldFail ? 1 : 0, 5, e2eShouldFail ? "e2e red" : "ok", !e2eShouldFail)));

        var run = service.RegisterRun(_repo, "main", baseCommit, "Conflicts");
        service.RegisterLane(run.RunId, "c1", wtA, "feat/c1", new LaneBrief { Goal = "C1", BaseCommit = baseCommit, AllowedPaths = ["src/**"] });
        service.RegisterLane(run.RunId, "c2", wtB, "feat/c2", new LaneBrief { Goal = "C2", BaseCommit = baseCommit, AllowedPaths = ["src/**"] });
        service.RegisterLane(run.RunId, "c3", wtC, "feat/c3", new LaneBrief { Goal = "C3", BaseCommit = baseCommit, AllowedPaths = ["src/**"] });
        service.RegisterLane(run.RunId, "bad", wtBad, "feat/violated", new LaneBrief { Goal = "Bad", BaseCommit = baseCommit, AllowedPaths = ["src/**"] });

        Assert.Equal(CoordinatorLaneState.Passed, (await service.VerifyLaneAsync(run.RunId, "c1", Ct)).State);
        Assert.Equal(CoordinatorLaneState.Passed, (await service.VerifyLaneAsync(run.RunId, "c2", Ct)).State);
        Assert.Equal(CoordinatorLaneState.Passed, (await service.VerifyLaneAsync(run.RunId, "c3", Ct)).State);
        Assert.Equal(CoordinatorLaneState.ScopeViolated, (await service.VerifyLaneAsync(run.RunId, "bad", Ct)).State);

        var blocked = await service.VerifyIntegrationAsync(run.RunId, ["bad"], "main", cancellationToken: Ct);
        Assert.False(blocked.Succeeded);
        Assert.Contains("ScopeViolated", blocked.Error, StringComparison.Ordinal);

        // Include duplicate lane id ("c1") and untouched trailing lane ("c3"):
        // only the conflicting lane ("c2") should transition to Conflict.
        var conflict = await service.VerifyIntegrationAsync(run.RunId, ["c1", "c1", "c2", "c3"], "main", cancellationToken: Ct);
        Assert.False(conflict.Succeeded);
        Assert.Contains("src/app.txt", conflict.ConflictedPaths);
        var afterConflict = service.GetRun(run.RunId);
        Assert.NotNull(afterConflict);
        Assert.Equal(CoordinatorLaneState.Passed, afterConflict.Lanes.Single(l => l.LaneId == "c1").State);
        Assert.Equal(CoordinatorLaneState.Conflict, afterConflict.Lanes.Single(l => l.LaneId == "c2").State);
        Assert.Equal(CoordinatorLaneState.Passed, afterConflict.Lanes.Single(l => l.LaneId == "c3").State);
        Assert.Equal(baseCommit, Git(_repo, "rev-parse", "main"));

        // Verify c1 alone and fail the integration check.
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
    public async Task Verify_integration_blocks_toctou_branch_drift_after_lane_verification()
    {
        var baseCommit = InitRepo();
        var git = CreateGitService();

        var wt = AddWorktree("lane-drift", "feat/drift", baseCommit);
        File.WriteAllText(Path.Combine(wt, "src", "safe.txt"), "safe\n");
        CommitAll(wt, "safe change");

        var service = new CoordinatorService(git, _paths, checkRunner: new FakeCheckRunner((_, s) =>
            new LaneCheckResult(s.Name, s.Command, 0, 1, "ok", Passed: true)));
        var run = service.RegisterRun(_repo, "main", baseCommit, "TOCTOU");
        service.RegisterLane(run.RunId, "drift", wt, "feat/drift", new LaneBrief
        {
            Goal = "Only src",
            BaseCommit = baseCommit,
            AllowedPaths = ["src/**"],
        });

        var verified = await service.VerifyLaneAsync(run.RunId, "drift", Ct);
        Assert.Equal(CoordinatorLaneState.Passed, verified.State);
        Assert.False(string.IsNullOrWhiteSpace(verified.VerifiedHeadCommit));

        // After verification succeeds, commit an unaudited out-of-scope file onto the same branch.
        File.WriteAllText(Path.Combine(wt, "README.md"), "sneaky drift\n");
        CommitAll(wt, "unaudited commit");

        var integration = await service.VerifyIntegrationAsync(run.RunId, ["drift"], "main", cancellationToken: Ct);
        Assert.False(integration.Succeeded);
        Assert.Contains("moved after verification", integration.Error, StringComparison.OrdinalIgnoreCase);

        var afterDrift = service.GetRun(run.RunId);
        Assert.NotNull(afterDrift);
        Assert.Equal(CoordinatorLaneState.ScopeViolated, afterDrift.Lanes[0].State);
        Assert.Null(afterDrift.Lanes[0].VerifiedHeadCommit);
        Assert.Equal(baseCommit, Git(_repo, "rev-parse", "main"));
        Assert.True(string.IsNullOrWhiteSpace(Git(_repo, "branch", "--list", "coordinator/*")));
    }

    [Fact]
    public async Task Verify_lane_and_integration_recover_cleanly_on_cancel_exception_and_concurrent_reentry()
    {
        var baseCommit = InitRepo();
        var git = CreateGitService();

        var wt = AddWorktree("lane-recover", "feat/recover", baseCommit);
        File.WriteAllText(Path.Combine(wt, "src", "recover.txt"), "ok\n");
        CommitAll(wt, "recover");

        // 1. Concurrent re-entry rejected while Checking; snapshots remain immutable.
        var enteredCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gatedService = new CoordinatorService(git, _paths, checkRunner: new AsyncCheckRunner(async (_, spec, ct) =>
        {
            enteredCheck.TrySetResult();
            await releaseCheck.Task.WaitAsync(ct).ConfigureAwait(false);
            return new LaneCheckResult(spec.Name, spec.Command, 0, 1, "ok", Passed: true);
        }));
        var run = gatedService.RegisterRun(_repo, "main", baseCommit, "Recovery");
        gatedService.RegisterLane(run.RunId, "r1", wt, "feat/recover", new LaneBrief
        {
            Goal = "Check",
            BaseCommit = baseCommit,
            AllowedPaths = ["src/**"],
            Checks = [new LaneCheckSpec("gate", "noop")],
        });

        var firstVerifyTask = gatedService.VerifyLaneAsync(run.RunId, "r1", Ct);
        await enteredCheck.Task.WaitAsync(Ct);

        // Concurrent re-entry on same lane must throw InvalidOperationException.
        await Assert.ThrowsAsync<InvalidOperationException>(() => gatedService.VerifyLaneAsync(run.RunId, "r1", Ct));

        // Mutating returned snapshot must NOT mutate internal state.
        var snapshot = gatedService.GetRun(run.RunId);
        Assert.NotNull(snapshot);
        Assert.Equal(CoordinatorLaneState.Checking, snapshot.Lanes[0].State);
        snapshot.Lanes.Clear();
        Assert.Single(gatedService.GetRun(run.RunId)!.Lanes);

        releaseCheck.TrySetResult();
        var passed = await firstVerifyTask;
        Assert.Equal(CoordinatorLaneState.Passed, passed.State);

        // 2. Cancellation during VerifyLaneAsync transitions cleanly to Cancelled (never stuck in Checking).
        using var cancelCts = new CancellationTokenSource();
        var cancelService = new CoordinatorService(git, _paths, checkRunner: new AsyncCheckRunner(async (_, _, ct) =>
        {
            cancelCts.Cancel();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            throw new InvalidOperationException("Unreachable");
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelService.VerifyLaneAsync(run.RunId, "r1", cancelCts.Token));
        Assert.Equal(CoordinatorLaneState.Cancelled, cancelService.GetRun(run.RunId)!.Lanes[0].State);

        // 3. Unexpected exception during VerifyLaneAsync transitions cleanly to Failed (never stuck in Checking).
        var throwingService = new CoordinatorService(git, _paths, checkRunner: new FakeCheckRunner((_, _) =>
            throw new RegexMatchTimeoutException("input", "pattern", TimeSpan.FromMilliseconds(200))));
        await Assert.ThrowsAsync<RegexMatchTimeoutException>(() => throwingService.VerifyLaneAsync(run.RunId, "r1", Ct));
        Assert.Equal(CoordinatorLaneState.Failed, throwingService.GetRun(run.RunId)!.Lanes[0].State);

        // 4. Cancellation and unexpected exception during VerifyIntegrationAsync recover state and clean up temp branch.
        var passService = new CoordinatorService(git, _paths, checkRunner: new FakeCheckRunner((_, s) =>
            new LaneCheckResult(s.Name, s.Command, 0, 1, "ok", Passed: true)));
        Assert.Equal(CoordinatorLaneState.Passed, (await passService.VerifyLaneAsync(run.RunId, "r1", Ct)).State);

        using var intCancelCts = new CancellationTokenSource();
        var cancelIntService = new CoordinatorService(git, _paths, checkRunner: new AsyncCheckRunner(async (_, _, ct) =>
        {
            intCancelCts.Cancel();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            throw new InvalidOperationException("Unreachable");
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelIntService.VerifyIntegrationAsync(
            run.RunId,
            ["r1"],
            "main",
            [new LaneCheckSpec("cancel-e2e", "noop")],
            intCancelCts.Token));
        Assert.Equal(CoordinatorLaneState.Passed, cancelIntService.GetRun(run.RunId)!.Lanes[0].State);
        Assert.True(string.IsNullOrWhiteSpace(Git(_repo, "branch", "--list", "coordinator/*")));

        var throwIntService = new CoordinatorService(git, _paths, checkRunner: new FakeCheckRunner((_, _) =>
            throw new InvalidOperationException("boom integration")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => throwIntService.VerifyIntegrationAsync(
            run.RunId,
            ["r1"],
            "main",
            [new LaneCheckSpec("throw-e2e", "noop")],
            Ct));
        Assert.Equal(CoordinatorLaneState.IntegrationFailed, throwIntService.GetRun(run.RunId)!.Lanes[0].State);
        Assert.True(string.IsNullOrWhiteSpace(Git(_repo, "branch", "--list", "coordinator/*")));
    }

    [Fact]
    public async Task Scope_checker_hardens_traversal_trailing_slash_non_ascii_missing_worktree_and_regex_timeout()
    {
        // Path traversal escaping repo root fails closed even when AllowedPaths is empty.
        var emptyAllowed = new LaneBrief { Goal = "Escape guard", BaseCommit = "abc1234" };
        var escaped = LaneScopeChecker.EvaluatePaths(emptyAllowed, ["../outside.txt", "src/../../etc/passwd"]);
        Assert.False(escaped.Passed);
        Assert.Equal(2, escaped.OutOfScopeFiles.Count);
        Assert.NotNull(escaped.Error);

        // Internal .., ., // normalization and trailing slash directory patterns (src/feature/ -> src/feature/**).
        var dirBrief = new LaneBrief
        {
            Goal = "Directory patterns",
            BaseCommit = "abc1234",
            AllowedPaths = ["src/feature/"],
            ForbiddenPaths = ["src/feature/generated/"],
        };
        var dirPassed = LaneScopeChecker.EvaluatePaths(dirBrief, ["src//feature/./sub/../a.cs", "src/feature/nested/b.cs"]);
        Assert.True(dirPassed.Passed);

        var dirBypassAttempt = LaneScopeChecker.EvaluatePaths(dirBrief, ["src/feature/sub/../generated/x.cs"]);
        Assert.False(dirBypassAttempt.Passed);
        Assert.Equal(["src/feature/generated/x.cs"], dirBypassAttempt.ForbiddenHits);

        // RegexMatchTimeoutException must be caught and fail closed.
        var timeoutBrief = new LaneBrief
        {
            Goal = "Timeout guard",
            BaseCommit = "abc1234",
            AllowedPaths = ["*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*b"],
        };
        var timedOutAudit = LaneScopeChecker.EvaluatePaths(timeoutBrief, [new string('a', 64) + "c"]);
        Assert.False(timedOutAudit.Passed);
        Assert.Contains("timed out", timedOutAudit.Error, StringComparison.OrdinalIgnoreCase);

        // Missing worktree directory must fail closed instead of falling back to repositoryRoot.
        var baseCommit = InitRepo();
        var git = CreateGitService();
        var missingPath = Path.Combine(_paths.Root, "missing-worktree");
        var missingAudit = await LaneScopeChecker.CheckWorktreeAsync(
            git,
            _repo,
            missingPath,
            "HEAD",
            new LaneBrief { Goal = "Missing wt", BaseCommit = baseCommit, AllowedPaths = ["src/**"] },
            Ct);
        Assert.False(missingAudit.Passed);
        Assert.Contains("does not exist", missingAudit.Error, StringComparison.OrdinalIgnoreCase);

        // Non-ASCII (Chinese) filenames must not be C-quoted or bypass ForbiddenPaths / AllowedPaths.
        Git(_repo, "config", "core.quotepath", "true");
        var i18nWt = AddWorktree("lane-i18n", "feat/i18n", baseCommit);
        Directory.CreateDirectory(Path.Combine(i18nWt, "src", "功能"));
        Directory.CreateDirectory(Path.Combine(i18nWt, "src", "秘密"));
        File.WriteAllText(Path.Combine(i18nWt, "src", "功能", "实现.txt"), "ok\n");
        File.WriteAllText(Path.Combine(i18nWt, "src", "秘密", "密钥.txt"), "secret\n");
        CommitAll(i18nWt, "add non-ascii files");

        var i18nAudit = await LaneScopeChecker.CheckWorktreeAsync(
            git,
            _repo,
            i18nWt,
            "feat/i18n",
            new LaneBrief
            {
                Goal = "Chinese paths",
                BaseCommit = baseCommit,
                AllowedPaths = ["src/功能/"],
                ForbiddenPaths = ["src/秘密/"],
            },
            Ct);
        Assert.False(i18nAudit.Passed);
        Assert.Contains("src/功能/实现.txt", i18nAudit.ChangedFiles);
        Assert.Contains("src/秘密/密钥.txt", i18nAudit.ForbiddenHits);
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

        // Changing Request must reset guardrails expansion and input text.
        var nextRequest = new AwFanOutDispatchRequest(
            Agents: [new AwFanOutAgentOption("codex", "Codex", Preselected: true)],
            DefaultCreateWorktrees: true,
            ProjectName: "NextProject");
        var updatedDialog = new AwFanOutDispatchDialogView
        {
            Request = nextRequest,
            OnSubmit = r => submitted = r,
        };
        using var mountedUpdated = session.MountNode(updatedDialog, new Size(580, 720));
        session.PumpFrames(2);
        Assert.False(updatedDialog.GuardrailsExpanded);
        Assert.Null(FindByAttr(mountedUpdated.Root.RootElement, "data-dialog-input", "fanout-allowed-paths"));

        // Also verify in-place prop update on the same dialog instance via host re-render.
        dialog.SetGuardrailsExpanded(true);
        dialog.SetAllowedPaths("src/old/**");
        dialog.Request = nextRequest;
        // Re-opening with a new request through a wrapper component triggers AdoptProps + EnsureInitialized.
        var host = new DialogRequestHost(nextRequest);
        using var hostMounted = session.MountNode(host, new Size(580, 720));
        session.PumpFrames(2);
        Assert.NotNull(host.MountedDialog);
        host.MountedDialog.SetGuardrailsExpanded(true);
        host.MountedDialog.SetAllowedPaths("src/stale/**");
        host.MountedDialog.SetForbiddenPaths("secret/**");
        host.MountedDialog.SetChecks("echo stale");
        session.PumpFrames(2);
        Assert.True(host.MountedDialog.GuardrailsExpanded);

        host.SetRequest(new AwFanOutDispatchRequest(
            Agents: [new AwFanOutAgentOption("claude", "Claude Code", Preselected: true)],
            DefaultCreateWorktrees: true,
            ProjectName: "FreshProject"));
        session.PumpFrames(2);
        Assert.False(host.MountedDialog.GuardrailsExpanded);
        AwFanOutDispatchResult? freshSubmitted = null;
        host.MountedDialog.OnSubmit = r => freshSubmitted = r;
        host.MountedDialog.SetPrompt("Fresh prompt");
        Assert.True(host.MountedDialog.TrySubmit());
        Assert.NotNull(freshSubmitted);
        Assert.Null(freshSubmitted.AllowedPaths);
        Assert.Null(freshSubmitted.ForbiddenPaths);
        Assert.Null(freshSubmitted.Checks);
    }

    [Fact]
    public void Verification_badge_distinguishes_planned_running_cancelled_from_checking()
    {
        var checking = AwCollabVerificationBadge.FromLaneState(CoordinatorLaneState.Checking);
        var integrating = AwCollabVerificationBadge.FromLaneState(CoordinatorLaneState.IntegrationTesting);
        var planned = AwCollabVerificationBadge.FromLaneState(CoordinatorLaneState.Planned);
        var running = AwCollabVerificationBadge.FromLaneState(CoordinatorLaneState.Running);
        var cancelled = AwCollabVerificationBadge.FromLaneState(CoordinatorLaneState.Cancelled);

        Assert.Equal(AppLangResources.Get(AppLangResourceKind.CollabVerifyChecking), checking.Label);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.CollabVerifyChecking), integrating.Label);
        Assert.NotEqual(checking.Label, planned.Label);
        Assert.NotEqual(checking.Label, running.Label);
        Assert.NotEqual(checking.Label, cancelled.Label);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.CollabVerifyPending), planned.Label);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.CollabVerifyRunning), running.Label);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.CollabVerifyCancelled), cancelled.Label);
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

        Click(mounted, verifyBtn);
        Click(mounted, integrateBtn);
        Assert.Equal("lane-1", verifiedTask?.CoordinatorLaneId);
        Assert.Equal("run-1", integratedBatch?.CoordinatorRunId);
    }

    [Fact]
    public void Collab_panel_hides_merge_until_verified_and_invokes_diff_and_merge_callbacks()
    {
        using var session = AwTestApp.Fresh();
        AwCollabTaskRow? diffTask = null;
        AwCollabBatchRow? mergeBatch = null;

        var preVerifyState = new AwCollabPanelState { ActiveTaskCount = 1 };
        preVerifyState.Batches.Add(new AwCollabBatchRow(
            BatchId: "coord:run-1",
            Title: "Feature Wave",
            StateLabel: "main",
            ProgressText: "1/1",
            JoinPolicyText: "guardrails",
            CoordinatorRunId: "run-1",
            CanVerifyIntegration: true,
            IntegrableLaneIds: ["lane-1"],
            CanMergeVerified: false,
            PreferredWorkspaceId: null,
            Members:
            [
                new AwCollabTaskRow(
                    TaskId: "t-1",
                    Title: "Lane 1",
                    AgentId: "codex",
                    StatusLabel: "Passed",
                    CanFocus: false,
                    CoordinatorRunId: "run-1",
                    CoordinatorLaneId: "lane-1",
                    CanVerifyLane: true,
                    CanViewDiff: true),
            ]));

        using (var preMounted = session.MountNode(
            new AwCollabPanelView
            {
                State = preVerifyState,
                OnVerifyIntegration = _ => { },
                OnViewLaneDiff = row => diffTask = row,
                OnMergeVerifiedBatch = batch => mergeBatch = batch,
            },
            new Size(360, 720)))
        {
            session.PumpFrames(2);
            Assert.Null(FindBySlot(preMounted.Root.RootElement, "collab-merge-verified-btn"));
            var diffBtn = FindBySlot(preMounted.Root.RootElement, "collab-view-lane-diff-btn");
            Assert.NotNull(diffBtn);
            Click(preMounted, diffBtn);
            Assert.Equal("lane-1", diffTask?.CoordinatorLaneId);
        }

        var verifiedState = new AwCollabPanelState { ActiveTaskCount = 1 };
        verifiedState.Batches.Add(preVerifyState.Batches[0] with
        {
            CanMergeVerified = true,
            PreferredWorkspaceId = "ws-verified-42",
        });

        using var verifiedMounted = session.MountNode(
            new AwCollabPanelView
            {
                State = verifiedState,
                OnVerifyIntegration = _ => { },
                OnViewLaneDiff = row => diffTask = row,
                OnMergeVerifiedBatch = batch => mergeBatch = batch,
            },
            new Size(360, 720));
        session.PumpFrames(2);

        var mergeBtn = FindBySlot(verifiedMounted.Root.RootElement, "collab-merge-verified-btn");
        Assert.NotNull(mergeBtn);
        Click(verifiedMounted, mergeBtn);
        Assert.Equal("ws-verified-42", mergeBatch?.PreferredWorkspaceId);
    }

    [Fact]
    public async Task Verified_integration_enables_merge_with_preferred_workspace_and_opens_lane_diff()
    {
        var baseCommit = InitRepo();
        var wt = AddWorktree("lane-diff-merge", "feat/diff-merge", baseCommit);
        File.WriteAllText(Path.Combine(wt, "src", "app.txt"), "base\nupdated\n");
        File.WriteAllText(Path.Combine(wt, "src", "added.txt"), "brand new\n");
        CommitAll(wt, "modify and add");

        using var host = await LiveRuntimeTestHost.StartAsync(Ct);
        var project = host.Runtime.ProjectService.AddProject(_repo);
        project.Workspaces.Add(new Octopus.Core.Projects.ProjectWorkspace
        {
            Id = "ws-lane-1",
            Name = "feat/diff-merge",
            Path = wt,
            Branch = "feat/diff-merge",
        });

        var run = host.Runtime.Coordinator.RegisterRun(_repo, "main", baseCommit, "Diff & Merge");
        host.Runtime.Coordinator.RegisterLane(run.RunId, "lane-1", wt, "feat/diff-merge", new LaneBrief
        {
            Goal = "Modify app.txt and add added.txt",
            BaseCommit = baseCommit,
            AllowedPaths = ["src/**"],
        }, taskId: "task-dm");

        var verified = await host.Runtime.Coordinator.VerifyLaneAsync(run.RunId, "lane-1", Ct);
        Assert.Equal(CoordinatorLaneState.Passed, verified.State);

        host.Runtime.RefreshExplorerCollab();
        var preBatch = Assert.Single(host.Runtime.ExplorerState.Collab.Batches, b => b.CoordinatorRunId == run.RunId);
        Assert.True(preBatch.CanVerifyIntegration);
        Assert.False(preBatch.CanMergeVerified);
        Assert.Null(preBatch.PreferredWorkspaceId);
        var member = Assert.Single(preBatch.Members);
        Assert.True(member.CanViewDiff);

        var integration = await host.Runtime.VerifyCollabIntegrationAsync(preBatch, Ct);
        Assert.NotNull(integration);
        Assert.True(integration.Succeeded);

        var postBatch = Assert.Single(host.Runtime.ExplorerState.Collab.Batches, b => b.CoordinatorRunId == run.RunId);
        Assert.True(postBatch.CanMergeVerified);
        Assert.Equal("ws-lane-1", postBatch.PreferredWorkspaceId);

        var opened = await host.Runtime.OpenCollabLaneDiffAsync(member, Ct);
        Assert.Equal(2, opened);
    }

    [Fact]
    public async Task Review_verdict_parser_prompt_builder_persistence_and_reverify_clear()
    {
        var now = DateTimeOffset.Parse("2026-12-31T06:00:00Z");

        var approved = CoordinatorService.TryParseReviewVerdict(
            "claude",
            "VERDICT: APPROVE\nSUMMARY: Scoped change with matching tests.",
            now,
            "review-1");
        Assert.True(approved.Approved);
        Assert.Equal("Scoped change with matching tests.", approved.Summary);
        Assert.Equal("claude", approved.ReviewerAgentId);

        var changes = CoordinatorService.TryParseReviewVerdict(
            "codex",
            "**VERDICT:** CHANGES_REQUESTED\nSUMMARY: Missing edge case guard.",
            now);
        Assert.False(changes.Approved);

        // Plain format with markdown line prefixes.
        var markdownChanges = CoordinatorService.TryParseReviewVerdict(
            "codex",
            "VERDICT: CHANGES_REQUESTED\nSUMMARY: Missing edge case guard.",
            now);
        Assert.False(markdownChanges.Approved);
        Assert.Equal("Missing edge case guard.", markdownChanges.Summary);

        // Ambiguous or empty replies must fail closed (Approved = false).
        Assert.False(CoordinatorService.TryParseReviewVerdict("claude", "", now).Approved);
        Assert.False(CoordinatorService.TryParseReviewVerdict("claude", "Looks okay maybe?", now).Approved);

        var longSummary = CoordinatorService.TryParseReviewVerdict(
            "claude",
            "VERDICT: APPROVE\nSUMMARY: " + new string('x', 400),
            now);
        Assert.True(longSummary.Approved);
        Assert.True(longSummary.Summary.Length <= 240);

        var baseCommit = InitRepo();
        var wt = AddWorktree("lane-review-persist", "feat/review-persist", baseCommit);
        File.WriteAllText(Path.Combine(wt, "src", "r.txt"), "ok\n");
        CommitAll(wt, "review change");

        var git = CreateGitService();
        var service = new CoordinatorService(git, _paths, checkRunner: new FakeCheckRunner((_, s) =>
            new LaneCheckResult(s.Name, s.Command, 0, 1, "ok", Passed: true)));
        var run = service.RegisterRun(_repo, "main", baseCommit, "Review Persist");
        var lane = service.RegisterLane(run.RunId, "l1", wt, "feat/review-persist", new LaneBrief
        {
            Goal = "Add r.txt",
            BaseCommit = baseCommit,
            AllowedPaths = ["src/**"],
            ForbiddenPaths = ["secret/**"],
        });

        var prompt = CoordinatorService.BuildReviewPrompt(
            run,
            lane,
            new GitBranchDiffSummary(baseCommit, "feat/review-persist", 1, 0, 1, 0, [new GitBranchDiffFile("src/r.txt", GitChangeKind.Added, 1, 0)]),
            new string('+', 8000));
        Assert.Contains("VERDICT: APPROVE", prompt, StringComparison.Ordinal);
        Assert.Contains("src/r.txt", prompt, StringComparison.Ordinal);
        Assert.Contains("truncated", prompt, StringComparison.Ordinal);

        Assert.Equal(CoordinatorLaneState.Passed, (await service.VerifyLaneAsync(run.RunId, "l1", Ct)).State);
        service.RecordReviewVerdict(run.RunId, "l1", approved);

        // Reload from disk to confirm source-generated JSON round-trip.
        var reloaded = new CoordinatorService(git, _paths);
        var loadedLane = Assert.Single(reloaded.GetRun(run.RunId)!.Lanes);
        Assert.NotNull(loadedLane.ReviewVerdict);
        Assert.True(loadedLane.ReviewVerdict.Approved);
        Assert.Equal("Scoped change with matching tests.", loadedLane.ReviewVerdict.Summary);
        Assert.Equal("review-1", loadedLane.ReviewVerdict.ReviewerItemId);

        // Re-verifying a lane clears any stale review verdict.
        Assert.Equal(CoordinatorLaneState.Passed, (await reloaded.VerifyLaneAsync(run.RunId, "l1", Ct)).State);
        Assert.Null(reloaded.GetRun(run.RunId)!.Lanes[0].ReviewVerdict);
    }

    [Fact]
    public void Collab_panel_renders_review_button_and_verdict_line_and_invokes_callback()
    {
        using var session = AwTestApp.Fresh();
        AwCollabTaskRow? reviewedTask = null;

        var state = new AwCollabPanelState { ActiveTaskCount = 1 };
        state.Batches.Add(new AwCollabBatchRow(
            BatchId: "coord:run-r",
            Title: "Review Wave",
            StateLabel: "main",
            ProgressText: "1/1",
            JoinPolicyText: "guardrails",
            CoordinatorRunId: "run-r",
            Members:
            [
                new AwCollabTaskRow(
                    TaskId: "t-r1",
                    Title: "Lane 1",
                    AgentId: "claude",
                    StatusLabel: "Passed",
                    CanFocus: false,
                    CoordinatorRunId: "run-r",
                    CoordinatorLaneId: "lane-1",
                    CanVerifyLane: true,
                    CanRequestReview: true,
                    ReviewVerdictText: "Clean and minimal.",
                    ReviewApproved: true),
            ]));

        using var mounted = session.MountNode(
            new AwCollabPanelView
            {
                State = state,
                OnRequestLaneReview = row => reviewedTask = row,
            },
            new Size(360, 720));
        session.PumpFrames(2);

        var verdictEl = FindBySlot(mounted.Root.RootElement, "collab-task-review-verdict");
        Assert.NotNull(verdictEl);
        Assert.Equal("true", verdictEl.GetAttribute("data-approved"));

        var reviewBtn = FindBySlot(mounted.Root.RootElement, "collab-review-lane-btn");
        Assert.NotNull(reviewBtn);
        Click(mounted, reviewBtn);
        Assert.Equal("lane-1", reviewedTask?.CoordinatorLaneId);

        // Non-integrable row with no review action hides button and shows rejected verdict color.
        var rejectedState = new AwCollabPanelState { ActiveTaskCount = 1 };
        rejectedState.Batches.Add(state.Batches[0] with
        {
            Members =
            [
                state.Batches[0].Members[0] with
                {
                    CanRequestReview = false,
                    ReviewVerdictText = "Needs error handling.",
                    ReviewApproved = false,
                },
            ],
        });

        using var rejectedMounted = session.MountNode(
            new AwCollabPanelView
            {
                State = rejectedState,
                OnRequestLaneReview = row => reviewedTask = row,
            },
            new Size(360, 720));
        session.PumpFrames(2);

        Assert.Null(FindBySlot(rejectedMounted.Root.RootElement, "collab-review-lane-btn"));
        var rejectedEl = FindBySlot(rejectedMounted.Root.RootElement, "collab-task-review-verdict");
        Assert.NotNull(rejectedEl);
        Assert.Equal("false", rejectedEl.GetAttribute("data-approved"));
    }

    [Fact]
    public async Task Request_collab_lane_review_runs_read_only_agent_and_persists_verdict()
    {
        var baseCommit = InitRepo();
        var wt = AddWorktree("lane-review-e2e", "feat/review-e2e", baseCommit);
        File.WriteAllText(Path.Combine(wt, "src", "app.txt"), "base\nreviewed\n");
        CommitAll(wt, "reviewed change");

        var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport();
        transport.OnPrompt = (_, _, written, _) =>
        {
            written?.Invoke();
            transport.Emit(new AcpTextDeltaEvent("message", "VERDICT: APPROVE\nSUMMARY: Clean minimal change.", null));
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        };

        using var host = await LiveRuntimeTestHost.StartAsync(
            Ct,
            services =>
            {
                services.RemoveAll<IAwAgentTransportFactory>();
                services.AddSingleton<IAwAgentTransportFactory>(new FixedTransportFactory(transport));
            });

        var project = host.Runtime.ProjectService.AddProject(_repo);
        var run = host.Runtime.Coordinator.RegisterRun(_repo, "main", baseCommit, "Review E2E");
        host.Runtime.Coordinator.RegisterLane(run.RunId, "lane-rev", wt, "feat/review-e2e", new LaneBrief
        {
            Goal = "Update src/app.txt",
            BaseCommit = baseCommit,
            AllowedPaths = ["src/**"],
        }, taskId: "task-rev");

        var plannedRow = new AwCollabTaskRow("task-rev", "lane-rev", "claude", "Planned", CoordinatorRunId: run.RunId, CoordinatorLaneId: "lane-rev");
        Assert.Null(await host.Runtime.RequestCollabLaneReviewAsync(plannedRow, "claude", Ct));

        Assert.Equal(CoordinatorLaneState.Passed, (await host.Runtime.Coordinator.VerifyLaneAsync(run.RunId, "lane-rev", Ct)).State);
        var verdict = await host.Runtime.RequestCollabLaneReviewAsync(plannedRow, "claude", Ct);
        Assert.NotNull(verdict);
        Assert.True(verdict.Approved);
        Assert.Equal("Clean minimal change.", verdict.Summary);

        // Verify the reviewer session was created strictly read-only.
        var reviewerItem = project.Items.FirstOrDefault(i => i.Id == verdict.ReviewerItemId);
        Assert.NotNull(reviewerItem);
        Assert.Equal("read_only", reviewerItem.CollabIsolation);
        Assert.Equal(PermissionModes.Plan, reviewerItem.Launch?.Permission);

        // Verify Explorer batch row exposes the persisted verdict.
        var batch = Assert.Single(host.Runtime.ExplorerState.Collab.Batches, b => b.CoordinatorRunId == run.RunId);
        var member = Assert.Single(batch.Members);
        Assert.True(member.ReviewApproved);
        Assert.Equal("Clean minimal change.", member.ReviewVerdictText);
    }

    private sealed class FixedTransportFactory(LiveAcpSessionTests.InMemoryFakeAgentTransport transport) : IAwAgentTransportFactory
    {
        public IAwAgentTransport Create(string agentId) => transport;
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
        Git(_repo, "config", "user.name", "Tester");
        Git(_repo, "config", "user.email", "t@example.com");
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

    private static void Click(AwMountedNodeHandle handle, Element element)
    {
        var rect = element.GetBoundingRect();
        var point = new Point(rect.X + rect.Width / 2f, rect.Y + rect.Height / 2f);
        var down = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            pointerId: 1,
            point,
            PointerButtons.Left,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(10));
        var up = new RawPointerEvent(
            RawPointerEventType.Up,
            PointerType.Mouse,
            pointerId: 1,
            point,
            PointerButtons.Left,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(20));
        handle.Window.SendPointer(in down);
        handle.Window.SendPointer(in up);
        handle.Session.PumpFrames(2);
    }

    private sealed class DialogRequestHost(AwFanOutDispatchRequest initialRequest) : Component
    {
        private AwFanOutDispatchRequest? _currentRequest = initialRequest;

        public AwFanOutDispatchDialogView? MountedDialog { get; private set; }

        public void SetRequest(AwFanOutDispatchRequest request)
        {
            _currentRequest = request;
            Invalidate();
        }

        protected override Node Build()
        {
            var dialog = new AwFanOutDispatchDialogView
            {
                Key = "fanout",
                Request = _currentRequest,
            };
            MountedDialog ??= dialog;
            return dialog;
        }

        protected override bool PropsEqual(Component other) => ReferenceEquals(this, other);

        protected override void AdoptProps(Component other)
        {
        }
    }

    private sealed class FakeCheckRunner(Func<string, LaneCheckSpec, LaneCheckResult> run) : ICoordinatorCheckRunner
    {
        public Task<LaneCheckResult> RunAsync(string workingDirectory, LaneCheckSpec spec, CancellationToken cancellationToken = default) =>
            Task.FromResult(run(workingDirectory, spec));
    }

    private sealed class AsyncCheckRunner(Func<string, LaneCheckSpec, CancellationToken, Task<LaneCheckResult>> run) : ICoordinatorCheckRunner
    {
        public Task<LaneCheckResult> RunAsync(string workingDirectory, LaneCheckSpec spec, CancellationToken cancellationToken = default) =>
            run(workingDirectory, spec, cancellationToken);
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
