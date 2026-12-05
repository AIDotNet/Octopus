using Avalonia.Controls;

namespace Octopus.App.AgentGui;

/// <summary>
/// Applies responsive width classes to the Agent GUI composer card and its footer caption so
/// secondary inline hints yield gracefully before toolbar controls wrap or clip on narrow viewports.
/// </summary>
internal static class ComposerLayoutHelper
{
    internal const double InlineHintMinWidth = 740;
    internal const double CompactCapsuleWidth = 360;
    internal const double NarrowFooterWithTelemetryWidth = 400;
    internal const double UltraNarrowFooterWidth = 260;

    public static void Attach(Border composerCard, Grid? footerCaption = null)
    {
        void UpdateCard(double width)
        {
            if (width <= 0 || double.IsNaN(width)) return;
            composerCard.Classes.Set("compactHint", width < InlineHintMinWidth);
            composerCard.Classes.Set("compactCapsule", width < CompactCapsuleWidth);
        }

        composerCard.SizeChanged += (_, e) => UpdateCard(e.NewSize.Width);
        UpdateCard(composerCard.Bounds.Width);

        if (footerCaption is null) return;

        void UpdateFooter(double width)
        {
            if (width <= 0 || double.IsNaN(width)) return;
            footerCaption.Classes.Set("narrow", width < NarrowFooterWithTelemetryWidth);
            footerCaption.Classes.Set("ultraNarrow", width < UltraNarrowFooterWidth);
        }

        footerCaption.SizeChanged += (_, e) => UpdateFooter(e.NewSize.Width);
        UpdateFooter(footerCaption.Bounds.Width);
    }
}
