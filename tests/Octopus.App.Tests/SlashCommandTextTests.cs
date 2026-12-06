using Octopus.App.Common.Mentions;
using Xunit;

namespace Octopus.App.Tests;

public sealed class SlashCommandTextTests
{
    [Fact]
    public void Leading_slash_is_a_command_trigger_anywhere_in_the_query()
    {
        var query = SlashCommandText.FindQuery("/rev", 4, []);

        Assert.NotNull(query);
        Assert.Equal(0, query.Value.Start);
        Assert.Equal(4, query.Value.End);
        Assert.Equal('/', query.Value.Prefix);
        Assert.Equal("rev", query.Value.Query);
        Assert.True(query.Value.IsLeading);
    }

    [Fact]
    public void Mid_prompt_slash_after_whitespace_is_a_skill_trigger()
    {
        const string text = "please use /test-skill and continue";
        var caret = text.IndexOf("/test", StringComparison.Ordinal) + 5;
        var query = SlashCommandText.FindQuery(text, caret, []);

        Assert.NotNull(query);
        Assert.Equal(text.IndexOf('/'), query.Value.Start);
        Assert.Equal("test", query.Value.Query);
        Assert.False(query.Value.IsLeading);
    }

    [Fact]
    public void Slashes_inside_paths_urls_and_words_do_not_trigger()
    {
        Assert.Null(SlashCommandText.FindQuery("open src/foo", 13, []));
        Assert.Null(SlashCommandText.FindQuery("open https://example.com/x", 26, []));
        Assert.Null(SlashCommandText.FindQuery("write a/b", 9, []));
        Assert.Null(SlashCommandText.FindQuery("use /bad/path", 13, []));
    }

    [Fact]
    public void Newlines_and_spaces_can_precede_mid_prompt_skill_triggers()
    {
        const string text = "first line\nsecond /rev";
        var query = SlashCommandText.FindQuery(text, text.Length, []);

        Assert.NotNull(query);
        Assert.Equal(text.IndexOf('/'), query.Value.Start);
        Assert.Equal("rev", query.Value.Query);
    }

    [Fact]
    public void Skill_namespace_is_valid_but_extra_colons_are_not()
    {
        Assert.Equal("skill:review", SlashCommandText.FindQuery("use /skill:review", 17, [])?.Query);
        Assert.Null(SlashCommandText.FindQuery("use /other:review", 17, []));
    }

    [Fact]
    public void Existing_mention_tokens_suppress_nested_triggers()
    {
        var token = new MentionToken(MentionText.SkillKind, "test-skill", "/test-skill");
        var spans = MentionText.Scan("use /test-skill now", [token]);
        Assert.Null(SlashCommandText.FindQuery("use /test-skill now", 12, spans));
    }

    [Theory]
    [InlineData("$rev", 4, "rev")]
    [InlineData("use $rev", 8, "rev")]
    [InlineData("use $skill:review", 17, "skill:review")]
    public void Codex_dollar_sigil_triggers_skills_at_start_or_after_whitespace(string text, int caret, string expected)
    {
        var query = SlashCommandText.FindQuery(text, caret, [], skillSigil: '$');

        Assert.NotNull(query);
        Assert.Equal('$', query.Value.Prefix);
        Assert.Equal(expected, query.Value.Query);
        Assert.False(query.Value.IsLeading);
    }

    [Theory]
    [InlineData("echo $HOME")]
    [InlineData("echo $PATH")]
    [InlineData("echo $USER")]
    [InlineData("echo $SHELL")]
    [InlineData("echo $PWD")]
    [InlineData("echo $TMPDIR")]
    [InlineData("echo $LANG")]
    [InlineData("echo $TERM")]
    [InlineData("echo $_")]
    [InlineData("echo $1")]
    [InlineData("echo $?")]
    [InlineData("echo $(pwd)")]
    public void Shell_environment_and_special_forms_do_not_trigger_codex_skills(string text)
    {
        Assert.Null(SlashCommandText.FindQuery(text, text.Length, [], skillSigil: '$'));
    }

    [Fact]
    public void Lowercase_home_still_triggers_codex_skill_completion()
    {
        Assert.Equal("home", SlashCommandText.FindQuery("echo $home", 10, [], skillSigil: '$')?.Query);
    }

    [Fact]
    public void Trigger_inside_a_path_does_not_open_the_picker()
    {
        const string text = "open /review/file";
        var caret = text.IndexOf("/file", StringComparison.Ordinal);

        Assert.Null(SlashCommandText.FindQuery(text, caret, []));
    }

    [Fact]
    public void Trigger_inside_a_valid_partial_token_still_matches_and_insertion_absorbs_the_suffix()
    {
        const string text = "open /review then";
        var caret = text.IndexOf("iew", StringComparison.Ordinal);
        var query = SlashCommandText.FindQuery(text, caret, []);

        Assert.NotNull(query);
        Assert.Equal("rev", query.Value.Query);
        var inserted = SlashCommandText.ApplyInsertion(text, caret, query.Value, "/review");
        Assert.Equal("open /review then", inserted.Text);
    }

    [Fact]
    public void Insertion_absorbs_partially_typed_suffixes_case_insensitively()
    {
        const string text = "use /Tes carefully";
        var caret = text.IndexOf("/Tes", StringComparison.Ordinal) + 4;
        var query = SlashCommandText.FindQuery(text, caret, [])!.Value;

        var inserted = SlashCommandText.ApplyInsertion(text, caret, query, "/test-skill");

        Assert.Equal("use /test-skill carefully", inserted.Text);
    }

    [Theory]
    [InlineData("open https://github.com", "/github")]
    [InlineData("run /review/file now", "/review")]
    [InlineData("open https://example.com/review", "/review")]
    public void Skill_tokens_do_not_rehydrate_inside_paths_or_urls(string text, string tokenText)
    {
        var skill = new MentionToken(MentionText.SkillKind, tokenText.TrimStart('/'), tokenText);

        Assert.Empty(MentionText.Scan(text, [skill]));
        Assert.DoesNotContain(MentionText.SyncSkillTokens(text, [], [skill]).Tokens, t => t.Kind == MentionText.SkillKind);
    }

    [Fact]
    public void Skill_tokens_still_rehydrate_at_real_token_boundaries_alongside_mentions()
    {
        var skill = new MentionToken(MentionText.SkillKind, "review", "/review");
        var session = new MentionToken("session", "s1", "@Codex");
        const string text = "@Codex please use /review now";

        var synced = MentionText.SyncSkillTokens(text, [session], [skill]).Tokens;
        var spans = MentionText.Scan(text, synced);

        Assert.Contains(spans, s => s.Token.Kind == MentionText.SkillKind && s.Token.Text == "/review");
        Assert.Contains(spans, s => s.Token.Kind == "session" && s.Token.Text == "@Codex");
    }

    [Fact]
    public void Insertion_replaces_only_the_trigger_and_preserves_both_sides()
    {
        const string text = "use /tes carefully";
        var caret = text.IndexOf("/tes", StringComparison.Ordinal) + 4;
        var query = SlashCommandText.FindQuery(text, caret, [])!.Value;

        var inserted = SlashCommandText.ApplyInsertion(text, caret, query, "/test-skill");

        Assert.Equal("use /test-skill carefully", inserted.Text);
        Assert.Equal("use /test-skill ".Length, inserted.Caret);
    }

    [Fact]
    public void Insertion_absorbs_the_matching_remainder_of_a_partially_typed_token()
    {
        const string text = "use /test-skill carefully";
        var caret = text.IndexOf("/test", StringComparison.Ordinal) + 4;
        var query = SlashCommandText.FindQuery(text, caret, [])!.Value;

        var inserted = SlashCommandText.ApplyInsertion(text, caret, query, "/test-skill");

        Assert.Equal("use /test-skill carefully", inserted.Text);
    }

    [Fact]
    public void Insertion_keeps_unmatching_text_right_of_the_caret()
    {
        const string text = "use /teUNKNOWN carefully";
        var caret = text.IndexOf("/te", StringComparison.Ordinal) + 3;
        var query = SlashCommandText.FindQuery(text, caret, [])!.Value;

        var inserted = SlashCommandText.ApplyInsertion(text, caret, query, "/test-skill");

        Assert.Equal("use /test-skill UNKNOWN carefully", inserted.Text);
    }

    [Fact]
    public void Insertion_supports_codex_dollar_tokens_and_consumes_one_existing_space()
    {
        const string text = "use $rev now";
        var caret = text.IndexOf("$rev", StringComparison.Ordinal) + 4;
        var query = SlashCommandText.FindQuery(text, caret, [], '$')!.Value;

        var inserted = SlashCommandText.ApplyInsertion(text, caret, query, "$review-skill");

        Assert.Equal("use $review-skill now", inserted.Text);
        Assert.Equal("use $review-skill ".Length, inserted.Caret);
    }

    [Fact]
    public void Skill_tokens_rehydrate_at_boundaries_without_joining_collab_routing()
    {
        var session = new MentionToken("session", "s1", "@Codex");
        var test = new MentionToken(MentionText.SkillKind, "test-skill", "/test-skill");
        var review = new MentionToken(MentionText.SkillKind, "review-skill", "/review-skill");
        const string text = "use /test-skill then /review-skill with @Codex";

        var synced = MentionText.SyncSkillTokens(text, [session], [test, review]).Tokens;

        Assert.Equal(3, synced.Count);
        Assert.Contains(synced, t => ReferenceEquals(t, session));
        Assert.Contains(synced, t => t.Text == "/test-skill");
        Assert.Contains(synced, t => t.Text == "/review-skill");
        Assert.True(MentionText.IsNonCollabKind(MentionText.SkillKind));
        Assert.True(MentionText.IsNonCollabKind(MentionText.ImageKind));
        Assert.False(MentionText.IsNonCollabKind("session"));
        Assert.Equal(2, MentionText.Scan(text, synced).Count(s => s.Token.Kind == MentionText.SkillKind));
    }

    [Fact]
    public void Skill_token_sync_prunes_tokens_no_longer_in_the_text_and_ignores_longer_words()
    {
        var test = new MentionToken(MentionText.SkillKind, "test-skill", "/test-skill");

        var kept = MentionText.SyncSkillTokens("use /test-skill now", [], [test]).Tokens;
        var pruned = MentionText.SyncSkillTokens("use plain text", kept, [test]).Tokens;
        var longer = MentionText.SyncSkillTokens("use /test-skill-extra", [], [test]).Tokens;

        Assert.Single(kept, t => t.Kind == MentionText.SkillKind);
        Assert.Empty(pruned);
        Assert.Empty(longer);
    }
}
