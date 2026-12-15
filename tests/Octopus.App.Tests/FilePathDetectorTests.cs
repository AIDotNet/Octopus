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
    public void Urls_and_plain_text_are_not_paths()
    {
        Assert.Null(FilePathDetector.FindFirst("visit https://example.com/docs/readme", "/tmp"));
        Assert.Null(FilePathDetector.FindFirst("just a sentence", "/tmp"));
        Assert.Null(FilePathDetector.FindFirst(null, "/tmp"));
    }
}
