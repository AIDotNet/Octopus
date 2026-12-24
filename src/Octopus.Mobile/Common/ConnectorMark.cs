using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Common.Icons;
using Octopus.Mobile.Common.Ui;

namespace Octopus.Mobile.Common;

/// <summary>A connected service's mark on a quiet tile, or its letters on its color where there is no mark.</summary>
public sealed partial class ConnectorMark : Component
{
    public string? AppId { get; set; }
    public double Size { get; set; } = 36;
    public double CornerRadius { get; set; } = 10;
    public double IconPadding { get; set; } = 7;
    public UiBrush? FallbackBrush { get; set; }
    public string? FallbackText { get; set; }
    public string? Style { get; set; }

    protected override Node Build()
    {
        var tokens = ArcThemeManager.Tokens;
        return new Div
        {
            Class = "mark",
            Style = Style ?? "",
            Children =
            [
                new ConnectorIconView
                {
                    AppId = AppId,
                    Size = Size,
                    CornerRadius = CornerRadius,
                    IconPadding = IconPadding,
                    TileBackground = tokens.SurfaceMuted,
                    TileBorderColor = tokens.Border,
                    FallbackText = FallbackText,
                    FallbackColor = FallbackBrush is null ? null : AwAUI.Color.FromRgba(
                        FallbackBrush.Color.R, FallbackBrush.Color.G, FallbackBrush.Color.B, FallbackBrush.Color.A),
                },
            ],
        };
    }
}
