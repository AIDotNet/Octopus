using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Mobile.Common.Ui;
using StreamMark.AwAUI;
using Xunit;
using Xunit.Sdk;

namespace Octopus.Mobile.Tests;

/// <summary>Looking around on a screen: which component drew what, what lies under a finger, how far a list is scrolled.</summary>
internal static class ScreenQueries
{
    /// <summary>The components of this type that draw something on the screen.</summary>
    public static IReadOnlyList<T> Components<T>(this Screen screen) where T : Component
    {
        var seen = new HashSet<Component>(ReferenceEqualityComparer.Instance);
        var found = new List<T>();
        foreach (var element in screen.Elements())
        {
            for (var owner = element.Owner; owner is not null && seen.Add(owner); owner = owner.ParentComponent)
            {
                if (owner is T match) found.Add(match);
            }
        }
        return found;
    }

    /// <summary>The components of this type that draw something inside an element.</summary>
    public static IReadOnlyList<T> Components<T>(this Screen screen, Element within) where T : Component =>
        [.. screen.Components<T>().Where(c => c.GetRootElements().Any(within.IsInclusiveAncestorOf))];

    /// <summary>The component on the screen that was given this name.</summary>
    public static T Part<T>(this Screen screen, string name) where T : Component =>
        screen.Components<T>().LastOrDefault(c => c.GetType().GetProperty("Name")?.GetValue(c) as string == name)
        ?? throw new XunitException($"No {typeof(T).Name} \"{name}\" is on the screen.");

    /// <summary>Whether the sheet, menu or dialog with this name is open.</summary>
    public static bool IsOpen(this Screen screen, string name) => screen.Components<MOverlay>().Any(o => o.Name == name && o.Open);

    /// <summary>Whether a Markdown view on the screen shows this text; it paints its text itself, so <see cref="Screen.Shows"/> does not see it.</summary>
    public static bool ShowsMarkdown(this Screen screen, string text) => screen.Components<MarkdownView>().Any(view =>
    {
        if (!view.GetRootElements().Any(Screen.IsShown)) return false;
        view.SelectionController.SelectAll();
        return view.SelectionController.GetSelectedText().Contains(text, StringComparison.Ordinal);
    });

    public static IEnumerable<Element> WithClass(this Element root, string name) => Screen.Walk(root).Where(e => e.HasClass(name));

    /// <summary>The innermost elements inside this one that show a text.</summary>
    public static IEnumerable<Element> TextElements(this Element root) =>
        Screen.Walk(root).Where(static e => e.Children.Count == 0 && !string.IsNullOrWhiteSpace(e.TextContent));

    /// <summary>The element inside the named one that shows exactly this text.</summary>
    public static Element? WithinFind(this Screen screen, string name, string text) =>
        screen.Find(name) is { } root ? root.TextElements().LastOrDefault(e => e.TextContent == text && Screen.IsShown(e)) : null;

    /// <summary>The text field with this name, or inside the element with this name.</summary>
    public static InputElement Field(this Screen screen, string name) =>
        Screen.Walk(screen.Get(name)).OfType<InputElement>().FirstOrDefault() ?? throw new XunitException($"\"{name}\" holds no text field.");

    public static Point Center(this Element element)
    {
        var box = element.BoundingRect;
        return new Point(box.Left + (box.Width / 2), box.Top + (box.Height / 2));
    }

    /// <summary>Whether a finger on the middle of the element reaches it, and not something that covers it.</summary>
    public static bool IsReachable(this Screen screen, Element element) =>
        Screen.IsShown(element) && !element.IsDisabled && screen.Host.Pipeline.HitTest(element.Center()) is { } hit && element.IsInclusiveAncestorOf(hit);

    /// <summary>Touches an element once it has come to rest and nothing covers it.</summary>
    public static void TapWhenReady(this Screen screen, Func<Element?> find)
    {
        Point? previous = null;
        Element? target = null;
        Assert.True(Screen.Until(() =>
        {
            target = find();
            Point? center = target is not null && screen.IsReachable(target) ? target.Center() : null;
            var still = center is not null && center == previous;
            previous = center;
            return still;
        }), $"{target?.GetAttribute("data-name") ?? target?.ClassName ?? "The element"} never became tappable.");
        screen.Tap(target!);
    }

    public static void TapWhenReady(this Screen screen, string name) => screen.TapWhenReady(() => screen.Find(name));

    /// <summary>Scrolls the named element into view and taps it.</summary>
    public static void Press(this Screen screen, string name)
    {
        var element = screen.Get(name);
        // The nearest one may be a card that only clips its corners.
        for (var scroll = element.GetScrollContainer(); scroll is not null; scroll = scroll.Element is { Parent: not null } outer ? outer.GetScrollContainer() : null)
            _ = scroll.ScrollIntoView(element);
        Screen.Pump();
        screen.TapWhenReady(name);
    }

    public static void Resize(this Screen screen, double width, double height)
    {
        screen.Window.SetClientSize(new Size((float)width, (float)height));
        Screen.Pump();
    }

    public static void Swipe(this Screen screen, Point from, Point to)
    {
        screen.Touch(RawPointerEventType.Down, from);
        Screen.Pump();
        for (var step = 1; step <= 4; step++)
        {
            screen.Touch(RawPointerEventType.Move, new Point(from.X + ((to.X - from.X) * step / 4), from.Y + ((to.Y - from.Y) * step / 4)));
            Screen.Pump();
        }
        screen.Touch(RawPointerEventType.Up, to);
        Screen.Pump();
    }

    public static void Press(this Screen screen, PhysicalKey key)
    {
        foreach (var type in new[] { RawKeyEventType.Down, RawKeyEventType.Up })
            screen.Window.SendKey(new RawKeyEvent(type, key, KeyModifiers.None, isRepeat: false, nativeCode: 0, screen.Now));
        Screen.Pump();
    }

    /// <summary>What scrolls inside this element, itself included; the outermost if there are several.</summary>
    public static ScrollController Scroller(this Element element) =>
        Screen.Walk(element).Select(static e => e.FirstChild?.GetScrollContainer()).OfType<ScrollController>().FirstOrDefault(c => c.Element is { } scrolled && element.IsInclusiveAncestorOf(scrolled))
        ?? throw new XunitException($"{element.ClassName} does not scroll.");

    /// <summary>Brings the named list to its start under a finger, as a person would; a list that follows its end goes back there otherwise.</summary>
    public static void DragToStart(this Screen screen, string name)
    {
        var area = screen.Get(name);
        var center = area.Center();
        screen.Touch(RawPointerEventType.Down, center);
        Screen.Pump();
        area.Scroller().JumpTo(0, 0);
        Screen.Pump();
        screen.Touch(RawPointerEventType.Up, center);
        Screen.Pump();
    }

    public static double LeftToScroll(this ScrollController scroll) => scroll.MaxOffset.Y - scroll.Offset.Y;
}

/// <summary>Shows what a test builds, and builds it again when the test has changed something.</summary>
internal sealed partial class Stage(Func<Node?> build) : Component
{
    protected override Node Build() => new Div { Style = "display: grid; width: 100%; height: 100%;", Children = build() is { } content ? [content] : [] };

    public void Refresh()
    {
        Invalidate();
        Screen.Pump();
    }
}
