using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Acp;
using Octopus.Acp.Client;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Acp.Transport;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.Agents.Sessions;
using Octopus.App.Activity;
using Octopus.App.Collab;
using Octopus.Cli.Runtime;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.FileSystem;
using Octopus.Git;
using Octopus.Platform;
using Octopus.Platform.Linux;
using Octopus.Platform.MacOS;
using Octopus.Platform.Windows;
using Octopus.Remote.Client;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Octopus.Runtime.Headless;
using Octopus.Storage;
using Octopus.Terminal;
using Octopus.Terminal.MiniPty;
using Xunit;

namespace Octopus.Cli.Tests;

public sealed class HeadlessAcpTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Saved_session_reaches_the_host_acp_start_request()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var item = await fixture.Workspace.ResumeProjectSessionAsync(new ResumeProjectSessionRequest
        {
            ProjectId = fixture.Project.Id,
            AgentId = "fake-acp",
            SessionId = "saved-id",
        }, ct);
        using var signal = new SemaphoreSlim(0);
        using var view = await fixture.Workspace.AttachConversationAsync(item.Id, _ => signal.Release());
        await WaitUntilAsync(() => fixture.SessionFactory.LastSession?.SessionId is not null, signal);
        Assert.Equal("saved-id", fixture.SessionFactory.LastSession?.RequestedSessionId);
    }

    [Fact]
    public async Task Changed_backing_model_applies_to_the_next_turn_without_restarting_the_session()
    {
        await using var fixture = await TestFixture.CreateAsync();
        using var signal = new SemaphoreSlim(0);
        var item = new ProjectItem { Id = "bot-home", AgentId = "fake-acp", Launch = new AgentLaunchOptions { Model = "model-a" } };
        var installation = new AgentInstallation { AgentId = "fake-acp", Path = "/usr/local/bin/fake-acp" };
        var conversation = fixture.Conversations.GetOrCreate(fixture.Project, item, installation, _ => false);
        using var view = conversation.Attach(_ => signal.Release());
        await conversation.EnqueuePromptAsync(new AcpPromptMessage { ItemId = item.Id, Text = "first" });
        await WaitUntilAsync(() => fixture.SessionFactory.LastSession is { CompletedPromptCount: 1 }, signal);
        var session = fixture.SessionFactory.LastSession;
        Assert.NotNull(session);
        Assert.Equal("model-a", session.SelectedModelId);
        item.Launch.Model = "model-b";
        await conversation.EnqueuePromptAsync(new AcpPromptMessage { ItemId = item.Id, Text = "second" });
        await WaitUntilAsync(() => session.CompletedPromptCount == 2, signal);
        Assert.Equal("model-b", session.SelectedModelId);
        fixture.Settings.Update(s => s.Agents.DefaultModel = "model-a");
        item.Launch.Model = null;
        await conversation.EnqueuePromptAsync(new AcpPromptMessage { ItemId = item.Id, Text = "third" });
        await WaitUntilAsync(() => session.CompletedPromptCount == 3, signal);
        Assert.Equal("model-a", session.SelectedModelId);
        Assert.Same(session, fixture.SessionFactory.LastSession);
    }

    [Fact]
    public async Task Gui_title_uses_first_user_prompt_until_agent_or_user_supplies_a_name()
    {
        await using var fixture = await TestFixture.CreateAsync();
        using var signal = new SemaphoreSlim(0);
        var item = await CreateGuiItemAsync(fixture, "/status");
        using var view = await fixture.Workspace.AttachConversationAsync(item.Id, _ => signal.Release());
        await WaitUntilAsync(() => fixture.SessionFactory.LastSession is { CompletedPromptCount: 1 }, signal);
        var session = fixture.SessionFactory.LastSession;
        var conversation = fixture.Conversations.Find(item.Id);
        Assert.NotNull(session);
        Assert.NotNull(conversation);
        Assert.Equal(item.Title, conversation.DisplayTitle);
        await fixture.Workspace.PromptAsync(new AcpPromptMessage { ItemId = item.Id, Text = "Fix login" });
        await WaitUntilAsync(() => session.CompletedPromptCount == 2, signal);
        Assert.Equal("Fix login", conversation.DisplayTitle);
        session.Emit(new AcpTitleUpdatedEvent("Fake ACP"));
        await fixture.Workspace.PromptAsync(new AcpPromptMessage { ItemId = item.Id, Text = "More details" });
        await WaitUntilAsync(() => session.CompletedPromptCount == 3, signal);
        Assert.Equal("Fix login", conversation.DisplayTitle);
        session.Emit(new AcpTitleUpdatedEvent("Login issue"));
        Assert.Equal("Login issue", conversation.DisplayTitle);
        await fixture.Workspace.RenameItemAsync(item.Id, "Pinned");
        session.Emit(new AcpTitleUpdatedEvent("Revised title"));
        Assert.Equal("Pinned", conversation.DisplayTitle);
        Assert.Equal("Pinned", Assert.Single(await fixture.Workspace.ListItemsAsync(fixture.Project.Id)).Title);
        await fixture.Workspace.RenameItemAsync(item.Id, null);
        Assert.Equal("Revised title", conversation.DisplayTitle);
    }

    [Fact]
    public async Task Scheduled_prompts_reuse_the_attached_cloud_conversation()
    {
        await using var fixture = await TestFixture.CreateAsync();
        using var signal = new SemaphoreSlim(0);
        var item = await CreateGuiItemAsync(fixture, "initial chat");
        using var view = await fixture.Workspace.AttachConversationAsync(item.Id, _ => signal.Release());
        await WaitUntilAsync(() => fixture.SessionFactory.LastSession is { CompletedPromptCount: 1 }, signal);
        var writer = fixture.SessionFactory.LastSession;
        var conversation = fixture.Conversations.Find(item.Id);
        Assert.NotNull(conversation);
        foreach (var opId in new[] { "sched_custom", "sched_look_around" })
        {
            Assert.True(await conversation.DeliverPromptAsync("Check CI", null, opId, null, TestContext.Current.CancellationToken));
        }
        await WaitUntilAsync(() => writer is { CompletedPromptCount: 3 }, signal);
        Assert.Same(writer, fixture.SessionFactory.LastSession);
    }

    [Fact]
    public async Task Group_inspection_keeps_the_tools_of_each_operation_separate_in_a_reused_chat()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await TestFixture.CreateAsync();
        using var signal = new SemaphoreSlim(0);
        var item = await CreateGuiItemAsync(fixture, prompt: null);
        using var view = await fixture.Workspace.AttachConversationAsync(item.Id, _ => signal.Release());
        await WaitUntilAsync(() => fixture.SessionFactory.LastSession is { IsConnected: true }, signal);
        var session = fixture.SessionFactory.LastSession;
        Assert.NotNull(session);
        var conversation = fixture.Conversations.Find(item.Id);
        Assert.NotNull(conversation);
        for (var n = 1; n <= 2; n++)
        {
            var number = n;
            session.NextPromptHandler = (_, _, _) =>
            {
                session.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                {
                    ToolCallId = $"tool-{number}",
                    Title = $"Read {number}",
                    Status = "completed",
                }));
                session.Emit(new AcpTextDeltaEvent("assistant", $"Answer {number}", null));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
            Assert.True(await conversation.DeliverCollabPromptAsync("same request", "bot-group:team:main", $"run-{number}", ct));
            await WaitUntilAsync(() => session.CompletedPromptCount == number, signal);
        }

        Assert.Null(conversation.GetTurnTrace("another-operation"));
        var first = conversation.GetTurnTrace("run-1");
        Assert.NotNull(first);
        Assert.Equal("Answer 1", first.Reply);
        Assert.Equal("Read 1", Assert.Single(first.Steps).Title);
        var second = conversation.GetTurnTrace("run-2");
        Assert.NotNull(second);
        Assert.Equal("Answer 2", second.Reply);
        Assert.Equal("Read 2", Assert.Single(second.Steps).Title);
        Assert.Equal(2, session.Prompts.Count);
    }

    [Fact]
    public void BuildHello_advertises_acp_gui_v2_history_inbox_and_upload_capabilities()
    {
        var hello = HeadlessHostRuntime.BuildHello();
        Assert.Contains(RemoteMethods.CapabilityWorkspace, hello.Capabilities);
        Assert.Contains(RemoteMethods.CapabilityWorkspaces, hello.Capabilities);
        Assert.Contains(RemoteMethods.CapabilityWorkspacesV2, hello.Capabilities);
        Assert.Contains(RemoteMethods.CapabilityAcpGui, hello.Capabilities);
        Assert.Contains(RemoteMethods.CapabilityAcpV2, hello.Capabilities);
        Assert.Contains(RemoteMethods.CapabilityAcpHistory, hello.Capabilities);
        Assert.Contains(RemoteMethods.CapabilityAcpInbox, hello.Capabilities);
        Assert.Contains(RemoteMethods.CapabilityUpload, hello.Capabilities);
        Assert.Contains(RemoteMethods.CapabilityAcpSwitchBackend, hello.Capabilities);
        Assert.Contains(RemoteMethods.CapabilityAcpForkAt, hello.Capabilities);
        Assert.Contains(RemoteMethods.CapabilityAcpStopSubagent, hello.Capabilities);
        Assert.Contains(RemoteMethods.CapabilityAcpRetryTurn, hello.Capabilities);
        Assert.Null(hello.TerminalBuild);
    }

    [Fact]
    public async Task Fork_from_an_earlier_turn_shows_that_part_and_hands_it_over_with_the_first_prompt()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var signal = new SemaphoreSlim(0);
        var source = await CreateGuiItemAsync(fixture, "first question");
        using var sourceView = await fixture.Workspace.AttachConversationAsync(source.Id, _ => signal.Release());
        await WaitUntilAsync(() => fixture.SessionFactory.LastSession is { CompletedPromptCount: 1 }, signal);
        await fixture.Workspace.PromptAsync(new AcpPromptMessage { ItemId = source.Id, Text = "second question" });
        await WaitUntilAsync(() => fixture.SessionFactory.LastSession is { CompletedPromptCount: 2 }, signal);
        var sourceSession = fixture.SessionFactory.LastSession;
        var entries = await ReadEntriesAsync(fixture, source.Id);

        var fork = await fixture.Workspace.ForkConversationAsync(
            new AcpForkRequestMessage { ItemId = source.Id, UpToEntryId = entries[1].Id },
            TestContext.Current.CancellationToken);

        var updates = new ConcurrentQueue<AcpUpdateMessage>();
        using var forkView = await fixture.Workspace.AttachConversationAsync(fork.ItemId, u =>
        {
            updates.Enqueue(u);
            signal.Release();
        });
        Assert.Equal(["first question", "Echo: first question"], forkView.Snapshot.Entries.Select(static e => e.Text));
        Assert.False(string.IsNullOrEmpty(forkView.Snapshot.PendingHandoffBanner));

        await fixture.Workspace.PromptAsync(new AcpPromptMessage { ItemId = fork.ItemId, Text = "go on" });
        await WaitUntilAsync(
            () => fixture.SessionFactory.LastSession is { CompletedPromptCount: 1 } session && !ReferenceEquals(session, sourceSession),
            signal);
        await fixture.Workspace.PromptAsync(new AcpPromptMessage { ItemId = fork.ItemId, Text = "and on" });
        await WaitUntilAsync(() => fixture.SessionFactory.LastSession is { CompletedPromptCount: 2 }, signal);

        var prompts = fixture.SessionFactory.LastSession!.Prompts;
        Assert.StartsWith("<session_handoff>", prompts[0].Text, StringComparison.Ordinal);
        Assert.EndsWith("go on", prompts[0].Text, StringComparison.Ordinal);
        Assert.Contains("first question", prompts[0].Text, StringComparison.Ordinal);
        Assert.DoesNotContain("second question", prompts[0].Text, StringComparison.Ordinal);
        Assert.Equal("and on", prompts[1].Text);
        Assert.Contains(updates, static u => u.PendingHandoffBanner == "");
        // People only see what they wrote.
        Assert.Contains(await ReadEntriesAsync(fixture, fork.ItemId), static e => e is { Kind: AcpEntryKinds.User, Text: "go on" });
        Assert.Equal(4, (await ReadEntriesAsync(fixture, source.Id)).Count);
    }

    [Fact]
    public async Task Fork_hands_the_conversation_over_again_when_the_first_prompt_fails()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var signal = new SemaphoreSlim(0);
        var source = await CreateGuiItemAsync(fixture, "first question");
        using var sourceView = await fixture.Workspace.AttachConversationAsync(source.Id, _ => signal.Release());
        await WaitUntilAsync(() => fixture.SessionFactory.LastSession is { CompletedPromptCount: 1 }, signal);
        fixture.SessionFactory.OnCreate = static session =>
            session.NextPromptHandler = static (_, _, _) => throw new InvalidOperationException("rate limited");
        var fork = await fixture.Workspace.ForkConversationAsync(source.Id, TestContext.Current.CancellationToken);
        using var forkView = await fixture.Workspace.AttachConversationAsync(fork.ItemId, _ => signal.Release());

        await fixture.Workspace.PromptAsync(new AcpPromptMessage { ItemId = fork.ItemId, Text = "go on" });
        await fixture.Workspace.PromptAsync(new AcpPromptMessage { ItemId = fork.ItemId, Text = "try again" });
        await WaitUntilAsync(() => fixture.SessionFactory.LastSession is { Prompts.Count: 2, CompletedPromptCount: 1 }, signal);

        var retried = fixture.SessionFactory.LastSession!.Prompts[1].Text;
        Assert.StartsWith("<session_handoff>", retried, StringComparison.Ordinal);
        Assert.EndsWith("try again", retried, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Fork_from_a_message_the_host_no_longer_has_is_refused()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var source = await CreateGuiItemAsync(fixture, prompt: null);

        var error = await Assert.ThrowsAsync<RemoteException>(() => fixture.Workspace.ForkConversationAsync(
            new AcpForkRequestMessage { ItemId = source.Id, UpToEntryId = "gone" },
            TestContext.Current.CancellationToken));

        Assert.Equal(RemoteMethods.NotFound, error.Code);
        Assert.Single(await fixture.Workspace.ListItemsAsync(fixture.Project.Id));
    }

    [Fact]
    public async Task Retry_drops_the_reply_and_what_followed_and_sends_the_prompt_with_its_files_again()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var signal = new SemaphoreSlim(0);
        var item = await CreateGuiItemAsync(fixture, prompt: null);
        using var view = await fixture.Workspace.AttachConversationAsync(item.Id, _ => signal.Release());
        var file = Path.Combine(fixture.Project.Path, "shot.png");
        await File.WriteAllTextAsync(file, "png", TestContext.Current.CancellationToken);
        await fixture.Workspace.PromptAsync(new AcpPromptMessage { ItemId = item.Id, Text = "first question", Attachments = [file] });
        await WaitUntilAsync(() => fixture.SessionFactory.LastSession is { CompletedPromptCount: 1 }, signal);
        await fixture.Workspace.PromptAsync(new AcpPromptMessage { ItemId = item.Id, Text = "second question" });
        await WaitUntilAsync(() => fixture.SessionFactory.LastSession is { CompletedPromptCount: 2 }, signal);
        var oldSession = fixture.SessionFactory.LastSession;
        var entries = await ReadEntriesAsync(fixture, item.Id);

        await fixture.Workspace.RetryConversationTurnAsync(new AcpRetryTurnMessage { ItemId = item.Id, EntryId = entries[1].Id });
        await WaitUntilAsync(
            () => fixture.SessionFactory.LastSession is { CompletedPromptCount: 1 } session && !ReferenceEquals(session, oldSession),
            signal);

        var resent = Assert.Single(fixture.SessionFactory.LastSession!.Prompts);
        Assert.Equal("first question", resent.Text);
        Assert.Equal("shot.png", Assert.Single(resent.Attachments!).DisplayName);
        var after = await ReadEntriesAsync(fixture, item.Id);
        Assert.Equal(["first question", null], after.Select(static e => e.Kind == AcpEntryKinds.User ? e.Text : null));
        Assert.DoesNotContain(after, e => entries.Any(old => old.Id == e.Id));
    }

    [Fact]
    public async Task Retry_of_a_later_reply_tells_the_new_session_what_was_said_before()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var signal = new SemaphoreSlim(0);
        var item = await CreateGuiItemAsync(fixture, "first question");
        using var view = await fixture.Workspace.AttachConversationAsync(item.Id, _ => signal.Release());
        await WaitUntilAsync(() => fixture.SessionFactory.LastSession is { CompletedPromptCount: 1 }, signal);
        await fixture.Workspace.PromptAsync(new AcpPromptMessage { ItemId = item.Id, Text = "second question" });
        await WaitUntilAsync(() => fixture.SessionFactory.LastSession is { CompletedPromptCount: 2 }, signal);
        var oldSession = fixture.SessionFactory.LastSession;
        var entries = await ReadEntriesAsync(fixture, item.Id);

        await fixture.Workspace.RetryConversationTurnAsync(new AcpRetryTurnMessage { ItemId = item.Id, EntryId = entries[^1].Id });
        await WaitUntilAsync(
            () => fixture.SessionFactory.LastSession is { CompletedPromptCount: 1 } session && !ReferenceEquals(session, oldSession),
            signal);

        var resent = Assert.Single(fixture.SessionFactory.LastSession!.Prompts).Text;
        Assert.StartsWith("<session_handoff>", resent, StringComparison.Ordinal);
        Assert.Contains("first question", resent, StringComparison.Ordinal);
        Assert.EndsWith("second question", resent, StringComparison.Ordinal);
        Assert.Equal(4, (await ReadEntriesAsync(fixture, item.Id)).Count);
    }

    [Fact]
    public async Task Retry_shows_the_prompt_again_when_the_agent_cannot_start()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var signal = new SemaphoreSlim(0);
        var item = await CreateGuiItemAsync(fixture, "first question");
        using var view = await fixture.Workspace.AttachConversationAsync(item.Id, _ => signal.Release());
        await WaitUntilAsync(() => fixture.SessionFactory.LastSession is { CompletedPromptCount: 1 }, signal);
        var entries = await ReadEntriesAsync(fixture, item.Id);
        fixture.SessionFactory.NextStartException = new InvalidOperationException("agent is gone");

        await fixture.Workspace.RetryConversationTurnAsync(new AcpRetryTurnMessage { ItemId = item.Id, EntryId = entries[1].Id });
        await WaitUntilAsync(
            () => ReadEntriesAsync(fixture, item.Id).GetAwaiter().GetResult() is [_, { ErrorText: "agent is gone" }],
            signal);

        var failed = await ReadEntriesAsync(fixture, item.Id);
        Assert.Equal("first question", failed[0].Text);

        // And it can be regenerated from there.
        await fixture.Workspace.RetryConversationTurnAsync(new AcpRetryTurnMessage { ItemId = item.Id, EntryId = failed[1].Id });
        await WaitUntilAsync(() => fixture.SessionFactory.LastSession is { CompletedPromptCount: 1, IsConnected: true }, signal);
        Assert.Equal("first question", Assert.Single(fixture.SessionFactory.LastSession!.Prompts).Text);
    }

    [Fact]
    public async Task Subagents_are_reported_with_their_steps_and_can_be_stopped()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var signal = new SemaphoreSlim(0);
        var updates = new ConcurrentQueue<AcpUpdateMessage>();
        var item = await CreateGuiItemAsync(fixture, prompt: null);
        using var view = await fixture.Workspace.AttachConversationAsync(item.Id, u =>
        {
            updates.Enqueue(u);
            signal.Release();
        });
        await WaitUntilAsync(() => fixture.SessionFactory.LastSession is { IsConnected: true }, signal);
        var session = fixture.SessionFactory.LastSession!;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.NextPromptHandler = async (_, _, ct) =>
        {
            foreach (var id in new[] { "task-1", "task-2" })
            {
                session.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                {
                    ToolCallId = id,
                    Name = "Task",
                    Status = "in_progress",
                    IsSubagentLaunch = true,
                    SubagentType = "explorer",
                    SubagentPrompt = "Look around",
                    Description = "Explore " + id,
                }));
            }

            session.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
            {
                ToolCallId = "read-1",
                ParentToolCallId = "task-1",
                Name = "Read",
                Kind = "read",
                Description = "README.md",
                Status = "in_progress",
            }));
            await release.Task.WaitAsync(ct);
            return new AcpPromptResult { StopReason = "end_turn" };
        };
        await fixture.Workspace.PromptAsync(new AcpPromptMessage { ItemId = item.Id, Text = "explore" });
        await WaitUntilAsync(() => Latest()?.Any(static s => s.Steps is { Count: 1 }) == true, signal);

        var first = Latest()![0];
        Assert.Equal(("task-1", "explorer", "Explore task-1", "Look around", "running"), (first.Id, first.AgentType, first.Description, first.Prompt, first.Status));
        Assert.Equal(("Read", "README.md"), (first.Steps![0].ToolName, first.Steps[0].Target));

        await fixture.Workspace.StopSubagentAsync(new AcpStopSubagentMessage { ItemId = item.Id, SubagentId = "task-1" });
        await WaitUntilAsync(() => Latest()![0].Status == "interrupted", signal);
        Assert.Equal("running", Latest()![1].Status);
        await Assert.ThrowsAsync<RemoteException>(() =>
            fixture.Workspace.StopSubagentAsync(new AcpStopSubagentMessage { ItemId = item.Id, SubagentId = "nobody" }));

        // Cancelling the turn ends the rest, which the agent never reports.
        await fixture.Workspace.CancelTurnAsync(item.Id);
        await WaitUntilAsync(() => Latest()![1].Status == "interrupted", signal);
        using var second = await fixture.Workspace.AttachConversationAsync(item.Id, static _ => { });
        Assert.Equal(2, second.Snapshot.Subagents?.Count);

        List<AcpSubagentMessage>? Latest() => updates.LastOrDefault(static u => u.Subagents is not null)?.Subagents;
    }

    private static Task<ItemMessage> CreateGuiItemAsync(TestFixture fixture, string? prompt) =>
        fixture.Workspace.CreateItemAsync(new CreateItemMessage
        {
            ProjectId = fixture.Project.Id,
            Kind = ItemKinds.Agent,
            AgentId = "fake-acp",
            Surface = ItemSurfaces.Gui,
            Prompt = prompt,
        });

    private static async Task<List<AcpEntryMessage>> ReadEntriesAsync(TestFixture fixture, string itemId) =>
        (await fixture.Workspace.ReadConversationHistoryAsync(new AcpHistoryRequestMessage { ItemId = itemId, Limit = 20 })).Entries;

    [Fact]
    public async Task ListAgents_and_CreateItem_expose_SupportsAcp_and_enforce_surface_boundaries()
    {
        await using var fixture = await TestFixture.CreateAsync();

        var agents = await fixture.Workspace.ListAgentsAsync();
        var acpAgent = Assert.Single(agents, a => a.Id == "fake-acp");
        var termAgent = Assert.Single(agents, a => a.Id == "fake-term");

        Assert.True(acpAgent.SupportsAcp);
        Assert.Equal(ItemSurfaces.Gui, acpAgent.DefaultSurface);
        Assert.Single(acpAgent.Models, m => m.Id == "model-a");

        Assert.False(termAgent.SupportsAcp);
        Assert.Equal(ItemSurfaces.Terminal, termAgent.DefaultSurface);

        // Creating a GUI item for an ACP-capable agent succeeds and returns Surface = "gui".
        var guiItem = await fixture.Workspace.CreateItemAsync(new CreateItemMessage
        {
            ProjectId = fixture.Project.Id,
            Kind = ItemKinds.Agent,
            AgentId = "fake-acp",
            Surface = ItemSurfaces.Gui,
        });
        Assert.Equal(ItemSurfaces.Gui, guiItem.Surface);

        // Creating a GUI item for a terminal-only agent is refused with NotAllowed.
        var ex = await Assert.ThrowsAsync<RemoteException>(() => fixture.Workspace.CreateItemAsync(new CreateItemMessage
        {
            ProjectId = fixture.Project.Id,
            Kind = ItemKinds.Agent,
            AgentId = "fake-term",
            Surface = ItemSurfaces.Gui,
        }));
        Assert.Equal(RemoteMethods.NotAllowed, ex.Code);

        // Terminal attach on a GUI item is refused.
        var termAttachEx = await Assert.ThrowsAsync<RemoteException>(() => fixture.Workspace.AttachAsync(
            guiItem.Id, 80, 24, nativeSnapshot: false, claimSize: false, new NoopSink()));
        Assert.Equal(RemoteMethods.NotAllowed, termAttachEx.Code);

        // Conversation attach on a terminal item is refused.
        var termItem = await fixture.Workspace.CreateItemAsync(new CreateItemMessage
        {
            ProjectId = fixture.Project.Id,
            Kind = ItemKinds.Agent,
            AgentId = "fake-term",
            Surface = ItemSurfaces.Terminal,
        });
        Assert.Equal(ItemSurfaces.Terminal, termItem.Surface);
        var acpAttachEx = await Assert.ThrowsAsync<RemoteException>(() =>
            fixture.Workspace.AttachConversationAsync(termItem.Id, _ => { }));
        Assert.Equal(RemoteMethods.NotAllowed, acpAttachEx.Code);
    }

    [Fact]
    public async Task Session_delegated_from_another_device_keeps_its_origin_on_the_host()
    {
        await using var fixture = await TestFixture.CreateAsync();

        var delegated = await fixture.Workspace.CreateItemAsync(new CreateItemMessage
        {
            ProjectId = fixture.Project.Id,
            Kind = ItemKinds.Agent,
            AgentId = "fake-acp",
            Surface = ItemSurfaces.Gui,
            OriginDevice = " MacBook ",
            OriginDeviceId = "dev-mac",
            OriginSession = "Lead",
            OriginSessionId = "lead-1",
        });

        var listed = (await fixture.Workspace.ListItemsAsync(fixture.Project.Id)).Single(i => i.Id == delegated.Id);
        Assert.Equal(
            ("MacBook", "dev-mac", "Lead", "lead-1"),
            (listed.OriginDevice, listed.OriginDeviceId, listed.OriginSession, listed.OriginSessionId));
    }

    [Fact]
    public async Task Headless_acp_conversation_streams_turns_handles_permissions_questions_options_queue_history_and_uploads()
    {
        await using var fixture = await TestFixture.CreateAsync();

        var item = await fixture.Workspace.CreateItemAsync(new CreateItemMessage
        {
            ProjectId = fixture.Project.Id,
            Kind = ItemKinds.Agent,
            AgentId = "fake-acp",
            Surface = ItemSurfaces.Gui,
            Prompt = "initial hello",
        });

        var updates = new ConcurrentQueue<AcpUpdateMessage>();
        var signal = new SemaphoreSlim(0);
        using var attachment = await fixture.Workspace.AttachConversationAsync(item.Id, u =>
        {
            updates.Enqueue(u);
            signal.Release();
        });

        // Wait for startup + initial prompt completion.
        await WaitUntilAsync(
            () => fixture.SessionFactory.LastSession is { CompletedPromptCount: >= 1 }
                && updates.Any(u => u.State == AcpStates.Ready && u.Upserts.Any(e => e.Kind == AcpEntryKinds.Assistant && !e.IsStreaming)),
            signal);

        var fakeSession = fixture.SessionFactory.LastSession!;
        Assert.Equal("initial hello", fakeSession.Prompts[0].Text);

        // Upload an attachment and verify it arrives on the next prompt.
        var uploadBytes = Encoding.UTF8.GetBytes("hello file");
        var uploadedPath = await fixture.Workspace.UploadAsync(item.Id, "up1", "note.txt", uploadBytes, last: true);
        Assert.NotNull(uploadedPath);
        Assert.True(File.Exists(uploadedPath!));

        // Next prompt triggers a permission card + question card + tool call + streaming text.
        fakeSession.NextPromptHandler = async (_, _, ct) =>
        {
            fakeSession.Emit(new AcpTextDeltaEvent("reasoning", "thinking...", null));
            fakeSession.Emit(new AcpTextDeltaEvent("assistant", "Checking file. ", null));
            fakeSession.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
            {
                ToolCallId = "tc1",
                Title = "Read note.txt",
                Kind = "read",
                Status = "completed",
                Stdout = "hello file",
            }));
            fakeSession.Emit(new AcpPlanEvent([new AcpPlanEntry { Id = "p1", Content = "Verify file", Status = "completed" }]));

            var chosenOption = await fakeSession.Callbacks.OnPermissionRequest!(new AcpPermissionRequest
            {
                RequestId = "perm1",
                ToolCall = new AcpToolCallUpdate { ToolCallId = "tc2", Title = "Run build", Command = "dotnet build" },
                Options =
                [
                    new AcpPermissionOption { OptionId = "allow_once", Name = "Allow once", Kind = "allow_once" },
                    new AcpPermissionOption { OptionId = "reject_once", Name = "Reject", Kind = "reject_once" },
                ],
            }, ct);
            Assert.Equal("allow_once", chosenOption);

            var formReply = await fakeSession.Callbacks.OnFormElicitationRequest!(new AcpQuestionRequest
            {
                RequestId = "q1",
                Title = "Pick target",
                Questions =
                [
                    new AcpQuestionItem
                    {
                        Id = "env",
                        Prompt = "Which env?",
                        Options = [new AcpQuestionOption { Id = "prod", Label = "Production" }],
                    },
                ],
            }, ct);
            Assert.Equal(AcpElicitationAction.Accept, formReply.Action);
            Assert.Equal(["prod"], formReply.Answers!["env"]);

            fakeSession.Emit(new AcpTextDeltaEvent("assistant", "All done!", null));
            return new AcpPromptResult { StopReason = "end_turn" };
        };

        await fixture.Workspace.PromptAsync(new AcpPromptMessage
        {
            ItemId = item.Id,
            Text = "run check",
            Attachments = [uploadedPath!],
        });

        // Wait for permission card to appear in ListPendingApprovalsAsync.
        IReadOnlyList<PendingApprovalMessage> pending = [];
        await WaitUntilAsync(async () =>
        {
            pending = await fixture.Workspace.ListPendingApprovalsAsync();
            return pending.Count == 1;
        }, signal);

        Assert.Equal(item.Id, pending[0].ItemId);
        Assert.Equal("Run build", pending[0].Title);
        Assert.Equal("dotnet build", pending[0].Detail);

        // Approve the permission card.
        await fixture.Workspace.RespondAsync(new AcpRespondMessage
        {
            ItemId = item.Id,
            EntryId = pending[0].EntryId,
            OptionId = "allow_once",
        });

        // Wait for question card update and answer it.
        AcpEntryMessage? questionEntry = null;
        await WaitUntilAsync(() =>
        {
            questionEntry = updates.SelectMany(u => u.Upserts).FirstOrDefault(e => e.Kind == AcpEntryKinds.Question && e.Question is { IsResolved: false });
            return questionEntry is not null;
        }, signal);

        await fixture.Workspace.RespondAsync(new AcpRespondMessage
        {
            ItemId = item.Id,
            EntryId = questionEntry!.Id,
            Answers = new Dictionary<string, List<string>> { ["env"] = ["prod"] },
        });

        // Wait for second prompt to complete.
        await WaitUntilAsync(() => fakeSession.CompletedPromptCount >= 2, signal);
        Assert.NotNull(fakeSession.Prompts[1].Attachments);
        Assert.Equal("note.txt", Assert.Single(fakeSession.Prompts[1].Attachments!).DisplayName);

        // Option switching (model + mobile mode-mirrored permission).
        await fixture.Workspace.SetConversationOptionAsync(new AcpSetOptionMessage
        {
            ItemId = item.Id,
            Kind = AcpOptionKinds.Model,
            Value = "model-b",
        });
        Assert.Equal("model-b", fakeSession.SelectedModelId);

        await fixture.Workspace.SetConversationOptionAsync(new AcpSetOptionMessage
        {
            ItemId = item.Id,
            Kind = AcpOptionKinds.Mode,
            Value = PermissionModes.AcceptEdits,
        });
        Assert.Equal(PermissionModes.AcceptEdits, fakeSession.Callbacks.GetActivePermissionMode!());

        // History pagination returns entries in oldest-first order.
        var fullPage = await fixture.Workspace.ReadConversationHistoryAsync(new AcpHistoryRequestMessage
        {
            ItemId = item.Id,
            Limit = 2,
        });
        Assert.Equal(2, fullPage.Entries.Count);
        Assert.True(fullPage.HasEarlier);

        var olderPage = await fixture.Workspace.ReadConversationHistoryAsync(new AcpHistoryRequestMessage
        {
            ItemId = item.Id,
            BeforeId = fullPage.Entries[0].Id,
            Limit = 10,
        });
        Assert.NotEmpty(olderPage.Entries);
        Assert.False(olderPage.HasEarlier);

        // Removing the item closes the conversation and deletes its uploaded files.
        await fixture.Workspace.RemoveItemAsync(item.Id);
        Assert.False(File.Exists(uploadedPath!));
    }

    [Fact]
    public async Task Snapshot_reaches_back_to_the_reply_being_written_when_many_cards_follow_it()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var item = await fixture.Workspace.CreateItemAsync(new CreateItemMessage
        {
            ProjectId = fixture.Project.Id,
            Kind = ItemKinds.Agent,
            AgentId = "fake-acp",
            Surface = ItemSurfaces.Gui,
            Prompt = "hello",
        });
        var signal = new SemaphoreSlim(0);
        using var attachment = await fixture.Workspace.AttachConversationAsync(item.Id, _ => signal.Release());
        await WaitUntilAsync(() => fixture.SessionFactory.LastSession is { CompletedPromptCount: >= 1 }, signal);

        var session = fixture.SessionFactory.LastSession!;
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.NextPromptHandler = async (_, _, ct) =>
        {
            session.Emit(new AcpTextDeltaEvent("assistant", "Working on it. ", null));
            var cards = Enumerable.Range(0, AcpLimits.SnapshotEntries + 5).Select(i => session.Callbacks.OnPermissionRequest!(new AcpPermissionRequest
            {
                RequestId = "perm" + i,
                ToolCall = new AcpToolCallUpdate { ToolCallId = "tc" + i, Title = "Run " + i },
                Options = [new AcpPermissionOption { OptionId = "allow_once", Name = "Allow once", Kind = "allow_once" }],
            }, ct)).ToList();
            asked.SetResult();
            await finish.Task.WaitAsync(ct);
            return new AcpPromptResult { StopReason = "end_turn" };
        };
        await fixture.Workspace.PromptAsync(new AcpPromptMessage { ItemId = item.Id, Text = "go" });
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        using var late = await fixture.Workspace.AttachConversationAsync(item.Id, _ => { });
        Assert.Equal(AcpEntryKinds.Assistant, late.Snapshot.Entries[0].Kind);
        Assert.True(late.Snapshot.Entries[0].IsStreaming);
        Assert.Equal(AcpLimits.SnapshotEntries + 6, late.Snapshot.Entries.Count);
        Assert.True(late.Snapshot.HasEarlier);
        finish.SetResult();
    }

    [Fact]
    public async Task Remote_client_connects_to_cli_host_and_runs_gui_session_end_to_end()
    {
        await using var fixture = await TestFixture.CreateAsync();

        var hostIdentity = DeviceIdentity.Create();
        var mobileIdentity = DeviceIdentity.Create();
        var pairedStore = new PairedPeerStore(null);

        await using var hostService = new RemoteHostService(
            hostIdentity,
            () => new DeviceDescription("CLI Server", DeviceKind.Desktop),
            pairedStore,
            fixture.Workspace,
            HeadlessHostRuntime.BuildHello())
        {
            AutoTrustPeer = (key, _, _) => Task.FromResult(key.Equals(mobileIdentity.PublicKey)),
        };

        var (mobileEnd, hostEnd) = InMemoryTransport.CreatePair();
        var serveTask = hostService.ServeAsync(hostEnd);

        var mobileHello = new HelloMessage
        {
            Protocol = RemoteProtocol.Version,
            MinProtocol = 1,
            MaxProtocol = RemoteProtocol.Version,
            AppVersion = "1.0.test",
            Capabilities =
            [
                RemoteMethods.CapabilityWorkspace,
                RemoteMethods.CapabilityAcpGui,
                RemoteMethods.CapabilityAcpV2,
                RemoteMethods.CapabilityProjectSessions,
                RemoteMethods.CapabilityAcpHistory,
                RemoteMethods.CapabilityAcpInbox,
                RemoteMethods.CapabilityUpload,
                RemoteMethods.CapabilityAcpRetryTurn,
            ],
        };

        await using var client = await RemoteHostClient.ConnectAsync(
            mobileEnd,
            mobileIdentity,
            new DeviceDescription("Phone", DeviceKind.Phone),
            PeerExpectation.Paired(hostIdentity.PublicKey),
            mobileHello);

        Assert.True(client.SupportsAcpGui);
        Assert.True(client.SupportsAcpV2);
        Assert.True(client.SupportsAcpInbox);

        var agents = await client.ListAgentsAsync();
        var acpAgent = Assert.Single(agents, a => a.Id == "fake-acp");
        Assert.True(client.SupportsProjectSessions);
        var ct = TestContext.Current.CancellationToken;
        var saved = Assert.Single((await client.ListProjectSessionsAsync(fixture.Project.Id, ct)).Sessions);
        Assert.Equal("Earlier conversation", saved.Title);
        var resume = new ResumeProjectSessionRequest
        {
            AgentId = saved.AgentId,
            ProjectId = fixture.Project.Id,
            SessionId = saved.SessionId,
        };
        var restored = await client.ResumeProjectSessionAsync(resume, ct);
        Assert.Equal(ItemSurfaces.Gui, restored.Surface);
        Assert.Equal(restored.Id, (await client.ResumeProjectSessionAsync(resume, ct)).Id);
        resume.SessionId = "unrelated";
        await Assert.ThrowsAsync<RemoteException>(() => client.ResumeProjectSessionAsync(resume, ct));
        Assert.True(acpAgent.SupportsAcp);

        var created = await client.CreateItemAsync(new CreateItemMessage
        {
            ProjectId = fixture.Project.Id,
            Kind = ItemKinds.Agent,
            AgentId = "fake-acp",
            Surface = ItemSurfaces.Gui,
        });
        Assert.Equal(ItemSurfaces.Gui, created.Surface);

        var wireUpdates = new ConcurrentQueue<AcpUpdateMessage>();
        var signal = new SemaphoreSlim(0);
        client.AcpUpdated += u =>
        {
            wireUpdates.Enqueue(u);
            signal.Release();
        };

        var snapshot = await client.AttachConversationAsync(created.Id);
        Assert.Equal(AcpProtocolVersions.V2, snapshot.ProtocolVersion);
        Assert.Equal("Fake ACP", snapshot.AgentName);

        await WaitUntilAsync(() => wireUpdates.Any(u => u.State == AcpStates.Ready), signal);

        await client.SendPromptAsync(created.Id, "ping from phone");

        await WaitUntilAsync(() =>
            wireUpdates.Any(u => u.Upserts.Any(e => e.Kind == AcpEntryKinds.Assistant && !e.IsStreaming && (e.Text?.Contains("Echo: ping from phone", StringComparison.Ordinal) ?? false))),
            signal);

        Assert.True(client.SupportsAcpRetryTurn);
        var reply = wireUpdates.SelectMany(static u => u.Upserts).Last(static e => e.Kind == AcpEntryKinds.Assistant);
        await client.RetryTurnAsync(created.Id, reply.Id, TestContext.Current.CancellationToken);
        await WaitUntilAsync(() =>
            wireUpdates.Any(u => u.Removed.Contains(reply.Id))
            && wireUpdates.Any(u => u.Upserts.Any(e => e.Id != reply.Id && e is { Kind: AcpEntryKinds.Assistant, IsStreaming: false })),
            signal);

        await client.DetachConversationAsync(created.Id);
        await hostService.DisposeAsync();
        await serveTask.WaitAsync(TestTimeout);
    }

    [Fact]
    public async Task Queue_management_cancel_turn_and_auth_error_recovery_work_cleanly()
    {
        await using var fixture = await TestFixture.CreateAsync();

        var item = await fixture.Workspace.CreateItemAsync(new CreateItemMessage
        {
            ProjectId = fixture.Project.Id,
            Kind = ItemKinds.Agent,
            AgentId = "fake-acp",
            Surface = ItemSurfaces.Gui,
        });

        var updates = new ConcurrentQueue<AcpUpdateMessage>();
        var signal = new SemaphoreSlim(0);
        var turnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.SessionFactory.NextStartException = new AcpAuthRequiredException(
            "Sign in required",
            [new AcpAuthMethod { Id = "oauth", Name = "OAuth" }]);

        using var attachment = await fixture.Workspace.AttachConversationAsync(item.Id, u =>
        {
            updates.Enqueue(u);
            signal.Release();
        });

        // Initial startup fails with auth error -> State transitions to Error with actionable message.
        await WaitUntilAsync(() => updates.Any(u => u.State == AcpStates.Error && (u.ErrorText?.Contains("OAuth", StringComparison.Ordinal) ?? false)), signal);

        // Next prompt triggers reconnect, succeeds, and holds Turn 1 open so we can exercise queue + cancel.
        fixture.SessionFactory.OnCreate = session =>
        {
            session.NextPromptHandler = async (_, _, ct) =>
            {
                turnStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return new AcpPromptResult { StopReason = "end_turn" };
            };
        };

        await fixture.Workspace.PromptAsync(new AcpPromptMessage { ItemId = item.Id, Text = "turn 1" });
        await turnStarted.Task.WaitAsync(TestTimeout);

        await fixture.Workspace.PromptAsync(new AcpPromptMessage { ItemId = item.Id, Text = "queued A" });
        await fixture.Workspace.PromptAsync(new AcpPromptMessage { ItemId = item.Id, Text = "queued B" });
        await fixture.Workspace.PromptAsync(new AcpPromptMessage { ItemId = item.Id, Text = "queued C" });

        List<AcpQueuedPromptMessage>? latestQueue = null;
        await WaitUntilAsync(() =>
        {
            latestQueue = updates.LastOrDefault(u => u.QueuedPrompts is { Count: 3 })?.QueuedPrompts;
            return latestQueue is { Count: 3 };
        }, signal);

        // Remove queued B and move queued C above queued A.
        var queuedB = Assert.Single(latestQueue!, q => q.Text == "queued B");
        var queuedC = Assert.Single(latestQueue!, q => q.Text == "queued C");
        await fixture.Workspace.ManageQueueAsync(new AcpQueueActionMessage { ItemId = item.Id, Action = AcpQueueActions.Remove, PromptId = queuedB.Id });
        await fixture.Workspace.ManageQueueAsync(new AcpQueueActionMessage { ItemId = item.Id, Action = AcpQueueActions.MoveUp, PromptId = queuedC.Id });

        // Cancel Turn 1 -> marked manual_stop, then queued C runs before queued A.
        await fixture.Workspace.CancelTurnAsync(item.Id);

        var session = fixture.SessionFactory.LastSession!;
        await WaitUntilAsync(() => session.CompletedPromptCount >= 2 && updates.Any(u => u.Upserts.Any(e => e.StopKind == AcpStopKinds.ManualStop)), signal);
        Assert.True(session.CancelCalled);
        Assert.Equal(["turn 1", "queued C", "queued A"], session.Prompts.Select(static p => p.Text).ToArray());
    }

    [Fact]
    public async Task CreateItem_and_attach_apply_global_default_model_when_request_model_is_blank()
    {
        await using var fixture = await TestFixture.CreateAsync();
        fixture.Settings.Update(s => s.Agents.DefaultModel = "model-b");

        var item = await fixture.Workspace.CreateItemAsync(new CreateItemMessage
        {
            ProjectId = fixture.Project.Id,
            Kind = ItemKinds.Agent,
            AgentId = "fake-acp",
            Surface = ItemSurfaces.Gui,
            Title = "Delegated Global Default",
            Model = "   ",
        });

        Assert.Null(item.Model);

        using var signal = new SemaphoreSlim(0);
        var updates = new List<AcpUpdateMessage>();
        using var attachment = await fixture.Workspace.AttachConversationAsync(item.Id, update =>
        {
            lock (updates) updates.Add(update);
            signal.Release();
        });

        await WaitUntilAsync(() =>
        {
            lock (updates)
            {
                return updates.Any(u => u.State == AcpStates.Ready);
            }
        }, signal);

        Assert.Equal("model-b", fixture.SessionFactory.LastSession?.SelectedModelId);
    }

    [Fact]
    public void Mention_context_block_orders_entries_escapes_attributes_and_keeps_the_tool_hints()
    {
        var block = CollabMentionContext.Build(
        [
            new CollabMentionContextEntry(
                CollabMentionKinds.Session, "s1", "@Claude \"Lead\"",
                AgentId: "claude", Surface: "gui", Status: "working", Branch: "feat/login"),
            new CollabMentionContextEntry(CollabMentionKinds.Agent, "codex", "@Codex"),
            new CollabMentionContextEntry(
                CollabMentionKinds.DeviceAgent, "mac/claude", "@Mac/Claude", DeviceName: "MacBook Pro"),
        ]);

        Assert.StartsWith(Environment.NewLine + "<octopus-mentions>", block, StringComparison.Ordinal);
        Assert.Contains("<session order=\"1\" id=\"s1\" label=\"@Claude &quot;Lead&quot;\" agent=\"claude\" surface=\"gui\" status=\"working\" branch=\"feat/login\" />", block, StringComparison.Ordinal);
        Assert.Contains("<agent order=\"2\" id=\"codex\" label=\"@Codex\" action=\"delegate_or_spawn\" />", block, StringComparison.Ordinal);
        Assert.Contains("<device-agent order=\"3\" device_id=\"mac\" device=\"MacBook Pro\" agent=\"claude\" label=\"@Mac/Claude\" action=\"delegate\" />", block, StringComparison.Ordinal);
        // Host-neutral: the hint names the tools but not their arguments, which differ between hosts.
        Assert.Contains("send_message or read_session with a <session>'s id", block, StringComparison.Ordinal);
        Assert.DoesNotContain("target_session_id", block, StringComparison.Ordinal);
        Assert.Contains("delegate_task(target=<agent>, device=<device_id>", block, StringComparison.Ordinal);
        Assert.EndsWith("</octopus-mentions>", block, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Headless_prompt_resolves_inline_session_mentions_into_the_context_block_without_changing_the_visible_turn()
    {
        await using var fixture = await TestFixture.CreateAsync();

        var item = await fixture.Workspace.CreateItemAsync(new CreateItemMessage
        {
            ProjectId = fixture.Project.Id,
            Kind = ItemKinds.Agent,
            AgentId = "fake-acp",
            Surface = ItemSurfaces.Gui,
            Prompt = "initial hello",
        });
        var peer = await fixture.Workspace.CreateItemAsync(new CreateItemMessage
        {
            ProjectId = fixture.Project.Id,
            Kind = ItemKinds.Agent,
            AgentId = "fake-acp",
            Surface = ItemSurfaces.Gui,
            Title = "Reviewer",
        });

        var updates = new ConcurrentQueue<AcpUpdateMessage>();
        var signal = new SemaphoreSlim(0);
        using var attachment = await fixture.Workspace.AttachConversationAsync(item.Id, u =>
        {
            updates.Enqueue(u);
            signal.Release();
        });
        await WaitUntilAsync(() => fixture.SessionFactory.LastSession is { CompletedPromptCount: >= 1 }, signal);

        const string prompt = "请 @Fake ACP（Reviewer） 看一下";
        await fixture.Workspace.PromptAsync(new AcpPromptMessage
        {
            ItemId = item.Id,
            Text = prompt,
            Mentions =
            [
                new AcpMentionMessage
                {
                    Kind = CollabMentionKinds.Session,
                    TargetId = peer.Id,
                    Text = "@Fake ACP（Reviewer）",
                    AgentId = "fake-acp",
                },
            ],
        });

        await WaitUntilAsync(() => fixture.SessionFactory.LastSession is { CompletedPromptCount: >= 2 }, signal);
        var sent = fixture.SessionFactory.LastSession!.Prompts[^1].Text;
        Assert.StartsWith(prompt, sent, StringComparison.Ordinal);
        Assert.Contains("<octopus-mentions>", sent, StringComparison.Ordinal);
        Assert.Contains($"id=\"{peer.Id}\"", sent, StringComparison.Ordinal);
        Assert.Contains("label=\"@Fake ACP（Reviewer）\"", sent, StringComparison.Ordinal);
        Assert.Contains("status=\"idle\"", sent, StringComparison.Ordinal);

        // The person's turn keeps exactly what they wrote; the block is model context only.
        var history = await fixture.Workspace.ReadConversationHistoryAsync(new AcpHistoryRequestMessage
        {
            ItemId = item.Id,
            Limit = 10,
        });
        var userTurn = Assert.Single(history.Entries, e => e.Kind == AcpEntryKinds.User && e.Text == prompt);
        Assert.Equal(prompt, userTurn.Text);
    }

    [Fact]
    public async Task Turn_lifecycle_broadcasts_telemetry_live_on_completion_and_on_reattach()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var signal = new SemaphoreSlim(0);
        var updates = new ConcurrentQueue<AcpUpdateMessage>();
        var item = await CreateGuiItemAsync(fixture, prompt: null);
        using var view = await fixture.Workspace.AttachConversationAsync(item.Id, u =>
        {
            updates.Enqueue(u);
            signal.Release();
        });
        await WaitUntilAsync(() => fixture.SessionFactory.LastSession is { IsConnected: true }, signal);
        var session = fixture.SessionFactory.LastSession!;

        session.NextPromptHandler = async (_, _, ct) =>
        {
            session.Emit(new AcpTextDeltaEvent("assistant", new string('a', 120), null));
            session.Emit(new AcpToolCallEvent(new AcpToolCallUpdate { ToolCallId = "tool-1", Title = "Read", Status = "in_progress" }));
            await Task.Delay(30, ct);
            session.Emit(new AcpToolCallEvent(new AcpToolCallUpdate { ToolCallId = "tool-1", Status = "completed" }) { IsToolCallUpdate = true });
            session.Emit(new AcpUsageEvent(new AcpContextUsage { Used = 50_000, Size = 200_000, CostAmount = 0.25, CostCurrency = "USD" }));
            return new AcpPromptResult
            {
                StopReason = "end_turn",
                Usage = new AcpUsage
                {
                    InputTokens = 1_000,
                    CachedReadTokens = 3_000,
                    OutputTokens = 250,
                    ThoughtTokens = 50,
                    TotalTokens = 4_300,
                },
            };
        };

        await fixture.Workspace.PromptAsync(new AcpPromptMessage { ItemId = item.Id, Text = "measure telemetry" });
        await WaitUntilAsync(
            () => updates.Any(static u => u.Telemetry is { IsStreaming: false, TurnCount: 1, TotalTokens: 4_300 }),
            signal);

        Assert.Contains(updates, static u => u.Telemetry is { IsStreaming: true });
        var completed = updates.Last(static u => u.Telemetry is { IsStreaming: false, TurnCount: 1 }).Telemetry!;
        Assert.Equal(1, completed.TurnCount);
        Assert.True(completed.CurrentTps is > 0);
        Assert.False(completed.IsTpsEstimated);
        Assert.Equal(1_000, completed.InputTokens);
        Assert.Equal(250, completed.OutputTokens);
        Assert.Equal(3_000, completed.CachedTokens);
        Assert.Equal(50, completed.ThoughtTokens);
        Assert.Equal(4_300, completed.TotalTokens);
        Assert.NotNull(completed.CacheHitRate);
        Assert.InRange(completed.CacheHitRate!.Value, 0.74, 0.76);
        Assert.Equal(50_000, completed.ContextUsed);
        Assert.Equal(200_000, completed.ContextSize);
        Assert.Equal(0.25m, completed.CostAmount);
        Assert.Equal("USD", completed.CostCurrency);

        // Re-attaching receives the full accumulated telemetry snapshot immediately.
        using var reattached = await fixture.Workspace.AttachConversationAsync(item.Id, _ => { });
        var snap = reattached.Snapshot.Telemetry;
        Assert.NotNull(snap);
        Assert.False(snap.IsStreaming);
        Assert.Equal(1, snap.TurnCount);
        Assert.Equal(4_300, snap.TotalTokens);
        Assert.Equal(50_000, snap.ContextUsed);
        Assert.Equal(200_000, snap.ContextSize);
        Assert.Equal(0.25m, snap.CostAmount);

        // Reset clears host telemetry and broadcasts a clean snapshot.
        await fixture.Conversations.Find(item.Id)!.ResetConversationAsync();
        await WaitUntilAsync(
            () => updates.LastOrDefault(static u => u.Telemetry is not null)?.Telemetry is { TurnCount: 0, TotalTokens: 0, IsStreaming: false },
            signal);
    }

    [Fact]
    public async Task Cumulative_usage_and_compaction_broadcast_telemetry_and_replays_do_not_start_streaming()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var signal = new SemaphoreSlim(0);
        var updates = new ConcurrentQueue<AcpUpdateMessage>();
        var item = await CreateGuiItemAsync(fixture, prompt: null);
        using var view = await fixture.Workspace.AttachConversationAsync(item.Id, u =>
        {
            updates.Enqueue(u);
            signal.Release();
        });
        await WaitUntilAsync(() => fixture.SessionFactory.LastSession is { IsConnected: true }, signal);
        var session = fixture.SessionFactory.LastSession!;

        // Replayed text outside an active turn must not mark the session as streaming.
        session.Emit(new AcpTextDeltaEvent("assistant", "replayed text", null) { IsReplay = true });
        Assert.False(fixture.Telemetry.Get(item.Id)?.IsStreaming);

        // Cumulative usage event (e.g. Cognition/Devin turn_stats) updates and broadcasts totals.
        session.Emit(new AcpCumulativeUsageEvent(new AcpUsage
        {
            InputTokens = 2_000,
            CachedReadTokens = 8_000,
            OutputTokens = 400,
            ThoughtTokens = 100,
            TotalTokens = 10_500,
        }));
        await WaitUntilAsync(
            () => updates.Any(static u => u.Telemetry is { TotalTokens: 10_500, InputTokens: 2_000, CachedTokens: 8_000 }),
            signal);

        // Context usage followed by compaction broadcasts the post-compaction token count.
        session.Emit(new AcpUsageEvent(new AcpContextUsage { Used = 150_000, Size = 200_000, CostAmount = 0.4, CostCurrency = "USD" }));
        session.Emit(new AcpCompactionEvent(new AcpCompactionUpdate { Status = "completed", PostTokens = 24_000 }));
        await WaitUntilAsync(
            () => updates.Any(static u => u.Telemetry is { ContextUsed: 24_000, ContextSize: 200_000 }),
            signal);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, SemaphoreSlim signal)
    {
        using var cts = new CancellationTokenSource(TestTimeout);
        while (!condition())
        {
            await signal.WaitAsync(TimeSpan.FromMilliseconds(50), cts.Token);
        }
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, SemaphoreSlim signal)
    {
        using var cts = new CancellationTokenSource(TestTimeout);
        while (!await condition())
        {
            await signal.WaitAsync(TimeSpan.FromMilliseconds(50), cts.Token);
        }
    }

    private sealed class SavedSource(string root) : ISessionSource
    {
        public string AgentId => "fake-acp";
        public string DefaultDirectory(string home) => root;

        public Task<IReadOnlyList<AgentSessionInfo>> ListAsync(
            string accountDirectory, string projectPath, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AgentSessionInfo>>(projectPath == root
                ? [new AgentSessionInfo(AgentId, root, "saved-id", "Earlier conversation", DateTimeOffset.UnixEpoch,
                    DateTimeOffset.UnixEpoch, 1, null, null, Path.Combine(root, "private.jsonl"))]
                : []);

        public Task<SessionTranscript> ReadAsync(AgentSessionInfo session, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class TestFixture : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        public string TempDir { get; }
        public Project Project { get; }
        public FakeAcpSessionFactory SessionFactory { get; }
        public HeadlessHostWorkspace Workspace { get; }
        public HeadlessAcpManager Conversations => _services.GetRequiredService<HeadlessAcpManager>();
        public ISessionTelemetryService Telemetry => _services.GetRequiredService<ISessionTelemetryService>();
        public ISettingsStore Settings => _services.GetRequiredService<ISettingsStore>();

        private TestFixture(ServiceProvider services, string tempDir, Project project, FakeAcpSessionFactory sessionFactory, HeadlessHostWorkspace workspace)
        {
            _services = services;
            TempDir = tempDir;
            Project = project;
            SessionFactory = sessionFactory;
            Workspace = workspace;
        }

        public static async Task<TestFixture> CreateAsync()
        {
            var tempDir = Directory.CreateTempSubdirectory("octopus-cli-acp-").FullName;
            var dataDir = Path.Combine(tempDir, "data");
            var projectDir = Path.Combine(tempDir, "repo");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(projectDir);

            var acpDef = new AgentDefinition
            {
                Id = "fake-acp",
                Name = "Fake ACP",
                Acp = new AgentAcpDefinition
                {
                    Mode = "native",
                    Dialect = "generic",
                    Args = ["acp"],
                    PermissionStrategy = AcpPermissionStrategy.ClientApproval,
                },
                Capabilities = new AgentCapabilities
                {
                    Model = new ModelCapability
                    {
                        Options =
                        [
                            new AgentOption { Id = "model-a", Label = "Model A" },
                            new AgentOption { Id = "model-b", Label = "Model B" },
                        ],
                    },
                },
            };

            var termDef = new AgentDefinition
            {
                Id = "fake-term",
                Name = "Fake Terminal",
            };

            var services = new ServiceCollection();
            if (OperatingSystem.IsMacOS()) services.AddMacOSPlatform();
            else if (OperatingSystem.IsWindows()) services.AddWindowsPlatform();
            else services.AddLinuxPlatform();

            var paths = new FixedAppPaths(dataDir);
            services.Replace(ServiceDescriptor.Singleton<IAppPaths>(paths));
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(paths)));
            services.Replace(ServiceDescriptor.Singleton<IExecutableLocator>(new FakeExecutableLocator()));
            services.Replace(ServiceDescriptor.Singleton<ILoginEnvironment>(new FakeLoginEnvironment()));

            services.AddSingleton<IProjectStore, JsonProjectStore>();
            services.AddSingleton<ISettingsStore, JsonSettingsStore>();
            services.AddSingleton<IAccountStore, JsonAccountStore>();
            services.AddSingleton<IProviderStore, JsonProviderStore>();
            services.AddSingleton<IFileTreeService, FileTreeService>();
            services.AddSingleton<IGitService, GitService>();
            services.AddOctopusAgents();
            services.AddSingleton<ISessionSource>(new SavedSource(projectDir));
            services.AddOctopusAcp();
            services.AddOctopusTerminal();
            services.AddMiniPtyTerminal();

            var sessionFactory = new FakeAcpSessionFactory();
            services.Replace(ServiceDescriptor.Singleton<IAgentCatalog>(new FakeAgentCatalog([acpDef, termDef])));
            services.Replace(ServiceDescriptor.Singleton<IAgentScanner>(new FakeAgentScanner([
                new AgentInstallation { AgentId = "fake-acp", Path = "/usr/local/bin/fake-acp", Version = "1.0.0" },
                new AgentInstallation { AgentId = "fake-term", Path = "/usr/local/bin/fake-term", Version = "1.0.0" },
            ])));
            services.Replace(ServiceDescriptor.Singleton<IAcpSessionFactory>(sessionFactory));
            services.Replace(ServiceDescriptor.Singleton<IAgentBackendResolver>(new FakeBackendResolver()));
            services.AddSingleton<ISessionTelemetryService, SessionTelemetryService>();
            services.AddSingleton<HeadlessAcpManager>();
            services.AddSingleton<HeadlessHostWorkspace>();

            var provider = services.BuildServiceProvider();
            var settingsStore = provider.GetRequiredService<ISettingsStore>();
            settingsStore.Load();
            settingsStore.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);
            settingsStore.Flush();

            var project = new Project { Id = "proj1", Name = "repo", Path = projectDir, Items = [] };
            var projectStore = provider.GetRequiredService<IProjectStore>();
            await projectStore.SaveAsync(new ProjectsDocument { Projects = [project] });

            var workspace = provider.GetRequiredService<HeadlessHostWorkspace>();
            await workspace.InitializeAsync();
            return new TestFixture(provider, tempDir, project, sessionFactory, workspace);
        }

        public async ValueTask DisposeAsync()
        {
            await _services.DisposeAsync();
            try { Directory.Delete(TempDir, recursive: true); } catch { }
        }
    }

    private sealed class FakeAcpSessionFactory : IAcpSessionFactory
    {
        public FakeAcpSession? LastSession { get; private set; }
        public Exception? NextStartException { get; set; }
        public Action<FakeAcpSession>? OnCreate { get; set; }

        public IAcpSession Create(AcpLaunchPlan plan, AcpSessionCallbacks callbacks)
        {
            var startEx = NextStartException;
            NextStartException = null;
            var session = new FakeAcpSession(plan, callbacks) { StartException = startEx };
            OnCreate?.Invoke(session);
            LastSession = session;
            return session;
        }
    }

    private sealed class FakeAcpSession(AcpLaunchPlan plan, AcpSessionCallbacks callbacks) : IAcpSession
    {
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _completedPrompts;

        public AcpSessionCallbacks Callbacks { get; } = callbacks;
        public Exception? StartException { get; init; }
        public bool CancelCalled { get; private set; }
        public List<(string Text, IReadOnlyList<AcpPromptAttachment>? Attachments)> Prompts { get; } = [];
        public Func<string, IReadOnlyList<AcpPromptAttachment>?, CancellationToken, Task<AcpPromptResult>>? NextPromptHandler { get; set; }
        public string? SelectedModelId { get; private set; } = "model-a";
        public int CompletedPromptCount => Volatile.Read(ref _completedPrompts);

        public event Action<AcpRuntimeEvent>? EventReceived;
        public bool IsConnected { get; private set; }
        public Task ProcessExited => _exited.Task;
        public string? SessionId { get; private set; }
        public AcpInitializeResult? Initialized { get; private set; }
        public AcpSessionModeState? Modes => null;
        public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => [];
        public AcpSessionModelState? Models => new()
        {
            CurrentModelId = SelectedModelId ?? "model-a",
            AvailableModels =
            [
                new AcpModelInfo { ModelId = "model-a", Name = "Model A" },
                new AcpModelInfo { ModelId = "model-b", Name = "Model B" },
            ],
        };
        public IReadOnlyList<AcpAvailableCommand> AvailableCommands => [new AcpAvailableCommand { Name = "review", Description = "Review changes" }];
        public IAcpDialect Dialect => GenericAcpDialect.Instance;
        public string SourceLabel => plan.SourceLabel;

        public void Emit(AcpRuntimeEvent evt) => EventReceived?.Invoke(evt);

        public string? RequestedSessionId { get; private set; }

        public Task<AcpSessionStartResult> StartAsync(string workingDirectory, IReadOnlyList<string>? additionalDirectories = null, string? resumeSessionId = null, CancellationToken cancellationToken = default)
        {
            if (StartException is not null)
            {
                return Task.FromException<AcpSessionStartResult>(StartException);
            }

            IsConnected = true;
            RequestedSessionId = resumeSessionId;
            SessionId = "sess-1";
            Initialized = new AcpInitializeResult();
            return Task.FromResult(new AcpSessionStartResult
            {
                Kind = "new",
                SessionId = SessionId,
                Models = Models,
            });
        }

        public async Task<AcpPromptResult> PromptAsync(string text, IReadOnlyList<AcpPromptAttachment>? attachments = null, CancellationToken cancellationToken = default)
        {
            Prompts.Add((text, attachments));
            var handler = NextPromptHandler;
            NextPromptHandler = null;
            AcpPromptResult result;
            if (handler is not null)
            {
                result = await handler(text, attachments, cancellationToken);
            }
            else
            {
                Emit(new AcpTextDeltaEvent("assistant", $"Echo: {text}", null));
                result = new AcpPromptResult { StopReason = "end_turn" };
            }
            Interlocked.Increment(ref _completedPrompts);
            return result;
        }

        public Task CancelAsync()
        {
            CancelCalled = true;
            return Task.CompletedTask;
        }
        public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default)
        {
            SelectedModelId = modelId;
            return Task.CompletedTask;
        }

        public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task AuthenticateAsync(string methodId, IReadOnlyDictionary<string, string>? meta = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LogoutAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AcpSessionListResult> ListSessionsAsync(string? workingDirectory = null, string? cursor = null, CancellationToken cancellationToken = default) => Task.FromResult(new AcpSessionListResult());
        public Task<AcpSessionStartResult> ForkSessionAsync(string? workingDirectory = null, string? cursorId = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AcpSessionStartResult> ForkSessionInSeparateProcessAsync(string sourceSessionId, string workingDirectory, IReadOnlyDictionary<string, string?> environmentOverrides, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task CloseSessionAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ArchiveSessionAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public AcpTerminalSnapshot? TryGetTerminalSnapshot(string terminalId) => null;
        public string GetStderrSnapshot() => "";

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            _exited.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeAgentCatalog(IReadOnlyList<AgentDefinition> defs) : IAgentCatalog
    {
        public IReadOnlyList<AgentDefinition> Definitions => defs;
        public event EventHandler? Changed { add { } remove { } }
        public AgentDefinition? Find(string agentId) => defs.FirstOrDefault(d => string.Equals(d.Id, agentId, StringComparison.OrdinalIgnoreCase));
        public void Reload() { }
    }

    private sealed class FakeAgentScanner(IReadOnlyList<AgentInstallation> installs) : IAgentScanner
    {
        public AgentScanResult Current { get; } = new() { Installations = [.. installs] };
        public bool IsScanning => false;
        public event EventHandler? Changed { add { } remove { } }
        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public AgentInstallation? Find(string agentId) => installs.FirstOrDefault(i => string.Equals(i.AgentId, agentId, StringComparison.OrdinalIgnoreCase));
    }

    private sealed class FakeBackendResolver : IAgentBackendResolver
    {
        public string? ResolvePreferredBackendRef(AgentDefinition definition, AgentProfile profile, Project? project = null) => null;
        public string? DescribeBackend(AgentDefinition definition, string? backendRef) => null;
        public string? ResolveEffectiveAccountId(AgentDefinition definition, AgentProfile profile, Project? project = null, AgentLaunchOptions? launch = null) => null;
        public Task<ResolvedAgentBackend> ResolveAsync(AgentDefinition definition, AgentProfile profile, Project? project = null, AgentLaunchOptions? launch = null, CancellationToken cancellationToken = default, string? defaultModel = null) =>
            Task.FromResult(new ResolvedAgentBackend("", false, definition.Name, null, null, new Dictionary<string, string>(), [], null, []));
    }

    private sealed class FakeExecutableLocator : IExecutableLocator
    {
        public IReadOnlyList<string> FindAll(string name, string? pathVariable) => [$"/usr/local/bin/{name}"];
    }

    private sealed class FakeLoginEnvironment : ILoginEnvironment
    {
        public Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> { ["PATH"] = "/usr/local/bin:/usr/bin" });
    }

    private sealed class NoopSink : ISessionSink
    {
        public void Output(ulong position, ReadOnlySpan<byte> bytes) { }
        public void Resized(ulong position, int columns, int rows) { }
        public void Reset(ulong position) { }
        public void Exited(int? exitCode) { }
    }
}
