using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.App.Bots.Live;
using Octopus.App.Composition;
using Octopus.App.Runtime;
using Octopus.App.Shell;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Verifies creating and switching Bot Group threads from both the sidebar and the group room header in the live shell.</summary>
public sealed class BotGroupThreadSidebarTests
{
    [Fact]
    public void Sidebar_new_thread_and_thread_switching_work_in_shell()
    {
        using var app = new ShellGroupApp();
        var bot = app.Bridge.CreateBot(new NewBotRequest("小李", "codex", "#5B5BD6", "blank", "Test bot"));
        var group = app.Bridge.CreateGroup(new CreateBotGroupRequest("测试", [bot.Id]));
        Assert.NotNull(group);

        var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
        var shell = new OctopusAwShell { Runtime = runtime, ThemeService = runtime.ThemeService };
        using var mounted = app.Session.MountNode(shell, new Size(1280, 900));
        runtime.SidebarState.EnterBotMode();
        shell.SetBotSubMode("group");
        app.Bridge.SelectGroup(group!.Id);
        app.Session.PumpFrames(6);

        var root = mounted.Root.RootElement;
        var sidebar = FindByAttribute(root, "data-slot", "bot-panel-view");
        Assert.NotNull(sidebar);
        Assert.NotNull(FindByAttribute(root, "data-slot", "bot-group-room"));

        // 1. Clicking "+ 新建话题" in the sidebar creates a thread and selects it in both sidebar and room.
        var inlineNewThread = FindByAttribute(sidebar!, "data-action", "inline-new-thread");
        Assert.NotNull(inlineNewThread);
        ClickCenter(mounted, inlineNewThread!);
        WaitUntil(app.Session, () => app.Groups.FindGroup(group.Id)?.Threads.Count == 1 && app.Bridge.SelectedGroupThreadId is not null);

        var thread1 = Assert.Single(app.Groups.FindGroup(group.Id)!.Threads);
        Assert.Equal(thread1.Id, app.Groups.CurrentThreadId);
        Assert.Equal(thread1.Id, app.Bridge.SelectedGroupThreadId);

        var thread1Row = FindByAttribute(root, "data-thread-id", thread1.Id);
        Assert.NotNull(thread1Row);
        Assert.Contains("selected", thread1Row!.ClassName, StringComparison.Ordinal);

        var mainRoomRow = FindByAttribute(root, "data-slot", "bot-group-main-room");
        Assert.NotNull(mainRoomRow);
        Assert.DoesNotContain("selected", mainRoomRow!.ClassName, StringComparison.Ordinal);

        // 2. Clicking the "+" icon button on the group row creates a second thread and selects it.
        var headerNewThread = FindByAttribute(sidebar!, "data-action", "new-group-thread");
        Assert.NotNull(headerNewThread);
        ClickCenter(mounted, headerNewThread!);
        WaitUntil(app.Session, () => app.Groups.FindGroup(group.Id)?.Threads.Count == 2);

        var threadsAfterSecond = app.Groups.FindGroup(group.Id)!.Threads;
        var thread2 = threadsAfterSecond[1];
        WaitUntil(app.Session, () => string.Equals(app.Bridge.SelectedGroupThreadId, thread2.Id, StringComparison.Ordinal));
        Assert.Equal(thread2.Id, app.Groups.CurrentThreadId);

        // 3. Clicking Main Room in the sidebar switches both sidebar and room back to the main room.
        mainRoomRow = FindByAttribute(root, "data-slot", "bot-group-main-room");
        Assert.NotNull(mainRoomRow);
        ClickCenter(mounted, mainRoomRow!);
        app.Session.PumpFrames(4);

        Assert.Null(app.Groups.CurrentThreadId);
        Assert.Null(app.Bridge.SelectedGroupThreadId);
        Assert.Contains("selected", FindByAttribute(root, "data-slot", "bot-group-main-room")!.ClassName, StringComparison.Ordinal);

        // 4. Clicking an existing thread row in the sidebar switches back to that thread.
        thread1Row = FindByAttribute(root, "data-thread-id", thread1.Id);
        Assert.NotNull(thread1Row);
        ClickCenter(mounted, thread1Row!);
        app.Session.PumpFrames(4);

        Assert.Equal(thread1.Id, app.Groups.CurrentThreadId);
        Assert.Equal(thread1.Id, app.Bridge.SelectedGroupThreadId);
        Assert.Contains("selected", FindByAttribute(root, "data-thread-id", thread1.Id)!.ClassName, StringComparison.Ordinal);

        // 5. Clicking "+" in the group room topbar creates a third thread and syncs sidebar selection.
        var roomNewThread = FindByAttribute(root, "data-action", "group-new-thread");
        Assert.NotNull(roomNewThread);
        ClickCenter(mounted, roomNewThread!);
        WaitUntil(app.Session, () => app.Groups.FindGroup(group.Id)?.Threads.Count == 3);

        var thread3 = app.Groups.FindGroup(group.Id)!.Threads[2];
        WaitUntil(app.Session, () => string.Equals(app.Bridge.SelectedGroupThreadId, thread3.Id, StringComparison.Ordinal));
        Assert.Equal(thread3.Id, app.Groups.CurrentThreadId);
        Assert.Contains("selected", FindByAttribute(root, "data-thread-id", thread3.Id)!.ClassName, StringComparison.Ordinal);

        // 6. Deleting the active thread removes it from the sidebar and resets selection to Main Room.
        var deleteTask = app.Bridge.DeleteGroupThreadAsync(group.Id, thread3.Id, TestContext.Current.CancellationToken);
        WaitUntil(app.Session, () => deleteTask.IsCompleted && app.Groups.FindGroup(group.Id)?.Threads.Count == 2);
        Assert.True(deleteTask.IsCompletedSuccessfully);
        WaitUntil(app.Session, () => app.Bridge.SelectedGroupThreadId is null);
        Assert.Null(app.Groups.CurrentThreadId);
        Assert.Null(FindByAttribute(root, "data-thread-id", thread3.Id));
        Assert.Contains("selected", FindByAttribute(root, "data-slot", "bot-group-main-room")!.ClassName, StringComparison.Ordinal);

        runtime.Dispose();
    }

    [Fact]
    public void Sidebar_new_thread_from_bot_mode_switches_to_group_and_switching_groups_isolates_threads()
    {
        using var app = new ShellGroupApp();
        var bot = app.Bridge.CreateBot(new NewBotRequest("小李", "codex", "#5B5BD6", "blank", "Test bot"));
        var groupA = app.Bridge.CreateGroup(new CreateBotGroupRequest("群组A", [bot.Id]));
        var groupB = app.Bridge.CreateGroup(new CreateBotGroupRequest("群组B", [bot.Id]));
        Assert.NotNull(groupA);
        Assert.NotNull(groupB);

        var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
        var shell = new OctopusAwShell { Runtime = runtime, ThemeService = runtime.ThemeService };
        using var mounted = app.Session.MountNode(shell, new Size(1280, 900));
        runtime.SidebarState.EnterBotMode();
        app.Bridge.SelectBot(bot.Id);
        app.Session.PumpFrames(6);

        var root = mounted.Root.RootElement;
        Assert.Null(FindByAttribute(root, "data-slot", "bot-group-room"));

        // Clicking "+ 新建话题" on Group B while viewing a Bot switches shell to Group B's newly created thread.
        var groupBNode = FindByAttribute(root, "data-group-id", groupB!.Id);
        Assert.NotNull(groupBNode);
        var groupBNewThread = FindByAttribute(groupBNode!, "data-action", "inline-new-thread");
        Assert.NotNull(groupBNewThread);
        ClickCenter(mounted, groupBNewThread!);

        WaitUntil(app.Session, () =>
            app.Groups.FindGroup(groupB.Id)?.Threads.Count == 1
            && string.Equals(app.Bridge.SelectedGroupId, groupB.Id, StringComparison.Ordinal)
            && app.Bridge.SelectedGroupThreadId is not null
            && FindByAttribute(root, "data-slot", "bot-group-room") is not null);

        var threadB = Assert.Single(app.Groups.FindGroup(groupB.Id)!.Threads);
        Assert.Equal(threadB.Id, app.Groups.CurrentThreadId);
        Assert.Equal(threadB.Id, app.Bridge.SelectedGroupThreadId);
        Assert.Contains("selected", FindByAttribute(root, "data-thread-id", threadB.Id)!.ClassName, StringComparison.Ordinal);

        // Switching to Group A Main Room does not leak Group B's thread selection.
        var groupANode = FindByAttribute(root, "data-group-id", groupA!.Id);
        Assert.NotNull(groupANode);
        var groupAMainRoom = FindByAttribute(groupANode!, "data-slot", "bot-group-main-room");
        Assert.NotNull(groupAMainRoom);
        ClickCenter(mounted, groupAMainRoom!);
        app.Session.PumpFrames(6);

        Assert.Equal(groupA.Id, app.Bridge.SelectedGroupId);
        Assert.Null(app.Bridge.SelectedGroupThreadId);
        Assert.Null(app.Groups.CurrentThreadId);
        Assert.Contains("selected", FindByAttribute(FindByAttribute(root, "data-group-id", groupA.Id)!, "data-slot", "bot-group-main-room")!.ClassName, StringComparison.Ordinal);
        Assert.DoesNotContain("selected", FindByAttribute(root, "data-thread-id", threadB.Id)!.ClassName, StringComparison.Ordinal);

        runtime.Dispose();
    }

    private static void WaitUntil(AwTestSession session, Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            session.PumpFrames(2);
            Thread.Sleep(10);
        }

        session.PumpFrames(4);
        Assert.True(condition(), "Timed out waiting for expected group thread state.");
    }

    private static Element? FindByAttribute(Element root, string name, string value) =>
        string.Equals(root.GetAttribute(name), value, StringComparison.Ordinal)
            ? root
            : root.Children.Select(child => FindByAttribute(child, name, value)).FirstOrDefault(static match => match is not null);

    private static void ClickCenter(AwMountedNodeHandle mounted, Element element)
    {
        var rect = element.GetBoundingRect();
        var center = new Point(rect.X + (rect.Width * 0.5f), rect.Y + (rect.Height * 0.5f));
        var down = new RawPointerEvent(RawPointerEventType.Down, PointerType.Mouse, 1, center,
            PointerButtons.Left, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(10));
        var up = new RawPointerEvent(RawPointerEventType.Up, PointerType.Mouse, 1, center,
            PointerButtons.Left, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds(20));
        mounted.Window.SendPointer(in down);
        mounted.Window.SendPointer(in up);
    }

    private sealed class ShellGroupApp : IDisposable
    {
        private readonly IsolatedHostEnv _env = new();

        public ShellGroupApp()
        {
            _env.ConfigureHost(extraOverrides: services =>
            {
                services.Replace(ServiceDescriptor.Singleton(Session.PlatformServices));
            });
            Bridge = AwAppHost.Get<AwBotRuntimeBridge>();
        }

        public AwTestSession Session { get; } = AwTestApp.Fresh();

        public AwBotRuntimeBridge Bridge { get; }

        public IBotGroupService Groups => Bridge.GroupService!;

        public void Dispose()
        {
            AwAppHost.Reset();
            AwAppHost.ConfigureOverrides = null;
            Session.Dispose();
            _env.Dispose();
        }
    }
}
