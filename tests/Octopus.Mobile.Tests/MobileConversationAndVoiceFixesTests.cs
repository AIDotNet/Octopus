using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Common.Ui;
using Octopus.Mobile.Conversations;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Remote;
using Octopus.Mobile.Voice;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// Regression tests for Task 3/5 (Core conversation UX, streaming Markdown, and voice input):
/// expanded composer Z-order / mention strip / single-editor caret sync, voice+draft stop button &amp; active-turn draft controls,
/// queued edit attachment preservation &amp; canceled-send draft restoration, MobileMarkdownView background flush &amp; stream recovery,
/// extended long-press copy extraction, LoadEarlierVisible anchor preservation, fixed ErrorBanner, AskUserQuestion radio/checkbox &amp; empty submit guard,
/// AgentSwitch system divider, and VoiceComposer/VoiceService/VoiceSettings reliability fixes.
/// </summary>
public sealed class MobileConversationAndVoiceFixesTests
{
    private static (ConversationPage Page, ConversationViewModel ViewModel, RemoteSession Session) OpenDemoConversation(Phone phone)
    {
        phone.Workspace.ConversationStep = TimeSpan.FromMilliseconds(40);
        var station = phone.Workspace.Hosts.Single(host => host.Id == "station");
        var gui = station.Projects[0].Sessions.Single(session => session.IsGui);
        phone.Shell.ShowHost(station);
        phone.Shell.ShowSession(gui);
        Assert.True(Phone.Until(() => phone.Top<ConversationPage>().Model() is ConversationViewModel { IsLoaded: true }));
        var page = phone.Top<ConversationPage>();
        return (page, (ConversationViewModel)page.Model(), gui);
    }

    // ---- 1. Expanded composer Z-order, MentionStrip & active-editor caret sync ----

    [Fact]
    public void Expanded_composer_stacks_below_settings_and_option_sheets_has_mention_strip_and_avoids_dual_caret_clobber()
    {
        using var phone = new Phone();
        var (page, vm, _) = OpenDemoConversation(phone);

        // Open expanded composer first, then open ComposerSettingsSheet & OptionSheet from inside it.
        vm.PromptText = "第一行\n第二行";
        vm.PromptCaretIndex = vm.PromptText.Length;
        Phone.Pump();

        vm.OpenExpandedComposerCommand.Execute(null);
        Assert.True(Phone.Until(() => vm.IsExpandedComposerOpen));

        vm.OpenComposerSettingsCommand.Execute(null);
        Phone.Pump();
        Assert.True(vm.IsComposerSettingsOpen);

        vm.OpenModelPickerCommand.Execute(null);
        Phone.Pump();
        Assert.True(page.IsOptionSheetOpen);

        // What was opened last lies on top, and closes first.
        var order = phone.Screen.Elements().ToList();
        var expandedIdx = order.IndexOf(phone.Screen.Get("ExpandedComposerSheet"));
        var settingsIdx = order.IndexOf(phone.Screen.Get("ComposerSettingsSheet"));
        var optionIdx = order.IndexOf(phone.Screen.Get("OptionSheet"));
        Assert.True(expandedIdx >= 0);
        Assert.True(settingsIdx > expandedIdx, $"Expected ComposerSettingsSheet ({settingsIdx}) above ExpandedComposerSheet ({expandedIdx}).");
        Assert.True(optionIdx > expandedIdx, $"Expected OptionSheet ({optionIdx}) above ExpandedComposerSheet ({expandedIdx}).");

        // Close pickers and test @ mention inside ExpandedComposerSheet.
        Assert.True(phone.Shell.HandleBackRequest());
        Assert.False(page.IsOptionSheetOpen);
        Assert.True(vm.IsComposerSettingsOpen);
        vm.IsComposerSettingsOpen = false;
        Phone.Settle(400);

        Assert.True(phone.Screen.Find("ExpandedMentionTrigger") is not null);
        phone.Screen.TapWhenReady("ExpandedMentionTrigger");
        Assert.True(Phone.Until(() => vm.IsMentionStripOpen && phone.Screen.Find("ExpandedMentionStrip") is not null));

        // Inactive inline PromptField caret resets must NOT overwrite PromptCaretIndex or collapse MentionStrip while expanded is open.
        var caretBefore = vm.PromptCaretIndex;
        phone.Screen.Field("PromptField").SetSelectionRange(0, 0);
        Phone.Pump();
        Assert.Equal(caretBefore, vm.PromptCaretIndex);
        Assert.True(vm.IsMentionStripOpen);

        // Close expanded composer: now inactive ExpandedPromptField caret resets must NOT clobber inline caret.
        vm.CloseExpandedComposerCommand.Execute(null);
        Phone.Pump();
        Assert.False(vm.IsExpandedComposerOpen);

        vm.PromptText = "请 @co";
        vm.PromptCaretIndex = vm.PromptText.Length;
        Assert.True(Phone.Until(() => vm.IsMentionStripOpen));
        var inlineCaret = vm.PromptCaretIndex;
        Phone.Settle(400);
        Assert.Equal(inlineCaret, vm.PromptCaretIndex);
        Assert.True(vm.IsMentionStripOpen);
    }

    [Fact]
    public void Prompt_field_select_all_and_partial_selection_are_not_collapsed_by_caret_sync()
    {
        using var phone = new Phone();
        var (_, vm, _) = OpenDemoConversation(phone);

        vm.PromptText = "hello world";
        Phone.Pump();

        var field = phone.Screen.Field("PromptField");
        field.Focus();
        field.SetSelectionRange(3, 3);
        Phone.Pump();
        Assert.Equal(3, vm.PromptCaretIndex);

        // User-initiated Select All (SelectionStart=0, SelectionEnd=11) updates PromptCaretIndex to 11
        // and must NOT be echoed back into SetSelectionRange(11, 11).
        field.SelectAll();
        Phone.Settle(100);
        Assert.Equal(0, field.SelectionStart);
        Assert.Equal(vm.PromptText.Length, field.SelectionEnd);

        // Partial selection (e.g. long-press word select) must also remain intact.
        field.SetSelectionRange(0, 5);
        Phone.Settle(100);
        Assert.Equal(0, field.SelectionStart);
        Assert.Equal(5, field.SelectionEnd);

        // Programmatic VM caret updates (such as mention/slash insertion) still move the field caret.
        vm.PromptCaretIndex = 6;
        Phone.Settle(100);
        Assert.Equal(6, field.SelectionStart);
        Assert.Equal(6, field.SelectionEnd);
    }

    // ---- 2. Input bar controls (voice + draft + running), active-turn draft actions, queue edit & canceled send ----

    [Fact]
    public void Voice_mode_with_draft_keeps_stop_visible_and_text_mode_exposes_stop_and_send_now_while_running()
    {
        var previousVoice = MobileHost.Voice;
        MobileHost.Voice = new VoiceService(new Dictionary<VoiceEngineKind, IDictationEngine> { [VoiceEngineKind.System] = new StubDictationEngine() });
        try
        {
            using var phone = new Phone();
            var (page, vm, session) = OpenDemoConversation(phone);
            phone.Workspace.ConversationStep = TimeSpan.FromMinutes(1);

            // Demo session starts in Waiting (CanStop == true). Type a draft in text mode.
            Assert.True(vm.CanStop);
            vm.PromptText = "插队紧急修复";
            Phone.Pump();

            // Text mode: right primary button is Send (queue), while contextual ActiveTurnActionBar exposes Stop & Send Now.
            Assert.False(vm.ShowComposerStop);
            Assert.True(vm.ShowComposerSend);
            Assert.True(phone.Screen.Find("SendButton") is not null);
            Assert.True(vm.ShowActiveTurnDraftActions);
            Assert.True(phone.Screen.Find("ActiveTurnActionBar") is not null);
            Assert.True(phone.Screen.Find("DraftStopButton") is not null);
            Assert.True(phone.Screen.Find("DraftSendNowButton") is not null);

            // Switch to voice mode while draft exists and agent is still active: StopButton MUST be visible (not blank!).
            vm.Voice.ToggleVoiceModeCommand.Execute(null);
            Phone.Pump();
            Assert.True(vm.Voice.IsVoiceMode);
            Assert.True(vm.HasComposerInput);
            Assert.True(vm.ShowComposerStop);
            Assert.True(phone.Screen.Find("StopButton") is not null);
            Assert.False(phone.Screen.Find("ActiveTurnActionBar") is not null);

            // Switch back to text mode and trigger Send Now to interrupt immediately.
            vm.Voice.ToggleVoiceModeCommand.Execute(null);
            Phone.Pump();
            Assert.True(vm.CanSendNow);
            phone.Screen.TapWhenReady("DraftSendNowButton");

            var demo = phone.Workspace.Conversations[session.Id];
            Assert.True(Phone.Until(() => demo.Sent.Count > 0 && demo.SentImmediate[^1]));
            Assert.Equal("插队紧急修复", demo.Sent[^1]);
        }
        finally
        {
            MobileHost.Voice = previousVoice;
        }
    }

    [Fact]
    public async Task EditQueued_preserves_attachments_and_OperationCanceled_send_restores_draft_attachments_and_quotes()
    {
        var savedPickFile = MobileHost.PickFile;
        try
        {
            MobileHost.PickFile = _ => Task.FromResult<Terminals.PickedImage?>(
                new Terminals.PickedImage("design.md", System.Text.Encoding.UTF8.GetBytes("# Design")));

            using var phone = new Phone();
            var (_, vm, _) = OpenDemoConversation(phone);
            phone.Workspace.ConversationStep = TimeSpan.FromMinutes(1);

            // Attach a file and queue a prompt while the demo turn is active.
            vm.AttachFileCommand.Execute(null);
            Assert.True(Phone.Until(() => vm.PendingAttachments.Count == 1 && !vm.IsUploading));
            var originalPath = vm.PendingAttachments[0].RemotePath;

            vm.PromptText = "带上附件的排队消息";
            vm.SendCommand.Execute(null);
            Assert.True(Phone.Until(() => vm.QueuedPrompts.Count == 1 && vm.PendingAttachments.Count == 0));
            Assert.True(vm.QueuedPrompts[0].HasAttachments);

            // EditQueued must restore both the text AND the attachment (with its original remote path!).
            vm.EditQueuedCommand.Execute(vm.QueuedPrompts[0]);
            Assert.True(Phone.Until(() => vm.QueuedPrompts.Count == 0));
            Assert.Equal("带上附件的排队消息", vm.PromptText);
            var restoredAttachment = Assert.Single(vm.PendingAttachments);
            Assert.Equal(originalPath, restoredAttachment.RemotePath);
            Assert.Equal("design.md", restoredAttachment.Name);
        }
        finally
        {
            MobileHost.PickFile = savedPickFile;
        }

        // Now verify OperationCanceledException during SendAsync restores draft text, attachments, and quotes.
        var (stubWorkspace, stubSession, stubConv) = CreateStubWorkspace();
        stubConv.SendBehavior = () => Task.FromException(new OperationCanceledException("transport reset"));
        using var nav = new NoopNavigator();
        using var cancelVm = new ConversationViewModel(stubSession, stubWorkspace, nav);
        Assert.True(Phone.Until(() => cancelVm.IsLoaded));

        cancelVm.PromptText = "不能丢失的草稿";
        cancelVm.PendingAttachments.Add(new ConversationAttachmentItem("spec.md", "/repo/spec.md", IsImage: false));
        cancelVm.AddQuote("引用的关键报错");

        await cancelVm.SendCommand.ExecuteAsync(null);

        Assert.Equal("不能丢失的草稿", cancelVm.PromptText);
        Assert.Single(cancelVm.PendingAttachments);
        Assert.Equal("/repo/spec.md", cancelVm.PendingAttachments[0].RemotePath);
        Assert.Single(cancelVm.Quotes);
        Assert.Equal("引用的关键报错", cancelVm.Quotes[0].Text);
        Assert.False(cancelVm.IsSending);
    }

    // ---- 3. Streaming Markdown, copy extraction, LoadEarlier anchor, ErrorBanner, Question, AgentSwitch ----

    [Fact]
    public void MobileMarkdownView_flushes_on_foreground_and_recovers_incremental_streaming_after_non_monotonic_edit()
    {
        MobilePreferences.Current.ResetToDefaults();
        MobileHost.NotifyForegrounded();
        var text = "Hello world";
        var isShown = true;
        var stage = new Stage(() => isShown ? new MobileMarkdownView { IsStreaming = true, Markdown = text } : null);
        try
        {
            // Initial streaming render opens an incremental StreamMark stream.
            using var screen = new Screen(stage, 390, 500);
            var view = Assert.Single(screen.Components<MobileMarkdownView>());
            Assert.Equal(1, view.RestartCount);
            Assert.True(view.IsStreamOpen);

            // Background with SuspendStreamInBackground=true skips streaming updates, then Foregrounded flushes them.
            MobileHost.NotifyBackgrounded();
            text = "Hello world from background";
            stage.Refresh();
            Assert.Equal(0, view.AppendCount);

            MobileHost.NotifyForegrounded();
            Assert.True(Phone.Until(() => view.AppendCount == 1));
            Assert.True(view.IsStreamOpen);
            Assert.Equal(1, view.RestartCount);

            // Non-monotonic edit (prefix changed) restarts an incremental stream instead of permanently degrading to Text = ...
            Thread.Sleep(140);
            text = "Rewritten prefix";
            stage.Refresh();
            Assert.Equal(2, view.RestartCount);
            Assert.True(view.IsStreamOpen);

            // Subsequent monotonic append uses incremental Append() again!
            Thread.Sleep(140);
            var appendsBefore = view.AppendCount;
            text = "Rewritten prefix + streamed delta";
            stage.Refresh();
            Assert.True(view.IsStreamOpen);
            Assert.Equal(appendsBefore + 1, view.AppendCount);

            // Detaching unsubscribes from MobileHost.Foregrounded so background/foreground cycles don't trigger stale work.
            isShown = false;
            stage.Refresh();
            var before = (view.RestartCount, view.AppendCount);
            MobileHost.NotifyBackgrounded();
            MobileHost.NotifyForegrounded();
            Phone.Pump();
            Assert.Equal(before, (view.RestartCount, view.AppendCount));
        }
        finally
        {
            MobileHost.NotifyForegrounded();
            MobilePreferences.Current.ResetToDefaults();
        }
    }

    [Fact]
    public void ExtractCopyableText_handles_work_steps_permissions_questions_agent_switch_and_error_only_turns()
    {
        var thought = ConversationWorkStep.CreateThought("Analyzing stack trace", isActive: false);
        Assert.Equal("Analyzing stack trace", ConversationCopyText.Of(thought));

        var toolWithCmdAndOutput = ConversationWorkStep.CreateTool(new ConversationTool("t1")
        {
            Title = "Run tests",
            Kind = "execute",
            Command = "dotnet test",
            Output = "Failed: 1 assertion",
        });
        var toolText = ConversationCopyText.Of(toolWithCmdAndOutput);
        Assert.Contains("$ dotnet test", toolText);
        Assert.Contains("Failed: 1 assertion", toolText);

        var toolWithDiff = ConversationWorkStep.CreateTool(new ConversationTool("t2")
        {
            Title = "Edit file",
            Kind = "edit",
            Diff = [new ConversationDiffLine("-old"), new ConversationDiffLine("+new")],
        });
        Assert.Equal("-old\n+new", ConversationCopyText.Of(toolWithDiff));

        var permission = new ConversationPermissionEntry("p1")
        {
            Title = "Run shell command",
            Detail = "rm -rf build/",
            Warning = "Destructive operation",
        };
        var permText = ConversationCopyText.Of(permission);
        Assert.Contains("Run shell command", permText);
        Assert.Contains("rm -rf build/", permText);
        Assert.Contains("Destructive operation", permText);

        var question = new ConversationQuestionEntry("q1")
        {
            Title = "Choose deployment target",
            Fields =
            [
                new ConversationQuestionField("f1", "Environment", multiSelect: false, allowFreeText: true,
                    [new ConversationOption("staging", "Staging", "Pre-production")])
                {
                    FreeText = "canary",
                },
            ],
        };
        var questionText = ConversationCopyText.Of(question);
        Assert.Contains("Choose deployment target", questionText);
        Assert.Contains("Environment", questionText);
        Assert.Contains("Staging: Pre-production", questionText);
        Assert.Contains("canary", questionText);

        var agentSwitch = new ConversationAgentSwitchEntry("sw1")
        {
            FromAgentName = "Claude Code",
            ToAgentName = "Codex",
            ErrorMessage = "handoff timeout",
        };
        var switchText = ConversationCopyText.Of(agentSwitch);
        Assert.Contains("Claude Code", switchText);
        Assert.Contains("Codex", switchText);
        Assert.Contains("handoff timeout", switchText);

        var errorAssistant = new ConversationAssistantEntry("a-err") { ErrorText = "Rate limit exceeded" };
        Assert.Equal("Rate limit exceeded", ConversationCopyText.Of(errorAssistant));
    }

    [Fact]
    public void LoadEarlierVisible_compensates_viewport_scroll_anchor_instead_of_jumping_to_top()
    {
        var (stubWorkspace, stubSession, stubConv) = CreateStubWorkspace();
        // Populate 40 multi-line entries before opening the conversation so InitialVisibleEntries (18) leaves 22 hidden earlier entries.
        var entries = new List<AcpEntryMessage>();
        for (var i = 1; i <= 40; i++)
        {
            entries.Add(new AcpEntryMessage
            {
                Id = $"m-{i}",
                Kind = i % 2 == 1 ? AcpEntryKinds.User : AcpEntryKinds.Assistant,
                Text = $"Message {i}\nLine B of message {i} with enough content to occupy real vertical height.\nLine C of message {i}.",
            });
        }
        stubConv.Timeline.ApplySnapshot(new AcpSnapshotMessage
        {
            ItemId = stubSession.Id,
            Sequence = 1,
            State = AcpStates.Ready,
            Entries = entries,
        });

        using var nav = new NoopNavigator();
        using var vm = new ConversationViewModel(stubSession, stubWorkspace, nav);
        var page = new ConversationPage { Vm = vm };
        using var screen = new Screen(page, MobileAwApplication.PreviewWidth, MobileAwApplication.PreviewHeight);
        try
        {
            Assert.True(Phone.Until(() => vm.IsLoaded && vm.HasHiddenEarlier));
            Assert.Equal(ConversationViewModel.InitialVisibleEntries, vm.DisplayedEntries.Count);
            Assert.Equal(22, vm.HiddenEarlierCount);

            var scroller = screen.Get("TimelineScroll").Scroller();
            Assert.True(Phone.Until(() => scroller.MaxOffset.Y > 100));

            // Scroll up to the top of the currently visible window to tap LoadEarlierVisibleButton.
            scroller.JumpTo(0, 0);
            Phone.Pump();
            var extentBefore = scroller.ContentSize.Height;

            vm.LoadEarlierVisibleCommand.Execute(null);
            Assert.True(Phone.Until(() => scroller.ContentSize.Height > extentBefore + 100));
            Phone.Pump();

            // Viewport anchor compensation shifted Offset.Y downward to keep the previously visible messages in place.
            Assert.True(scroller.Offset.Y > 100, $"Expected scroll offset to compensate downward after loading earlier entries, actual={scroller.Offset.Y:0.0}");
            Assert.False(vm.HasHiddenEarlier);
            Assert.Equal(40, vm.DisplayedEntries.Count);
        }
        finally
        {
            page.OnClosed();
        }
    }

    [Fact]
    public void Scroll_to_bottom_button_glides_to_the_end_and_a_finger_stops_it() => OnScrolledUpConversation((screen, page, scroller) =>
    {
        var steps = new List<double>();
        void Record(ScrollEvent e) => steps.Add(e.Delta.Y);
        scroller.Scrolled += Record;
        screen.TapWhenReady("ScrollToBottomButton");
        Assert.True(page.IsPinnedToBottom);
        Assert.True(Phone.Until(() => scroller.LeftToScroll() <= 1));
        scroller.Scrolled -= Record;
        // A step stands for 50 ms at most, so even a slow machine takes eight of them.
        Assert.True(steps.Count >= 8, $"Expected a gradual movement, saw {string.Join(", ", steps)}");
        Assert.All(steps, static step => Assert.True(step > 0));
        Phone.Pump();
        Assert.Null(screen.Find("ScrollToBottomButton"));

        screen.DragToStart("TimelineScroll");
        screen.TapWhenReady("ScrollToBottomButton");
        Assert.True(scroller.LeftToScroll() > 100);
        var center = screen.Get("TimelineScroll").Center();
        screen.Touch(RawPointerEventType.Down, center);
        var held = scroller.OffsetY;
        Phone.Settle(600);
        Assert.Equal(held, scroller.OffsetY, 1.0);
        Assert.False(page.IsPinnedToBottom);
        screen.Touch(RawPointerEventType.Up, center);
        Phone.Pump();
        Assert.NotNull(screen.Find("ScrollToBottomButton"));
    });

    [Fact]
    public void Scroll_to_bottom_button_snaps_when_motion_is_reduced() => OnScrolledUpConversation((screen, page, scroller) =>
    {
        MobileHost.PreferReducedMotion = true;
        try
        {
            screen.TapWhenReady("ScrollToBottomButton");
            Assert.True(scroller.LeftToScroll() <= 1);
            Assert.True(page.IsPinnedToBottom);
        }
        finally
        {
            MobileHost.PreferReducedMotion = false;
        }
    });

    [Fact]
    public void Streaming_output_does_not_block_touch_scrolling_up_and_resumes_following_after_returning_to_bottom()
    {
        var (stubWorkspace, stubSession, stubConv) = CreateStubWorkspace();
        var streamText = string.Join("\n\n", Enumerable.Range(1, 4).Select(i => $"Initial streaming paragraph {i} with enough text to wrap cleanly across the phone viewport."));
        stubConv.Timeline.ApplySnapshot(new AcpSnapshotMessage
        {
            ItemId = stubSession.Id,
            Sequence = 1,
            State = AcpStates.Working,
            Entries =
            [
                .. Enumerable.Range(1, 14).Select(i => new AcpEntryMessage
                {
                    Id = $"m{i}",
                    Kind = i % 2 == 1 ? AcpEntryKinds.User : AcpEntryKinds.Assistant,
                    Text = $"History message {i} — line one\nHistory message {i} — line two\nHistory message {i} — line three",
                }),
                new AcpEntryMessage
                {
                    Id = "live-stream",
                    Kind = AcpEntryKinds.Assistant,
                    Text = streamText,
                    IsStreaming = true,
                },
            ],
        });

        using var nav = new NoopNavigator();
        using var vm = new ConversationViewModel(stubSession, stubWorkspace, nav);
        var page = new ConversationPage { Vm = vm };
        using var screen = new Screen(page, MobileAwApplication.PreviewWidth, MobileAwApplication.PreviewHeight);
        try
        {
            Assert.True(Phone.Until(() => vm.IsLoaded));
            var scroller = screen.Get("TimelineScroll").Scroller();
            Assert.True(Phone.Until(() => scroller.MaxOffset.Y > 300));
            Assert.True(page.IsPinnedToBottom);
            Assert.True(scroller.LeftToScroll() <= 2);

            long seq = 2;
            void EmitStreamingChunk()
            {
                streamText += $"\n\nStreaming chunk {seq}: new output keeps arriving while the user scrolls through earlier messages.";
                stubConv.Timeline.Apply(new AcpUpdateMessage
                {
                    ItemId = stubSession.Id,
                    Sequence = seq++,
                    State = AcpStates.Working,
                    Upserts =
                    [
                        new AcpEntryMessage
                        {
                            Id = "live-stream",
                            Kind = AcpEntryKinds.Assistant,
                            Text = streamText,
                            IsStreaming = true,
                        },
                    ],
                });
            }

            // 1. Holding a finger still at the bottom freezes the viewport under the finger while chunks arrive,
            //    and releasing without scrolling up resumes following to the new end.
            var initialMax = scroller.MaxOffset.Y;
            var center = screen.Get("TimelineScroll").Center();
            var heldBefore = scroller.OffsetY;
            screen.Touch(RawPointerEventType.Down, center);
            EmitStreamingChunk();
            Phone.Settle(180);
            var maxWhileHeld = scroller.MaxOffset.Y;
            Assert.Equal(heldBefore, scroller.OffsetY, 1.0);
            Assert.True(page.IsPinnedToBottom);
            screen.Touch(RawPointerEventType.Up, center);
            Assert.True(Phone.Until(() => scroller.LeftToScroll() <= 2));
            Assert.True(maxWhileHeld > initialMax + 10, $"Expected chunk 1 to grow content: initial={initialMax:0.0}, whileHeld={maxWhileHeld:0.0}");

            // 2. Touch-dragging upward while new streaming chunks arrive every frame (triggering LayoutCompleted
            //    after ScrollManager fires PointerCancel) must smoothly scroll up and unpin instead of snapping back.
            var startY = center.Y - 40f;
            screen.Touch(RawPointerEventType.Down, new Point(center.X, startY));
            for (var step = 1; step <= 6; step++)
            {
                screen.Touch(RawPointerEventType.Move, new Point(center.X, startY + (step * 30f)));
                EmitStreamingChunk();
                Phone.Pump();
            }
            screen.Touch(RawPointerEventType.Up, new Point(center.X, startY + 180f));
            Assert.True(Phone.Until(() => !scroller.IsScrolling));
            Phone.Settle(150);

            Assert.False(page.IsPinnedToBottom);
            Assert.True(scroller.LeftToScroll() > 100, $"Expected timeline to stay scrolled up during streaming, leftToScroll={scroller.LeftToScroll():0.0}");
            Assert.NotNull(screen.Find("ScrollToBottomButton"));

            // More streaming chunks while unpinned must never yank the user back to the bottom.
            var pinnedOffset = scroller.OffsetY;
            EmitStreamingChunk();
            Phone.Settle(200);
            EmitStreamingChunk();
            Phone.Settle(200);
            Assert.False(page.IsPinnedToBottom);
            Assert.Equal(pinnedOffset, scroller.OffsetY, 2.0);

            // 3. Tapping ScrollToBottomButton re-pins and follows subsequent streaming output again.
            screen.TapWhenReady("ScrollToBottomButton");
            Assert.True(Phone.Until(() => page.IsPinnedToBottom && scroller.LeftToScroll() <= 2 && screen.Find("ScrollToBottomButton") is null));
            EmitStreamingChunk();
            Phone.Settle(160);
            var maxBeforeFollow = scroller.MaxOffset.Y;
            EmitStreamingChunk();
            Assert.True(
                Phone.Until(() => scroller.MaxOffset.Y > maxBeforeFollow + 20 && scroller.LeftToScroll() <= 2),
                $"Expected follow after streaming chunk: maxBefore={maxBeforeFollow:0.0}, maxNow={scroller.MaxOffset.Y:0.0}, offset={scroller.OffsetY:0.0}, pinned={page.IsPinnedToBottom}");
        }
        finally
        {
            page.OnClosed();
        }
    }

    private static void OnScrolledUpConversation(Action<Screen, ConversationPage, ScrollController> check)
    {
        var (stubWorkspace, stubSession, stubConv) = CreateStubWorkspace();
        stubConv.Timeline.ApplySnapshot(new AcpSnapshotMessage
        {
            ItemId = stubSession.Id,
            Sequence = 1,
            State = AcpStates.Ready,
            Entries = [.. Enumerable.Range(1, 18).Select(i => new AcpEntryMessage
            {
                Id = $"m-{i}",
                Kind = i % 2 == 1 ? AcpEntryKinds.User : AcpEntryKinds.Assistant,
                Text = $"Message {i}\nLine B of message {i} with enough content to occupy real vertical height.\nLine C of message {i}.",
            })],
        });
        using var nav = new NoopNavigator();
        using var vm = new ConversationViewModel(stubSession, stubWorkspace, nav);
        var page = new ConversationPage { Vm = vm };
        using var screen = new Screen(page, MobileAwApplication.PreviewWidth, MobileAwApplication.PreviewHeight);
        try
        {
            Assert.True(Phone.Until(() => vm.IsLoaded));
            var scroller = screen.Get("TimelineScroll").Scroller();
            Assert.True(Phone.Until(() => scroller.MaxOffset.Y > 400 && scroller.LeftToScroll() <= 1), $"max={scroller.MaxOffset.Y}");
            screen.DragToStart("TimelineScroll");
            check(screen, page, scroller);
        }
        finally
        {
            page.OnClosed();
        }
    }

    [Fact]
    public void Timeline_maps_AgentSwitch_to_divider_entry_and_ConversationPage_has_no_hardcoded_skill()
    {
        var (_, _, conv) = CreateStubWorkspace();
        conv.Timeline.ApplySnapshot(new AcpSnapshotMessage
        {
            ItemId = "s1",
            Sequence = 1,
            State = AcpStates.Ready,
            Entries =
            [
                new AcpEntryMessage
                {
                    Id = "sw-1",
                    Kind = AcpEntryKinds.AgentSwitch,
                    AgentSwitch = new AcpAgentSwitchMessage
                    {
                        FromAgentId = "claude",
                        FromAgentName = "Claude Code",
                        ToAgentId = "codex",
                        ToAgentName = "Codex",
                        Status = "delivered",
                        TurnCount = 4,
                        ChangedFileCount = 2,
                    },
                },
            ],
        });

        var entry = Assert.Single(conv.Entries);
        var divider = Assert.IsType<ConversationAgentSwitchEntry>(entry);
        Assert.Equal("Claude Code", divider.FromAgentName);
        Assert.Equal("Codex", divider.ToAgentName);
        Assert.True(divider.HasTransition);
        Assert.False(divider.IsFailed);

        var markup = File.ReadAllText(FindRepoFile("src", "Octopus.Mobile", "Conversations", "ConversationPage.awaui"));
        Assert.DoesNotContain("Text=\"skill\"", markup, StringComparison.Ordinal);
        Assert.DoesNotContain(">skill<", markup, StringComparison.Ordinal);
    }

    // ---- 4. Voice state machine, ZoneAt midline dead zone, SendDictation attachments/quotes/IsUploading, VoiceService & Settings ----

    [Fact]
    public void VoiceComposer_cancels_start_handshake_on_early_release_and_cancels_stalled_finishing()
    {
        // 4a. Early release during StartAsync cancels the start token and converges IsRecording back to false.
        var startObservedCancel = false;
        var cancelAwareEngine = new CancelAwareEngine(onStartCancelled: () => startObservedCancel = true);
        var service1 = new VoiceService(new Dictionary<VoiceEngineKind, IDictationEngine> { [VoiceEngineKind.System] = cancelAwareEngine });
        var notices1 = new List<string>();
        using var vm1 = new VoiceComposerViewModel(service1, _ => { }, _ => Task.CompletedTask, () => { }, notices1.Add);

        vm1.Press();
        Assert.True(vm1.IsRecording);
        vm1.Release();
        Assert.True(Phone.Until(() => startObservedCancel && !vm1.IsRecording && !vm1.IsFinishing));
        Assert.Empty(notices1);

        // 4b. Stalled StopAsync during IsFinishing can be canceled immediately via CancelFinishingCommand + VoiceOverlay hit-testable.
        var stalledSession = new StalledStopSession();
        var stalledEngine = new StubDictationEngine { SessionFactory = () => stalledSession };
        var previousVoice = MobileHost.Voice;
        MobileHost.Voice = new VoiceService(new Dictionary<VoiceEngineKind, IDictationEngine> { [VoiceEngineKind.System] = stalledEngine });
        try
        {
            using var phone = new Phone();
            var (page, convVm, _) = OpenDemoConversation(phone);
            convVm.Voice.Press();
            Assert.True(Phone.Until(() => convVm.Voice.IsRecording && stalledEngine.Last is not null));
            Phone.Pump();
            Assert.True(phone.Screen.Get("VoiceOverlay").HasClass("no-hit"));

            convVm.Voice.Release();
            Assert.True(Phone.Until(() => convVm.Voice.IsFinishing));
            Phone.Pump();
            Assert.False(phone.Screen.Get("VoiceOverlay").HasClass("no-hit"));
            Assert.True(phone.Screen.Find("VoiceCancelFinishingButton") is not null);

            phone.Screen.TapWhenReady("VoiceCancelFinishingButton");
            Assert.True(Phone.Until(() => !convVm.Voice.IsRecording && !convVm.Voice.IsFinishing));
            Assert.True(stalledSession.Cancelled);
            Assert.True(stalledSession.StopTokenCancelled);
            Phone.Pump();
            Assert.Null(phone.Screen.Find("VoiceCancelFinishingButton"));
        }
        finally
        {
            MobileHost.Voice = previousVoice;
        }
    }

    [Fact]
    public void ZoneAt_preserves_midline_dead_zone_as_Fill_while_far_left_and_right_trigger_Cancel_and_Send()
    {
        var origin = new Point(195, 800);
        // Straight up near midline (1px or 20px drift) stays Fill so vertical drag never misfires Cancel/Send.
        Assert.Equal(VoiceZone.Fill, ConversationPage.ZoneAt(new Point(194, 680), origin, 390));
        Assert.Equal(VoiceZone.Fill, ConversationPage.ZoneAt(new Point(195, 680), origin, 390));
        Assert.Equal(VoiceZone.Fill, ConversationPage.ZoneAt(new Point(196, 680), origin, 390));
        Assert.Equal(VoiceZone.Fill, ConversationPage.ZoneAt(new Point(175, 680), origin, 390));
        Assert.Equal(VoiceZone.Fill, ConversationPage.ZoneAt(new Point(215, 680), origin, 390));

        // Clearly left / right above TargetRise triggers Cancel / Send.
        Assert.Equal(VoiceZone.Cancel, ConversationPage.ZoneAt(new Point(80, 680), origin, 390));
        Assert.Equal(VoiceZone.Send, ConversationPage.ZoneAt(new Point(310, 680), origin, 390));
    }

    [Fact]
    public async Task SendDictation_includes_pending_attachments_and_quotes_and_falls_back_while_uploading()
    {
        var (stubWorkspace, stubSession, stubConv) = CreateStubWorkspace();
        using var nav = new NoopNavigator();
        using var vm = new ConversationViewModel(stubSession, stubWorkspace, nav);
        Assert.True(Phone.Until(() => vm.IsLoaded));

        vm.PendingAttachments.Add(new ConversationAttachmentItem("log.txt", "/repo/log.txt", IsImage: false));
        vm.AddQuote("NullReferenceException at line 42");

        await vm.SendDictationAsync("请看这个报错");

        Assert.Single(stubConv.SentPrompts);
        Assert.Contains("NullReferenceException at line 42", stubConv.SentPrompts[0]);
        Assert.Contains("请看这个报错", stubConv.SentPrompts[0]);
        Assert.Equal(["/repo/log.txt"], stubConv.SentAttachments[0]);
        Assert.Empty(vm.PendingAttachments);
        Assert.Empty(vm.Quotes);

        // When upload is in progress, SendDictation must NOT bypass IsUploading; it inserts text into the draft instead.
        var uploadGate = new TaskCompletionSource<string>();
        stubWorkspace.UploadGate = uploadGate;
        vm.SetPickers(
            () => Task.FromResult<Terminals.PickedImage?>(null),
            () => Task.FromResult<Terminals.PickedImage?>(new Terminals.PickedImage("a.txt", "hi"u8.ToArray())));
        var uploadTask = vm.AttachFileCommand.ExecuteAsync(null);
        Assert.True(Phone.Until(() => vm.IsUploading));

        await vm.SendDictationAsync("上传中语音");
        Assert.Single(stubConv.SentPrompts); // still only 1 sent!
        Assert.Contains("上传中语音", vm.PromptText);

        uploadGate.SetResult("/repo/a.txt");
        await uploadTask;
    }

    [Fact]
    public async Task VoiceService_reports_IOException_and_VoiceSettings_exposes_self_check_and_retry()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-voice-fix-").FullName;
        try
        {
            var store = new ThrowingMobileStore(tempDir) { ShouldThrowOnWrite = true };
            var service = new VoiceService(store, system: new StubDictationEngine());
            await service.Loaded;

            string? reportedError = null;
            service.PersistenceError += msg => reportedError = msg;

            var settings = service.Settings.Clone();
            settings.AliyunApiKey = "sk-test";
            await Assert.ThrowsAsync<IOException>(() => service.SaveAsync(settings));
            Assert.Equal("Simulated disk full", service.LastSaveError);
            Assert.Equal("Simulated disk full", reportedError);

            // VoiceSettingsViewModel surfaces save error, recovers via RetrySaveCommand, and runs CheckConfigurationCommand.
            using var nav = new NoopNavigator();
            var vm = new VoiceSettingsViewModel(service, nav);
            vm.SelectEngineCommand.Execute(nameof(VoiceEngineKind.System));
            vm.Punctuation = !vm.Punctuation;
            vm.Flush();
            Assert.True(Phone.Until(() => vm.HasSaveError));
            Assert.Contains("Simulated disk full", vm.SaveErrorText);

            store.ShouldThrowOnWrite = false;
            await vm.RetrySaveCommand.ExecuteAsync(null);
            Assert.True(Phone.Until(() => !vm.HasSaveError));

            // Self-check reports healthy system engine.
            await vm.CheckConfigurationCommand.ExecuteAsync(null);
            Assert.True(vm.HasCheckResult);
            Assert.False(vm.IsCheckResultError);

            // Self-check reports missing key for unconfigured cloud engine (when microphone exists).
            var cloudEngine = new StubDictationEngine { Problem = DictationProblem.NotConfigured };
            var cloudService = new VoiceService(
                new Dictionary<VoiceEngineKind, IDictationEngine>
                {
                    [VoiceEngineKind.System] = new StubDictationEngine(),
                    [VoiceEngineKind.Aliyun] = cloudEngine,
                },
                new VoiceSettings { Engine = VoiceEngineKind.Aliyun });
            var cloudVm = new VoiceSettingsViewModel(cloudService, nav);
            await cloudVm.CheckConfigurationCommand.ExecuteAsync(null);
            Assert.True(cloudVm.HasCheckResult);
            Assert.True(cloudVm.IsCheckResultError);
            Assert.Contains(VoiceService.NameOf(VoiceEngineKind.Aliyun), cloudVm.CheckResultText);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // ---- helpers & fakes ----

    private static string FindRepoFile(params string[] segments)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine([dir.FullName, .. segments]);
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException($"Could not find {Path.Combine(segments)} from {AppContext.BaseDirectory}");
    }

    private static (StubWorkspace Workspace, RemoteSession Session, StubConversation Conversation) CreateStubWorkspace()
    {
        var host = new RemoteHost("h1", "Mac", HostLink.Lan, isPaired: true);
        var project = new RemoteProject(host, "p1", "Octopus", "/repo");
        var session = new RemoteSession(project, "s1", SessionKind.Agent, "Claude") { IsGui = true };
        var conv = new StubConversation(session);
        var workspace = new StubWorkspace(host, conv);
        return (workspace, session, conv);
    }

    private sealed class StubConversation(RemoteSession session) : RemoteConversation(session)
    {
        public Func<Task>? SendBehavior { get; set; }
        public List<string> SentPrompts { get; } = [];
        public List<IReadOnlyList<string>> SentAttachments { get; } = [];

        public override Task SendAsync(string text, IReadOnlyList<string>? attachments = null, CancellationToken cancellationToken = default)
        {
            if (SendBehavior is not null) return SendBehavior();
            SentPrompts.Add(text);
            SentAttachments.Add(attachments ?? []);
            return Task.CompletedTask;
        }

        public override Task CancelAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override Task RespondAsync(ConversationPermissionEntry card, string optionId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override Task AnswerAsync(ConversationQuestionEntry card, IReadOnlyDictionary<string, IReadOnlyList<string>> answers, IReadOnlyDictionary<string, string> freeText, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override Task SetOptionAsync(ConversationOptionKind kind, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubWorkspace(RemoteHost host, StubConversation conversation) : IRemoteWorkspace
    {
        public TaskCompletionSource<string>? UploadGate { get; set; }
        public System.Collections.ObjectModel.ObservableCollection<RemoteHost> Hosts { get; } = [host];
        public System.Collections.ObjectModel.ObservableCollection<AccountDevice> OtherDevices { get; } = [];
        public bool MirrorsTerminals => false;
        public bool SupportsUpload(RemoteHost _) => true;
        public bool SupportsConversations(RemoteHost _) => true;
        public Task<RemoteConversation> OpenConversationAsync(RemoteSession session, CancellationToken cancellationToken = default)
            => Task.FromResult<RemoteConversation>(conversation);
        public Task<AccessOutcome> AccessWithPasswordAsync(RemoteHost h, string password, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<RemoteSession> CreateSessionAsync(RemoteProject project, NewSessionRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Octopus.Terminal.ITerminalConnectionFactory OpenTerminal(RemoteSession session)
            => throw new NotSupportedException();
        public Task ClaimSizeAsync(RemoteSession session, int columns, int rows) => Task.CompletedTask;
        public Task ReleaseSizeAsync(RemoteSession session) => Task.CompletedTask;
        public PairingAttempt BeginPairing(RemoteHost h) => throw new NotSupportedException();
        public PairingAttempt AddHost(string target) => throw new NotSupportedException();
        public Task RefreshAsync() => Task.CompletedTask;
        public Task<string> UploadImageAsync(RemoteSession session, string name, byte[] data, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
            => UploadGate is not null ? UploadGate.Task : Task.FromResult("/repo/" + name);
    }

    private sealed class NoopNavigator : Shell.INavigator, IDisposable
    {
        public void ShowHost(RemoteHost host, string? initialProjectGroupKey = null, string? initialExpandedProjectId = null) { }
        public void ShowSession(RemoteSession session) { }
        public void ShowConversation(RemoteSession session) { }
        public void ShowSessionDetails(RemoteSession session) { }
        public void ShowFolderPicker(RemoteHost host, Action<RemoteProject>? created = null) { }
        public void ShowFiles(RemoteProject project, string? folder = null) { }
        public void ShowFile(RemoteProject project, string path, string? location = null) { }
        public void ShowChanges(RemoteProject project, string? workspacePath = null) { }
        public void ShowDiff(RemoteProject project, string? workspacePath, RemoteChange change) { }
        public void ShowPairing(RemoteHost host) { }
        public void ShowAccessPassword(RemoteHost host) { }
        public void ShowPairing(string hostName, PairingAttempt attempt) { }
        public void ShowAddHost() { }
        public void ShowSignIn() { }
        public void ShowCustomServer() { }
        public void ShowFirst() { }
        public void Back() { }
        public void Dispose() { }
    }

    private sealed class StubDictationEngine : IDictationEngine
    {
        public DictationProblem Problem { get; set; }
        public Func<IDictationSession>? SessionFactory { get; set; }
        public IDictationSession? Last { get; private set; }

        public DictationProblem Check(VoiceSettings settings) => Problem;

        public Task<IDictationSession> StartAsync(VoiceSettings settings, CancellationToken cancellationToken)
        {
            Last = SessionFactory?.Invoke() ?? new InstantSession();
            return Task.FromResult(Last);
        }
    }

    private sealed class InstantSession : IDictationSession
    {
        public event Action<float>? LevelChanged { add { } remove { } }
        public event Action<string, string>? TextChanged { add { } remove { } }
        public event Action<DictationException>? Failed { add { } remove { } }
        public Task<string> StopAsync(CancellationToken cancellationToken) => Task.FromResult("ok");
        public void Cancel() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CancelAwareEngine(Action onStartCancelled) : IDictationEngine
    {
        public DictationProblem Check(VoiceSettings settings) => DictationProblem.None;

        public async Task<IDictationSession> StartAsync(VoiceSettings settings, CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return new InstantSession();
            }
            catch (OperationCanceledException)
            {
                onStartCancelled();
                throw;
            }
        }
    }

    private sealed class StalledStopSession : IDictationSession
    {
        public bool Cancelled { get; private set; }
        public bool StopTokenCancelled { get; private set; }
        public event Action<float>? LevelChanged { add { } remove { } }
        public event Action<string, string>? TextChanged { add { } remove { } }
        public event Action<DictationException>? Failed { add { } remove { } }

        public async Task<string> StopAsync(CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return "never";
            }
            catch (OperationCanceledException)
            {
                StopTokenCancelled = true;
                throw;
            }
        }

        public void Cancel() => Cancelled = true;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ThrowingMobileStore(string dir) : IMobileStore
    {
        public bool ShouldThrowOnWrite { get; set; }
        public string DataDirectory { get; } = dir;
        public Task<string?> GetSecretAsync(string name) => Task.FromResult<string?>(null);

        public Task SetSecretAsync(string name, string? value)
        {
            if (ShouldThrowOnWrite) throw new IOException("Simulated disk full");
            return Task.CompletedTask;
        }
    }

    [Fact]
    public void ErrorBanner_is_fixed_outside_TimelineScroll_and_AskUserQuestion_distinguishes_modes_and_blocks_empty_submit()
    {
        using var phone = new Phone();
        var (_, vm, session) = OpenDemoConversation(phone);
        var screen = phone.Screen;
        var conversation = phone.Workspace.Conversations[session.Id];
        conversation.ErrorText = "Cannot load conversation";
        Phone.Pump();
        Assert.False(screen.Get("TimelineScroll").IsInclusiveAncestorOf(screen.Get("ErrorBanner")));
        conversation.ErrorText = null;
        conversation.Ask();
        Assert.True(Phone.Until(() => vm.Entries.OfType<ConversationQuestionEntry>().Any()));
        var question = Assert.Single(vm.Entries.OfType<ConversationQuestionEntry>());
        Assert.True(question.Fields[0].SingleSelect);
        Assert.True(question.Fields[1].MultiSelect);
        var marks = screen.Root.WithClass("choiceMark").ToArray();
        var multi = Assert.Single(screen.Root.WithClass("multi"), e => e.WithClass("choiceMark").Any());
        Assert.Equal(question.Fields[1].Choices.Count, marks.Count(multi.IsInclusiveAncestorOf));
        Assert.Equal(question.Fields[0].Choices.Count, marks.Count(e => !multi.IsInclusiveAncestorOf(e)));

        var submit = Assert.Single(screen.Components<MButton>(), b => b.Text == MobileLangResources.Get(MobileLangResourceKind.ConversationSubmit));
        Assert.True(submit.Disabled);
        vm.SubmitQuestionCommand.Execute(question);
        Phone.Pump();
        Assert.False(question.IsAnswering);
        Assert.False(question.IsResolved);
        vm.ToggleChoiceCommand.Execute(question.Fields[0].Choices[0]);
        Phone.Pump();
        Assert.False(submit.Disabled);
        vm.SubmitQuestionCommand.Execute(question);
        Assert.True(Phone.Until(() => question.IsResolved));
    }
}
