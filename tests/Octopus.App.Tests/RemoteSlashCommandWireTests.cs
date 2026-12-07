using System.Text.Json;
using Octopus.App.AgentGui;
using Octopus.App.Remote;
using Octopus.Remote.Protocol;
using Xunit;

namespace Octopus.App.Tests;

public sealed class RemoteSlashCommandWireTests
{
    [Fact]
    public void Composer_commands_round_trip_and_null_commands_are_omitted()
    {
        var message = new AcpComposerMessage
        {
            Commands = [new AcpSlashCommandMessage { Name = "review-skill", Description = "Review", IsSkill = true, Prefix = "$" }],
        };

        var wire = JsonSerializer.SerializeToUtf8Bytes(message, RemoteJsonContext.Default.AcpComposerMessage);
        var decoded = JsonSerializer.Deserialize(wire, RemoteJsonContext.Default.AcpComposerMessage);

        Assert.NotNull(decoded);
        Assert.NotNull(decoded.Commands);
        var command = Assert.Single(decoded.Commands);
        Assert.Equal("review-skill", command.Name);
        Assert.True(command.IsSkill);
        Assert.Equal("$", command.Prefix);
        Assert.DoesNotContain("commands", JsonSerializer.Serialize(new AcpComposerMessage(), RemoteJsonContext.Default.AcpComposerMessage), StringComparison.OrdinalIgnoreCase);
    }
    [Fact]
    public void Host_wire_catalog_caps_lengths_bytes_and_preserves_skill_slots()
    {
        var commands = Enumerable.Range(0, 64)
            .Select(i => new SlashCommandSuggestion(new string('n', 180) + i, new string('界', 240), null, false))
            .Concat([new SlashCommandSuggestion("skill-a", "skill", null, true, '$')])
            .ToList();

        var wire = HostConversations.BuildWireCommands(commands);
        var json = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(wire, RemoteJsonContext.Default.ListAcpSlashCommandMessage);

        Assert.All(wire, c => Assert.True(c.Name.Length <= AcpLimits.ComposerCommandNameChars));
        Assert.All(wire, c => Assert.True(c.Description.Length <= AcpLimits.ComposerCommandDescriptionChars));
        Assert.All(wire, c => Assert.Contains(c.Prefix, new[] { "/", "$" }));
        Assert.Contains(wire, c => c.IsSkill);
        Assert.True(json.Length <= AcpLimits.ComposerCommandsUtf8Bytes, $"wire catalog was {json.Length} bytes");
    }

    [Fact]
    public void Wire_catalog_uses_capacity_left_over_from_the_other_command_kind()
    {
        var commands = Enumerable.Range(0, 64)
            .Select(i => new SlashCommandSuggestion($"command-{i}", new string('x', 256), new string('h', 128), false))
            .Prepend(new SlashCommandSuggestion("review", "Review", null, true));

        var catalog = HostConversations.BuildWireCommands(commands);

        Assert.Equal(AcpLimits.ComposerCommands, catalog.Count);
        Assert.True(catalog[0].IsSkill);
        Assert.Equal("command-62", catalog[^1].Name);
    }
}
