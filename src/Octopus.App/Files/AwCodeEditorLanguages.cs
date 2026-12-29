using System.Reflection;
using AwA.Arc;

namespace Octopus.App.Files;

/// <summary>
/// Registers custom syntax highlighting grammars and editor languages (such as full Vue SFC support)
/// with <see cref="CodeEditorLanguages"/> and enables <see cref="ArcHighlighting"/> for Markdown code blocks.
/// </summary>
public static class AwCodeEditorLanguages
{
    public const string VueLanguageId = "vue";
    public const string VueScopeName = "text.html.vue";

    private const string VueGrammarResourceName = "Octopus.App.Assets.Grammars.vue.tmLanguage.json";
    private const string VueLanguageConfigResourceName = "Octopus.App.Assets.Grammars.vue.language-configuration.json";

    private static int s_registered;

    /// <summary>
    /// Idempotently registers Octopus's custom <see cref="CodeEditor"/> languages and enables Monarch highlighting
    /// for Markdown / <see cref="CodeBlock"/> fenced blocks. Safe to call from startup and isolated UI tests.
    /// </summary>
    public static void EnsureRegistered()
    {
        if (!ArcHighlighting.IsEnabled)
        {
            ArcHighlighting.Enable();
        }

        if (Interlocked.CompareExchange(ref s_registered, 1, 0) != 0)
        {
            return;
        }

        RegisterVueSfc();
    }

    private static void RegisterVueSfc()
    {
        var languageConfigJson = ReadEmbeddedText(VueLanguageConfigResourceName);
        var grammarJson = ReadEmbeddedText(VueGrammarResourceName);

        _ = CodeEditorLanguages.RegisterLanguage(new CodeEditorLanguageRegistration(
            Id: VueLanguageId,
            Aliases: ["Vue", "vue"],
            Extensions: [".vue"],
            LanguageConfigurationJson: languageConfigJson));

        if (!string.IsNullOrWhiteSpace(grammarJson))
        {
            _ = CodeEditorLanguages.RegisterTextMateGrammar(new CodeEditorTextMateGrammarRegistration(
                ScopeName: VueScopeName,
                GrammarContent: grammarJson,
                LanguageId: VueLanguageId,
                IsPlist: false));
        }
    }

    private static string? ReadEmbeddedText(string logicalName)
    {
        var assembly = Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream(logicalName);
        if (stream is null)
        {
            return null;
        }

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
