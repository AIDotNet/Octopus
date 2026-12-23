using System.Text.Json.Nodes;
using AwA.Arc;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.AgentGui;
using Octopus.App.Appearance.Overlays;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.App.Common.Icons;
using Octopus.App.Plugins;
using Octopus.App.Shell;
using Octopus.Core.Plugins;
using Xunit;

namespace Octopus.App.Tests;

public sealed class PluginUiParityTests
{
    private static readonly ComposerSnowEffect Snow = new(
        Enabled: true, Density: 0.95, FallSpeed: 1.45, DriftHeight: 8.5, SkyHeight: 112, FrostIntensity: 0.92, Wind: 0.45, Opacity: 1.0);

    [Fact]
    public void Composer_draws_snow_above_its_card_and_clears_it_when_the_plugin_turns_it_off()
    {
        using var session = AwTestApp.Fresh();
        AwShellStyles.EnsureRegistered();
        var effects = new AwThemeEffectsState();
        var composer = new AwAgentComposerView { State = new AwComposerState(), EffectsState = effects };
        using var mounted = session.MountNode(
            new Div { Style = "padding: 140px 24px 24px 24px; background-color: #101010; width: 100%; height: 100%;", Children = { composer } },
            new Size(720, 340));
        session.PumpFrames(3);
        var root = mounted.Root.RootElement;
        var card = FindByAttribute(root, "data-slot", "composer-card")!.GetBoundingRect();
        Assert.True(card.Y > 112, $"The card must leave room for the sky, got y={card.Y}.");
        Assert.Equal(0, CountBrightPixels(mounted, card));

        effects.SetEffects(new ThemeEffects(ComposerSnow: Snow));
        session.PumpFrames(30);
        Assert.True(CountBrightPixels(mounted, card) > 60, "Falling snow and the drift cap must be painted above the composer card.");
        var before = SkyChecksum(mounted, card);
        LetTimePass(session);
        Assert.NotEqual(before, SkyChecksum(mounted, card));

        effects.SetEffects(null);
        session.PumpFrames(3);
        Assert.Equal(0, CountBrightPixels(mounted, card));
    }

    [Fact]
    public void Composer_in_a_background_tab_does_not_animate_the_snow()
    {
        using var session = AwTestApp.Fresh();
        AwShellStyles.EnsureRegistered();
        var effects = new AwThemeEffectsState();
        effects.SetEffects(new ThemeEffects(ComposerSnow: Snow));
        var composer = new AwAgentComposerView { State = new AwComposerState(), EffectsState = effects, IsHostVisible = false };
        using var mounted = session.MountNode(
            new Div { Style = "padding: 140px 24px 24px 24px; background-color: #101010; width: 100%; height: 100%;", Children = { composer } },
            new Size(720, 340));
        session.PumpFrames(5);
        var card = FindByAttribute(mounted.Root.RootElement, "data-slot", "composer-card")!.GetBoundingRect();
        var before = SkyChecksum(mounted, card);
        LetTimePass(session);
        Assert.Equal(before, SkyChecksum(mounted, card));
    }

    [Fact]
    public void Composer_hosts_every_overlay_the_theme_and_plugins_can_ask_for()
    {
        using var session = AwTestApp.Fresh();
        using var composer = session.MountNode(new AwAgentComposerView { State = new AwComposerState(), EffectsState = new AwThemeEffectsState() }, new Size(640, 240));
        var card = FindByAttribute(composer.Root.RootElement, "data-slot", "composer-card")!;
        foreach (var overlay in new[] { "input-glow", "composer-snow", "plugin-composer", "mascot" })
        {
            Assert.NotNull(FindByAttribute(card, "data-overlay", overlay));
        }

        var group = new AwBotGroupEntry("g1", "Room", string.Empty, [], string.Empty, 0);
        using var room = session.MountNode(new AwBotGroupRoomView { Group = group }, new Size(900, 600));
        foreach (var overlay in new[] { "input-glow", "composer-snow", "plugin-composer" })
        {
            Assert.NotNull(FindByAttribute(room.Root.RootElement, "data-overlay", overlay));
        }
    }

    [Theory]
    [InlineData("lucide:snowflake")]
    [InlineData("lucide:message-square-plus")]
    [InlineData("lucide:git-pull-request")]
    [InlineData("lucide:check-circle-2")]
    [InlineData("lucide:plus-circle")]
    [InlineData("lucide:container")]
    public void Plugin_icons_outside_the_arc_set_resolve_to_their_own_glyph(string name)
    {
        var icon = AwPluginIconCatalog.Resolve(name);

        Assert.NotSame(ArcIcons.Package, icon);
        Assert.Same(icon, AwPluginIconCatalog.Resolve(name));
    }

    [Fact]
    public void Unknown_plugin_icon_falls_back_to_the_package_glyph()
    {
        Assert.Null(LucideIconStore.Find("no-such-icon"));
        Assert.Null(LucideIconStore.Find(null));
        Assert.Same(ArcIcons.Package, AwPluginIconCatalog.Resolve("lucide:no-such-icon"));
    }

    [Fact]
    public void Plugin_button_with_grow_fills_the_row_and_the_popover_matches_the_snow_plugin()
    {
        using var session = AwTestApp.Fresh();
        AwShellStyles.EnsureRegistered();
        var tree = JsonNode.Parse("""
        { "t": "Column", "p": { "gap": 2, "width": 320 }, "c": [
          { "t": "Row", "p": { "gap": 1.5, "align": "center" }, "c": [
            { "t": "Icon", "p": { "icon": "lucide:snowflake", "size": "md", "color": "accent" } },
            { "t": "Text", "p": { "value": "Composer Snow", "variant": "heading", "grow": 1, "truncate": true } },
            { "t": "Badge", "p": { "text": "Active", "color": "accent" } } ] },
          { "t": "Row", "p": { "gap": 1.5, "align": "center" }, "c": [
            { "t": "Button", "p": { "label": "Turn Off", "variant": "secondary", "size": "sm", "icon": "lucide:eye-off", "grow": 1 } },
            { "t": "Button", "p": { "label": "Custom", "variant": "ghost", "size": "sm", "icon": "lucide:sliders-horizontal" } } ] } ] }
        """);
        using var mounted = session.MountNode(
            new Div { Style = "padding: 16px; background-color: #161616;", Children = { new AwPluginUiRenderer(new Sink([])).Render(tree) } },
            new Size(380, 160));
        session.PumpFrames(3);

        var buttons = FindAll(mounted.Root.RootElement, "data-plugin-type", "Button");
        Assert.Equal(2, buttons.Count);
        var grown = buttons[0].GetBoundingRect();
        var custom = buttons[1].GetBoundingRect();
        Assert.InRange(grown.Width + custom.Width + 6f, 316f, 322f);
        Assert.True(grown.Width > custom.Width * 1.5f, $"grow: 1 must take the free space, got {grown.Width} and {custom.Width}.");
    }

    [Fact]
    public void Clickable_row_fires_its_own_handler_but_not_for_a_click_on_a_button_inside_it()
    {
        using var session = AwTestApp.Fresh();
        AwShellStyles.EnsureRegistered();
        var fired = new List<string>();
        var tree = JsonNode.Parse("""
        { "t": "Row", "p": { "width": 300, "padding": 2, "onClick": { "$h": "row" } }, "c": [
          { "t": "Text", "p": { "value": "Session", "grow": 1 } },
          { "t": "Button", "p": { "label": "Open", "onClick": { "$h": "button" } } } ] }
        """);
        using var mounted = session.MountNode(new AwPluginUiRenderer(new Sink(fired)).Render(tree), new Size(360, 120));
        session.PumpFrames(2);
        var root = mounted.Root.RootElement;

        Click(mounted, FindByAttribute(root, "data-plugin-type", "Text")!);
        Assert.Equal(["row"], fired);

        fired.Clear();
        Click(mounted, FindByAttribute(root, "data-plugin-type", "Button")!);
        Assert.Equal(["button"], fired);
    }

    /// <summary>The overlays run on the window's clock, which follows real time; stay on this thread, as the headless dispatcher does.</summary>
    private static void LetTimePass(AwTestSession session)
    {
        for (var i = 0; i < 6; i++)
        {
            Thread.Sleep(40);
            session.PumpFrames(2);
        }
    }

    private static void Click(AwMountedNodeHandle handle, Element element)
    {
        var rect = element.GetBoundingRect();
        var point = new Point(rect.X + rect.Width / 2f, rect.Y + rect.Height / 2f);
        var down = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            pointerId: 1,
            point,
            PointerButtons.Left,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(10));
        var up = new RawPointerEvent(
            RawPointerEventType.Up,
            PointerType.Mouse,
            pointerId: 1,
            point,
            PointerButtons.Left,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(20));
        handle.Window.SendPointer(in down);
        handle.Window.SendPointer(in up);
        handle.Session.PumpFrames(2);
    }

    /// <summary>Bright pixels in the band above the card, where only the snow can be on the dark test background.</summary>
    private static int CountBrightPixels(AwMountedNodeHandle handle, Rect card)
    {
        var count = 0;
        foreach (var color in SkyPixels(handle, card))
        {
            count += color.R + color.G + color.B > 1.2f ? 1 : 0;
        }

        return count;
    }

    private static int SkyChecksum(AwMountedNodeHandle handle, Rect card)
    {
        var hash = new HashCode();
        foreach (var color in SkyPixels(handle, card))
        {
            hash.Add(color);
        }

        return hash.ToHashCode();
    }

    private static IEnumerable<Color> SkyPixels(AwMountedNodeHandle handle, Rect card)
    {
        var frame = handle.Window.Framebuffer ?? throw new InvalidOperationException("No frame was presented.");
        var scale = (float)handle.Window.RenderScale;
        for (var y = (int)((card.Y - 110f) * scale); y < (int)((card.Y - 2f) * scale); y++)
        {
            for (var x = (int)(card.X * scale); x < (int)((card.X + card.Width) * scale); x++)
            {
                yield return frame.GetPixel(x, y);
            }
        }
    }

    private static Element? FindByAttribute(Element root, string name, string value) => FindAll(root, name, value).FirstOrDefault();

    private static List<Element> FindAll(Element root, string name, string value)
    {
        var found = new List<Element>();
        Collect(root);
        return found;

        void Collect(Element element)
        {
            if (string.Equals(element.GetAttribute(name), value, StringComparison.Ordinal))
            {
                found.Add(element);
            }

            foreach (var child in element.Children)
            {
                Collect(child);
            }
        }
    }

    private sealed class Sink(List<string> fired) : IAwPluginUiEventSink
    {
        public void Fire(string handlerId, JsonArray args) => fired.Add(handlerId);

        public void ExecuteCommand(string commandId, JsonArray args) => fired.Add(commandId);

        public Task<string?> PickPathAsync(bool folder, string? title) => Task.FromResult<string?>(null);
    }
}
