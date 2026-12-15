using System.Buffers;
using System.Collections.Frozen;
using System.Collections.Immutable;
using StreamMark.Core.Highlighting;
using TKCode.Arc;

namespace Octopus.App.Files;

/// <summary>The syntax roles of Arc's code palette (the roles of <c>TKCode.Arc.CodeBlockSyntaxKind</c>, which is internal).</summary>
public enum SyntaxRole : byte
{
    None,
    Comment,
    String,
    Number,
    Keyword,
    Type,
    Function,
    Property,
    Tag,
    Punctuation,
}

/// <summary>A colored run of one line (offsets relative to the line start).</summary>
public readonly record struct SyntaxSpan(int Start, int Length, SyntaxRole Role);

/// <summary>
/// Tokens from the same shared pure-.NET Monarch engine <c>arc:CodeBlock</c> and <c>arc:Markdown</c> use
/// (installed by <c>UseArcHighlighting()</c> and exposed through <see cref="MarkdownHighlightPlugin.Highlighter"/>),
/// avoiding any duplicate grammar registry. Arc's own <c>CodeBlockSyntaxKind</c> is internal; what this adapter adds
/// is the reverse lookup table from Arc's Light palette colors back to <see cref="SyntaxRole"/> so <see cref="CodeView"/>
/// follows the active theme's <c>CodeBlock</c> design tokens.
/// </summary>
public static class CodeSyntax
{
    private enum Family { Code, Markup }

    // Arc's Light syntax role colors (0xAARRGGBB) from TKCode.Arc.CodeBlockSyntaxColors.Get(kind, dark: false).
    private static readonly FrozenDictionary<uint, SyntaxRole> Roles = new Dictionary<uint, SyntaxRole>
    {
        [0xFF7D7D7D] = SyntaxRole.Comment,
        [0xFF006B2D] = SyntaxRole.String,
        [0xFF9D4700] = SyntaxRole.Number,
        [0xFF584CAD] = SyntaxRole.Keyword,
        [0xFF00628B] = SyntaxRole.Type,
        [0xFF852E2C] = SyntaxRole.Function,
        [0xFF6E4C00] = SyntaxRole.Property,
        [0xFF585858] = SyntaxRole.Punctuation,
    }.ToFrozenDictionary();

    private static readonly SearchValues<char> PunctuationCharacters = SearchValues.Create("{}[]();,.<>:=+*/!?|&-");

    internal static ISyntaxHighlighter SharedHighlighter { get; } = new MarkdownHighlightPlugin().Highlighter;

    /// <summary>Whether the shared highlighter has a grammar for the language identifier.</summary>
    public static bool Supports(string? language) => !string.IsNullOrWhiteSpace(language) && SharedHighlighter.SupportsLanguage(language);

    /// <summary>An incremental session (one thread at a time), or null for a language without a grammar.</summary>
    public static IHighlightSession? CreateSession(string? language) =>
        Supports(language) ? SharedHighlighter.CreateSession(language!, HighlightThemeKind.Light) : null;

    private static Family FamilyOf(string? language) => language switch
    {
        "xml" or "html" or "axaml" or "vue" or "svelte" or "astro" => Family.Markup,
        _ => Family.Code,
    };

    private static SyntaxRole RoleOf(uint foreground, Family family)
    {
        if (foreground == 0) return SyntaxRole.None;
        // Type and Tag share 0xFF00628B in Arc's palette; disambiguate markup languages to Tag.
        if (family == Family.Markup && foreground == 0xFF00628B) return SyntaxRole.Tag;
        return Roles.GetValueOrDefault(foreground);
    }

    /// <summary>The role spans of one line (ascending, merged); plain stretches are not listed, except punctuation.</summary>
    public static SyntaxSpan[] SpansOf(string? language, ImmutableArray<HighlightToken> tokens, ReadOnlySpan<char> line) =>
        SpansOf(language, tokens, line, scratch: null);

    internal static SyntaxSpan[] SpansOf(string? language, ImmutableArray<HighlightToken> tokens, ReadOnlySpan<char> line, List<SyntaxSpan>? scratch)
    {
        var family = FamilyOf(language);
        List<SyntaxSpan> result;
        if (scratch is not null)
        {
            scratch.Clear();
            result = scratch;
        }
        else
        {
            result = [];
        }
        var position = 0;
        if (!tokens.IsDefault)
        {
            foreach (var token in tokens)
            {
                var start = Math.Min(token.Start, line.Length);
                if (start >= line.Length) break;
                var end = Math.Min(line.Length, token.Start + token.Length);
                if (start > position) Emit(result, line, position, start, SyntaxRole.None);
                if (end > start && start >= position)
                {
                    Emit(result, line, start, end, RoleOf(token.Foreground, family));
                    position = end;
                }
            }
        }
        if (line.Length > position) Emit(result, line, position, line.Length, SyntaxRole.None);
        return result.Count == 0 ? [] : result.ToArray();
    }

    private static void Emit(List<SyntaxSpan> output, ReadOnlySpan<char> line, int start, int end, SyntaxRole role)
    {
        if (role != SyntaxRole.None)
        {
            Add(output, start, end - start, role);
            return;
        }
        // Operators and brackets keep the editor foreground in TextMate themes: Arc's punctuation role is restored by character.
        for (var i = start; i < end; i++)
        {
            if (PunctuationCharacters.Contains(line[i]))
            {
                Add(output, i, 1, SyntaxRole.Punctuation);
            }
        }
    }

    private static void Add(List<SyntaxSpan> output, int start, int length, SyntaxRole role)
    {
        if (output.Count > 0 && output[^1] is { } last && last.Role == role && last.Start + last.Length == start)
        {
            output[^1] = last with { Length = last.Length + length };
            return;
        }
        output.Add(new SyntaxSpan(start, length, role));
    }
}
