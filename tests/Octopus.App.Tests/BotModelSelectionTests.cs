using Octopus.App.AgentGui;
using Octopus.App.Bots;
using Octopus.Core.Bots;
using Xunit;

namespace Octopus.App.Tests;

public sealed class BotModelSelectionTests
{
    [Fact]
    public void ModelChoices_KeepCustomSelectionAndExcludeOtherAgents()
    {
        var composer = new AwComposerState { AgentId = "claude" };
        composer.SetSelectedModel("custom", "Custom", "claude");
        composer.EnginePicker.Models.Add(new("a", "claude", "A"));
        composer.EnginePicker.Models.Add(new("a", "claude", "Duplicate"));
        composer.EnginePicker.Models.Add(new("b", "codex", "B"));

        Assert.Equal(["a", "custom"], AwBotRightPanelView.ModelChoices(composer).Select(option => option.Value));
        var bot = new BotDefinition { Model = "saved" };
        Assert.Equal(["a", "custom", "saved"], AwBotRightPanelView.ModelChoices(composer, bot).Select(option => option.Value));
    }

    [Fact]
    public void SelectChatModel_UpdatesPickerAndComposerWithoutChangingOtherSessions()
    {
        var composer = new AwComposerState { AgentId = "claude" };
        composer.EnginePicker.Models.Add(new("a", "codex", "Other"));
        composer.EnginePicker.Models.Add(new("a", "claude", "A", ModelIconKey: "claude"));
        AwBotRightPanelView.SelectChatModel(composer, "a");

        Assert.Equal("a", composer.SelectedModelId);
        Assert.Equal("A", composer.SelectedModelLabel);
        Assert.Equal("claude", composer.SelectedModelIconKey);
        Assert.Equal("a", composer.EnginePicker.SelectedModelId);
        Assert.False(composer.EnginePicker.Models[0].IsSelected);
        Assert.True(composer.EnginePicker.Models[1].IsSelected);
        AwBotRightPanelView.SelectChatModel(composer, "");
        Assert.Equal("a", composer.SelectedModelId);
    }
}
