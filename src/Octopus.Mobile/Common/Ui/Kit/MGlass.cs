using AwA.Arc.Special;
using AwAUI.UI;

namespace Octopus.Mobile.Common.Ui;

/// <summary>
/// A pane of frosted glass that lies still: Arc's glass card without its tilt, as large as its content or its style says.
/// Its children lie on each other in one cell, like those of <c>.p</c>.
/// </summary>
public sealed partial class MGlass : Component
{
    public string? Class { get; set; }
    public string? Style { get; set; }
    public string? Name { get; set; }

    /// <summary>The corner radius; more than half the height makes a capsule.</summary>
    public double Radius { get; set; } = 21;

    /// <summary>The space inside, as in CSS.</summary>
    public string? Padding { get; set; }

    /// <summary>How strong the gloss is that follows a finger.</summary>
    public double Sheen { get; set; }

    public NodeList? Children { get; set; }

    protected override Node Build()
    {
        var content = new Div { Children = KitParts.Copy(Children) }
            .With("p glass-content", null, null, string.IsNullOrEmpty(Padding) ? null : $"padding: {Padding};");
        var pane = new GlassCard
        {
            Class = "glass-pane",
            NoBackdrop = MobileHost.PreferReducedGlassEffects,
            MaxTilt = 0,
            SheenIntensity = Sheen,
            CornerRadius = Radius,
            Children = [content],
        };
        return new Div { Children = [pane] }.With("p glass", Class, Name, Style);
    }
}
