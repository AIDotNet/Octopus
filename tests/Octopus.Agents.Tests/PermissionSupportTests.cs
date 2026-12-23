using Octopus.Core.Agents;

namespace Octopus.Agents.Tests;

public sealed class PermissionSupportTests
{
    [Theory]
    [InlineData("agy", "default,acceptEdits,plan,auto,dontAsk,full")]
    [InlineData("claude", "default,acceptEdits,plan,auto,full")]
    [InlineData("codex", "default,acceptEdits,auto,dontAsk,full")]
    [InlineData("gemini", "default,acceptEdits,plan,full")]
    // No ACP mode list: only what Octopus enforces by answering permission requests.
    [InlineData("opencode", "default,acceptEdits,dontAsk,full")]
    public void Graphical_sessions_offer_the_levels_the_agent_supports(string agentId, string expected) =>
        Assert.Equal(expected.Split(','), Builtins.Get(agentId).GuiPermissionModes());
}
