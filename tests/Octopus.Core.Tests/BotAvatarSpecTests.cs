using Octopus.Core.Bots;
using Xunit;

namespace Octopus.Core.Tests;

public sealed class BotAvatarSpecTests
{
    [Fact]
    public void CatalogCountsMatchAwABloub()
    {
        Assert.Equal(14, BotAvatarSpec.Shapes.Count);
        Assert.Equal(4, BotAvatarSpec.Materials.Count);
        Assert.Equal(9, BotAvatarSpec.Expressions.Count);
        Assert.Equal(11, BotAvatarSpec.Palette.Count);
    }

    [Fact]
    public void FormatAndResolveRoundTripNamedAndCustomHexColors()
    {
        var named = new BotAvatarSpec("ghost", "sticker", "curious", "purple", "#905afa");
        var icon = named.FormatIcon();
        Assert.Equal("bloub:ghost:sticker:curious:purple", icon);

        var parsed = BotAvatarSpec.Resolve(icon, "#905afa");
        Assert.Equal("ghost", parsed.Shape);
        Assert.Equal("sticker", parsed.Material);
        Assert.Equal("curious", parsed.Expression);
        Assert.Equal("purple", parsed.ColorKey);
        Assert.Equal("#905afa", parsed.ColorHex);
        Assert.Equal("幽灵 · 贴纸 · 好奇", parsed.FormatSummary(isZh: true));
        Assert.Equal("Ghost · Sticker · Curious", parsed.FormatSummary(isZh: false));

        var custom = new BotAvatarSpec("cloud", "plush", "smile", null, "#12ab34");
        var customIcon = custom.FormatIcon();
        Assert.Equal("bloub:cloud:plush:smile", customIcon);

        var parsedCustom = BotAvatarSpec.Resolve(customIcon, "#12AB34");
        Assert.Equal("cloud", parsedCustom.Shape);
        Assert.Equal("plush", parsedCustom.Material);
        Assert.Equal("smile", parsedCustom.Expression);
        Assert.Null(parsedCustom.ColorKey);
        Assert.Equal("#12ab34", parsedCustom.ColorHex);
    }

    [Fact]
    public void ResolveDropsStaleColorKeyWhenHexWasCustomized()
    {
        var parsed = BotAvatarSpec.Resolve("bloub:octopus:matrix:focus:orange", "#00cc88");
        Assert.Equal("octopus", parsed.Shape);
        Assert.Equal("matrix", parsed.Material);
        Assert.Equal("focus", parsed.Expression);
        Assert.Null(parsed.ColorKey);
        Assert.Equal("#00cc88", parsed.ColorHex);
    }

    [Fact]
    public void ResolveDefaultOctopusBotUsesOctopusShape()
    {
        var fromLogo = BotAvatarSpec.Resolve(BotAvatarSpec.DefaultOctopusIcon, "#F97316", "bot-1", "Octopus", "octopus");
        Assert.Equal("octopus", fromLogo.Shape);
        Assert.Equal("flat", fromLogo.Material);
        Assert.Equal("natural", fromLogo.Expression);
        Assert.Equal("orange", fromLogo.ColorKey);
        Assert.Equal("#f97316", fromLogo.ColorHex);
    }

    [Fact]
    public void ResolveMigratesLegacyLucideIconsAndFallsBackDeterministically()
    {
        Assert.Equal("spark", BotAvatarSpec.Resolve("Sparkles", "#5b5bd6").Shape);
        Assert.Equal("ghost", BotAvatarSpec.Resolve("lucide:Bug", "#5b5bd6").Shape);
        Assert.Equal("hexagon", BotAvatarSpec.Resolve("Cpu", "#5b5bd6").Shape);

        var a = BotAvatarSpec.Resolve(null, "#5b5bd6", botId: "bot-alpha", botName: "Alpha");
        var b = BotAvatarSpec.Resolve(null, "#5b5bd6", botId: "bot-alpha", botName: "Alpha");
        Assert.Equal(a, b);
    }

    [Fact]
    public void TryNormalizeHexAcceptsShortAndFullHex()
    {
        Assert.True(BotAvatarSpec.TryNormalizeHex("#f0a", out var expanded));
        Assert.Equal("#ff00aa", expanded);

        Assert.True(BotAvatarSpec.TryNormalizeHex("1E86FC", out var normalized));
        Assert.Equal("#1e86fc", normalized);

        Assert.False(BotAvatarSpec.TryNormalizeHex("not-a-color", out _));
        Assert.False(BotAvatarSpec.TryNormalizeHex("#12345", out _));
    }

    [Fact]
    public void RandomizeProducesValidBloubSpec()
    {
        var spec = BotAvatarSpec.Randomize(new Random(42));
        Assert.Contains(BotAvatarSpec.Shapes, s => s.Key == spec.Shape);
        Assert.Contains(BotAvatarSpec.Materials, m => m.Key == spec.Material);
        Assert.Contains(BotAvatarSpec.Expressions, e => e.Key == spec.Expression);
        Assert.NotNull(spec.ColorKey);
        Assert.True(BotAvatarSpec.TryNormalizeHex(spec.ColorHex, out _));
    }
}
