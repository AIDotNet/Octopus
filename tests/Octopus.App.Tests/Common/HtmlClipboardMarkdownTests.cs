using Octopus.App.Common;
using Xunit;

namespace Octopus.App.Tests.Common;

/// <summary>Rich-text paste: clipboard HTML becomes Markdown that keeps its links and nothing that could be markup.</summary>
public sealed class HtmlClipboardMarkdownTests
{
    [Fact]
    public void Link_becomes_a_markdown_link()
    {
        var md = HtmlClipboardMarkdown.Convert("<p>See the <a href=\"https://example.com/docs\">docs</a> for more.</p>");
        Assert.Equal("See the [docs](https://example.com/docs) for more.", md);
    }

    [Fact]
    public void Link_text_that_is_the_url_stays_a_bare_url()
    {
        // Nothing to preserve: the caller pastes the plain text as usual.
        Assert.Null(HtmlClipboardMarkdown.Convert("<a href=\"https://example.com/a\">https://example.com/a</a>"));

        // Next to a real link, the bare one is not wrapped a second time.
        var md = HtmlClipboardMarkdown.Convert(
            "<p><a href=\"https://example.com/a\">https://example.com/a</a> and <a href=\"https://example.com/b\">the b page</a></p>");
        Assert.Equal("https://example.com/a and [the b page](https://example.com/b)", md);
    }

    [Theory]
    [InlineData("https://example.com", "example.com")]
    [InlineData("https://example.com/", "https://example.com")]
    [InlineData("https://www.example.com/x", "www.example.com/x")]
    [InlineData("mailto:a@b.co", "a@b.co")]
    public void Link_text_is_the_url_ignoring_scheme_and_trailing_slash(string url, string text) =>
        Assert.True(HtmlClipboardMarkdown.TextIsUrl(text, url));

    [Fact]
    public void Layout_survives_and_styling_does_not()
    {
        const string html = """
            <html><body><!--StartFragment-->
            <h2 style="color:red">Links</h2>
            <p style="font-family:Comic Sans"><b>One</b> <i>two</i><br>three <a href="https://a.test/x" style="color:blue">a link</a></p>
            <ul><li>first <a href="https://b.test">B</a></li><li>second<ul><li>nested</li></ul></li></ul>
            <ol><li>one</li><li>two</li></ol>
            <!--EndFragment--></body></html>
            """;
        var md = HtmlClipboardMarkdown.Convert(html);
        Assert.Equal(
            "Links\n\nOne two\nthree [a link](https://a.test/x)\n\n- first [B](https://b.test)\n- second\n  - nested\n\n1. one\n2. two",
            md);
    }

    [Fact]
    public void Code_is_kept_as_code()
    {
        const string html = """
            <p>Run <code>dotnet test</code> from <a href="https://example.com/repo">the repo</a>:</p>
            <pre><code>if (a &lt; b) {
              run();
            }</code></pre>
            """;
        Assert.Equal(
            "Run `dotnet test` from [the repo](https://example.com/repo):\n\n```\nif (a < b) {\n  run();\n}\n```",
            HtmlClipboardMarkdown.Convert(html));
    }

    [Fact]
    public void Fence_is_longer_than_any_backtick_run_in_the_code()
    {
        var md = HtmlClipboardMarkdown.Convert("<a href=\"https://e.test\">x</a><pre>a ``` b</pre>");
        Assert.Equal("[x](https://e.test)\n\n````\na ``` b\n````", md);
    }

    [Fact]
    public void Windows_cf_html_header_and_mac_chrome_wrapper_are_ignored()
    {
        const string body = "<!--StartFragment-->Go <a href=\"https://example.com\">here</a><!--EndFragment-->";
        var cfHtml = "Version:0.9\r\nStartHTML:0000000105\r\nEndHTML:0000000300\r\nStartFragment:0000000141\r\nEndFragment:0000000260\r\n"
            + "<html><body>\r\n" + body + "\r\n</body></html>";
        Assert.Equal("Go [here](https://example.com)", HtmlClipboardMarkdown.Convert(cfHtml));
        Assert.Equal("Go [here](https://example.com)", HtmlClipboardMarkdown.Convert("<meta charset='utf-8'><html><body>" + body + "</body></html>"));
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("JaVaScRiPt:alert(1)")]
    [InlineData("jav&#x09;ascript:alert(1)")]
    [InlineData("&#106;avascript:alert(1)")]
    [InlineData("data:text/html;base64,PHNjcmlwdD4=")]
    [InlineData("vbscript:msgbox(1)")]
    [InlineData("file:///etc/passwd")]
    [InlineData("/relative/path")]
    [InlineData("#anchor")]
    [InlineData("//cdn.example.com/x")]
    public void Unsafe_or_unresolvable_links_are_dropped_to_their_text(string href)
    {
        // The only link is not kept, so there is nothing to convert at all …
        Assert.Null(HtmlClipboardMarkdown.Convert($"<a href=\"{href}\">click me</a>"));

        // … and next to a good link the bad one is plain text, never a Markdown destination.
        var md = HtmlClipboardMarkdown.Convert($"<a href=\"{href}\">click me</a> <a href=\"https://ok.test\">fine</a>");
        Assert.Equal("click me [fine](https://ok.test)", md);
    }

    [Fact]
    public void Markup_never_reaches_the_output()
    {
        const string html = """
            <script>alert('x')</script><style>a{color:red}</style>
            <p onclick="steal()">Hello <img src="x" onerror="alert(1)"> <a href="https://e.test" onmouseover="bad()">world</a></p>
            <iframe src="https://evil.test"></iframe><svg><text>vector</text></svg>
            <p>&lt;script&gt;alert(1)&lt;/script&gt; and &lt;img src=x onerror=alert(1)&gt;</p>
            """;
        var md = HtmlClipboardMarkdown.Convert(html)!;
        Assert.Equal("Hello [world](https://e.test)\n\n\\<script>alert(1)\\</script> and \\<img src=x onerror=alert(1)>", md);
        Assert.DoesNotContain("onclick", md);
        Assert.DoesNotContain("steal", md);
        Assert.DoesNotContain("evil.test", md);
        Assert.DoesNotContain("vector", md);
    }

    [Fact]
    public void Link_text_and_url_cannot_break_out_of_the_markdown_link()
    {
        var md = HtmlClipboardMarkdown.Convert(
            "<a href=\"https://e.test/a b(c)\">[x] \\ <b>y</b>\nz</a>");
        Assert.Equal("[\\[x\\] \\\\ y z](https://e.test/a%20b%28c%29)", md);

        // A quote or angle bracket in the URL is encoded too, so it cannot start a title or an autolink.
        Assert.Equal("[t](https://e.test/%22%3Ex)", HtmlClipboardMarkdown.Convert("<a href='https://e.test/\">x'>t</a>"));
    }

    [Fact]
    public void Image_only_link_uses_the_alt_text_or_the_bare_url()
    {
        Assert.Equal("[logo](https://e.test)", HtmlClipboardMarkdown.Convert("<a href=\"https://e.test\"><img src=\"l.png\" alt=\"logo\"></a>"));
        Assert.Equal("[logo](https://e.test) https://f.test", HtmlClipboardMarkdown.Convert(
            "<a href=\"https://e.test\"><img src=\"l.png\" alt=\"logo\"></a> <a href=\"https://f.test\"><img src=\"m.png\"></a>"));
    }

    [Fact]
    public void Spaces_around_link_text_stay_in_the_sentence()
    {
        Assert.Equal("see [a link](https://e.test) now", HtmlClipboardMarkdown.Convert("see <a href=\"https://e.test\"> a link </a>now"));
    }

    [Fact]
    public void Nested_and_unclosed_markup_is_tolerated()
    {
        Assert.Equal("[outer inner](https://e.test)", HtmlClipboardMarkdown.Convert(
            "<a href=\"https://e.test\">outer <a href=\"https://other.test\">inner</a></a>"));
        Assert.Equal("[never closed](https://e.test)", HtmlClipboardMarkdown.Convert("<div><a href=\"https://e.test\">never closed"));
        Assert.Equal("[x](https://e.test) a < b", HtmlClipboardMarkdown.Convert("<a href=\"https://e.test\">x</a> a < b"));
        Assert.Equal("[x](https://e.test)", HtmlClipboardMarkdown.Convert("<a href=\"https://e.test\">x</a><!-- <a href=\"https://c.test\">c</a> --><![CDATA[ junk ]]>"));
    }

    [Fact]
    public void Nothing_to_convert_returns_null()
    {
        Assert.Null(HtmlClipboardMarkdown.Convert(null));
        Assert.Null(HtmlClipboardMarkdown.Convert(""));
        Assert.Null(HtmlClipboardMarkdown.Convert("   "));
        Assert.Null(HtmlClipboardMarkdown.Convert("<p>No links, <b>just</b> style.</p>"));
        Assert.Null(HtmlClipboardMarkdown.Convert(new string('x', HtmlClipboardMarkdown.MaxHtmlChars + 1)));
    }

    [Fact]
    public void Huge_and_deeply_nested_input_does_not_blow_the_stack()
    {
        var deep = string.Concat(Enumerable.Repeat("<div><ul><li><a href=\"https://e.test\">", 20_000)) + "x";
        var md = HtmlClipboardMarkdown.Convert(deep);
        Assert.NotNull(md);
    }

    [Theory]
    [InlineData("https://e.test/path?q=1&r=2#frag", "https://e.test/path?q=1&r=2#frag")]
    [InlineData("  https://e.test\t/x\n  ", "https://e.test/x")]
    [InlineData("MAILTO:me@e.test", "MAILTO:me@e.test")]
    [InlineData("ftp://e.test/x", null)]
    [InlineData("http:///x", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void SanitizeUrl_allows_http_https_and_mailto_only(string? href, string? expected) =>
        Assert.Equal(expected, HtmlClipboardMarkdown.SanitizeUrl(href));
}
