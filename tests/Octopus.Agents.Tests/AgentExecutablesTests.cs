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
}
