using AwA.Arc;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;
using Octopus.Mobile.Common.Ui;

namespace Octopus.Mobile.Common;

/// <summary>What a <see cref="MobileLoadingView"/> stands in for.</summary>
public enum MobileLoadingVariant
{
    /// <summary>Only the orbiting ring and its caption.</summary>
    Center,

    /// <summary>A question bubble and lines of an answer.</summary>
    Conversation,

    /// <summary>Rows with an icon, a title and a subtitle.</summary>
    List,

    /// <summary>Lines of code with their numbers.</summary>
    Code,
}

/// <summary>What a page shows while its content is on its way: a small orbiting ring, what is loading, and its outline.</summary>
public sealed partial class MobileLoadingView : Component
{
    private static readonly double[] ListTitleWidths = [0.54, 0.40, 0.62, 0.46, 0.58, 0.36];
    private static readonly double[] ListSubWidths = [0.34, 0.28, 0.42, 0.30, 0.38, 0.24];
    private static readonly double[] CodeBarWidths = [0.38, 0.68, 0.52, 0.78, 0.30, 0.64, 0.48, 0.72, 0.42, 0.58];
    private static readonly double[] ConversationLineWidths = [0.46, 0.86, 0.78, 0.62, 0.40];

    public MobileLoadingVariant Variant { get; set; } = MobileLoadingVariant.List;
    public string? Label { get; set; }
    public string? Style { get; set; }
    public string? Name { get; set; }

    protected override Node Build()
    {
        var isCenter = Variant == MobileLoadingVariant.Center;
        var parts = new NodeList
        {
            new OrbitalBadge { Radius = isCenter ? 18 : 14 },
            new Text(Label ?? "") { Class = "m-loading-label" },
        };
        if (!isCenter)
        {
            parts.Add(Variant switch
            {
                MobileLoadingVariant.Conversation => ConversationOutline(),
                MobileLoadingVariant.Code => CodeOutline(),
                _ => ListOutline(),
            });
        }
        return new Div
        {
            Role = Role.Status,
            AriaLabel = Label,
            Children = parts,
        }.With("m-loading " + Variant.ToString().ToLowerInvariant(), null, Name, Style);
    }

    private static Div ListOutline()
    {
        var rows = new NodeList();
        for (var i = 0; i < ListTitleWidths.Length; i++)
        {
            rows.Add(new Div
            {
                Class = "m-loading-row",
                Children =
                [
                    Bone("m-loading-tile", null, i * 0.14),
                    new Div
                    {
                        Class = "m-loading-lines",
                        Children =
                        [
                            Bone("m-loading-title", ListTitleWidths[i], i * 0.14),
                            Bone("m-loading-sub", ListSubWidths[i], i * 0.14),
                        ],
                    },
                ],
            });
        }
        return new Div { Class = "m-loading-list", Children = rows };
    }

    private static Div CodeOutline()
    {
        var rows = new NodeList();
        for (var i = 0; i < CodeBarWidths.Length; i++)
        {
            var indent = (i % 3) switch { 1 => 14, 2 => 28, _ => 0 };
            rows.Add(new Div
            {
                Class = "m-loading-code-row",
                Children =
                [
                    Bone("m-loading-number", null, i * 0.10),
                    new Div
                    {
                        Class = "m-loading-code-line",
                        Style = FormattableString.Invariant($"padding-left: {indent}px;"),
                        Children = [Bone("m-loading-bar", CodeBarWidths[i], i * 0.10)],
                    },
                ],
            });
        }
        return new Div { Class = "m-loading-code", Children = rows };
    }

    private static Div ConversationOutline()
    {
        var parts = new NodeList { Bone("m-loading-bubble", null, 0) };
        for (var i = 0; i < ConversationLineWidths.Length; i++)
        {
            parts.Add(Bone(i == 0 ? "m-loading-line first" : "m-loading-line", ConversationLineWidths[i], 0.18 + i * 0.12));
        }
        return new Div { Class = "m-loading-conversation", Children = parts };
    }

    /// <summary>A pulsing bar; <paramref name="phase"/> (in turns of the pulse) lets the light travel downwards.</summary>
    private static Div Bone(string cls, double? width, double phase) => new()
    {
        Class = "m-pulse " + cls,
        Style = (width is { } part ? FormattableString.Invariant($"width: {part * 100:0.#}%; ") : "")
            + FormattableString.Invariant($"animation-delay: {(phase - 1) * 1.15:0.###}s;"),
    };
}

/// <summary>A ring with an arc running around it and a breathing dot in the middle, in the accent color.</summary>
internal sealed partial class OrbitalBadge() : PaintedView(TimeSpan.FromMilliseconds(50))
{
    private const double TurnSeconds = 1.15;
    private static readonly Stroke TrackStroke = new(2.2f);
    private static readonly Stroke ArcStroke = new(2.4f, StrokeCap.Round);

    public float Radius { get; init; } = 14;

    protected override Node Build()
    {
        var side = Radius * 2 + 20;
        Style = FormattableString.Invariant($"width: {side}px; height: {side}px;");
        return base.Build();
    }

    protected override void Paint(DrawingContext drawing, float width, float height)
    {
        var accent = ArcThemeManager.PeekTokens().Accent;
        var center = new Point(width / 2, height / 2);
        var phase = IsStill ? 0.25 : Elapsed / TurnSeconds % 1;
        var breathe = 0.5 + 0.5 * Math.Sin(phase * Math.Tau);

        drawing.FillCircle(center, (float)(Radius + 4 + breathe * 4), Oklch.WithAlpha(accent, (22 + 26 * (1 - breathe)) / 255));
        var ring = new Rect(center.X - Radius, center.Y - Radius, Radius * 2, Radius * 2);
        drawing.StrokeRoundRect(new RoundRect(ring, Radius), Oklch.WithAlpha(accent, 46 / 255.0), TrackStroke);
        var arc = new PathBuilder().AddArc(center, Radius, Radius, (float)(phase * Math.Tau), (float)(Math.PI * 0.62)).ToPath();
        drawing.StrokePath(arc, accent, ArcStroke);
        drawing.FillCircle(center, (float)(2.6 + breathe * 1.1), Oklch.WithAlpha(accent, (170 + 85 * breathe) / 255));
    }
}
