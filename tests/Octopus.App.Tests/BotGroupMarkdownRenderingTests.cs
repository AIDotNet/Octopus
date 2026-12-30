using AwA.Arc;
using AwAUI;
using AwAUI.UI;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.Core.Bots;
using StreamMark.AwAUI;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Verifies Markdown rendering for historical and streaming Bot Group turns and Bot Detail messages (#570).</summary>
public sealed class BotGroupMarkdownRenderingTests
{
    [Fact]
    public void BotGroupRoom_renders_historical_turn_replies_with_StreamMark_Markdown()
    {
        using var session = AwTestApp.Fresh();

        var localWorkingDir = Path.Combine(session.Paths.Root, "bot-work");
        Directory.CreateDirectory(localWorkingDir);
        var bot = new BotDefinition
        {
            Id = "bot-1",
            Name = "Architect",
            Slug = "architect",
            AgentId = "claude",
            Color = "#5B5BD6",
            WorkingDirectory = localWorkingDir,
        };
        var group = new BotGroupDefinition
        {
            Id = "grp-md-1",
            Name = "Design Room",
            WorkingDirectory = localWorkingDir,
            Members = [new BotGroupMember { BotId = bot.Id, ChatId = "chat-1" }],
        };

        var replyMarkdown = """
            ## Summary

            - **Item A** with `inline_code`
            - Item B

            ```csharp
            var answer = 42;
            ```
            """;

        var message = new BotGroupMessage
        {
            Id = "msg-1",
            GroupId = group.Id,
            Sequence = 1,
            IsOwner = true,
            Text = "@Architect please summarize",
            Turns =
            [
                new BotGroupTurn
                {
                    OperationId = "op-hist-1",
                    BotId = bot.Id,
                    BotName = bot.Name,
                    BotColor = bot.Color,
                    AgentId = bot.AgentId,
                    ChatId = "chat-1",
                    Status = BotGroupTurnStatus.Completed,
                    Reply = replyMarkdown,
                },
            ],
        };

        var fakeService = new FakeBotGroupService(group, [message]);
        var groupEntry = new AwBotGroupEntry(group.Id, group.Name, "Architect", [bot.Id], localWorkingDir, 1);

        var view = new AwBotGroupRoomView
        {
            GroupService = fakeService,
            Group = groupEntry,
            Members = [bot],
        };

        using var mounted = session.MountNode(view, new Size(1000, 720));
        session.PumpFrames(6);

        var root = mounted.Root.RootElement;
        var turnBubble = FindBySlot(root, "group-turn-bubble");
        Assert.NotNull(turnBubble);

        var markdownHost = FindBySlot(turnBubble!, "group-turn-markdown-body");
        Assert.NotNull(markdownHost);
        Assert.True(markdownHost!.GetBoundingRect().Height > 0, "Expected Markdown turn body to lay out with positive height.");

        var markdownView = FindDescendantOwner<MarkdownView>(markdownHost);
        Assert.NotNull(markdownView);
        var markdown = Assert.IsType<Markdown>(markdownView!.ParentComponent);
        Assert.Null(markdown.Stream);
        Assert.Equal(replyMarkdown, markdown.Text);
        Assert.Equal(Path.GetFullPath(localWorkingDir), markdown.ImageBaseUri);
    }

    [Fact]
    public void BotGroupRoom_streams_live_turn_incrementally_via_MarkdownStream_and_seals_on_completion()
    {
        using var session = AwTestApp.Fresh();

        var bot = new BotDefinition
        {
            Id = "bot-stream",
            Name = "Coder",
            Slug = "coder",
            AgentId = "codex",
            Color = "#0EA5E9",
        };
        var group = new BotGroupDefinition
        {
            Id = "grp-stream-1",
            Name = "Streaming Room",
            Members = [new BotGroupMember { BotId = bot.Id, ChatId = "chat-s1" }],
        };

        var turn = new BotGroupTurn
        {
            OperationId = "op-stream-1",
            BotId = bot.Id,
            BotName = bot.Name,
            BotColor = bot.Color,
            AgentId = bot.AgentId,
            ChatId = "chat-s1",
            Status = BotGroupTurnStatus.Running,
            Reply = null,
        };
        var message = new BotGroupMessage
        {
            Id = "msg-stream-1",
            GroupId = group.Id,
            Sequence = 1,
            IsOwner = true,
            Text = "@Coder write a snippet",
            Turns = [turn],
        };

        var fakeService = new FakeBotGroupService(group, [message]);
        fakeService.SetStreamingPreview(turn.OperationId, "### Plan\n\n- Step 1");
        var groupEntry = new AwBotGroupEntry(group.Id, group.Name, "Coder", [bot.Id], "", 1);

        var view = new AwBotGroupRoomView
        {
            GroupService = fakeService,
            Group = groupEntry,
            Members = [bot],
        };

        using var mounted = session.MountNode(view, new Size(1000, 720));
        session.PumpFrames(6);

        var root = mounted.Root.RootElement;
        var markdownHost = Assert.IsType<Element>(FindBySlot(root, "group-turn-markdown-body"));
        var markdownView = Assert.IsType<MarkdownView>(FindDescendantOwner<MarkdownView>(markdownHost));
        var markdown = Assert.IsType<Markdown>(markdownView.ParentComponent);
        var initialStream = markdown.Stream;
        Assert.NotNull(initialStream);
        Assert.Null(markdown.Text);

        // Push a monotonic streaming update; the same MarkdownStream instance is reused incrementally.
        fakeService.EmitStreaming(group.Id, null, turn.OperationId, "### Plan\n\n- Step 1\n- **Step 2**");
        session.PumpFrames(4);

        var updatedHost = Assert.IsType<Element>(FindBySlot(mounted.Root.RootElement, "group-turn-markdown-body"));
        var updatedView = Assert.IsType<MarkdownView>(FindDescendantOwner<MarkdownView>(updatedHost));
        var updatedMarkdown = Assert.IsType<Markdown>(updatedView.ParentComponent);
        Assert.Same(initialStream, updatedMarkdown.Stream);
        Assert.True(updatedHost.GetBoundingRect().Height > 0);

        // Complete the turn with the final monotonic reply; the stream seals cleanly without flicker.
        turn.Status = BotGroupTurnStatus.Completed;
        turn.Reply = "### Plan\n\n- Step 1\n- **Step 2**\n\nDone.";
        fakeService.EmitChanged(new BotGroupChangedEventArgs(BotGroupChangeKind.Messages, group.Id));
        session.PumpFrames(4);

        var completedHost = Assert.IsType<Element>(FindBySlot(mounted.Root.RootElement, "group-turn-markdown-body"));
        var completedView = Assert.IsType<MarkdownView>(FindDescendantOwner<MarkdownView>(completedHost));
        var completedMarkdown = Assert.IsType<Markdown>(completedView.ParentComponent);
        Assert.Same(initialStream, completedMarkdown.Stream);
        Assert.False(completedMarkdown.IsPaced);
        Assert.True(completedHost.GetBoundingRect().Height > 0);
    }

    [Fact]
    public void BotGroupRoom_remote_member_turn_disables_local_image_base_uri()
    {
        using var session = AwTestApp.Fresh();

        var localWorkingDir = Path.Combine(session.Paths.Root, "local-dir");
        Directory.CreateDirectory(localWorkingDir);
        var remoteSource = new BotGroupMemberReference
        {
            HostId = "host-remote-1",
            BotId = "bot-remote",
            BotName = "Remote Bot",
            BotColor = "#22C55E",
            AgentId = "claude",
        };
        var group = new BotGroupDefinition
        {
            Id = "grp-remote-md",
            Name = "Cross-Host Room",
            WorkingDirectory = localWorkingDir,
            Members = [new BotGroupMember { BotId = remoteSource.MemberId, Source = remoteSource, ChatId = "chat-r1" }],
        };
        var message = new BotGroupMessage
        {
            Id = "msg-r1",
            GroupId = group.Id,
            Sequence = 1,
            IsOwner = true,
            Text = "Check status",
            Turns =
            [
                new BotGroupTurn
                {
                    OperationId = "op-remote-1",
                    BotId = remoteSource.MemberId,
                    Source = remoteSource,
                    BotName = remoteSource.BotName,
                    BotColor = remoteSource.BotColor,
                    AgentId = remoteSource.AgentId,
                    ChatId = "chat-r1",
                    Status = BotGroupTurnStatus.Completed,
                    Reply = "**Remote** reply with `code`.",
                },
            ],
        };

        var fakeService = new FakeBotGroupService(group, [message]);
        var view = new AwBotGroupRoomView
        {
            GroupService = fakeService,
            Group = new AwBotGroupEntry(group.Id, group.Name, "Remote Bot", [remoteSource.MemberId], localWorkingDir, 1),
        };

        using var mounted = session.MountNode(view, new Size(1000, 720));
        session.PumpFrames(6);

        var markdownHost = Assert.IsType<Element>(FindBySlot(mounted.Root.RootElement, "group-turn-markdown-body"));
        var markdownView = Assert.IsType<MarkdownView>(FindDescendantOwner<MarkdownView>(markdownHost));
        var markdown = Assert.IsType<Markdown>(markdownView.ParentComponent);
        Assert.Null(markdown.ImageBaseUri);
        Assert.Equal("**Remote** reply with `code`.", markdown.Text);
    }

    [Fact]
    public void BotGroupRoom_renders_non_owner_top_level_bot_message_with_Markdown()
    {
        using var session = AwTestApp.Fresh();

        var localWorkingDir = Path.Combine(session.Paths.Root, "handoff-work");
        Directory.CreateDirectory(localWorkingDir);
        var bot = new BotDefinition
        {
            Id = "bot-handoff",
            Name = "Reviewer",
            Slug = "reviewer",
            AgentId = "claude",
            Color = "#8B5CF6",
            WorkingDirectory = localWorkingDir,
        };
        var group = new BotGroupDefinition
        {
            Id = "grp-handoff-md",
            Name = "Handoff Room",
            WorkingDirectory = localWorkingDir,
            Members = [new BotGroupMember { BotId = bot.Id, ChatId = "chat-h1" }],
        };
        var handoffMarkdown = "### Handoff\n\nPlease verify **edge case** in `AwBotGroupRoomView.awaui`.";
        var message = new BotGroupMessage
        {
            Id = "msg-handoff-1",
            GroupId = group.Id,
            Sequence = 1,
            IsOwner = false,
            AuthorBotId = bot.Id,
            AuthorBotName = bot.Name,
            Text = handoffMarkdown,
            Turns = [],
        };

        var fakeService = new FakeBotGroupService(group, [message]);
        var view = new AwBotGroupRoomView
        {
            GroupService = fakeService,
            Group = new AwBotGroupEntry(group.Id, group.Name, "Reviewer", [bot.Id], localWorkingDir, 1),
            Members = [bot],
        };

        using var mounted = session.MountNode(view, new Size(1000, 720));
        session.PumpFrames(6);

        var markdownHost = FindBySlot(mounted.Root.RootElement, "group-message-markdown-body");
        Assert.NotNull(markdownHost);
        Assert.True(markdownHost!.GetBoundingRect().Height > 0);
        var markdownView = Assert.IsType<MarkdownView>(FindDescendantOwner<MarkdownView>(markdownHost));
        var markdown = Assert.IsType<Markdown>(markdownView.ParentComponent);
        Assert.Equal(handoffMarkdown, markdown.Text);
        Assert.Equal(Path.GetFullPath(localWorkingDir), markdown.ImageBaseUri);
    }

    [Fact]
    public void BotDetailView_renders_assistant_messages_with_Markdown_and_user_messages_plain()
    {
        using var session = AwTestApp.Fresh();

        var bot = new BotDefinition
        {
            Id = "bot-detail-1",
            Name = "Helper",
            Slug = "helper",
            AgentId = "claude",
            Color = "#6366F1",
            WorkingDirectory = session.Paths.Root,
        };
        var view = new AwBotDetailView
        {
            Bot = bot,
            InitialMessages =
            [
                new AwBotMessageItem("m1", "You", "user", "Explain **bold**", "10:00"),
                new AwBotMessageItem("m2", "Helper", "assistant", "# Answer\n\nUse **Markdown** and `code`.", "10:01"),
            ],
        };

        using var mounted = session.MountNode(view, new Size(920, 680));
        session.PumpFrames(6);

        var root = mounted.Root.RootElement;
        var markdownHost = FindBySlot(root, "bot-detail-markdown-body");
        Assert.NotNull(markdownHost);
        var markdownView = Assert.IsType<MarkdownView>(FindDescendantOwner<MarkdownView>(markdownHost!));
        var markdown = Assert.IsType<Markdown>(markdownView.ParentComponent);
        Assert.Equal("# Answer\n\nUse **Markdown** and `code`.", markdown.Text);
        Assert.True(markdownHost.GetBoundingRect().Height > 0);
    }

    private static Element? FindBySlot(Element root, string slot)
    {
        if (string.Equals(root.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            var found = FindBySlot(child, slot);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static T? FindDescendantOwner<T>(Element root) where T : Component
    {
        for (var component = root.Owner; component is not null; component = component.ParentComponent)
        {
            if (component is T match)
            {
                return match;
            }
        }

        foreach (var child in root.Children)
        {
            if (FindDescendantOwner<T>(child) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private sealed class FakeBotGroupService(BotGroupDefinition group, List<BotGroupMessage> messages) : IBotGroupService
    {
        private readonly Dictionary<string, string> _previews = new(StringComparer.Ordinal);

        public IReadOnlyList<BotGroupDefinition> Groups => [group];
        public BotGroupDefinition? CurrentGroup => group;
        public string? CurrentThreadId => null;

        public event EventHandler<BotGroupChangedEventArgs>? Changed;
        public event EventHandler<BotGroupStreamingEventArgs>? StreamingUpdated;

        public void SetStreamingPreview(string operationId, string previewText) =>
            _previews[operationId] = previewText;

        public void EmitStreaming(string groupId, string? threadId, string operationId, string previewText)
        {
            _previews[operationId] = previewText;
            StreamingUpdated?.Invoke(this, new BotGroupStreamingEventArgs(groupId, threadId, operationId, previewText));
        }

        public void EmitChanged(BotGroupChangedEventArgs args) => Changed?.Invoke(this, args);

        public void Load() { }
        public Task ResumePendingDeliveriesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public BotGroupDefinition? FindGroup(string groupId) =>
            string.Equals(groupId, group.Id, StringComparison.Ordinal) ? group : null;
        public BotGroupDefinition CreateGroup(CreateBotGroupRequest request) => group;
        public Task<BotGroupDefinition> UpdateGroupAsync(UpdateBotGroupRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(group);
        public Task<BotGroupDefinition> SetPermissionModeAsync(string groupId, string? permissionMode, CancellationToken cancellationToken = default) =>
            Task.FromResult(group);
        public Task DeleteGroupAsync(string groupId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<BotGroupThread> CreateThreadAsync(string groupId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new BotGroupThread());
        public Task DeleteThreadAsync(string groupId, string threadId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void SelectGroup(string groupId, string? threadId = null) { }
        public void SetGroupExpanded(string groupId, bool expanded) { }
        public void MarkGroupRead(string groupId) { }
        public BotGroupRoomPage ReadRoom(string groupId, string? threadId = null, long? beforeSequence = null, int limit = 60) =>
            new(group, threadId, messages, [], HasEarlier: false);
        public BotGroupRoomPage ReadRoomWindow(string groupId, string? threadId, long? oldestSequence, int limit) =>
            ReadRoom(groupId, threadId, null, limit);
        public Task<BotGroupMessage> SendMessageAsync(
            string groupId,
            int revision,
            string text,
            string? threadId = null,
            string? messageId = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(messages[0]);
        public Task StopAsync(string groupId, string? threadId = null, string? botId = null, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public Task StopTurnAsync(string groupId, string? threadId, string operationId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public Task StopAllRoomsAsync(string groupId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> ContinueHandoffAsync(string groupId, string pausedMessageId, int extraHops = 3, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);
        public IReadOnlyList<BotGroupPendingApproval> GetPendingApprovals(string? groupId = null, string? threadId = null) => [];
        public bool RespondApproval(string approvalId, string? optionId) => false;
        public string? GetStreamingPreview(string operationId) =>
            _previews.TryGetValue(operationId, out var preview) ? preview : null;
        public IReadOnlyList<BotGroupImpactedFile> GetImpactedFiles(string groupId, string? threadId = null) => [];
        public int TotalPendingApprovalCount() => 0;
        public bool HasWorkingGroups() => messages.Any(static m => m.Turns.Any(static t => t.Status is BotGroupTurnStatus.Queued or BotGroupTurnStatus.Running));
        public bool IsTopicWorking(string groupId, string? threadId) => IsGroupWorking(groupId);
        public bool IsGroupWorking(string groupId) => HasWorkingGroups();
        public Task<BotGroupTurnTrace?> ReadTurnTraceAsync(
            string groupId, string? threadId, string operationId, CancellationToken cancellationToken) =>
            Task.FromResult<BotGroupTurnTrace?>(null);
        public BotGroupMemberLiveActivity? GetMemberLiveActivity(string groupId, string? threadId, string botId) => null;
        public IReadOnlyList<BotGroupSessionEntry> ReadMemberSession(string groupId, string? threadId, string botId, string chatId) => [];
        public string? ResolveHandoffContent(string groupId, BotGroupMessage message) => message.HandoffContent;
    }
}
