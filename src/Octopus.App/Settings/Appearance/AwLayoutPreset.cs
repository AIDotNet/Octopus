using AwAUI.Svg;
using AwAUI.UI;
using Octopus.Core.Settings;
using K = Octopus.App.Localization.AppLangResourceKind;

namespace Octopus.App.Settings.Appearance;

internal sealed record AwLayoutPreset(string Id, K Title, K Description, SvgDocument Preview)
{
    public static IReadOnlyList<AwLayoutPreset> All { get; } =
    [
        new(WorkbenchLayoutPresets.Split, K.AppearanceLayoutPresetSplit, K.AppearanceLayoutPresetSplitDesc,
            Diagram("M10 2v36 M6 7h.5 M6 12h.5 M6 17h.5 M6 22h.5 M6 33h.5 M14 8h8 M14 13h6 M14 18h8 M14 23h6 M14 28h8", card: true)),
        new(WorkbenchLayoutPresets.Inset, K.AppearanceLayoutPresetInset, K.AppearanceLayoutPresetInsetDesc,
            Diagram("M6 8h15 M6 13h12 M6 18h15 M6 25h15 M10 30h9 M6 34h.5", card: true)),
        new(WorkbenchLayoutPresets.Classic, K.AppearanceLayoutPresetClassic, K.AppearanceLayoutPresetClassicDesc,
            Diagram("M12 2v36 M5 9h3 M5 16h3 M5 23h3 M5 33h3 M27 2v36 M16 9h7 M16 15h6 M16 21h7 M27 10h35")),
        new(WorkbenchLayoutPresets.Codex, K.AppearanceLayoutPresetCodex, K.AppearanceLayoutPresetCodexDesc,
            Diagram("M22 2v36 M6 8h11 M10 13h7 M10 18h6 M6 25h11 M10 30h6 M22 10h40")),
        new(WorkbenchLayoutPresets.Focus, K.AppearanceLayoutPresetFocus, K.AppearanceLayoutPresetFocusDesc,
            Diagram("M2 10h60 M7 6h10 M20 6h8 M11 30h42")),
    ];

    public Svg BuildPreview() => new(Preview) { Class = "octo-layout-preview" };

    private static SvgDocument Diagram(string path, bool card = false)
    {
        var inset = card ? """<rect x="26" y="5" width="33" height="30" rx="3"/><path d="M26 12h33"/>""" : "";
        return SvgDocument.Parse($"""
            <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 40" fill="none" stroke="currentColor" stroke-linecap="round" stroke-width="1.7">
                <rect x="1.5" y="1.5" width="61" height="37" rx="5"/>
                <path d="{path}"/>
                {inset}
            </svg>
            """);
    }
}
