using System.Collections.ObjectModel;
using System.Globalization;
using AwAUI.Platform;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Common;
using Octopus.Mobile.Files;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Terminals;
using Octopus.Mobile.Workspace;
using Octopus.Terminal;
using Octopus.Terminal.AwAUI;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// Regression tests for TerminalPage, BotGroupDetailPage, and BotDetailPage fixes (Task 4/5).
/// </summary>
public sealed class MobileTerminalAndBotsFixesTests
{
    // =========================================================================
    // 1. TerminalPage & TerminalViewModel
    // =========================================================================

    [Fact]
    public void Terminal_TryControlOf_OnlyAcceptsValidAsciiControlRange()
    {
        Assert.Equal("\u0003", TerminalViewModel.TryControlOf('c'));
        Assert.Equal("\u0003", TerminalViewModel.TryControlOf('C'));
        Assert.Equal("\u0001", TerminalViewModel.TryControlOf('a'));
        Assert.Equal("\u001a", TerminalViewModel.TryControlOf('z'));
        Assert.Equal("\u0000", TerminalViewModel.TryControlOf('@'));
        Assert.Equal("\u001b", TerminalViewModel.TryControlOf('['));
        Assert.Equal("\u001c", TerminalViewModel.TryControlOf('\\'));
        Assert.Equal("\u001d", TerminalViewModel.TryControlOf(']'));
        Assert.Equal("\u001e", TerminalViewModel.TryControlOf('^'));
        Assert.Equal("\u001f", TerminalViewModel.TryControlOf('_'));
        Assert.Equal("\u007f", TerminalViewModel.TryControlOf('?'));

        // Never mangle CJK, non-ASCII, digits, or unsupported punctuation with & 0x1F.
        Assert.Null(TerminalViewModel.TryControlOf('中'));
        Assert.Null(TerminalViewModel.TryControlOf('你'));
        Assert.Null(TerminalViewModel.TryControlOf('é'));
        Assert.Null(TerminalViewModel.TryControlOf('1'));
        Assert.Null(TerminalViewModel.TryControlOf('9'));
        Assert.Null(TerminalViewModel.TryControlOf('!'));
        Assert.Null(TerminalViewModel.TryControlOf(' '));
    }

    [Fact]
    public void Terminal_StickyCtrl_DoesNotMangleCjkOrDigits_AndAllowsValidAscii()
    {
        using var phone = new Phone();
        var session = phone.Workspace.Hosts[0].Projects[0].Sessions[2];
        var surface = new FakeTerminalSurface();
        using var vm = new TerminalViewModel(session, phone.Workspace, phone.Shell);
        vm.Attach(surface);

        var ctrl = vm.Keys.Single(k => k.IsControl);
        ctrl.PressCommand.Execute(null);
        Assert.True(ctrl.IsArmed);
        // CJK input must NOT be consumed or mangled into a control character.
        Assert.False(vm.TryTakeTyped("你好"));
        Assert.False(ctrl.IsArmed);
        Assert.Empty(surface.SentTexts);

        ctrl.PressCommand.Execute(null);
        Assert.False(vm.TryTakeTyped("5"));
        Assert.Empty(surface.SentTexts);

        // Valid ASCII still works.
        ctrl.PressCommand.Execute(null);
        Assert.True(vm.TryTakeTyped("d"));
        Assert.Equal(["\u0004"], surface.SentTexts);
    }

    [Fact]
    public async Task Terminal_DirectModePasteConfirmer_IsWiredAndHonorsPreference()
    {
        var originalPref = MobilePreferences.Current.TerminalPasteConfirm;
        try
        {
            MobilePreferences.Current.TerminalPasteConfirm = true;
            using var phone = new Phone();
            var session = phone.Workspace.Hosts[0].Projects[0].Sessions[2];
            phone.Shell.ShowHost(session.Project.Host);
            phone.Shell.ShowSession(session);
            var page = phone.Top<TerminalPage>();
            Assert.True(Phone.Until(() => page.ReadScreenText().Trim().Length > 0));
            var vm = Assert.IsType<TerminalViewModel>(page.Model());
            var terminal = page.Terminal;

            Assert.True(terminal.ConfirmMultilinePaste);
            Assert.NotNull(terminal.PasteConfirmer);

            // Confirming approves the direct paste task.
            var preview = TerminalPasteGuard.Preview("line1\nline2");
            var confirmTask = terminal.PasteConfirmer!("line1\nline2", preview);
            Assert.True(vm.IsPasteConfirmOpen);
            Assert.False(confirmTask.IsCompleted);
            vm.ConfirmPasteCommand.Execute(null);
            Assert.True(await confirmTask);
            Assert.False(vm.IsPasteConfirmOpen);

            // Cancelling rejects the direct paste task.
            var cancelTask = terminal.PasteConfirmer!("line1\nline2", preview);
            Assert.True(vm.IsPasteConfirmOpen);
            vm.CancelPasteCommand.Execute(null);
            Assert.False(await cancelTask);

            // Turning the preference off bypasses confirmation immediately.
            MobilePreferences.Current.TerminalPasteConfirm = false;
            Phone.Pump();
            Assert.False(terminal.ConfirmMultilinePaste);
            Assert.True(await terminal.PasteConfirmer!("line1\nline2", preview));
            Assert.False(vm.IsPasteConfirmOpen);
        }
        finally
        {
            MobilePreferences.Current.TerminalPasteConfirm = originalPref;
        }
    }

    [Fact]
    public void Terminal_FontSizePersistsToPreferences_AndSizeOwnerReclaimSyncsState()
    {
        var originalFontSize = MobilePreferences.Current.TerminalFontSize;
        try
        {
            MobilePreferences.Current.TerminalFontSize = 12;
            using var phone = new Phone();
            var session = phone.Workspace.Hosts[0].Projects[0].Sessions[2];
            var surface = new FakeTerminalSurface();
            using var vm = new TerminalViewModel(session, phone.Workspace, phone.Shell);
            vm.Attach(surface);

            vm.LargerTextCommand.Execute(null);
            Assert.Equal(13, vm.FontSize);
            Assert.Equal(13, MobilePreferences.Current.TerminalFontSize);

            vm.SmallerTextCommand.Execute(null);
            Assert.Equal(12, vm.FontSize);
            Assert.Equal(12, MobilePreferences.Current.TerminalFontSize);

            // Fit to phone, then simulate desktop reclaiming SizeOwner.
            vm.FitCommand.Execute(null);
            Phone.Pump();
            Assert.True(vm.IsFitted);
            Assert.Equal(TerminalInputMode.Direct, vm.Mode);

            session.SizeOwner = "MacBook Pro";
            Assert.False(vm.IsFitted);
            Assert.Equal(TerminalInputMode.Viewing, vm.Mode);
            Assert.Contains("MacBook Pro", vm.SizeText);
        }
        finally
        {
            MobilePreferences.Current.TerminalFontSize = originalFontSize;
        }
    }

    [Fact]
    public async Task Terminal_SendImageAsync_GuardsAgainstDisposeBeforeUploadCompletes()
    {
        using var phone = new Phone();
        var session = phone.Workspace.Hosts[0].Projects[0].Sessions[2];
        var pickTcs = new TaskCompletionSource<PickedImage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var surface = new FakeTerminalSurface { PickImage = () => pickTcs.Task };
        var vm = new TerminalViewModel(session, phone.Workspace, phone.Shell);
        vm.Attach(surface);

        var sendTask = vm.SendImageCommand.ExecuteAsync(null);
        vm.Dispose();
        pickTcs.SetResult(new PickedImage("pic.png", [1, 2, 3, 4]));
        await sendTask;

        Assert.Empty(surface.SentTexts);
        Assert.Equal("", vm.ComposeText);
    }

    // =========================================================================
    // 2. BotGroupDetailPage & BotGroupDetailViewModel
    // =========================================================================

    [Fact]
    public async Task BotGroup_StreamingApplySnapshot_UpdatesCardsInPlaceWithoutRebuilding()
    {
        using var phone = new Phone();
        var group = phone.Workspace.Hosts.SelectMany(h => h.BotGroups).Single(g => g.Id == "bgroup-release");
        var turn = new RemoteBotGroupTurn
        {
            OperationId = "op-stream-1",
            BotId = group.Members[0].BotId,
            BotName = group.Members[0].BotName,
            Status = "running",
            StreamingPreview = "Step 1",
        };
        var entry = new RemoteBotGroupEntry { Id = "entry-1", Sequence = 10, Turns = [turn] };
        var snapshot = new RemoteBotGroupRoomSnapshot(group, null, [entry], [], false);
        var workspace = new StubGroupWorkspace { Read = (_, _, _, _) => Task.FromResult(snapshot) };
        using var vm = new BotGroupDetailViewModel(group, workspace, phone.Shell);

        var initialEntryVm = Assert.Single(vm.Entries);
        var initialTurnVm = Assert.Single(initialEntryVm.Turns);
        Assert.True(initialTurnVm.IsRunning);
        Assert.Equal("Step 1", initialTurnVm.BodyText);

        // Streaming delta arrives: entry and turn VM instances MUST remain identical (updated in-place).
        turn = turn with { StreamingPreview = "Step 1\nStep 2" };
        snapshot = new RemoteBotGroupRoomSnapshot(group, null, [entry with { Turns = [turn] }], [], false);
        await vm.RefreshAsync();

        Assert.Same(initialEntryVm, Assert.Single(vm.Entries));
        Assert.Same(initialTurnVm, Assert.Single(initialEntryVm.Turns));
        Assert.Equal("Step 1\nStep 2", initialTurnVm.BodyText);
        Assert.True(initialTurnVm.IsRunning);

        // Turn completes: still updated in-place.
        turn = turn with { Status = "completed", Reply = "Step 1\nStep 2\nDone!" };
        snapshot = new RemoteBotGroupRoomSnapshot(group, null, [entry with { Turns = [turn] }], [], false);
        await vm.RefreshAsync();

        Assert.Same(initialEntryVm, Assert.Single(vm.Entries));
        Assert.Same(initialTurnVm, Assert.Single(initialEntryVm.Turns));
        Assert.Equal("Step 1\nStep 2\nDone!", initialTurnVm.BodyText);
        Assert.False(initialTurnVm.IsRunning);
        Assert.True(initialTurnVm.IsCompleted);
    }

    [Fact]
    public void BotGroup_MentionAutocomplete_ListsMembersAndInsertsSelection()
    {
        using var phone = new Phone();
        var group = phone.Workspace.Hosts.SelectMany(h => h.BotGroups).Single(g => g.Id == "bgroup-release");
        var workspace = new StubGroupWorkspace
        {
            Read = (_, _, _, _) => Task.FromResult(new RemoteBotGroupRoomSnapshot(group, null, [], [], false)),
        };
        using var vm = new BotGroupDetailViewModel(group, workspace, phone.Shell);

        Assert.False(vm.HasMentionSuggestions);

        // Typing "@" lists all group members.
        vm.ComposerText = "请帮我看下 @";
        Assert.True(vm.HasMentionSuggestions);
        Assert.Equal(group.Members.Count, vm.MentionSuggestions.Count);

        // Filtering by member name prefix narrows suggestions.
        var first = group.Members[0];
        vm.ComposerText = $"请帮我看下 @{first.BotName[..1]}";
        Assert.Contains(vm.MentionSuggestions, c => c.BotId == first.BotId);

        // Selecting inserts "@BotName " and closes suggestion bar.
        vm.MentionSuggestions.First(c => c.BotId == first.BotId).SelectCommand.Execute(null);
        Assert.Equal($"请帮我看下 @{first.BotName} ", vm.ComposerText);
        Assert.False(vm.HasMentionSuggestions);
    }

    // =========================================================================
    // 3. BotDetailPage & BotDetailViewModel
    // =========================================================================

    [Fact]
    public void BotDetail_TogglesRollbackImmediatelyOnRpcFailure_AndShowError()
    {
        using var phone = new Phone();
        var bot = phone.Workspace.Hosts.SelectMany(h => h.Bots).Single(b => b.Id == "bot-xigua");
        var workspace = new FailingBotWorkspace();
        using var vm = new BotDetailViewModel(bot, workspace, phone.Shell, BotDetailTab.Settings);

        var initialEnabled = vm.IsBotEnabled;
        var initialLookAround = vm.LookAroundEnabled;
        var initialTidy = vm.TidyUpMemoryEnabled;

        vm.IsBotEnabled = !initialEnabled;
        Phone.Settle(20);
        Phone.Pump();
        Assert.Equal(initialEnabled, vm.IsBotEnabled);
        Assert.True(vm.HasError);
        Assert.Contains("update failed", vm.ErrorMessage);

        vm.LookAroundEnabled = !initialLookAround;
        Phone.Settle(20);
        Phone.Pump();
        Assert.Equal(initialLookAround, vm.LookAroundEnabled);
        Assert.True(vm.HasError);

        vm.TidyUpMemoryEnabled = !initialTidy;
        Phone.Settle(20);
        Phone.Pump();
        Assert.Equal(initialTidy, vm.TidyUpMemoryEnabled);
        Assert.True(vm.HasError);

        // Connector toggle also rolls back on failure.
        var connectorRow = vm.Connectors[0];
        var initialConnectorEnabled = connectorRow.IsEnabled;
        connectorRow.IsEnabled = !initialConnectorEnabled;
        Phone.Settle(20);
        Phone.Pump();
        Assert.Equal(initialConnectorEnabled, connectorRow.IsEnabled);
        Assert.True(vm.HasError);
        Assert.Contains("connector failed", vm.ErrorMessage);
    }

    [Fact]
    public async Task BotDetail_OpenChatAndResolveWorkItem_GuardAgainstReentrancy()
    {
        using var phone = new Phone();
        var bot = phone.Workspace.Hosts.SelectMany(h => h.Bots).Single(b => b.Id == "bot-xigua");
        var openGate = new TaskCompletionSource<RemoteBotChat>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolveGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var openCalls = 0;
        var resolveCalls = 0;

        var workspace = new FailingBotWorkspace
        {
            OnOpenChat = chat =>
            {
                openCalls++;
                return openGate.Task;
            },
            OnResolveWorkItem = (_, _, _) =>
            {
                resolveCalls++;
                return resolveGate.Task;
            },
        };
        using var vm = new BotDetailViewModel(bot, workspace, phone.Shell, BotDetailTab.Sessions);

        // Closed chat triggers OpenBotChatAsync: double tap must only call once.
        var closedChat = vm.ClosedChats.First();
        var t1 = closedChat.ReopenCommand.ExecuteAsync(null);
        var t2 = closedChat.ReopenCommand.ExecuteAsync(null);
        Assert.True(vm.IsOpeningChat);
        Assert.Equal(1, openCalls);
        openGate.SetResult(closedChat.Chat);
        await Task.WhenAll(t1, t2);
        Assert.False(vm.IsOpeningChat);

        // Work item resolution double tap must only submit once.
        var option = vm.WorkItems[0].Options[0];
        var r1 = option.ChooseCommand.ExecuteAsync(null);
        var r2 = option.ChooseCommand.ExecuteAsync(null);
        Assert.True(vm.IsResolvingWorkItem);
        Assert.True(option.IsBusy);
        Assert.Equal(1, resolveCalls);
        resolveGate.SetResult();
        await Task.WhenAll(r1, r2);
        Assert.False(vm.IsResolvingWorkItem);
    }

    [Fact]
    public async Task BotDetail_DefaultModelButton_DisabledWithPlaceholderWhileLoadingOrFailed()
    {
        using var phone = new Phone();
        var bot = phone.Workspace.Hosts.SelectMany(h => h.Bots).Single(b => b.Id == "bot-xigua");
        bot.CanEditDefaultModel = true;
        var modelsGate = new TaskCompletionSource<IReadOnlyList<BotModelChoice>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var workspace = new FailingBotWorkspace { OnListModels = _ => modelsGate.Task };

        using var vm = new BotDetailViewModel(bot, workspace, phone.Shell, BotDetailTab.Settings);
        var page = new BotDetailPage { Vm = vm };
        phone.Screen.Host.Mount(page);
        Phone.Pump();

        vm.OpenDefaultAgentPickerCommand.Execute(null);
        Phone.Pump();

        // While loading: button is disabled and shows loading placeholder text.
        Assert.True(vm.IsLoadingDefaultModels);
        Assert.False(vm.CanOpenDefaultModelPicker);
        Assert.Equal(MobileLangResources.Get(MobileLangResourceKind.BotsModelLoading), vm.DefaultModelButtonText);
        Assert.True(phone.Screen.Get("DefaultModelButton").IsDisabled);

        // If loading fails: button stays disabled and shows failure placeholder text.
        modelsGate.SetException(new IOException("model list unavailable"));
        Assert.True(Phone.Until(() => vm.HasDefaultModelError));
        Assert.False(vm.CanOpenDefaultModelPicker);
        Phone.Pump();
        Assert.True(phone.Screen.Get("DefaultModelButton").IsDisabled);
        Assert.Equal(MobileLangResources.Get(MobileLangResourceKind.BotsModelLoadFailed), vm.DefaultModelButtonText);

        page.OnClosed();
    }

    [Fact]
    public void BotDetail_ChannelBadges_UseCleanAbbreviationsUnderEnglishCulture_AndKeepChineseUnderZhCulture()
    {
        var originalCulture = CultureInfo.CurrentUICulture;
        try
        {
            var host = new RemoteHost("h1", "Mac", HostLink.Lan, isPaired: true);
            var bot = new RemoteBot(host, "b1", "Bot", "/tmp/bot");
            BotChatItemViewModel Make(string title) => new(
                new RemoteBotChat(bot, "c_" + title, "channel", title),
                _ => Task.CompletedTask, _ => { }, _ => Task.CompletedTask);

            CultureInfo.CurrentUICulture = new CultureInfo("en-US");
            Assert.Equal("TG", Make("Telegram · Alice").AgentInitial);
            Assert.Equal("FS", Make("Feishu · Ops").AgentInitial);
            Assert.Equal("LK", Make("Lark · Ops").AgentInitial);
            Assert.Equal("DT", Make("DingTalk · Alert").AgentInitial);
            Assert.Equal("WC", Make("WeCom · Team").AgentInitial);
            Assert.Equal("WX", Make("WeChat · Support").AgentInitial);

            CultureInfo.CurrentUICulture = new CultureInfo("zh-CN");
            Assert.Equal("飞", Make("飞书 · 运维").AgentInitial);
            Assert.Equal("钉", Make("钉钉 · 告警").AgentInitial);
            Assert.Equal("企", Make("企业微信 · 团队").AgentInitial);
            Assert.Equal("微", Make("微信 · 客服").AgentInitial);
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalCulture;
        }
    }

    // =========================================================================
    // Test Doubles
    // =========================================================================

    private sealed class FakeTerminalSurface : ITerminalSurface
    {
        public List<string> SentTexts { get; } = [];
        public List<(TerminalKey Key, KeyMods Mods)> SentKeys { get; } = [];
        public Func<Task<PickedImage?>>? PickImage { get; init; }
        public (int Columns, int Rows)? GridSize => (80, 24);

        public void SendText(string text) => SentTexts.Add(text);
        public void SendKey(TerminalKey key, KeyMods mods) => SentKeys.Add((key, mods));
        public string ReadScreenText() => "$ ready";
        public void FocusTerminal() { }
        public Task<PickedImage?> PickImageAsync() => PickImage?.Invoke() ?? Task.FromResult<PickedImage?>(null);
    }

    private sealed class StubGroupWorkspace : IRemoteWorkspace
    {
        public Func<RemoteBotGroup, string?, long?, CancellationToken, Task<RemoteBotGroupRoomSnapshot>>? Read { get; init; }
        public Func<RemoteBotGroup, string, string?, Task>? RespondApproval { get; init; }

        public ObservableCollection<RemoteHost> Hosts { get; } = [];
        public ObservableCollection<AccountDevice> OtherDevices { get; } = [];
        public bool MirrorsTerminals => false;

        public Task<RemoteBotGroupRoomSnapshot> ReadBotGroupRoomAsync(RemoteBotGroup group, string? threadId, long? beforeSequence, int limit, CancellationToken cancellationToken)
            => Read is not null ? Read(group, threadId, beforeSequence, cancellationToken) : Task.FromResult(new RemoteBotGroupRoomSnapshot(group, threadId, [], [], false));

        public Task<RemoteBotGroupEntry> SendBotGroupMessageAsync(RemoteBotGroup group, string text, string? threadId = null, string? messageId = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new RemoteBotGroupEntry { Id = messageId ?? "sent", Text = text });

        public Task RespondBotGroupApprovalAsync(RemoteBotGroup group, string approvalId, string? optionId, CancellationToken cancellationToken = default)
            => RespondApproval is not null ? RespondApproval(group, approvalId, optionId) : Task.CompletedTask;

        public Task<AccessOutcome> AccessWithPasswordAsync(RemoteHost host, string password, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<RemoteSession> CreateSessionAsync(RemoteProject project, NewSessionRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ITerminalConnectionFactory OpenTerminal(RemoteSession session) => throw new NotSupportedException();
        public Task ClaimSizeAsync(RemoteSession session, int columns, int rows) => throw new NotSupportedException();
        public Task ReleaseSizeAsync(RemoteSession session) => throw new NotSupportedException();
        public PairingAttempt BeginPairing(RemoteHost host) => throw new NotSupportedException();
        public PairingAttempt AddHost(string target) => throw new NotSupportedException();
        public Task RefreshAsync() => throw new NotSupportedException();
    }

    private sealed class FailingBotWorkspace : IRemoteWorkspace
    {
        public Func<RemoteBotChat, Task<RemoteBotChat>>? OnOpenChat { get; init; }
        public Func<RemoteBot, RemoteBotWorkItem, string?, Task>? OnResolveWorkItem { get; init; }
        public Func<CancellationToken, Task<IReadOnlyList<BotModelChoice>>>? OnListModels { get; init; }

        public ObservableCollection<RemoteHost> Hosts { get; } = [];
        public ObservableCollection<AccountDevice> OtherDevices { get; } = [];
        public bool MirrorsTerminals => false;

        public Task<RemoteBot> UpdateBotAsync(
            RemoteBot bot,
            bool? isPaused = null,
            bool? lookAroundEnabled = null,
            bool? tidyUpMemoryEnabled = null,
            string? agentId = null,
            string? name = null,
            CancellationToken cancellationToken = default,
            string? defaultModelId = null,
            string? permissionMode = null,
            string? backendRef = null)
            => Task.FromException<RemoteBot>(new IOException("update failed"));

        public Task ToggleBotConnectorAsync(RemoteBot bot, RemoteBotConnector connector, bool enabled, CancellationToken cancellationToken = default)
            => Task.FromException(new IOException("connector failed"));

        public Task<RemoteBotChat> OpenBotChatAsync(RemoteBotChat chat, CancellationToken cancellationToken = default)
            => OnOpenChat is not null ? OnOpenChat(chat) : Task.FromResult(chat);

        public Task ResolveBotWorkItemAsync(RemoteBot bot, RemoteBotWorkItem item, string? chosenOption = null, CancellationToken cancellationToken = default)
            => OnResolveWorkItem is not null ? OnResolveWorkItem(bot, item, chosenOption) : Task.CompletedTask;

        public Task<IReadOnlyList<BotModelChoice>> ListBotDefaultModelsAsync(RemoteBot bot, string agentId, CancellationToken cancellationToken = default)
            => OnListModels is not null ? OnListModels(cancellationToken) : Task.FromResult<IReadOnlyList<BotModelChoice>>([]);

        public Task<AccessOutcome> AccessWithPasswordAsync(RemoteHost host, string password, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<RemoteSession> CreateSessionAsync(RemoteProject project, NewSessionRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ITerminalConnectionFactory OpenTerminal(RemoteSession session) => throw new NotSupportedException();
        public Task ClaimSizeAsync(RemoteSession session, int columns, int rows) => throw new NotSupportedException();
        public Task ReleaseSizeAsync(RemoteSession session) => throw new NotSupportedException();
        public PairingAttempt BeginPairing(RemoteHost host) => throw new NotSupportedException();
        public PairingAttempt AddHost(string target) => throw new NotSupportedException();
        public Task RefreshAsync() => throw new NotSupportedException();
    }

    [Fact]
    public void Terminal_StickyCtrlTunnel_IgnoresInputOutsideTerminal()
    {
        using var phone = new Phone();
        var session = phone.Workspace.Hosts[0].Projects[0].Sessions[2];
        phone.Shell.ShowHost(session.Project.Host);
        phone.Shell.ShowSession(session);
        var page = phone.Top<TerminalPage>();
        Assert.True(Phone.Until(() => page.ReadScreenText().Trim().Length > 0));
        var vm = Assert.IsType<TerminalViewModel>(page.Model());

        vm.FitCommand.Execute(null);
        Phone.Pump();
        Assert.Equal(TerminalInputMode.Direct, vm.Mode);

        var ctrl = vm.Keys.Single(k => k.IsControl);
        ctrl.PressCommand.Execute(null);
        Assert.True(ctrl.IsArmed);
        var connection = phone.Workspace.ConnectionOf(session);
        Assert.NotNull(connection);
        var before = connection.Received;
        vm.Actions.BeginRenameCommand.Execute(null);
        phone.Screen.TapWhenReady("RenameField");
        phone.Screen.Type("c");
        Assert.True(ctrl.IsArmed);
        Assert.Equal(before, connection.Received);
        vm.Actions.IsRenameOpen = false;
        Phone.Settle(400);
        page.FocusTerminal();
        Phone.Pump();
        phone.Screen.Type("c");
        Assert.False(ctrl.IsArmed);
        Assert.True(Phone.Until(() => connection.Received.EndsWith('\u0003')));
    }

    [Fact]
    public void Terminal_VirtualKeys_ComposerEnter_ConnectionBanner_AndScroll()
    {
        using var phone = new Phone();
        var session = phone.Workspace.Hosts[0].Projects[0].Sessions[1]; // Agent session (opens Composer when fitted)
        phone.Shell.ShowHost(session.Project.Host);
        phone.Shell.ShowSession(session);
        var page = phone.Top<TerminalPage>();
        Assert.True(Phone.Until(() => page.ReadScreenText().Trim().Length > 0));
        var vm = Assert.IsType<TerminalViewModel>(page.Model());

        // Check enhanced virtual keys are present.
        var labels = vm.Keys.Select(k => k.Label).ToList();
        Assert.Contains("Ctrl+C", labels);
        Assert.Contains("Alt", labels);
        Assert.Contains("Enter", labels);
        Assert.Contains("PgUp", labels);
        Assert.Contains("PgDn", labels);
        Assert.Contains("Paste", labels);
        Assert.Contains("Copy", labels);

        // Composer Enter key triggers send.
        vm.FitCommand.Execute(null);
        Phone.Pump();
        Assert.Equal(TerminalInputMode.Composing, vm.Mode);
        var connection = phone.Workspace.ConnectionOf(session);
        Assert.NotNull(connection);
        phone.Screen.TapWhenReady("Composer");
        phone.Screen.Type("hello mobile");
        phone.Screen.Press(PhysicalKey.Enter);
        Assert.Equal("", vm.ComposeText);
        Assert.True(Phone.Until(() => connection.Received.Contains("hello mobile\r")));

        // Ctrl+C one-tap key works in Direct mode.
        vm.ToggleInputCommand.Execute(null);
        Assert.Equal(TerminalInputMode.Direct, vm.Mode);
        vm.Keys.Single(k => k.Label == "Ctrl+C").PressCommand.Execute(null);
        Assert.True(Phone.Until(() => connection.Received.EndsWith('\u0003')));

        // Connection issue banner & Reconnect action.
        vm.ReportConnectionIssue("Connection dropped");
        Assert.True(vm.HasConnectionBanner);
        Assert.Equal("Connection dropped", vm.ConnectionBannerMessage);
        vm.ReconnectCommand.Execute(null);
        Assert.False(vm.HasConnectionBanner);

        // Scroll helper handles scroll calls without crashing.
        Assert.True(page.ScrollTerminalByLines(-2));
    }

    [Fact]
    public void BotGroup_MarkdownView_BindsStreamingLinksAndImageContext_AndSupportsLinkNavigation()
    {
        using var phone = new Phone();
        var group = phone.Workspace.Hosts.SelectMany(h => h.BotGroups).Single(g => g.Id == "bgroup-release");
        var openedUris = new List<Uri>();
        var turn = new RemoteBotGroupTurn
        {
            OperationId = "op-md-1",
            BotId = group.Members[0].BotId,
            BotName = group.Members[0].BotName,
            Status = "running",
            StreamingPreview = "See [docs](https://example.com) and `README.md`",
        };
        var entry = new RemoteBotGroupEntry { Id = "entry-md", Sequence = 1, Turns = [turn] };
        var workspace = new StubGroupWorkspace
        {
            Read = (_, _, _, _) => Task.FromResult(new RemoteBotGroupRoomSnapshot(group, null, [entry], [], false)),
        };
        using var vm = new BotGroupDetailViewModel(group, workspace, phone.Shell, openBrowser: openedUris.Add);
        var page = new BotGroupDetailPage { Vm = vm };
        using var screen = new Screen(page);
        Assert.True(Phone.Until(() => screen.ShowsMarkdown("docs")));
        var mdView = Assert.Single(screen.Components<MobileMarkdownView>());
        Assert.True(mdView.IsStreaming);
        Assert.NotNull(mdView.ImageContext);
        Assert.NotNull(mdView.LinkTargetCommand);
        Assert.NotNull(mdView.LinkCommand);

        // Web link delegates to browser callback.
        mdView.LinkTargetCommand.Execute("https://example.com/guide");
        Assert.Equal(new Uri("https://example.com/guide"), Assert.Single(openedUris));

        // Host file link opens FileViewerPage via navigator.
        mdView.LinkTargetCommand.Execute("README.md");
        Assert.IsType<FileViewerPage>(phone.Shell.Top);

        page.OnClosed();
    }

    [Fact]
    public async Task BotGroup_FixedErrorBanner_LongPressCopy_SendScrollToBottom_AndApprovalGuards()
    {
        using var phone = new Phone();
        var group = phone.Workspace.Hosts.SelectMany(h => h.BotGroups).Single(g => g.Id == "bgroup-release");
        var approvalGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var respondCount = 0;
        var approval = new RemoteBotGroupApproval
        {
            ApprovalId = "apr-1",
            BotName = group.Members[0].BotName,
            Title = "Run deploy script?",
            Options = [new("allow", "Allow", "allow_once"), new("reject", "Reject", "reject_once")],
        };
        var entry = new RemoteBotGroupEntry
        {
            Id = "entry-copy",
            Sequence = 1,
            IsOwner = false,
            Turns = [new RemoteBotGroupTurn { OperationId = "op-1", BotId = "b1", BotName = "BotA", Status = "completed", Reply = "Copyable markdown reply" }],
        };
        var failRead = true;
        var workspace = new StubGroupWorkspace
        {
            Read = (_, _, _, _) => failRead
                ? Task.FromException<RemoteBotGroupRoomSnapshot>(new IOException("Cannot load room"))
                : Task.FromResult(new RemoteBotGroupRoomSnapshot(group, null, [entry], [approval], false)),
            RespondApproval = (_, _, _) =>
            {
                respondCount++;
                return approvalGate.Task;
            },
        };
        using var vm = new BotGroupDetailViewModel(group, workspace, phone.Shell);
        var page = new BotGroupDetailPage { Vm = vm };
        using var screen = new Screen(page);
        Assert.True(Phone.Until(() => vm.HasError));
        Assert.False(screen.Get("TranscriptScroll").IsInclusiveAncestorOf(screen.Get("GroupErrorBanner")));
        failRead = false;
        group.InvalidateRoom();
        Assert.True(Phone.Until(() => vm.Entries.Count > 0 && !vm.HasError));
        Assert.Equal("Copyable markdown reply", page.CopyableText("t:entry-copy:0"));
        var scrollRequested = 0;
        vm.ScrollToBottomRequested += () => scrollRequested++;
        vm.ComposerText = "New message";
        await vm.SendCommand.ExecuteAsync(null);
        Assert.Equal(1, scrollRequested);
        Assert.True(page.IsFollowingLatest);
        // 4) Approval buttons disable during busy submission and prevent double submit.
        var allowOpt = vm.PendingApprovals[0].Options[0];
        var firstSubmit = allowOpt.ChooseCommand.ExecuteAsync(null);
        Assert.True(vm.IsActionBusy);
        Assert.True(allowOpt.IsActionBusy);
        await allowOpt.ChooseCommand.ExecuteAsync(null); // Second tap must be ignored while busy.
        Assert.Equal(1, respondCount);
        approvalGate.SetResult();
        await firstSubmit;
        Assert.False(vm.IsActionBusy);
        Assert.False(allowOpt.IsActionBusy);

        // 5) Approvals dock supports collapsing and expanding.
        Assert.False(vm.IsApprovalsCollapsed);
        vm.ToggleApprovalsCollapsedCommand.Execute(null);
        Assert.True(vm.IsApprovalsCollapsed);
        vm.ToggleApprovalsCollapsedCommand.Execute(null);
        Assert.False(vm.IsApprovalsCollapsed);

        page.OnClosed();
    }

    [Fact]
    public void BotGroup_ScrollToBottomButton_GlidesToTheEnd()
    {
        using var phone = new Phone();
        var group = phone.Workspace.Hosts.SelectMany(h => h.BotGroups).Single(g => g.Id == "bgroup-release");
        IReadOnlyList<RemoteBotGroupEntry> entries = [.. Enumerable.Range(1, 16).Select(i => new RemoteBotGroupEntry
        {
            Id = $"entry-{i}",
            Sequence = i,
            IsOwner = false,
            Turns = [new RemoteBotGroupTurn { OperationId = $"op-{i}", BotId = "b1", BotName = "BotA", Status = "completed", Reply = $"Reply {i}\n\nSecond paragraph\n\nThird paragraph" }],
        })];
        var workspace = new StubGroupWorkspace
        {
            Read = (_, _, _, _) => Task.FromResult(new RemoteBotGroupRoomSnapshot(group, null, [.. entries], [], false)),
        };
        using var vm = new BotGroupDetailViewModel(group, workspace, phone.Shell);
        var page = new BotGroupDetailPage { Vm = vm };
        using var screen = new Screen(page);
        try
        {
            Assert.True(Phone.Until(() => vm.Entries.Count == entries.Count));
            var scroller = screen.Get("TranscriptScroll").Scroller();
            Assert.True(Phone.Until(() => scroller.MaxOffset.Y > 400 && scroller.LeftToScroll() <= 1), $"max={scroller.MaxOffset.Y}");
            screen.DragToStart("TranscriptScroll");

            screen.TapWhenReady("ScrollToBottomButton");
            Assert.True(page.IsFollowingLatest);
            Assert.True(scroller.LeftToScroll() > 100, "Expected the glide to be on its way");
            Assert.True(Phone.Until(() => scroller.LeftToScroll() <= 1));
        }
        finally
        {
            page.OnClosed();
        }
    }
}
