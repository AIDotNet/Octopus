using Octopus.App.Plugins;
using Xunit;

namespace Octopus.App.Tests.Plugins;

/// <summary>Issue #322: a long notification body must not grow a toast past the bottom of the screen.</summary>
public sealed class PluginToastBodyTests
{
    [Fact]
    public void Short_body_stays_whole()
    {
        const string body = "Deployed to test.\nAll 3 services healthy.";

        Assert.False(PluginToastBody.IsLong(body));
        Assert.Equal(body, PluginToastBody.Preview(body));
    }

    [Fact]
    public void Body_over_six_lines_becomes_a_preview_with_an_ellipsis()
    {
        var body = string.Join('\n', Enumerable.Range(1, 10).Select(i => $"line {i}"));

        Assert.True(PluginToastBody.IsLong(body));
        var preview = PluginToastBody.Preview(body);
        Assert.Equal(string.Join('\n', Enumerable.Range(1, 6).Select(i => $"line {i}")) + "…", preview);
    }

    [Fact]
    public void Body_over_the_character_limit_is_cut_at_the_limit()
    {
        var body = new string('x', PluginToastBody.MaxChars + 40);

        Assert.True(PluginToastBody.IsLong(body));
        var preview = PluginToastBody.Preview(body);
        Assert.EndsWith("…", preview);
        Assert.Equal(PluginToastBody.MaxChars, preview.Length - 1);
    }

    [Fact]
    public void Empty_body_is_never_long()
    {
        Assert.False(PluginToastBody.IsLong(""));
        Assert.Equal("", PluginToastBody.Preview(""));
    }

    [Fact]
    public void Preview_does_not_split_surrogate_pair_at_char_limit()
    {
        // Put a 2-char UTF-16 surrogate pair (rocket emoji) right across the MaxChars boundary.
        var body = new string('a', PluginToastBody.MaxChars - 1) + "🚀tail";

        var preview = PluginToastBody.Preview(body);
        Assert.EndsWith("…", preview);
        Assert.Equal(PluginToastBody.MaxChars - 1, preview.Length - 1);
        Assert.False(char.IsHighSurrogate(preview[^2]));
    }

    [Fact]
    public void FormatToast_truncates_long_title_only_toast_message()
    {
        var longMessage = string.Join('\n', Enumerable.Range(1, 10).Select(i => $"step {i}"));

        var formatted = PluginToastBody.FormatToast(longMessage, description: null, source: "My Plugin");

        Assert.True(formatted.IsLong);
        Assert.Equal("My Plugin", formatted.ToastTitle);
        Assert.Equal(PluginToastBody.Preview(longMessage), formatted.ToastDescription);
        Assert.Equal("My Plugin", formatted.DialogTitle);
        Assert.Equal(longMessage, formatted.DialogBody);
    }

    [Fact]
    public void FormatToast_truncates_long_title_with_short_body_and_preserves_both_in_dialog()
    {
        var longTitle = new string('T', PluginToastBody.MaxTitleChars + 30);

        var formatted = PluginToastBody.FormatToast(longTitle, "short body", "My Plugin");

        Assert.True(formatted.IsLong);
        Assert.EndsWith("…", formatted.ToastTitle);
        Assert.Equal("short body\nMy Plugin", formatted.ToastDescription);
        Assert.Equal($"{longTitle}\n\nshort body", formatted.DialogBody);
    }
}
