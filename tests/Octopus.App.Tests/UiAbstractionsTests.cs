using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.App.Common;
using Octopus.App.Common.Abstractions;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Platform;
using Xunit;

namespace Octopus.App.Tests;

public sealed class UiAbstractionsTests
{
    [Fact]
    public async Task InlineUiDispatcher_executes_sync_and_async_callbacks_inline()
    {
        var ct = TestContext.Current.CancellationToken;
        var dispatcher = InlineUiDispatcher.Instance;
        Assert.True(dispatcher.CheckAccess());

        var posted = 0;
        dispatcher.Post(() => posted++, UiDispatchPriority.Background);
        Assert.Equal(1, posted);

        var invoked = 0;
        await dispatcher.InvokeAsync(() => invoked++);
        Assert.Equal(1, invoked);

        await dispatcher.InvokeAsync(() => invoked++, ct);
        Assert.Equal(2, invoked);

        var value = await dispatcher.InvokeAsync(() => 42);
        Assert.Equal(42, value);

        await dispatcher.InvokeAsync(async () =>
        {
            await Task.Yield();
            invoked++;
        });
        Assert.Equal(3, invoked);

        var asyncValue = await dispatcher.InvokeAsync(async () =>
        {
            await Task.Yield();
            return "ok";
        });
        Assert.Equal("ok", asyncValue);

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAsync<TaskCanceledException>(() => dispatcher.InvokeAsync(() => { }, cts.Token));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            dispatcher.InvokeAsync(new Action(() => throw new InvalidOperationException("boom")), ct));
        Assert.Equal("boom", ex.Message);
    }

    [Fact]
    public async Task InlineUiDispatcher_timer_ticks_stops_and_disposes()
    {
        var ct = TestContext.Current.CancellationToken;
        var ticked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;

        using var timer = InlineUiDispatcher.Instance.CreateTimer(TimeSpan.FromMilliseconds(15), () =>
        {
            if (Interlocked.Increment(ref count) >= 2)
            {
                ticked.TrySetResult();
            }
        });

        Assert.False(timer.IsEnabled);
        timer.Start();
        Assert.True(timer.IsEnabled);

        await ticked.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        timer.Stop();
        Assert.False(timer.IsEnabled);
        Assert.True(Volatile.Read(ref count) >= 2);
    }

    [Fact]
    public void UiDispatcher_scope_and_UiContext_route_through_ambient_dispatcher()
    {
        var fake = new RecordingUiDispatcher { HasAccess = false };
        var before = UiDispatcher.Current;

        using (var scope = UiDispatcher.UseScope(fake))
        {
            Assert.Same(fake, UiDispatcher.Current);

            var ran = 0;
            UiDispatcher.Run(() => ran++, UiDispatchPriority.Input);
            Assert.Equal(0, ran);
            Assert.Single(fake.Posted);
            Assert.Equal(UiDispatchPriority.Input, fake.Posted[0].Priority);

            UiContext.Run(() => ran++);
            Assert.Equal(2, fake.Posted.Count);
            Assert.Equal(UiDispatchPriority.Normal, fake.Posted[1].Priority);

            UiContext.PostToUi(() => ran++, UiDispatchPriority.Background);
            Assert.Equal(3, fake.Posted.Count);
            Assert.Equal(UiDispatchPriority.Background, fake.Posted[2].Priority);

            UiContext.PostToUi(() => ran++, DispatcherPriority.Loaded);
            Assert.Equal(4, fake.Posted.Count);
            Assert.Equal(UiDispatchPriority.Loaded, fake.Posted[3].Priority);

            // When CheckAccess returns true, Run executes synchronously without posting.
            fake.HasAccess = true;
            UiDispatcher.Run(() => ran++);
            Assert.Equal(1, ran);
            Assert.Equal(4, fake.Posted.Count);

            // Double dispose of scope is safe and idempotent.
            scope.Dispose();
        }

        Assert.Same(before, UiDispatcher.Current);
    }

    [Fact]
    public async Task AvaloniaHostDispatcher_delegates_to_wrapped_IUiDispatcher()
    {
        var ct = TestContext.Current.CancellationToken;
        var fake = new RecordingUiDispatcher { HasAccess = true };
        var host = new AvaloniaHostDispatcher(fake);

        Assert.True(host.CheckAccess());
        fake.HasAccess = false;
        Assert.False(host.CheckAccess());

        host.Post(() => { });
        Assert.Single(fake.Posted);

        var ranAction = false;
        await host.InvokeAsync(() => ranAction = true, ct);
        Assert.True(ranAction);

        var number = await host.InvokeAsync(() => 7);
        Assert.Equal(7, number);

        var ranAsync = false;
        await host.InvokeAsync(async () =>
        {
            await Task.Yield();
            ranAsync = true;
        });
        Assert.True(ranAsync);

        var text = await host.InvokeAsync(async () =>
        {
            await Task.Yield();
            return "delegated";
        });
        Assert.Equal("delegated", text);
    }

    [AvaloniaFact]
    public async Task AvaloniaUiDispatcher_marshals_background_calls_onto_ui_thread()
    {
        var ct = TestContext.Current.CancellationToken;
        var dispatcher = AppHost.Get<IUiDispatcher>();
        Assert.Same(AvaloniaUiDispatcher.Instance, dispatcher);
        Assert.Same(dispatcher, UiDispatcher.Current);
        Assert.True(dispatcher.CheckAccess());

        var uiThreadId = Environment.CurrentManagedThreadId;

        var checkFromBackground = await Task.Run(() => dispatcher.CheckAccess(), ct);
        Assert.False(checkFromBackground);

        var invokedThreadId = 0;
        var invokeTask = Task.Run(() => dispatcher.InvokeAsync(() => invokedThreadId = Environment.CurrentManagedThreadId), ct);
        await PumpUntilCompletedAsync(invokeTask, ct);
        Assert.Equal(uiThreadId, invokedThreadId);

        var valueTask = Task.Run(() => dispatcher.InvokeAsync(() => Environment.CurrentManagedThreadId), ct);
        await PumpUntilCompletedAsync(valueTask, ct);
        Assert.Equal(uiThreadId, await valueTask);

        var asyncTask = Task.Run(() => dispatcher.InvokeAsync(async () =>
        {
            var id = Environment.CurrentManagedThreadId;
            await Task.Yield();
            return id;
        }), ct);
        await PumpUntilCompletedAsync(asyncTask, ct);
        Assert.Equal(uiThreadId, await asyncTask);

        var posted = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        await Task.Run(() => dispatcher.Post(() => posted.TrySetResult(Environment.CurrentManagedThreadId), UiDispatchPriority.Input), ct);
        await PumpUntilCompletedAsync(posted.Task, ct);
        Assert.Equal(uiThreadId, await posted.Task);
    }

    [AvaloniaFact]
    public void AvaloniaUiDispatcher_timer_starts_and_stops_cleanly()
    {
        var dispatcher = AppHost.Get<IUiDispatcher>();
        using var timer = dispatcher.CreateTimer(TimeSpan.FromMilliseconds(50), () => { }, UiDispatchPriority.Background);

        Assert.False(timer.IsEnabled);
        Assert.Equal(TimeSpan.FromMilliseconds(50), timer.Interval);

        timer.Interval = TimeSpan.FromMilliseconds(100);
        Assert.Equal(TimeSpan.FromMilliseconds(100), timer.Interval);

        timer.Start();
        Assert.True(timer.IsEnabled);

        timer.Stop();
        Assert.False(timer.IsEnabled);
    }

    [AvaloniaFact]
    public void AppHost_registers_all_platform_abstractions_and_Fresh_resets_UiDispatcher()
    {
        Assert.NotNull(AppHost.Get<IUiDispatcher>());
        Assert.NotNull(AppHost.Get<IAppClipboard>());
        Assert.NotNull(AppHost.Get<IAppStoragePicker>());
        Assert.NotNull(AppHost.Get<IAppLauncher>());
        Assert.NotNull(AppHost.Get<IAppNotificationService>());
        Assert.NotNull(AppHost.Get<IAppTrayService>());
        Assert.NotNull(AppHost.Get<IAppWindowService>());

        var custom = new RecordingUiDispatcher();
        UiDispatcher.Configure(custom);
        Assert.Same(custom, UiDispatcher.Current);

        TestApp.Fresh();
        Assert.Same(AvaloniaUiDispatcher.Instance, UiDispatcher.Current);
    }

    [AvaloniaFact]
    public void AvaloniaAppNotificationService_forwards_send_and_activation()
    {
        var inner = new FakeSystemNotificationService();
        using var service = new AvaloniaAppNotificationService(inner);

        string? activatedAction = null;
        service.Activated += (_, actionId) => activatedAction = actionId;

        service.Initialize();
        Assert.Equal(1, inner.InitializeCount);

        service.Send(new AppNotificationRequest("Agent ready", "Done", PlaySound: false, ActionId: "item\np1\ni1"));
        Assert.Single(inner.Sent);
        Assert.Equal(("Agent ready", "Done", false, "item\np1\ni1"), inner.Sent[0]);

        inner.RaiseActivated("item\np1\ni1");
        Assert.Equal("item\np1\ni1", activatedAction);
    }

    [AvaloniaFact]
    public void AvaloniaAppWindowService_reflects_window_state_size_and_changes()
    {
        var accessor = new WindowAccessor();
        using var service = new AvaloniaAppWindowService(accessor, AvaloniaUiDispatcher.Instance);

        var changeCount = 0;
        service.MainWindowChanged += (_, _) => changeCount++;

        Assert.False(service.HasMainWindow);
        Assert.False(service.IsVisible);
        Assert.False(service.IsActive);
        Assert.True(service.IsHeadless);
        Assert.Equal(AppWindowState.Hidden, service.State);
        Assert.Equal(default, service.ClientSize);
        Assert.Null(service.Bounds);

        var window = new Window { Width = 640, Height = 480 };
        accessor.Window = window;
        Assert.Equal(1, changeCount);
        Assert.True(service.HasMainWindow);

        service.Show();
        Dispatcher.UIThread.RunJobs();
        Assert.True(service.IsVisible);
        Assert.Equal(AppWindowState.Normal, service.State);
        Assert.NotNull(service.Bounds);
        Assert.True(service.ClientSize.Width > 0);
        Assert.True(service.ClientSize.Height > 0);

        service.Hide();
        Dispatcher.UIThread.RunJobs();
        Assert.False(service.IsVisible);
        Assert.Equal(AppWindowState.Hidden, service.State);

        service.Close();
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task AvaloniaAppLauncher_delegates_file_folder_and_uri_calls()
    {
        var ct = TestContext.Current.CancellationToken;
        var accessor = new WindowAccessor();
        var opener = new FakeFileOpener();
        var launcher = new AvaloniaAppLauncher(accessor, opener, AvaloniaUiDispatcher.Instance);

        Assert.True(await launcher.OpenFileAsync("/tmp/demo.txt", ct));
        Assert.True(await launcher.OpenFolderAsync("/tmp", ct));
        Assert.True(await launcher.RevealInFileManagerAsync("/tmp/demo.txt", ct));
        Assert.True(await launcher.OpenUriAsync(new Uri("https://octoterm.si"), ct));
        Assert.False(await launcher.OpenFileAsync("   ", ct));

        Assert.Equal(["/tmp/demo.txt", "/tmp"], opener.Opened);
        Assert.Equal(["/tmp/demo.txt"], opener.Revealed);
        Assert.Equal(["https://octoterm.si/"], opener.OpenedUrls);
    }

    [AvaloniaFact]
    public async Task AvaloniaAppClipboard_and_StoragePicker_handle_missing_window_gracefully()
    {
        var ct = TestContext.Current.CancellationToken;
        var accessor = new WindowAccessor();
        var clipboard = new AvaloniaAppClipboard(accessor, AvaloniaUiDispatcher.Instance);
        var picker = new AvaloniaAppStoragePicker(accessor, AvaloniaUiDispatcher.Instance);

        Assert.Null(await clipboard.GetTextAsync(ct));
        Assert.Null(await clipboard.GetHtmlAsync(ct));
        Assert.Null(await clipboard.GetImageAsync(ct));
        await clipboard.SetTextAsync("hello", ct);
        await clipboard.SetHtmlAsync("hello", "<p>hello</p>", ct);
        await clipboard.SetImageAsync([1, 2, 3], "image/png", ct);
        await clipboard.ClearAsync(ct);

        Assert.Null(await picker.OpenFileAsync(cancellationToken: ct));
        Assert.Empty(await picker.OpenFilesAsync(cancellationToken: ct));
        Assert.Null(await picker.SaveFileAsync(new AppSaveFileOptions("export.json"), ct));
        Assert.Null(await picker.PickFolderAsync(cancellationToken: ct));
        Assert.Empty(await picker.PickFoldersAsync(cancellationToken: ct));
    }

    [Fact]
    public void Abstractions_assembly_surface_has_no_Avalonia_or_Arc_types()
    {
        var abstractionTypes = new[]
        {
            typeof(UiDispatchPriority),
            typeof(IUiTimer),
            typeof(IUiDispatcher),
            typeof(InlineUiDispatcher),
            typeof(UiDispatcher),
            typeof(AppClipboardImage),
            typeof(IAppClipboard),
            typeof(AppFileTypeFilter),
            typeof(AppOpenFileOptions),
            typeof(AppSaveFileOptions),
            typeof(AppFolderPickerOptions),
            typeof(IAppStoragePicker),
            typeof(IAppLauncher),
            typeof(AppNotificationRequest),
            typeof(IAppNotificationService),
            typeof(IAppTrayService),
            typeof(AppWindowState),
            typeof(AppWindowSize),
            typeof(AppWindowBounds),
            typeof(IAppWindowService),
        };

        foreach (var type in abstractionTypes)
        {
            Assert.Equal("Octopus.App.Common.Abstractions", type.Namespace);
            foreach (var method in type.GetMethods())
            {
                AssertNotUiFrameworkType(method.ReturnType);
                foreach (var parameter in method.GetParameters())
                {
                    AssertNotUiFrameworkType(parameter.ParameterType);
                }
            }
        }
    }

    private static void AssertNotUiFrameworkType(Type type)
    {
        var name = type.FullName ?? type.Name;
        Assert.DoesNotContain("Avalonia", name, StringComparison.Ordinal);
        Assert.DoesNotContain("TKCode.Arc", name, StringComparison.Ordinal);
    }

    private static async Task PumpUntilCompletedAsync(Task task, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Dispatcher.UIThread.RunJobs();
            if (!task.IsCompleted)
            {
                await Task.Delay(5, cancellationToken);
            }
        }
        Dispatcher.UIThread.RunJobs();
        await task;
    }

    private sealed class RecordingUiDispatcher : IUiDispatcher
    {
        public bool HasAccess { get; set; } = true;
        public List<(Action Action, UiDispatchPriority Priority)> Posted { get; } = [];

        public bool CheckAccess() => HasAccess;

        public void Post(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal) =>
            Posted.Add((action, priority));

        public Task InvokeAsync(Action action)
        {
            action();
            return Task.CompletedTask;
        }

        public Task<T> InvokeAsync<T>(Func<T> func) => Task.FromResult(func());

        public Task InvokeAsync(Func<Task> action) => action();

        public Task<T> InvokeAsync<T>(Func<Task<T>> action) => action();
    }

    private sealed class FakeSystemNotificationService : ISystemNotificationService
    {
        public event EventHandler<string?>? Activated;
        public int InitializeCount { get; private set; }
        public List<(string Title, string Body, bool PlaySound, string? ActionId)> Sent { get; } = [];

        public void Initialize() => InitializeCount++;

        public void Send(string title, string body, bool playSound = true, string? actionId = null) =>
            Sent.Add((title, body, playSound, actionId));

        public void RaiseActivated(string? actionId) => Activated?.Invoke(this, actionId);
    }

    private sealed class FakeFileOpener : IFileOpener
    {
        public List<string> Opened { get; } = [];
        public List<string> Revealed { get; } = [];
        public List<string> OpenedUrls { get; } = [];

        public void Open(string path) => Opened.Add(path);

        public void Reveal(string path) => Revealed.Add(path);

        public bool OpenUrl(string url)
        {
            OpenedUrls.Add(url);
            return true;
        }
    }
}
