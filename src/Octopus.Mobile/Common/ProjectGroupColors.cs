using Octopus.Mobile.Common.Ui;

namespace Octopus.Mobile.Common;

/// <summary>The color of a project group folder; one without a valid color gets the brand accent.</summary>
internal static class ProjectGroupColors
{
    private static readonly UiColor Fallback = UiColor.Parse("#5B5BD6");

    public static UiColor Parse(string? hex) => UiColor.TryParse(hex, out var parsed) ? parsed : Fallback;
}
