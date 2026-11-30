using Octopus.Core.Agents;

namespace Octopus.Agents.Tests;

public class AgentExecutablesTests
{
    [Fact]
    public void Recognizes_bare_absolute_and_windows_spellings()
    {
        var claude = Builtins.Get("claude");
        Assert.True(AgentExecutables.IsRecognized(claude, "claude"));
        Assert.True(AgentExecutables.IsRecognized(claude, "/opt/homebrew/bin/claude"));
        Assert.True(AgentExecutables.IsRecognized(claude, @"C:\Users\me\AppData\Roaming\npm\claude.cmd"));
        Assert.True(AgentExecutables.IsRecognized(claude, @"C:\Program Files\Claude\claude.exe"));
        Assert.True(AgentExecutables.IsRecognized(claude, "CLAUDE"));

        var cursor = Builtins.Get("cursor");
        Assert.True(AgentExecutables.IsRecognized(cursor, "/fixture/cursor-agent"));
        Assert.True(AgentExecutables.IsRecognized(cursor, @"C:\tools\cursor-agent.cmd"));
    }

    [Fact]
    public void Rejects_unrelated_commands_and_unrecognized_extensions()
    {
        var claude = Builtins.Get("claude");
        Assert.False(AgentExecutables.IsRecognized(claude, null));
        Assert.False(AgentExecutables.IsRecognized(claude, ""));
        Assert.False(AgentExecutables.IsRecognized(claude, "   "));
        Assert.False(AgentExecutables.IsRecognized(claude, "/usr/bin/true"));
        Assert.False(AgentExecutables.IsRecognized(claude, "my-claude"));
        Assert.False(AgentExecutables.IsRecognized(claude, "/opt/bin/claude.sh"));
        Assert.False(AgentExecutables.IsRecognized(claude, "/usr/bin/env"));
        Assert.False(AgentExecutables.IsRecognized(null, "claude"));
    }

    [Fact]
    public void Same_file_requires_a_path_and_resolves_links()
    {
        using var dir = new TempDir();
        var tool = Path.Combine(dir.Path, "tool");
        File.WriteAllText(tool, "");
        var other = Path.Combine(dir.Path, "other");
        File.WriteAllText(other, "");

        Assert.True(AgentExecutables.IsSameExecutable(tool, tool));
        Assert.True(AgentExecutables.IsSameExecutable(tool, Path.Combine(dir.Path, ".", "tool")));
        Assert.False(AgentExecutables.IsSameExecutable(tool, other));
        Assert.False(AgentExecutables.IsSameExecutable(tool, "tool"));
        Assert.False(AgentExecutables.IsSameExecutable(null, tool));
        Assert.False(AgentExecutables.IsSameExecutable(tool, null));

        if (!OperatingSystem.IsWindows())
        {
            var link = Path.Combine(dir.Path, "tool-link");
            File.CreateSymbolicLink(link, tool);
            Assert.True(AgentExecutables.IsSameExecutable(link, tool));
            Assert.True(AgentExecutables.IsSameExecutable(tool, link));
        }
    }

    [Fact]
    public void Malformed_null_detect_or_executables_fails_closed()
    {
        var nullDetect = new AgentDefinition { Id = "broken", Name = "Broken", Detect = null! };
        Assert.False(AgentExecutables.IsRecognized(nullDetect, "broken"));

        var nullExecutables = new AgentDefinition
        {
            Id = "broken",
            Name = "Broken",
            Detect = new AgentDetect { Executables = null! },
        };
        Assert.False(AgentExecutables.IsRecognized(nullExecutables, "broken"));
    }
}
