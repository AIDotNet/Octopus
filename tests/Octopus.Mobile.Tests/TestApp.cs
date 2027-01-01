using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using AwA.Arc;
using AwA.Arc.Fonts;
using AwAUI;
using AwAUI.Headless;
using AwAUI.Imaging;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Text;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Shell;
using Xunit;
using Xunit.Sdk;

namespace Octopus.Mobile.Tests;

/// <summary>What all tests share: the fonts, the styles and the language.</summary>
internal static class TestApp
{
    private static readonly Lazy<TextEngine> LazyText = new(() => new DefaultTextEngine(ArcFonts.CreateFontCollection(includeSystemFonts: true)));

    public static TextEngine Text => LazyText.Value;

    /// <summary>The text asserted on is the Chinese one, whatever the machine's language.</summary>
    [ModuleInitializer]
    internal static void Initialize() =>
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.CurrentUICulture = new CultureInfo("zh-CN");
}

/// <summary>A window with one component in it, drawn in software so that frames can be saved, and hands to use it with.</summary>
internal sealed class Screen : IDisposable
{
    private static Exception? s_error;

    private readonly SoftwareRenderBackend _renderer = new();
    private bool _closed;

    public Screen(Node content, double width = MobileAwApplication.PreviewWidth, double height = MobileAwApplication.PreviewHeight)
    {
        MobileAwApplication.RegisterStyles();
        MobilePreferences.Current.ApplyTheme();
        var platform = UiThread.Platform;
        Window = (HeadlessWindow)platform.CreateWindow(new WindowOptions { Title = "Octopus", Size = new Size((float)width, (float)height) });
        Host = new UIHost(Window, _renderer, TestApp.Text, platform.Dispatcher, platform.HeadlessSettings);
        Host.Root.UnhandledError += e => s_error ??= e.Exception;
        Host.Root.UseArcFonts();
        ArcTheme.Attach(Host.Root);
        Host.Mount(content);
        Window.Show();
        Pump();
    }

    public HeadlessWindow Window { get; }
    public UIHost Host { get; }
    public Element Root => Host.Root.RootElement;
    public TimeSpan Now => Host.Root.Clock?.Now ?? TimeSpan.Zero;

    /// <summary>Runs pending UI jobs and renders a few frames.</summary>
    public static void Pump()
    {
        for (var i = 0; i < 4; i++) UiThread.Platform.RunFrame();
        // AwAUI goes on after an error in a page, with the page as it was; a test must not take that for a success.
        if (Interlocked.Exchange(ref s_error, null) is { } error) throw new XunitException("The page failed: " + error);
    }

    /// <summary>Renders frames in real time (Arc's motion and the made-up delays run on the clock) until the condition holds.</summary>
    public static bool Until(Func<bool> done, int milliseconds = 4000)
    {
        // AwAUI 0.4.0's HeadlessPlatform uses a deterministic frame clock that only advances on RunFrame();
        // wait until both wall-clock time (for async delays/timers) and virtual UI time (for animations/gestures) elapse.
        var clock = UiThread.Platform.Clock;
        var end = DateTime.UtcNow.AddMilliseconds(milliseconds);
        var virtualEnd = clock.Now + TimeSpan.FromMilliseconds(milliseconds);
        while (true)
        {
            Pump();
            if (done()) return true;
            var wallDone = DateTime.UtcNow >= end;
            var virtualDone = clock.Now >= virtualEnd;
            if (wallDone && virtualDone) return false;
            if (!wallDone) Thread.Sleep(8);
        }
    }

    /// <summary>Lets a slide or a sheet come to rest.</summary>
    public static void Settle(int milliseconds = 1000) => Until(static () => false, milliseconds);

    public IEnumerable<Element> Elements() => Walk(Root);

    public static IEnumerable<Element> Walk(Element root)
    {
        yield return root;
        foreach (var child in root.Children)
        {
            foreach (var element in Walk(child)) yield return element;
        }
    }

    /// <summary>The element the markup names so, if it takes any space.</summary>
    public Element? Find(string name) => Elements().LastOrDefault(e => e.GetAttribute("data-name") == name && IsShown(e));

    public Element Get(string name) => Find(name) ?? throw new XunitException($"\"{name}\" is not on the screen. Shown: {string.Join(' ', Texts())}");

    /// <summary>The innermost element that shows exactly this text.</summary>
    public Element? FindText(string text) => Elements().LastOrDefault(e => e.Children.Count == 0 && e.TextContent == text && IsShown(e));

    public IEnumerable<string> Texts() => Elements().Where(static e => e.Children.Count == 0 && IsShown(e)).Select(static e => e.TextContent).Where(static t => !string.IsNullOrWhiteSpace(t))!;

    public bool Shows(string text) => Elements().Any(e => e.Children.Count == 0 && e.TextContent?.Contains(text, StringComparison.Ordinal) == true && IsShown(e));

    public static bool IsShown(Element element) => element.BoundingRect is { Width: > 0, Height: > 0 };

    /// <summary>Touches the middle of an element with a finger, wherever that lands: something on top of it gets the touch, as on a phone.</summary>
    public void Tap(Element element)
    {
        var box = element.BoundingRect;
        Tap(new Point(box.Left + (box.Width / 2), box.Top + (box.Height / 2)));
    }

    public void Tap(string name) => Tap(Get(name));

    public void Tap(Point point)
    {
        Touch(RawPointerEventType.Down, point);
        Pump();
        Touch(RawPointerEventType.Up, point);
        Pump();
    }

    public void Touch(RawPointerEventType type, Point point, int pointerId = 1)
    {
        var touch = new RawPointerEvent(type, PointerType.Touch, pointerId, point,
            type is RawPointerEventType.Move ? PointerButtons.None : PointerButtons.Left,
            type is RawPointerEventType.Up ? PointerButtons.None : PointerButtons.Left,
            KeyModifiers.None, Now);
        Window.SendPointer(in touch);
    }

    /// <summary>Types into what has the focus, as the soft keyboard does.</summary>
    public void Type(string text)
    {
        var client = Window.HeadlessTextInput.Client ?? throw new XunitException("No text field has the focus.");
        client.Commit(text);
        Pump();
    }

    public void Save(string path)
    {
        using var frame = Host.CaptureSnapshot(1f);
        PngCodec.Save(frame ?? throw new XunitException("The page drew no frame."), path);
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        // To look at what a test saw last: OCTOPUS_TEST_FRAMES names the folder the frames go to.
        if (Environment.GetEnvironmentVariable("OCTOPUS_TEST_FRAMES") is { Length: > 0 } folder)
            Save(Path.Combine(folder, $"{TestContext.Current.TestMethod?.MethodName ?? "frame"}.png"));
        Host.Mount(new Div());
        Host.RunFrame();
        Host.Dispose();
        Window.Close();
        _renderer.Dispose();
        GC.SuppressFinalize(this);
    }
}

/// <summary>A phone-sized window with the app in it, on its own made-up workspace and account.</summary>
internal sealed class Phone : IDisposable
{
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(60);

    /// <param name="signInDelay">How long the made-up browser confirmation takes; a moment unless the test needs the sign-in page to stay.</param>
    /// <param name="pairingDelay">How long the made-up host takes to allow a pairing; a moment unless the test looks at the number first.</param>
    /// <param name="localOnly">Used without an account: signed out, with the computers such a phone has.</param>
    /// <param name="official">The build knows the official service; without one "Sign in" asks for an address.</param>
    /// <param name="updater">The app's updater; none (no update row) unless the test is about updates.</param>
    public Phone(bool signedIn = true, TimeSpan? signInDelay = null, TimeSpan? pairingDelay = null, bool localOnly = false, bool official = true,
                 Updates.MobileUpdater? updater = null, bool useBotHomeRoot = false, bool useMainTabsRoot = false)
    {
        Workspace = new DemoWorkspace(localOnly) { PairingDelay = pairingDelay ?? Short };
        Account = new DemoAccount { SignInDelay = signInDelay ?? Short, OfficialServer = official ? "https://octopus.example" : null };
        if (!signedIn || localOnly) Account.SignOut();
        if (localOnly) Account.UseLocalOnly();
        Shell = new MobileShell(Workspace, Account, uri => Opened = uri, updater, useBotHomeRoot: useBotHomeRoot, useMainTabsRoot: useMainTabsRoot);
        Screen = new Screen(Shell);
    }

    public DemoWorkspace Workspace { get; }
    public DemoAccount Account { get; }
    public MobileShell Shell { get; }
    public Screen Screen { get; }

    /// <summary>The address the app last asked to open in the browser.</summary>
    public Uri? Opened { get; set; }

    /// <summary>The page on top, as the type the test expects.</summary>
    public T Top<T>() where T : class => Assert.IsType<T>(Shell.Top);

    /// <summary>The view model of the page on top.</summary>
    public T Model<T>() where T : class => Assert.IsType<T>(Shell.Top.Model());

    public static void Pump() => Screen.Pump();

    public static bool Until(Func<bool> done, int milliseconds = 4000) => Screen.Until(done, milliseconds);

    public static void Settle(int milliseconds = 1000) => Screen.Settle(milliseconds);

    public void Dispose() => Screen.Dispose();
}

internal static class PageExtensions
{
    /// <summary>The view model a page shows.</summary>
    public static object Model(this Component? page) =>
        page?.GetType().GetProperty("Vm", BindingFlags.Public | BindingFlags.Instance)?.GetValue(page)
        ?? throw new XunitException($"{page?.GetType().Name ?? "No page"} shows no view model.");
}
