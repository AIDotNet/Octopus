using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Octopus.App.AgentGui;
using Octopus.App.Bots.Remote;
using Octopus.Core.Common;
using Xunit;

namespace Octopus.App.Tests;

public sealed class FilePathDetectorTests
{
    [Fact]
    public void Absolute_path_with_line_suffix_is_recognized()
    {
        var path = Path.Combine(Path.GetTempPath(), "repo", "src", "Program.cs");
        var found = FilePathDetector.FindFirst($"Open {path}:42 for details.", Path.GetTempPath());

        Assert.NotNull(found);
        Assert.Equal(Path.GetFullPath(path), found.Path);
        Assert.Equal(42, found.Line);
    }

    [Fact]
    public void Relative_path_is_resolved_against_the_working_directory()
    {
        var working = Path.Combine(Path.GetTempPath(), "repo");
        var found = FilePathDetector.FindFirst("check src/App.cs now", working);

        Assert.NotNull(found);
        Assert.Equal(Path.GetFullPath(Path.Combine(working, "src/App.cs")), found.Path);
        Assert.Null(found.Line);
    }

    [Fact]
    public void Trailing_punctuation_is_not_part_of_the_path()
    {
        var working = Path.Combine(Path.GetTempPath(), "repo");
        var found = FilePathDetector.FindFirst("(see src/App.cs).", working);

        Assert.NotNull(found);
        Assert.Equal("src/App.cs", found.Token);
    }

    [Fact]
    public void Missing_candidates_do_not_hide_the_first_existing_path_or_its_line()
    {
        var working = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "repo"));
        var expected = Path.Combine(working, "src", "App.cs");
        var found = FilePathDetector.FindFirst("Agent/Bot read/write CI/CD true/false 1/2 missing/file.cs:3 src/App.cs:42 src/Other.cs",
            working, path => path == expected || path == Path.Combine(working, "src", "Other.cs"));

        Assert.NotNull(found);
        Assert.Equal(expected, found.Path);
        Assert.Equal(42, found.Line);
    }

    [Fact]
    public void No_accepted_candidate_returns_null()
    {
        Assert.Null(FilePathDetector.FindFirst("CI/CD missing/file.cs", Path.GetTempPath(), _ => false));
    }

    [Theory]
    [InlineData("请查看 src/App.cs，第 42 行")]
    [InlineData("路径：src/App.cs")]
    [InlineData("（src/App.cs）")]
    [InlineData("请查看“src/App.cs”。")]
    public void Chinese_punctuation_separates_paths_from_prose(string message)
    {
        var found = FilePathDetector.FindFirst(message, Path.GetTempPath());

        Assert.NotNull(found);
        Assert.Equal("src/App.cs", found.Token);
    }

    [Theory]
    [InlineData("A / B")]
    [InlineData("// comment in a code block")]
    [InlineData("go up with ../ or stay in ./")]
    [InlineData("\\\\ and \\")]
    public void Separators_and_roots_are_not_paths_even_though_they_exist(string message)
    {
        // A root and the working directory always exist, so the existence check cannot filter them out.
        Assert.Null(FilePathDetector.FindFirst(message, Path.GetTempPath(), _ => true));
    }

    [Fact]
    public void A_comment_marker_does_not_hide_the_path_after_it()
    {
        var found = FilePathDetector.FindFirst("// see src/App.cs", Path.GetTempPath(), _ => true);

        Assert.NotNull(found);
        Assert.Equal("src/App.cs", found.Token);
    }

    [Fact]
    public void A_path_that_resolves_to_the_root_is_rejected()
    {
        var root = Path.GetPathRoot(Path.GetTempPath());
        Assert.NotNull(root);
        var climb = string.Concat(Enumerable.Repeat("../", 64)) + "x/../";

        Assert.Null(FilePathDetector.FindFirst(root, Path.GetTempPath(), _ => true));
        Assert.Null(FilePathDetector.FindFirst(climb, Path.GetTempPath(), _ => true));
    }

    [Fact]
    public void Without_a_working_directory_only_absolute_paths_are_resolved()
    {
        var absolute = Path.Combine(Path.GetTempPath(), "repo", "App.cs");

        Assert.Null(FilePathDetector.FindFirst("see usr/bin and src/App.cs", null, _ => true));
        Assert.Null(FilePathDetector.FindFirst("see src/App.cs", "  ", _ => true));
        var found = FilePathDetector.FindFirst($"see src/App.cs or {absolute}", null, _ => true);
        Assert.NotNull(found);
        Assert.Equal(Path.GetFullPath(absolute), found.Path);
    }

    [AvaloniaFact]
    public void Conversations_on_another_device_do_not_check_message_paths_on_this_machine()
    {
        Assert.True(new AgentTimelineView().LocalPathActionsEnabled);

        var bot = new RemoteBotConversationView();
        Assert.False(bot.FindControl<AgentTimelineView>("TimelineView")?.LocalPathActionsEnabled ?? true);
        var remoteTab = new RemoteAgentGuiTabView();
        Assert.False(remoteTab.FindControl<AgentTimelineView>("TimelineView")?.LocalPathActionsEnabled ?? true);
    }

    [Fact]
    public void Urls_and_plain_text_are_not_paths()
    {
        Assert.Null(FilePathDetector.FindFirst("visit https://example.com/docs/readme", "/tmp"));
        Assert.Null(FilePathDetector.FindFirst("just a sentence", "/tmp"));
        Assert.Null(FilePathDetector.FindFirst(null, "/tmp"));
    }
}
