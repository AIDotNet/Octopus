using Octopus.App.AgentGui;
using Octopus.App.Common;
using Xunit;

namespace Octopus.App.Tests.Common;

/// <summary>Issue #325: copying a composer that carries pictures must take them to other windows too.</summary>
public sealed class ComposerImageClipboardTests
{
    private const string Png = "iVBORw0KGgo=";

    [Fact]
    public void Text_and_pictures_build_a_rich_payload()
    {
        var (plain, html) = ComposerImageClipboard.Build(
            "#图1 <fix> 这个\n再看一眼",
            [new ComposerClipboardImage("image/png", Png, "图1")]);

        Assert.Equal("#图1 <fix> 这个\n再看一眼", plain);
        Assert.Contains("<p>#图1 &lt;fix&gt; 这个<br>再看一眼</p>", html);
        Assert.Contains("src=\"data:image/png;base64," + Png + "\"", html);
        Assert.Contains("alt=\"图1\"", html);
    }

    [Fact]
    public void Surrogate_pair_emojis_survive_html_encoding()
    {
        var (_, html) = ComposerImageClipboard.Build(
            "看看这个 🚀🔥\n<ok>",
            [new ComposerClipboardImage("image/png", Png, "shot")]);

        // WebUtility.HtmlEncode emits full Unicode code points (&#128640;&#128293;) rather than splitting UTF-16 surrogates.
        Assert.Contains("<p>看看这个 &#128640;&#128293;<br>&lt;ok&gt;</p>", html);
        Assert.Contains("看看这个 🚀🔥", System.Net.WebUtility.HtmlDecode(html));
    }

    [Fact]
    public void Several_pictures_all_reach_the_html()
    {
        var (_, html) = ComposerImageClipboard.Build(
            "two shots",
            [
                new ComposerClipboardImage("image/png", Png, "one"),
                new ComposerClipboardImage("image/jpeg", Png, "two"),
            ]);

        Assert.Equal(2, html.Split("<img ").Length - 1);
        Assert.Contains("image/jpeg", html);
    }

    [Fact]
    public void Pictures_too_big_or_not_images_stay_out_of_the_html()
    {
        var oversized = Convert.ToBase64String(new byte[ComposerImageClipboard.MaxInlineBytes + 8]);
        var (plain, html) = ComposerImageClipboard.Build(
            "only text",
            [
                new ComposerClipboardImage("image/png", oversized, "huge"),
                new ComposerClipboardImage("application/pdf", Png, "doc"),
            ]);

        Assert.Equal("only text", plain);
        Assert.DoesNotContain("<img", html);
        Assert.Contains("<p>only text</p>", html);
    }

    [Fact]
    public void Picture_only_copy_has_no_text_paragraph()
    {
        var (plain, html) = ComposerImageClipboard.Build("", [new ComposerClipboardImage("image/png", Png, "图1")]);

        Assert.Equal("", plain);
        Assert.StartsWith("<img ", html);
        Assert.DoesNotContain("<p>", html);
    }

    [Fact]
    public void Partial_text_selection_does_not_intercept_copy_or_cut_with_images()
    {
        Assert.False(ComposerImageCopy.ShouldInterceptCopyOrCut("fix this typo", "typo", hasImages: true));
        Assert.False(ComposerImageCopy.ShouldInterceptCopyOrCut("fix this typo", "", hasImages: false));
        Assert.True(ComposerImageCopy.ShouldInterceptCopyOrCut("fix this typo", "fix this typo", hasImages: true));
        Assert.True(ComposerImageCopy.ShouldInterceptCopyOrCut("fix this typo", "", hasImages: true));
        Assert.True(ComposerImageCopy.ShouldInterceptCopyOrCut("", "", hasImages: true));
    }
}
