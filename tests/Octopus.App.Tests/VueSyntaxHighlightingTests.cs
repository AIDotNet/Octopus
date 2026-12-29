using AwA.Arc;
using AwAUI;
using Octopus.App.AgentGui;
using Octopus.App.Files;
using Octopus.App.Files.Live;
using StreamMark.Core.Highlighting;
using Xunit;

namespace Octopus.App.Tests;

public sealed class VueSyntaxHighlightingTests
{
    private const string SampleVueSfc = """
        <template>
          <!-- Vue SFC header -->
          <section class="card" v-if="isVisible">
            <UserCard :title="formatTitle(count)" @click.prevent="increment(1)">
              <template #header>
                <h2>{{ title }} ({{ count + 1 }})</h2>
              </template>
              <li v-for="item in items" :key="item.id">{{ item.label }}</li>
            </UserCard>
          </section>
        </template>

        <script setup lang="ts">
        import { computed, ref } from 'vue';

        // Reactive counter state
        interface CardProps {
          title: string;
        }

        const props = defineProps<CardProps>();
        const count = ref<number>(0);
        const label = computed(() => `${props.title}: ${count.value}`);

        function increment(step: number): void {
          count.value += step;
        }
        </script>

        <style lang="scss" scoped>
        $accent: #42b883;

        /* Scoped component styles */
        .card {
          width: 100%;
          padding: 12px;
          color: v-bind(accentColor);

          a:hover {
            color: $accent;
          }

          :deep(.badge) {
            font-weight: 600;
          }
        }

        @media (min-width: 768px) {
          .card {
            gap: 16px;
          }
        }
        </style>
        """;

    [Fact]
    public void File_kinds_map_vue_and_frontend_sfc_extensions()
    {
        Assert.Equal("vue", AwFileKinds.LanguageIdFor("App.vue"));
        Assert.Equal("vue", AwFileKinds.LanguageIdFor("/repo/src/components/CARD.VUE"));
        Assert.Equal("html", AwFileKinds.LanguageIdFor("Widget.svelte"));
        Assert.Equal("html", AwFileKinds.LanguageIdFor("Index.astro"));

        using var bridge = new AwLspHostBridge();
        var vueSpecs = bridge.FindSpecsForLanguage("vue");
        Assert.Contains(vueSpecs, static s => s.Id == "vue-language-server");
    }

    [Fact]
    public void Code_editor_highlights_all_vue_sfc_sections_and_nested_templates()
    {
        using var session = AwTestApp.Fresh();
        using var state = new AwFileTabState(AwFileLocation.Of("/repo/src/App.vue", "/repo"));
        state.LoadCleanText(SampleVueSfc);

        Assert.Equal("vue", state.LanguageId);

        var fileView = new AwFileTabView { State = state };
        using var mounted = session.MountNode(fileView, new Size(960, 720));
        session.PumpFrames(2);

        Assert.True(CodeEditorLanguages.HasCustomRegistration("vue"));
        var editor = fileView.ActiveCodeEditor;
        Assert.NotNull(editor);

        var lines = SampleVueSfc.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        int LineOf(string marker)
        {
            var idx = Array.FindIndex(lines, l => l.Contains(marker, StringComparison.Ordinal));
            Assert.True(idx >= 0, $"Marker not found: {marker}");
            return idx + 1;
        }

        CodeEditorTokenSpan FindToken(int lineNumber, string substring)
        {
            var lineText = lines[lineNumber - 1];
            var offset = lineText.IndexOf(substring, StringComparison.Ordinal);
            Assert.True(offset >= 0, $"Substring '{substring}' not found on line {lineNumber}: {lineText}");
            var spans = editor.GetLineTokenSpans(lineNumber, forceTokenization: true);
            foreach (var span in spans)
            {
                if (span.StartOffset <= offset && span.EndOffset > offset)
                {
                    return span;
                }
            }

            Assert.Fail($"No token span covered '{substring}' (offset {offset}) on line {lineNumber}: {lineText}");
            return default;
        }

        // <template> section: tags, comments, directives, component names, mustache interpolation, nested <template #header>
        var templateOpenLine = LineOf("<template>");
        var commentLine = LineOf("<!-- Vue SFC header -->");
        var sectionLine = LineOf("<section class=\"card\" v-if=\"isVisible\">");
        var componentLine = LineOf("<UserCard :title=");
        var nestedTemplateLine = LineOf("<template #header>");
        var mustacheLine = LineOf("<h2>{{ title }}");
        var vForLine = LineOf("v-for=\"item in items\"");

        var templateTagSpan = FindToken(templateOpenLine, "template");
        var htmlCommentSpan = FindToken(commentLine, "Vue SFC header");
        var directiveVIfSpan = FindToken(sectionLine, "v-if");
        var classAttrValueSpan = FindToken(sectionLine, "card");
        var componentTagSpan = FindToken(componentLine, "UserCard");
        var eventModifierSpan = FindToken(componentLine, ".prevent");
        var slotShorthandSpan = FindToken(nestedTemplateLine, "#");
        var mustacheDelimiterSpan = FindToken(mustacheLine, "{{");
        var vForInKeywordSpan = FindToken(vForLine, "in");

        Assert.False(templateTagSpan.IsDefaultForeground);
        Assert.False(htmlCommentSpan.IsDefaultForeground);
        Assert.False(directiveVIfSpan.IsDefaultForeground);
        Assert.False(classAttrValueSpan.IsDefaultForeground);
        Assert.False(componentTagSpan.IsDefaultForeground);
        Assert.False(eventModifierSpan.IsDefaultForeground);
        Assert.False(slotShorthandSpan.IsDefaultForeground);
        Assert.False(mustacheDelimiterSpan.IsDefaultForeground);
        Assert.False(vForInKeywordSpan.IsDefaultForeground);
        Assert.NotEqual(htmlCommentSpan.Foreground, templateTagSpan.Foreground);
        Assert.NotEqual(directiveVIfSpan.Foreground, classAttrValueSpan.Foreground);
        Assert.NotEqual(componentTagSpan.Foreground, templateTagSpan.Foreground);

        // <script setup lang="ts"> section: keywords, strings, comments, TS types, Vue macros, functions
        var importLine = LineOf("import { computed, ref } from 'vue';");
        var tsCommentLine = LineOf("// Reactive counter state");
        var interfaceLine = LineOf("interface CardProps");
        var definePropsLine = LineOf("defineProps<CardProps>()");
        var refLine = LineOf("const count = ref<number>(0);");
        var funcLine = LineOf("function increment(step: number): void");

        var importKeywordSpan = FindToken(importLine, "import");
        var vueStringSpan = FindToken(importLine, "'vue'");
        var tsCommentSpan = FindToken(tsCommentLine, "Reactive counter");
        var interfaceKeywordSpan = FindToken(interfaceLine, "interface");
        var cardPropsTypeSpan = FindToken(interfaceLine, "CardProps");
        var definePropsMacroSpan = FindToken(definePropsLine, "defineProps");
        var numberTypeSpan = FindToken(refLine, "number");
        var zeroLiteralSpan = FindToken(refLine, "0");
        var incrementFnSpan = FindToken(funcLine, "increment");

        Assert.False(importKeywordSpan.IsDefaultForeground);
        Assert.False(vueStringSpan.IsDefaultForeground);
        Assert.False(tsCommentSpan.IsDefaultForeground);
        Assert.False(interfaceKeywordSpan.IsDefaultForeground);
        Assert.False(cardPropsTypeSpan.IsDefaultForeground);
        Assert.False(definePropsMacroSpan.IsDefaultForeground);
        Assert.False(numberTypeSpan.IsDefaultForeground);
        Assert.False(zeroLiteralSpan.IsDefaultForeground);
        Assert.False(incrementFnSpan.IsDefaultForeground);
        Assert.NotEqual(importKeywordSpan.Foreground, vueStringSpan.Foreground);
        Assert.NotEqual(interfaceKeywordSpan.Foreground, cardPropsTypeSpan.Foreground);
        Assert.NotEqual(tsCommentSpan.Foreground, definePropsMacroSpan.Foreground);

        // <style lang="scss" scoped> section: SCSS vars, comments, properties, units, nested pseudo-class, :deep, v-bind, @media
        var scssVarLine = LineOf("$accent: #42b883;");
        var cssCommentLine = LineOf("/* Scoped component styles */");
        var percentLine = LineOf("width: 100%;");
        var vBindLine = LineOf("color: v-bind(accentColor);");
        var nestedHoverLine = LineOf("a:hover {");
        var nestedHoverPropLine = LineOf("color: $accent;");
        var deepLine = LineOf(":deep(.badge)");
        var mediaLine = LineOf("@media (min-width: 768px)");

        var scssVarDeclSpan = FindToken(scssVarLine, "$accent");
        var cssCommentSpan = FindToken(cssCommentLine, "Scoped component");
        var widthPropSpan = FindToken(percentLine, "width");
        var percentUnitSpan = FindToken(percentLine, "%");
        var vBindFnSpan = FindToken(vBindLine, "v-bind");
        var hoverPseudoSpan = FindToken(nestedHoverLine, ":hover");
        var nestedColorPropSpan = FindToken(nestedHoverPropLine, "color");
        var deepSelectorSpan = FindToken(deepLine, ":deep");
        var mediaAtRuleSpan = FindToken(mediaLine, "@media");

        Assert.False(scssVarDeclSpan.IsDefaultForeground);
        Assert.False(cssCommentSpan.IsDefaultForeground);
        Assert.False(widthPropSpan.IsDefaultForeground);
        Assert.False(percentUnitSpan.IsDefaultForeground);
        Assert.False(vBindFnSpan.IsDefaultForeground);
        Assert.False(hoverPseudoSpan.IsDefaultForeground);
        Assert.False(nestedColorPropSpan.IsDefaultForeground);
        Assert.False(deepSelectorSpan.IsDefaultForeground);
        Assert.False(mediaAtRuleSpan.IsDefaultForeground);
        Assert.NotEqual(widthPropSpan.Foreground, percentUnitSpan.Foreground);
        Assert.NotEqual(cssCommentSpan.Foreground, mediaAtRuleSpan.Foreground);
    }

    [Fact]
    public void Diff_tab_and_markdown_code_blocks_support_vue_highlighting()
    {
        using var session = AwTestApp.Fresh();
        using var diffState = new AwDiffTabState(
            AwFileLocation.Of("/repo/src/App.vue", "/repo"),
            "<template><div>old</div></template>",
            "<template><div v-if=\"ok\">{{ message }}</div></template>");

        Assert.Equal("vue", diffState.LanguageId);

        var diffView = new AwDiffTabView { State = diffState };
        using var mounted = session.MountNode(diffView, new Size(960, 600));
        session.PumpFrames(2);
        Assert.NotNull(diffView.ActiveDiffEditor);

        // Creating Markdown services enables Monarch highlighting so fenced ```vue blocks are tokenized.
        _ = AwMarkdownServicesFactory.Create();
        Assert.True(ArcHighlighting.IsEnabled);
        Assert.True(MarkdownCodeHighlighter.Shared.SupportsLanguage("vue"));

        using var highlightSession = MarkdownCodeHighlighter.Shared.CreateSession("vue", HighlightThemeKind.Dark);
        var lineTokens = highlightSession.Update("<template><div class=\"box\">hello</div></template>");
        Assert.Single(lineTokens);
        Assert.NotEmpty(lineTokens[0]);
    }
}
