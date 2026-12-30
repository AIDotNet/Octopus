using System.Text.Json.Nodes;
using Octopus.Agents;
using Octopus.App.Collab;
using Octopus.App.Common;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Runtime;
using Octopus.Runtime.Headless;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class HeadlessCollabHardeningTests : IDisposable
{
    private readonly TempAppPaths _paths = new();
    private readonly InMemoryTestSettingsStore _settings = new();
    private readonly ControllableSessionHost _sessions = new();
    private readonly ProjectService _projects;
    private readonly AgentCatalog _catalog;
    private readonly FakeAgentScanner _scanner = new();
    private readonly HeadlessCollabHandler _handler;
    private readonly Project _project;
    private readonly ProjectItem _lead;
    private readonly ProjectItem _outsider;

    public HeadlessCollabHardeningTests()
    {
        _settings.Update(static s => s.Agents.Collab.Enabled = true);
        var repo = Path.Combine(_paths.Root, "repo");
        Directory.CreateDirectory(repo);
        _catalog = new AgentCatalog(_paths);
        _projects = new ProjectService(new JsonProjectStore(_paths), new PathComparer(!OperatingSystem.IsLinux()), _settings);
        _project = _projects.AddProject(repo, "repo");
        _lead = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Coordinator", Surface = AgentSurface.Gui };
        _outsider = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Outsider", Surface = AgentSurface.Gui };
        _projects.AddItem(_project, _lead);
        _projects.AddItem(_project, _outsider);
        _sessions.GetOrCreate(_lead.Id);
        _handler = CreateHandler();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _handler.Dispose();
        _paths.Dispose();
    }

    private HeadlessCollabHandler CreateHandler() =>
        new(_projects, _catalog, _scanner, _settings, () => _sessions, paths: _paths);

    [Fact]
    public async Task Concurrent_same_key_delegation_launches_only_one_worker_and_rejects_conflicting_payload()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var launches = 0;
        _sessions.OnDeliverAsync = async (_, _, _) =>
        {
            Interlocked.Increment(ref launches);
            await gate.Task.ConfigureAwait(false);
            return true;
        };

        var args = new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Same work",
            ["permission"] = "full",
            ["idempotency_key"] = "dedup-concurrent",
        };
        var t1 = CallAsync(_lead.Id, "delegate_task", (JsonObject)args.DeepClone());
        var t2 = CallAsync(_lead.Id, "delegate_task", (JsonObject)args.DeepClone());

        await Task.Delay(50, Ct);
        gate.SetResult();

        var r1 = await t1;
        var r2 = await t2;
        Assert.Equal(1, Volatile.Read(ref launches));
        Assert.Equal(Text(r1, "task_id"), Text(r2, "task_id"));
        Assert.True(r1["deduplicated"]!.GetValue<bool>() || r2["deduplicated"]!.GetValue<bool>());

        // Reusing the same idempotency_key with a different goal/target must fail closed.
        _ = await CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "agy",
            ["goal"] = "Different work",
            ["permission"] = "full",
            ["idempotency_key"] = "dedup-concurrent",
        }, expectError: true);
    }

    [Fact]
    public async Task Fast_worker_can_reply_with_creation_delivery_before_launch_bridge_returns()
    {
        JsonObject? fastReply = null;
        _sessions.OnDeliverAsync = async (itemId, req, ct) =>
        {
            if (!req.IsInternalWakeup && !string.IsNullOrWhiteSpace(req.ThreadId))
            {
                fastReply = await CallAsync(itemId, "reply_thread", new JsonObject
                {
                    ["thread_id"] = req.ThreadId,
                    ["delivery_id"] = req.DeliveryId,
                    ["outcome"] = "agreed",
                    ["summary"] = "Fast reply before deliver returns",
                });
            }

            return true;
        };

        var open = await CallAsync(_lead.Id, "batch_open", new JsonObject { ["title"] = "Fast Worker" });
        var batchId = Text(open, "batch_id");

        var delegated = await CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Quick task",
            ["batch_id"] = batchId,
            ["permission"] = "full",
        });

        Assert.NotNull(fastReply);
        Assert.True(fastReply!["recorded"]!.GetValue<bool>());

        var seal = await CallAsync(_lead.Id, "batch_seal", new JsonObject
        {
            ["batch_id"] = batchId,
            ["expected_count"] = 1,
        });
        Assert.Equal("settled", Text(seal, "state"));
        Assert.Equal(1, seal["settled_count"]!.GetValue<int>());
        Assert.Equal(0, seal["running_count"]!.GetValue<int>());
        Assert.True(seal["wake_delivered"]!.GetValue<bool>());
        Assert.False(string.IsNullOrWhiteSpace(Text(delegated, "task_id")));
    }

    [Fact]
    public async Task Batch_seal_serializes_with_inflight_delegation_so_receipt_never_names_unrolled_batch()
    {
        var open = await CallAsync(_lead.Id, "batch_open", new JsonObject { ["title"] = "Race Seal" });
        var batchId = Text(open, "batch_id");

        _ = await CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "First seat",
            ["batch_id"] = batchId,
            ["permission"] = "full",
        });

        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _sessions.OnDeliverAsync = async (_, req, _) =>
        {
            if (req.PromptText.Contains("Second seat", StringComparison.Ordinal))
            {
                secondStarted.TrySetResult();
                await releaseSecond.Task.ConfigureAwait(false);
            }

            return true;
        };

        var delegateSecond = CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "agy",
            ["goal"] = "Second seat",
            ["batch_id"] = batchId,
            ["permission"] = "full",
        });

        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        // Seal with expected_count=1 while second delegation is in flight: must wait and then reject mismatch (2 != 1).
        var sealTask = CallAsync(_lead.Id, "batch_seal", new JsonObject
        {
            ["batch_id"] = batchId,
            ["expected_count"] = 1,
        }, expectError: true);

        await Task.Delay(50, Ct);
        releaseSecond.SetResult();

        var d2 = await delegateSecond;
        Assert.Equal(batchId, Text(d2, "batch_id"));
        var sealErr = await sealTask;
        Assert.Contains("expected_count", Text(sealErr, "error"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Reply_thread_and_cancel_task_enforce_worker_and_owner_authorization()
    {
        var open = await CallAsync(_lead.Id, "batch_open", new JsonObject { ["title"] = "Auth Check" });
        var batchId = Text(open, "batch_id");

        var delegated = await CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Protected work",
            ["batch_id"] = batchId,
            ["permission"] = "full",
        });
        var taskId = Text(delegated, "task_id");
        var threadId = Text(delegated, "thread_id");

        // Outsider cannot reply on behalf of the delegated worker to settle the task/batch.
        _ = await CallAsync(_outsider.Id, "reply_thread", new JsonObject
        {
            ["thread_id"] = threadId,
            ["task_id"] = taskId,
            ["outcome"] = "agreed",
            ["summary"] = "Spoofed completion",
        }, expectError: true);

        // Outsider cannot cancel a task it did not delegate.
        _ = await CallAsync(_outsider.Id, "cancel_task", new JsonObject
        {
            ["task_id"] = taskId,
        }, expectError: true);

        // Creation delivery closes after needs_input; worker cannot reuse it without a new follow-up delivery.
        var workerId = Text(delegated, "session_id");
        var creationDeliveryId = Text(delegated, "delivery_id");
        _ = await CallAsync(workerId, "reply_thread", new JsonObject
        {
            ["thread_id"] = threadId,
            ["delivery_id"] = creationDeliveryId,
            ["outcome"] = "needs_input",
            ["summary"] = "Need clarification",
        });

        _ = await CallAsync(workerId, "reply_thread", new JsonObject
        {
            ["thread_id"] = threadId,
            ["delivery_id"] = creationDeliveryId,
            ["outcome"] = "agreed",
            ["summary"] = "Reusing closed creation delivery must fail",
        }, expectError: true);
    }

    [Fact]
    public async Task Queued_idle_wake_survives_handler_restart_and_delivers_when_owner_becomes_idle()
    {
        var leadBridge = _sessions.GetOrCreate(_lead.Id);
        leadBridge.IsBusy = true;

        var open = await CallAsync(_lead.Id, "batch_open", new JsonObject
        {
            ["title"] = "Restart Idle Wake",
            ["join_policy"] = "all",
            ["wake_policy"] = "idle_only",
        });
        var batchId = Text(open, "batch_id");

        var d1 = await CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Work",
            ["batch_id"] = batchId,
            ["permission"] = "full",
        });
        await CallAsync(Text(d1, "session_id"), "reply_thread", new JsonObject
        {
            ["thread_id"] = Text(d1, "thread_id"),
            ["delivery_id"] = Text(d1, "delivery_id"),
            ["outcome"] = "agreed",
            ["summary"] = "Done",
        });

        var seal = await CallAsync(_lead.Id, "batch_seal", new JsonObject
        {
            ["batch_id"] = batchId,
            ["expected_count"] = 1,
            ["idempotency_key"] = "seal-restart-idle",
        });
        Assert.Equal("queued_for_idle", Text(seal, "wake_delivery_state"));
        Assert.Empty(leadBridge.Prompts);

        // Simulate restart with a fresh handler over the same ledger file.
        using var reloaded = CreateHandler();
        leadBridge.IsBusy = false;
        await reloaded.NotifySessionIdleAsync(_lead.Id, Ct);

        var wake = Assert.Single(leadBridge.Prompts);
        Assert.StartsWith("[Octopus Collab Batch", wake, StringComparison.Ordinal);
        Assert.Contains(batchId, wake, StringComparison.Ordinal);

        var reseal = await CallAsync(reloaded, _lead.Id, "batch_seal", new JsonObject
        {
            ["batch_id"] = batchId,
            ["expected_count"] = 1,
            ["idempotency_key"] = "seal-restart-idle",
        });
        Assert.Equal("delivered", Text(reseal, "wake_delivery_state"));
        Assert.True(reseal["wake_delivered"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Unsupported_terminal_surface_and_non_plan_independent_judge_are_rejected_fail_closed()
    {
        // Terminal surface must be rejected fail-closed rather than silently coerced to gui.
        _ = await CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Should fail",
            ["surface"] = "terminal",
            ["permission"] = "full",
        }, expectError: true);

        // Independent judge confirmation requires exact taskId/threadId/deliveryId and valid generation.
        Assert.False(_handler.ConfirmIndependentJudgePromptWritten(_lead.Id, null, null, null, null));

        // Independent judge MUST require read-only/plan permission and an agent with enforceable plan/read-only mode.
        var nonPlanJudge = await CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Judge with write permission",
            ["isolation"] = "read_only",
            ["permission"] = "full",
            ["surface"] = "gui",
            ["expect_independent_judge"] = true,
        }, expectError: true);
        Assert.Contains("plan", Text(nonPlanJudge, "error"), StringComparison.OrdinalIgnoreCase);

        var unsupportedPlanAgent = await CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "cursor",
            ["goal"] = "Judge on cursor without plan mode",
            ["isolation"] = "read_only",
            ["permission"] = "plan",
            ["surface"] = "gui",
            ["expect_independent_judge"] = true,
        }, expectError: true);
        Assert.Contains("plan", Text(unsupportedPlanAgent, "error"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Batch_open_idempotency_conflict_and_needs_input_delivery_lifecycle_are_enforced()
    {
        var open1 = await CallAsync(_lead.Id, "batch_open", new JsonObject
        {
            ["title"] = "First Batch",
            ["join_policy"] = "all",
            ["idempotency_key"] = "open-key-1",
        });
        var open2 = await CallAsync(_lead.Id, "batch_open", new JsonObject
        {
            ["title"] = "First Batch",
            ["join_policy"] = "all",
            ["idempotency_key"] = "open-key-1",
        });
        Assert.Equal(Text(open1, "batch_id"), Text(open2, "batch_id"));
        Assert.True(open2["deduplicated"]!.GetValue<bool>());

        // Reusing the same idempotency_key with conflicting parameters must fail.
        _ = await CallAsync(_lead.Id, "batch_open", new JsonObject
        {
            ["title"] = "Different Batch",
            ["join_policy"] = "any",
            ["idempotency_key"] = "open-key-1",
        }, expectError: true);

        // needs_input closes the creation delivery; coordinator follow-up opens a fresh active delivery.
        var delegated = await CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Needs clarification",
            ["permission"] = "full",
        });
        var workerId = Text(delegated, "session_id");
        var threadId = Text(delegated, "thread_id");
        var creationDeliveryId = Text(delegated, "delivery_id");

        var needsInput = await CallAsync(workerId, "reply_thread", new JsonObject
        {
            ["thread_id"] = threadId,
            ["delivery_id"] = creationDeliveryId,
            ["outcome"] = "needs_input",
            ["summary"] = "Need input from coordinator",
        });
        Assert.True(needsInput["recorded"]!.GetValue<bool>());

        // Reusing the closed creation delivery_id for another non-idempotent reply must be rejected.
        _ = await CallAsync(workerId, "reply_thread", new JsonObject
        {
            ["thread_id"] = threadId,
            ["delivery_id"] = creationDeliveryId,
            ["outcome"] = "agreed",
            ["summary"] = "Stale delivery replay",
        }, expectError: true);

        // Coordinator sends follow-up answer on the task thread, opening a new active delivery.
        var followUp = await CallAsync(_lead.Id, "send_message", new JsonObject
        {
            ["item_id"] = workerId,
            ["thread_id"] = threadId,
            ["message"] = "Use option A",
            ["expect_reply"] = true,
        });
        var newDeliveryId = Text(followUp, "delivery_id");
        Assert.False(string.IsNullOrWhiteSpace(newDeliveryId));
        Assert.NotEqual(creationDeliveryId, newDeliveryId);

        var finalReply = await CallAsync(workerId, "reply_thread", new JsonObject
        {
            ["thread_id"] = threadId,
            ["delivery_id"] = newDeliveryId,
            ["outcome"] = "agreed",
            ["summary"] = "Completed with option A",
        });
        Assert.True(finalReply["recorded"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Same_key_batch_seal_retries_settlement_after_prior_settlement_save_failure()
    {
        var open = await CallAsync(_lead.Id, "batch_open", new JsonObject { ["title"] = "Retry Settlement" });
        var batchId = Text(open, "batch_id");

        var d1 = await CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Task 1",
            ["batch_id"] = batchId,
            ["permission"] = "full",
        });
        await CallAsync(Text(d1, "session_id"), "reply_thread", new JsonObject
        {
            ["thread_id"] = Text(d1, "thread_id"),
            ["delivery_id"] = Text(d1, "delivery_id"),
            ["outcome"] = "agreed",
            ["summary"] = "Done",
        });

        // Allow seal save to succeed (call 1), then fail settlement save (call 2).
        var saveCount = 0;
        _handler.LedgerSaveOverrideForTests = _ => ++saveCount == 1;
        JsonObject firstSeal;
        try
        {
            firstSeal = await CallAsync(_lead.Id, "batch_seal", new JsonObject
            {
                ["batch_id"] = batchId,
                ["expected_count"] = 1,
                ["idempotency_key"] = "seal-retry-1",
            });
        }
        finally
        {
            _handler.LedgerSaveOverrideForTests = null;
        }

        Assert.False(firstSeal["settlement_saved"]!.GetValue<bool>());
        Assert.False(firstSeal["wake_delivered"]!.GetValue<bool>());

        // Same-key retry must re-attempt settlement and deliver the wake now that storage is healthy.
        var retrySeal = await CallAsync(_lead.Id, "batch_seal", new JsonObject
        {
            ["batch_id"] = batchId,
            ["expected_count"] = 1,
            ["idempotency_key"] = "seal-retry-1",
        });
        Assert.True(retrySeal["settlement_saved"]!.GetValue<bool>());
        Assert.True(retrySeal["wake_delivered"]!.GetValue<bool>());
        Assert.Equal("settled", Text(retrySeal, "state"));
    }

    [Fact]
    public async Task Id_less_reply_after_needs_input_is_rejected_until_coordinator_opens_new_delivery()
    {
        var delegated = await CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Ask for input",
            ["permission"] = "full",
        });
        var workerId = Text(delegated, "session_id");
        var threadId = Text(delegated, "thread_id");

        await CallAsync(workerId, "reply_thread", new JsonObject
        {
            ["thread_id"] = threadId,
            ["delivery_id"] = Text(delegated, "delivery_id"),
            ["outcome"] = "needs_input",
            ["summary"] = "Waiting on answer",
        });

        // Even without passing delivery_id, replying on a task whose delivery is closed must be rejected.
        _ = await CallAsync(workerId, "reply_thread", new JsonObject
        {
            ["thread_id"] = threadId,
            ["outcome"] = "agreed",
            ["summary"] = "Should fail without open delivery",
        }, expectError: true);
    }

    [Fact]
    public async Task Cancel_task_does_not_deadlock_while_batch_delivery_is_in_flight()
    {
        var open = await CallAsync(_lead.Id, "batch_open", new JsonObject { ["title"] = "Cancel In-Flight" });
        var batchId = Text(open, "batch_id");

        var taskIdTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDelivery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _sessions.OnDeliverAsync = async (_, req, _) =>
        {
            if (!req.IsInternalWakeup && !string.IsNullOrWhiteSpace(req.TaskId))
            {
                taskIdTcs.TrySetResult(req.TaskId);
                await releaseDelivery.Task.ConfigureAwait(false);
            }

            return true;
        };

        var delegateTask = CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Long synchronous turn",
            ["batch_id"] = batchId,
            ["permission"] = "full",
        });

        var inFlightTaskId = await taskIdTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        // Cancelling the in-flight batch task must complete promptly without blocking on the full turn.
        var cancelled = await CallAsync(_lead.Id, "cancel_task", new JsonObject
        {
            ["task_id"] = inFlightTaskId,
        }).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(inFlightTaskId, Text(cancelled, "task_id"));

        releaseDelivery.TrySetResult();
        _ = await delegateTask.WaitAsync(TimeSpan.FromSeconds(5), Ct);
    }

    [Fact]
    public async Task Fast_worker_report_is_preserved_even_if_bridge_returns_false_after_report()
    {
        var open = await CallAsync(_lead.Id, "batch_open", new JsonObject { ["title"] = "Preserve Report" });
        var batchId = Text(open, "batch_id");

        _sessions.OnDeliverAsync = async (itemId, req, _) =>
        {
            if (!req.IsInternalWakeup && !string.IsNullOrWhiteSpace(req.ThreadId))
            {
                await CallAsync(itemId, "reply_thread", new JsonObject
                {
                    ["thread_id"] = req.ThreadId,
                    ["delivery_id"] = req.DeliveryId,
                    ["outcome"] = "agreed",
                    ["summary"] = "Reported before turn aborted",
                });
                return false;
            }

            return true;
        };

        var delegated = await CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Report then abort",
            ["batch_id"] = batchId,
            ["permission"] = "full",
        });
        Assert.Equal(batchId, Text(delegated, "batch_id"));

        var seal = await CallAsync(_lead.Id, "batch_seal", new JsonObject
        {
            ["batch_id"] = batchId,
            ["expected_count"] = 1,
        });
        Assert.Equal("settled", Text(seal, "state"));
        Assert.Equal(1, seal["settled_count"]!.GetValue<int>());
        Assert.True(seal["wake_delivered"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Read_only_isolation_rejects_explicit_non_plan_permissions()
    {
        foreach (var badPermission in new[] { "full", "auto", "acceptEdits", "default" })
        {
            var err = await CallAsync(_lead.Id, "delegate_task", new JsonObject
            {
                ["target"] = "codex",
                ["goal"] = "Must not run writable under read_only",
                ["isolation"] = "read_only",
                ["permission"] = badPermission,
            }, expectError: true);
            Assert.Contains("read_only", Text(err, "error"), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Failed_or_exited_task_clears_active_delivery_and_rejects_late_reply_thread()
    {
        var open = await CallAsync(_lead.Id, "batch_open", new JsonObject { ["title"] = "Failed Task Late Reply" });
        var batchId = Text(open, "batch_id");

        var d1 = await CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Task that fails",
            ["batch_id"] = batchId,
            ["permission"] = "full",
        });
        var d2 = await CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Task whose session exits",
            ["batch_id"] = batchId,
            ["permission"] = "full",
        });

        await _handler.NotifyTurnEndedAsync(
            Text(d1, "session_id"),
            Text(d1, "thread_id"),
            Text(d1, "task_id"),
            finalText: null,
            succeeded: false,
            error: "transport crash",
            cancellationToken: Ct);

        await _handler.NotifySessionExitedAsync(
            Text(d2, "session_id"),
            reason: "process exited",
            cancellationToken: Ct);

        // Late replies carrying the original delivery_id must be rejected once the task failed or exited.
        _ = await CallAsync(Text(d1, "session_id"), "reply_thread", new JsonObject
        {
            ["thread_id"] = Text(d1, "thread_id"),
            ["delivery_id"] = Text(d1, "delivery_id"),
            ["outcome"] = "agreed",
            ["summary"] = "Late reply after failure",
        }, expectError: true);

        _ = await CallAsync(Text(d2, "session_id"), "reply_thread", new JsonObject
        {
            ["thread_id"] = Text(d2, "thread_id"),
            ["delivery_id"] = Text(d2, "delivery_id"),
            ["outcome"] = "agreed",
            ["summary"] = "Late reply after exit",
        }, expectError: true);
    }

    [Fact]
    public async Task Desktop_read_only_plan_does_not_silently_fallback_to_non_readonly_default_mode()
    {
        using var session = AwTestApp.Fresh();
        var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport();
        var state = new Octopus.App.AgentGui.AwAgentGuiTabState
        {
            AgentId = "kimi",
            AgentName = "Kimi",
            WorkingDirectory = "/tmp",
        };
        await using var controller = new Octopus.App.AgentGui.Live.AwAcpSessionController(
            state,
            transport,
            catalog: _catalog,
            settings: session.Settings,
            itemId: "item-kimi-ro")
        {
            CollabIsolation = "read_only",
            ConfiguredInitialPermissionId = PermissionModes.Plan,
        };

        // Kimi's catalog default mode is "default" (writable) and has no "plan" key.
        // Startup under read_only + plan MUST fail closed instead of silently falling back to "default".
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.StartAsync(cancellationToken: Ct));
        Assert.False(controller.IsConnected);
    }

    [Fact]
    public async Task Desktop_deferred_batch_wake_delivers_cleanly_after_collab_delivery_finishes()
    {
        using var session = AwTestApp.Fresh();
        var firstPromptStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstPrompt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var batchWakeReceived = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport
        {
            OnPrompt = async (prompt, _, onWritten, _) =>
            {
                onWritten?.Invoke();
                if (prompt.Contains("In-flight collab turn", StringComparison.Ordinal))
                {
                    firstPromptStarted.TrySetResult();
                    await releaseFirstPrompt.Task.ConfigureAwait(false);
                }
                else if (prompt.StartsWith("[Octopus Collab Batch", StringComparison.Ordinal))
                {
                    batchWakeReceived.TrySetResult(prompt);
                }

                return new Octopus.Acp.Protocol.AcpPromptResult { StopReason = "end_turn" };
            },
        };
        var state = new Octopus.App.AgentGui.AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = "/tmp",
        };
        await using var leadController = new Octopus.App.AgentGui.Live.AwAcpSessionController(
            state,
            transport,
            catalog: _catalog,
            settings: session.Settings,
            itemId: _lead.Id);
        var idleFlushCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        leadController.OnCollabSessionIdle = itemId =>
        {
            _ = Task.Run(async () =>
            {
                var wakeDeliveredBeforeFlush = batchWakeReceived.Task.IsCompleted;
                await _handler.NotifySessionIdleAsync(itemId, CancellationToken.None).ConfigureAwait(false);
                if (!wakeDeliveredBeforeFlush && batchWakeReceived.Task.IsCompleted)
                {
                    idleFlushCompleted.TrySetResult();
                }
            }, CancellationToken.None);
        };
        await leadController.StartAsync(cancellationToken: Ct);

        _sessions.BridgeOverrides[_lead.Id] = leadController;

        var open = await CallAsync(_lead.Id, "batch_open", new JsonObject
        {
            ["title"] = "Desktop Idle Wake Race",
            ["join_policy"] = "all",
            ["wake_policy"] = "idle_only",
        });
        var batchId = Text(open, "batch_id");

        var delegated = await CallAsync(_lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Worker task",
            ["batch_id"] = batchId,
            ["permission"] = "full",
        });
        await CallAsync(Text(delegated, "session_id"), "reply_thread", new JsonObject
        {
            ["thread_id"] = Text(delegated, "thread_id"),
            ["delivery_id"] = Text(delegated, "delivery_id"),
            ["outcome"] = "agreed",
            ["summary"] = "Worker finished",
        });

        // Start a collab delivery on the coordinator so _collabDeliveryInFlight == 1 while batch_seal runs.
        var inFlightDelivery = ((ICollabSessionBridge)leadController).DeliverCollabPromptAsync(
            new CollabDeliveryRequest("In-flight collab turn", ThreadId: "thr-inflight", TaskId: "task-inflight"),
            Ct);
        await firstPromptStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        var seal = await CallAsync(_lead.Id, "batch_seal", new JsonObject
        {
            ["batch_id"] = batchId,
            ["expected_count"] = 1,
            ["idempotency_key"] = "seal-desktop-race",
        });
        Assert.Equal("queued_for_idle", Text(seal, "wake_delivery_state"));

        // Release the in-flight collab turn; idle notification must fire AFTER _collabDeliveryInFlight clears
        // and deliver the deferred wake cleanly instead of marking it failed.
        releaseFirstPrompt.TrySetResult();
        Assert.True(await inFlightDelivery.WaitAsync(TimeSpan.FromSeconds(5), Ct));

        var wakePrompt = await batchWakeReceived.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Contains(batchId, wakePrompt, StringComparison.Ordinal);
        await idleFlushCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        var reseal = await CallAsync(_lead.Id, "batch_seal", new JsonObject
        {
            ["batch_id"] = batchId,
            ["expected_count"] = 1,
            ["idempotency_key"] = "seal-desktop-race",
        });
        Assert.Equal("delivered", Text(reseal, "wake_delivery_state"));
        Assert.True(reseal["wake_delivered"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Ledger_pruning_evicts_oldest_terminal_tasks_and_idempotency_entries_not_newest()
    {
        var store = new CollabLedgerStore(_paths);
        var seed = new CollabLedgerDocument { EventSeq = 1000 };
        for (var i = 1; i <= 205; i++)
        {
            seed.Tasks.Add(new CollabTaskDocument
            {
                TaskId = $"old-task-{i}",
                ThreadId = $"old-thread-{i}",
                TargetItemId = _outsider.Id,
                CallerItemId = _lead.Id,
                Status = "completed",
                UpdatedSeq = i,
            });
        }

        for (var i = 1; i <= 505; i++)
        {
            seed.Idempotency.Add(new CollabIdempotencyDocument
            {
                Caller = _lead.Id,
                Tool = "delegate_task",
                Key = $"old-idem-{i}",
                PayloadJson = "{}",
                RecordedSeq = i,
            });
        }

        Assert.True(store.TrySave(seed));

        using var reloaded = CreateHandler();
        var fresh = await CallAsync(reloaded, _lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Newest task must survive pruning",
            ["permission"] = "full",
            ["idempotency_key"] = "fresh-idem-key",
        });
        var freshTaskId = Text(fresh, "task_id");
        var freshThreadId = Text(fresh, "thread_id");
        var freshWorkerId = Text(fresh, "session_id");

        _ = await CallAsync(reloaded, freshWorkerId, "reply_thread", new JsonObject
        {
            ["thread_id"] = freshThreadId,
            ["result"] = "agreed",
            ["summary"] = "Fresh task completed",
            ["idempotency_key"] = "fresh-reply-key",
        });

        var persisted = store.TryLoad();
        Assert.NotNull(persisted);
        Assert.Contains(persisted!.Tasks, t => string.Equals(t.TaskId, freshTaskId, StringComparison.Ordinal));
        Assert.DoesNotContain(persisted.Tasks, static t => string.Equals(t.TaskId, "old-task-1", StringComparison.Ordinal));
        Assert.Contains(persisted.Idempotency, static e => string.Equals(e.Key, "fresh-idem-key", StringComparison.Ordinal));
        Assert.Contains(persisted.Idempotency, static e => string.Equals(e.Key, "fresh-reply-key", StringComparison.Ordinal));
        Assert.DoesNotContain(persisted.Idempotency, static e => string.Equals(e.Key, "old-idem-1", StringComparison.Ordinal));

        // Replaying the newest idempotency key still deduplicates after pruning.
        var replay = await CallAsync(reloaded, _lead.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Newest task must survive pruning",
            ["permission"] = "full",
            ["idempotency_key"] = "fresh-idem-key",
        });
        Assert.Equal(freshTaskId, Text(replay, "task_id"));
        Assert.True(replay["deduplicated"]!.GetValue<bool>());
    }

    private Task<JsonObject> CallAsync(string callerId, string tool, JsonObject? args, bool expectError = false) =>
        CallAsync(_handler, callerId, tool, args, expectError);

    private static async Task<JsonObject> CallAsync(
        HeadlessCollabHandler handler,
        string callerId,
        string tool,
        JsonObject? args,
        bool expectError = false)
    {
        var result = await handler.CallToolAsync(callerId, tool, args, Ct);
        var isError = result["isError"]?.GetValue<bool>() == true;
        var text = result["content"]![0]!["text"]!.GetValue<string>();
        Assert.Equal(expectError, isError);
        return isError ? new JsonObject { ["error"] = text } : JsonNode.Parse(text)!.AsObject();
    }

    private static string Text(JsonObject obj, string key) => obj[key]?.GetValue<string>() ?? "";

    private sealed class FakeAgentScanner : IAgentScanner
    {
        public AgentScanResult Current { get; } = new()
        {
            Installations =
            [
                new AgentInstallation { AgentId = "claude", Path = "/bin/claude" },
                new AgentInstallation { AgentId = "codex", Path = "/bin/codex" },
                new AgentInstallation { AgentId = "agy", Path = "/bin/agy" },
                new AgentInstallation { AgentId = "cursor", Path = "/bin/cursor" },
            ],
        };

        public bool IsScanning => false;
        public event EventHandler? Changed { add { } remove { } }
        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public AgentInstallation? Find(string agentId) => Current.Installations.FirstOrDefault(i => i.AgentId == agentId);
    }

    private sealed class ControllableSessionHost : IRuntimeSessionHost
    {
        private readonly Dictionary<string, ControllableBridge> _bridges = new(StringComparer.Ordinal);

        public Dictionary<string, ICollabSessionBridge> BridgeOverrides { get; } = new(StringComparer.Ordinal);

        public Func<string, CollabDeliveryRequest, CancellationToken, Task<bool>>? OnDeliverAsync { get; set; }

        public ControllableBridge GetOrCreate(string itemId)
        {
            if (!_bridges.TryGetValue(itemId, out var bridge))
            {
                bridge = new ControllableBridge(itemId, this);
                _bridges[itemId] = bridge;
            }

            return bridge;
        }

        public Func<Task>? CaptureForRelease(string itemId) => null;
        public Task WaitForReleaseAsync(string itemId) => Task.CompletedTask;
        public bool IsSessionRunning(string itemId) => BridgeOverrides.ContainsKey(itemId) || _bridges.ContainsKey(itemId);
        public IAgentConversationTarget? GetOrCreateConversationTarget(Project project, ProjectItem item) => null;
        public IAgentConversationTarget? FindConversationTarget(string itemId) => null;
        public ICollabSessionBridge? GetOrCreateCollabBridge(Project project, ProjectItem item) =>
            BridgeOverrides.TryGetValue(item.Id, out var over) ? over : GetOrCreate(item.Id);
        public ICollabSessionBridge? FindCollabBridge(string itemId) =>
            BridgeOverrides.TryGetValue(itemId, out var over) ? over : _bridges.GetValueOrDefault(itemId);
    }

    private sealed class ControllableBridge(string itemId, ControllableSessionHost host) : ICollabSessionBridge
    {
        public List<string> Prompts { get; } = [];
        public bool IsBusy { get; set; }
        public string ItemId => itemId;
        public string AgentId => "codex";
        public string DisplayTitle => itemId;
        public string WorkingDirectory => "";
        public bool IsConnected => true;
        public string? CurrentStatusDetail => null;

        public Task<bool> DeliverCollabPromptAsync(string promptText, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default) =>
            DeliverCollabPromptAsync(new CollabDeliveryRequest(promptText, threadId, taskId), cancellationToken);

        public async Task<bool> DeliverCollabPromptAsync(CollabDeliveryRequest request, CancellationToken cancellationToken = default)
        {
            if (request.RequireIdle && IsBusy) return false;
            if (host.OnDeliverAsync is { } hook)
            {
                var ok = await hook(itemId, request, cancellationToken).ConfigureAwait(false);
                if (!ok) return false;
            }

            Prompts.Add(request.PromptText);
            return true;
        }

        public string ReadRecentSummary(int maxTurns = 5) => "";
    }
}
