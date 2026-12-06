using Octopus.App.AgentGui;
using Xunit;

namespace Octopus.App.Tests;

public class ComposerPromptSuggestionStateTests
{
    [Fact]
    public void ApplyUpdate_preserves_the_first_valid_suggestion_and_reports_only_real_changes()
    {
        var state = new ComposerPromptSuggestionState();

        Assert.False(state.ApplyUpdate([], isReplay: false));
        Assert.Null(state.Suggestion);

        Assert.True(state.ApplyUpdate(["NO_PREDICTION", "  refactor\n\n the\t tests  "], isReplay: false));
        Assert.Equal("  refactor\n\n the\t tests  ", state.Suggestion);

        Assert.False(state.ApplyUpdate(["  refactor\n\n the\t tests  "], isReplay: false));
        Assert.Equal("  refactor\n\n the\t tests  ", state.Suggestion);

        Assert.True(state.ApplyUpdate(["inspect the diff"], isReplay: false));
        Assert.Equal("inspect the diff", state.Suggestion);
    }

    [Fact]
    public void ApplyUpdate_drops_late_nonempty_suggestion_when_turn_is_active_or_prompts_are_queued()
    {
        var state = new ComposerPromptSuggestionState();

        Assert.False(state.ApplyUpdate(["late turn-n suggestion"], isReplay: false, acceptNonEmpty: false));
        Assert.Null(state.Suggestion);

        Assert.True(state.ApplyUpdate(["fresh idle suggestion"], isReplay: false, acceptNonEmpty: true));
        Assert.Equal("fresh idle suggestion", state.Suggestion);
    }

    [Fact]
    public void ApplyUpdate_explicit_clear_still_clears_while_nonempty_updates_are_dropped()
    {
        var state = new ComposerPromptSuggestionState();
        Assert.True(state.ApplyUpdate(["visible suggestion"], isReplay: false, acceptNonEmpty: true));

        Assert.True(state.ApplyUpdate([], isReplay: false, acceptNonEmpty: false));
        Assert.Null(state.Suggestion);
    }

    [Fact]
    public void ApplyUpdate_ignores_replay_and_explicit_empty_update_clears_live_suggestion()
    {
        var state = new ComposerPromptSuggestionState();
        Assert.True(state.ApplyUpdate(["live suggestion"], isReplay: false));

        Assert.False(state.ApplyUpdate(["stale replay"], isReplay: true));
        Assert.Equal("live suggestion", state.Suggestion);

        Assert.False(state.ApplyUpdate([], isReplay: true));
        Assert.Equal("live suggestion", state.Suggestion);

        Assert.True(state.ApplyUpdate([], isReplay: false));
        Assert.Null(state.Suggestion);
    }

    [Fact]
    public void Clear_reports_only_real_changes()
    {
        var state = new ComposerPromptSuggestionState();
        Assert.False(state.Clear());
        Assert.True(state.ApplyUpdate(["next step"], isReplay: false));
        Assert.True(state.Clear());
        Assert.Null(state.Suggestion);
        Assert.False(state.Clear());
    }

    [Theory]
    [InlineData(null, false, false, false, true, true)]
    [InlineData("", false, false, false, true, true)]
    [InlineData("draft", false, false, false, true, false)]
    [InlineData(null, true, false, false, true, false)]
    [InlineData(null, false, true, false, true, false)]
    [InlineData(null, false, false, true, true, false)]
    [InlineData(null, false, false, false, false, false)]
    public void IsVisible_requires_empty_draft_closed_pickers_idle_session_and_live_connection(
        string? draft,
        bool pickerOpen,
        bool turnActive,
        bool queuedPrompts,
        bool liveSession,
        bool expected)
    {
        var state = new ComposerPromptSuggestionState();
        Assert.True(state.ApplyUpdate(["suggested prompt"], isReplay: false));

        Assert.Equal(expected, state.IsVisible(draft, pickerOpen, turnActive, queuedPrompts, liveSession));
    }

    [Fact]
    public void TryAccept_returns_suggestion_only_when_visible_and_ime_is_not_composing()
    {
        var state = new ComposerPromptSuggestionState();
        Assert.True(state.ApplyUpdate(["suggested prompt"], isReplay: false));

        Assert.True(state.TryAccept(null, false, false, false, true, false, out var accepted));
        Assert.Equal("suggested prompt", accepted);

        Assert.False(state.TryAccept("draft", false, false, false, true, false, out _));
        Assert.False(state.TryAccept(null, true, false, false, true, false, out _));
        Assert.False(state.TryAccept(null, false, true, false, true, false, out _));
        Assert.False(state.TryAccept(null, false, false, true, true, false, out _));
        Assert.False(state.TryAccept(null, false, false, false, false, false, out _));
        Assert.False(state.TryAccept(null, false, false, false, true, true, out _));
    }
}
