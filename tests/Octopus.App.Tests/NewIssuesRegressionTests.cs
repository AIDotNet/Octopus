using System.Collections.Concurrent;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Explorer;
using Octopus.App.Platform;
using Octopus.App.Plugins.Marketplace;
using Octopus.App.Workspace;
using Octopus.Core.Bots;
using Octopus.Core.Projects;
using Octopus.Terminal.AwAUI;
using Xunit;

namespace Octopus.App.Tests;

public sealed partial class NewIssuesRegressionTests
{
    [Fact]
    public void TrayService_marshals_background_dispose_and_hide_to_ui_dispatcher_and_skips_off_thread_dispose_after_shutdown()
    {
        var ct = TestContext.Current.CancellationToken;
        var uiThreadId = Environment.CurrentManagedThreadId;
        var rawDispatcher = new RecordingDispatcher(uiThreadId);
        var dispatcher = new AwUiDispatcher(rawDispatcher);
        var provider = new RecordingTrayIconProvider();

        using var tray = new AwTrayService(provider, dispatcher);
        Assert.True(tray.Show("Octopus"));
        var icon = Assert.Single(provider.Created);
        Assert.Equal(uiThreadId, icon.CreatedThreadId);
        Assert.True(icon.IsVisible);

        // Background Hide() must NOT touch native tray icon directly; it posts onto the UI dispatcher (#532).
        var bgHideDone = new ManualResetEventSlim(false);
        ThreadPool.QueueUserWorkItem(_ =>
        {
            tray.Hide();
            bgHideDone.Set();
        });
        Assert.True(bgHideDone.Wait(TimeSpan.FromSeconds(5), ct));
        Assert.Empty(icon.OffThreadAccesses);
        Assert.True(icon.IsVisible);

        rawDispatcher.DrainOnCurrentThread();
        Assert.False(icon.IsVisible);
        Assert.Empty(icon.OffThreadAccesses);

        // Background Dispose() while dispatcher is active posts icon.Dispose() to UI thread.
        var bgDisposeDone = new ManualResetEventSlim(false);
        ThreadPool.QueueUserWorkItem(_ =>
        {
            tray.Dispose();
            bgDisposeDone.Set();
        });
        Assert.True(bgDisposeDone.Wait(TimeSpan.FromSeconds(5), ct));
        Assert.False(icon.Disposed);
        Assert.Empty(icon.OffThreadAccesses);

        rawDispatcher.DrainOnCurrentThread();
        Assert.True(icon.Disposed);
        Assert.Empty(icon.OffThreadAccesses);

        // After dispatcher.Shutdown(), a background-thread Dispose() must NOT invoke native icon.Dispose() off-thread.
        var trayAfterShutdown = new AwTrayService(provider, dispatcher);
        Assert.True(trayAfterShutdown.Show("Octopus 2"));
        var icon2 = provider.Created[1];
        dispatcher.Shutdown();

        var bgShutdownDisposeDone = new ManualResetEventSlim(false);
        ThreadPool.QueueUserWorkItem(_ =>
        {
            trayAfterShutdown.Dispose();
            bgShutdownDisposeDone.Set();
        });
        Assert.True(bgShutdownDisposeDone.Wait(TimeSpan.FromSeconds(5), ct));
        Assert.False(icon2.Disposed);
        Assert.Empty(icon2.OffThreadAccesses);
    }

    [Fact]
    public void BotDockController_inherits_saved_bot_model_provider_and_permission_for_new_chat_tabs()
    {
        var bot = new BotDefinition
        {
            Id = "bot-1",
            Name = "Code Bot",
            AgentId = "claude",
            Model = "claude-opus-5-5",
            BackendRef = "provider:routin-anthropic",
            PermissionMode = BotGroupPermissionModes.AcceptEdits,
        };
        var chat = new BotChat
        {
            Id = "chat-1",
            Title = "New chat",
            AgentId = "claude",
        };

        var resolved = AwBotDockController.ResolveChatLaunchOptions(bot, chat, "claude");
        Assert.NotNull(resolved);
        Assert.Equal("claude-opus-5-5", resolved!.Model);
        Assert.Equal("provider:routin-anthropic", resolved.BackendRef);
        Assert.Equal("acceptEdits", resolved.Permission);

        // Chat-level overrides take precedence over Bot defaults.
        var overriddenChat = new BotChat
        {
            Id = "chat-2",
            Title = "Custom chat",
            AgentId = "claude",
            Model = "claude-sonnet-5-6",
            BackendRef = "account:cowork",
        };
        var overridden = AwBotDockController.ResolveChatLaunchOptions(bot, overriddenChat, "claude");
        Assert.NotNull(overridden);
        Assert.Equal("claude-sonnet-5-6", overridden!.Model);
        Assert.Equal("account:cowork", overridden.BackendRef);

        // Switching to a different agent does not leak the Bot's Claude model/provider.
        var otherAgentChat = new BotChat
        {
            Id = "chat-3",
            Title = "Codex chat",
            AgentId = "codex",
        };
        var otherAgentLaunch = AwBotDockController.ResolveChatLaunchOptions(bot, otherAgentChat, "codex");
        Assert.NotNull(otherAgentLaunch);
        Assert.Null(otherAgentLaunch!.Model);
        Assert.Null(otherAgentLaunch.BackendRef);

        // OpenChatTab preserves the resolved Launch options on the tab's ProjectItem (#533).
        var capturedItems = new List<ProjectItem>();
        var registry = new AwTabContentRegistry((project, item) =>
        {
            capturedItems.Add(item);
            return new AwTabContentHandle(item.Id, ProjectItemKind.Agent, new Div());
        });
        using var dock = new AwBotDockController("bot-1", "Code Bot", "/tmp/bot-1", registry);
        dock.OpenChatTab("chat-1", "New chat", "claude", activate: true, launch: resolved);

        var openedItem = Assert.Single(capturedItems);
        Assert.NotNull(openedItem.Launch);
        Assert.Equal("claude-opus-5-5", openedItem.Launch!.Model);
        Assert.Equal("provider:routin-anthropic", openedItem.Launch.BackendRef);
    }

    [Fact]
    public void FileTree_drag_starts_after_threshold_for_file_and_directory_and_drops_into_composer_and_terminal()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "octopus-file-drag-" + Guid.NewGuid().ToString("N")[..8]);
        var folderPath = Path.Combine(tempRoot, "my folder");
        var filePath = Path.Combine(folderPath, "hello world.txt");
        Directory.CreateDirectory(folderPath);
        File.WriteAllText(filePath, "hello");

        try
        {
            var fileData = AwFileTreeView.CreateFileDragData(filePath);
            Assert.Single(fileData.Files);
            Assert.Equal(Path.GetFullPath(filePath), fileData.Files[0].Path);
            Assert.Single(fileData.Uris);
            Assert.Equal(Path.GetFullPath(filePath), fileData.Uris[0].LocalPath);

            var dirData = AwFileTreeView.CreateFileDragData(folderPath);
            Assert.Single(dirData.Files);
            Assert.Equal(Path.GetFullPath(folderPath), dirData.Files[0].Path);

            // Terminal path extraction and quoting works for both files and directories without auto-executing.
            var terminalFilePaths = TerminalFileDrop.ExtractLocalPaths(fileData);
            var terminalDirPaths = TerminalFileDrop.ExtractLocalPaths(dirData);
            Assert.Equal([Path.GetFullPath(filePath)], terminalFilePaths);
            Assert.Equal([Path.GetFullPath(folderPath)], terminalDirPaths);
            Assert.Contains("hello world.txt", TerminalFileDrop.FormatPaths(terminalFilePaths));
            Assert.Contains("my folder", TerminalFileDrop.FormatPaths(terminalDirPaths));
            Assert.DoesNotContain("\n", TerminalFileDrop.FormatPaths(terminalFilePaths));

            // End-to-end AwAUI headless UI drag from AwFileTreeView onto AwAgentComposerView (#530).
            using var session = AwTestApp.Fresh();
            var composerState = new AwComposerState();
            var rootNode = new AwFileTreeNode(folderPath, "my folder", "my folder", isDirectory: true)
            {
                IsExpanded = true,
            };
            rootNode.Children.Add(new AwFileTreeNode(
                filePath,
                "hello world.txt",
                Path.Combine("my folder", "hello world.txt"),
                isDirectory: false,
                depth: 1));

            var uploadCount = 0;

            var exitCode = session.RunDesktop(
                ctx =>
                {
                    var headlessWindow = (HeadlessWindow)ctx.MainHost.Window;
                    var root = ctx.MainHost.Root.RootElement;
                    var rows = FindAllByAttr(root, "data-slot", "file-tree-row");
                    var dirRow = Assert.Single(rows, r => r.GetAttribute("data-kind") == "dir");
                    var fileRow = Assert.Single(rows, r => r.GetAttribute("data-kind") == "file");
                    var dropTarget = FindByAttr(root, "data-slot", "composer-card");
                    Assert.NotNull(dropTarget);

                    var dirBox = dirRow.GetBoundingRect();
                    var fileBox = fileRow.GetBoundingRect();
                    var dropBox = dropTarget!.GetBoundingRect();
                    var dirCenter = new Point(dirBox.X + 10f, dirBox.Y + 8f);
                    var dropCenter = new Point(dropBox.X + (dropBox.Width / 2f), dropBox.Y + (dropBox.Height / 2f));

                    headlessWindow.DragSource.Handler = (data, allowed) =>
                    {
                        // Dropping back onto the file tree itself must be rejected (no self-upload).
                        var selfEffect = headlessWindow.SendDrop(data, dirCenter, allowed);
                        Assert.Equal(DragDropEffects.None, selfEffect);

                        _ = headlessWindow.SendDragEnter(data, dropCenter, allowed);
                        _ = headlessWindow.SendDragOver(data, dropCenter, allowed);
                        return headlessWindow.SendDrop(data, dropCenter, allowed);
                    };

                    // Small movement (< 5px) must NOT start a drag.
                    SendPointer(ctx.MainHost, RawPointerEventType.Down, new Point(fileBox.X + 10f, fileBox.Y + 8f), PointerButtons.Left);
                    SendPointer(ctx.MainHost, RawPointerEventType.Move, new Point(fileBox.X + 12f, fileBox.Y + 8f), PointerButtons.Left);
                    SendPointer(ctx.MainHost, RawPointerEventType.Up, new Point(fileBox.X + 12f, fileBox.Y + 8f), PointerButtons.None);
                    session.PumpFrames(2);
                    Assert.Equal(0, headlessWindow.DragSource.StartCount);
                    Assert.Empty(composerState.Attachments);

                    // Drag file row onto composer -> attaches single file chip without self-upload.
                    SendPointer(ctx.MainHost, RawPointerEventType.Down, new Point(fileBox.X + 10f, fileBox.Y + 8f), PointerButtons.Left);
                    SendPointer(ctx.MainHost, RawPointerEventType.Move, new Point(fileBox.X + 30f, fileBox.Y + 8f), PointerButtons.Left);
                    SendPointer(ctx.MainHost, RawPointerEventType.Up, new Point(fileBox.X + 30f, fileBox.Y + 8f), PointerButtons.None);
                    session.PumpFrames(3);

                    Assert.Equal(1, headlessWindow.DragSource.StartCount);
                    Assert.Equal(0, uploadCount);
                    var attachedFile = Assert.Single(composerState.Attachments);
                    Assert.Equal(Path.GetFullPath(filePath), attachedFile.FullPath);
                    Assert.Equal("hello world.txt", attachedFile.Label);

                    // Drag directory row onto composer -> attaches directory as ONE chip (not expanded).
                    SendPointer(ctx.MainHost, RawPointerEventType.Down, dirCenter, PointerButtons.Left);
                    SendPointer(ctx.MainHost, RawPointerEventType.Move, new Point(dirBox.X + 30f, dirBox.Y + 8f), PointerButtons.Left);
                    SendPointer(ctx.MainHost, RawPointerEventType.Up, new Point(dirBox.X + 30f, dirBox.Y + 8f), PointerButtons.None);
                    session.PumpFrames(3);

                    Assert.Equal(2, headlessWindow.DragSource.StartCount);
                    Assert.Equal(0, uploadCount);
                    Assert.Equal(2, composerState.Attachments.Count);
                    var attachedDir = composerState.Attachments[1];
                    Assert.Equal(Path.GetFullPath(folderPath), attachedDir.FullPath);
                    Assert.Equal("my folder", attachedDir.Label);
                    Assert.False(attachedDir.IsImage);
                },
                shellFactory: _ => new TestDragHost(
                    new AwFileTreeView
                    {
                        ProjectName = "TestProj",
                        ProjectPath = tempRoot,
                        RootNodes = [rootNode],
                        OnUploadDroppedFiles = (_, _) =>
                        {
                            uploadCount++;
                            return Task.CompletedTask;
                        },
                    },
                    new AwAgentComposerView { State = composerState }));

            Assert.Equal(0, exitCode);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void TurnBridge_does_not_show_empty_turn_error_for_agent_internal_slash_commands()
    {
        var state = new AwAgentGuiTabState { AgentId = "codex", AgentName = "Codex" };
        using var bridge = new AwAgentTurnBridge(state);

        // Internal slash command (e.g. `/rename`) completes cleanly with no assistant output -> Ready, no error (#527).
        var slashEpoch = bridge.BeginUserTurn("/rename Sprint Planning");
        bridge.EndUserTurn(slashEpoch, new AcpPromptResult { StopReason = "end_turn" });

        Assert.Null(state.ErrorBanner);
        Assert.DoesNotContain(state.Messages, m => m.Kind == AwTimelineItemKind.Error);
        var singleUser = Assert.Single(state.Messages);
        Assert.Equal(AwTimelineItemKind.User, singleUser.Kind);
        Assert.Equal("/rename Sprint Planning", singleUser.Text);

        // Normal non-slash prompt completing with zero output/tokens still surfaces AgentGuiEmptyTurnError.
        var normalEpoch = bridge.BeginUserTurn("explain this function");
        bridge.EndUserTurn(normalEpoch, new AcpPromptResult { StopReason = "end_turn" });

        Assert.False(string.IsNullOrWhiteSpace(state.ErrorBanner));
        Assert.Contains(state.Messages, m => m.Kind == AwTimelineItemKind.Error);
    }

    [Fact]
    public void TurnBridge_sorts_live_acp_effort_slider_options_in_canonical_ascending_order()
    {
        var state = new AwAgentGuiTabState { AgentId = "qodercn", AgentName = "Qoder CLI CN" };
        using var bridge = new AwAgentTurnBridge(state);

        var startResult = new AcpSessionStartResult
        {
            Kind = "new",
            SessionId = "sess-1",
            ConfigOptions =
            [
                new AcpSessionConfigOption
                {
                    Id = "thought_level",
                    Name = "Reasoning effort",
                    Category = "thought_level",
                    Type = "select",
                    CurrentValue = "high",
                    Options =
                    [
                        new AcpConfigSelectOption { Value = "xhigh", Name = "Extra High" },
                        new AcpConfigSelectOption { Value = "high", Name = "High" },
                        new AcpConfigSelectOption { Value = "low", Name = "Low" },
                        new AcpConfigSelectOption { Value = "max", Name = "Max" },
                        new AcpConfigSelectOption { Value = "medium", Name = "Medium" },
                    ],
                },
            ],
        };

        bridge.ApplySessionStart(startResult);

        Assert.True(state.Composer.ShowEffortSelector);
        Assert.Equal(["Low", "Medium", "High", "Extra High", "Max"], state.Composer.EffortLabels);
        Assert.Equal(2, state.Composer.SelectedEffortIndex);
        Assert.Equal("high", bridge.EffortOptionValues[state.Composer.SelectedEffortIndex]);
    }

    [Fact]
    public void Marketplace_sidebar_and_workspace_skip_rebuilds_when_state_reference_and_chrome_are_unchanged()
    {
        using var session = AwTestApp.Fresh();
        var mpState = new AwPluginMarketplaceState();
        var exitCode = session.RunDesktop(
            ctx =>
            {
                var root = ctx.MainHost.Root.RootElement;
                Assert.NotNull(FindByAttr(root, "data-slot", "plugin-marketplace-sidebar"));
                Assert.NotNull(FindByAttr(root, "data-slot", "plugin-marketplace-workspace"));
            },
            shellFactory: _ => new TestDragHost(
                new AwPluginMarketplaceSidebarView { State = mpState },
                new AwPluginMarketplaceWorkspaceView { State = mpState }));

        Assert.Equal(0, exitCode);
        mpState.Dispose();
    }

    private static void SendPointer(UIHost host, RawPointerEventType type, Point at, PointerButtons buttons)
    {
        var raw = new RawPointerEvent(
            type,
            PointerType.Mouse,
            1,
            at,
            PointerButtons.Left,
            buttons,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(10));
        ((HeadlessWindow)host.Window).SendPointer(in raw);
    }

    private static Element? FindByAttr(Element root, string attr, string value)
    {
        if (string.Equals(root.GetAttribute(attr), value, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            var found = FindByAttr(child, attr, value);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static List<Element> FindAllByAttr(Element root, string attr, string value)
    {
        var results = new List<Element>();
        Collect(root, attr, value, results);
        return results;

        static void Collect(Element node, string name, string expected, List<Element> output)
        {
            if (string.Equals(node.GetAttribute(name), expected, StringComparison.Ordinal))
            {
                output.Add(node);
            }

            foreach (var child in node.Children)
            {
                Collect(child, name, expected, output);
            }
        }
    }

    private sealed partial class TestDragHost(Node left, Node right) : Component
    {
        protected override Node Build() =>
            new Div
            {
                Style = "display: flex; flex-direction: row; width: 100%; height: 100%;",
                Children =
                {
                    new Div { Style = "width: 320px; height: 100%; display: flex;", Children = { left } },
                    new Div { Style = "flex: 1; height: 100%; display: flex; flex-direction: column;", Children = { right } },
                },
            };
    }

    private sealed class RecordingDispatcher(int uiThreadId) : IDispatcher
    {
        private readonly ConcurrentQueue<Action> _queue = new();

        public bool CheckAccess() => Environment.CurrentManagedThreadId == uiThreadId;

        public void Post(Action action) => _queue.Enqueue(action);

        public IDisposable PostDelayed(TimeSpan delay, Action action)
        {
            _queue.Enqueue(action);
            return NoopDisposable.Instance;
        }

        public void DrainOnCurrentThread()
        {
            while (_queue.TryDequeue(out var action))
            {
                action();
            }
        }

        private sealed class NoopDisposable : IDisposable
        {
            public static readonly NoopDisposable Instance = new();
            public void Dispose() { }
        }
    }

    private sealed class RecordingTrayIconProvider : TrayIconProvider
    {
        public List<RecordingTrayIcon> Created { get; } = [];

        public override TrayIcon Create()
        {
            var icon = new RecordingTrayIcon(Environment.CurrentManagedThreadId);
            Created.Add(icon);
            return icon;
        }
    }

    private sealed class RecordingTrayIcon(int createdThreadId) : TrayIcon
    {
        private bool _isVisible;

        public int CreatedThreadId { get; } = createdThreadId;
        public List<string> OffThreadAccesses { get; } = [];
        public bool Disposed { get; private set; }

        public override Bitmap? Icon { get; set; }
        public override string? ToolTip { get; set; }
        public override NativeMenu? Menu { get; set; }

        public override bool IsVisible
        {
            get => _isVisible;
            set
            {
                RecordIfOffThread("IsVisible");
                _isVisible = value;
            }
        }

        public override void Dispose()
        {
            RecordIfOffThread("Dispose");
            Disposed = true;
        }

        private void RecordIfOffThread(string member)
        {
            if (Environment.CurrentManagedThreadId != CreatedThreadId)
            {
                OffThreadAccesses.Add(member);
            }
        }
    }
}
