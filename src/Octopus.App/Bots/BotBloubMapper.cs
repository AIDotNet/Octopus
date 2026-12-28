using AwA.Bloub;
using Octopus.Core.Bots;

namespace Octopus.App.Bots;

/// <summary>Shared mapper from UI-free <see cref="BotAvatarSpec"/> tokens onto <c>AwA.Bloub</c> primitives for Desktop and Mobile.</summary>
public static class BotBloubMapper
{
    private static readonly BloubActionId[] InteractiveGestures =
    [
        BloubActionId.Wink,
        BloubActionId.Nod,
        BloubActionId.Hop,
        BloubActionId.Laugh,
        BloubActionId.Tilt,
    ];

    public static BloubShapeId ToShape(string? key) => (key ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "circle" => BloubShapeId.Circle,
        "triangle" => BloubShapeId.Triangle,
        "diamond" => BloubShapeId.Diamond,
        "squircle" => BloubShapeId.Squircle,
        "capsule" => BloubShapeId.Capsule,
        "hexagon" => BloubShapeId.Hexagon,
        "pebble" => BloubShapeId.Pebble,
        "cloud" => BloubShapeId.Cloud,
        "droplet" => BloubShapeId.Droplet,
        "ghost" => BloubShapeId.Ghost,
        "spark" => BloubShapeId.Spark,
        "pentagon" => BloubShapeId.Pentagon,
        "flower" => BloubShapeId.Flower,
        _ => BloubShapeId.Octopus,
    };

    public static MaterialValue ToMaterial(string? key, bool allowBrush = false) => (key ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "plush" => BloubMaterials.Plush(brush: allowBrush),
        "sticker" => BloubMaterialId.Sticker,
        "matrix" => BloubMaterialId.Matrix,
        _ => BloubMaterialId.Flat,
    };

    public static BloubExpressionId ToExpression(string? key) => (key ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "focus" => BloubExpressionId.Focus,
        "curious" => BloubExpressionId.Curious,
        "unsure" => BloubExpressionId.Unsure,
        "smile" => BloubExpressionId.Smile,
        "surprise" => BloubExpressionId.Surprise,
        "concern" => BloubExpressionId.Concern,
        "firm" => BloubExpressionId.Firm,
        "drowsy" => BloubExpressionId.Drowsy,
        _ => BloubExpressionId.Natural,
    };

    public static ColorValue ToColor(BotAvatarSpec spec)
    {
        if (!string.IsNullOrWhiteSpace(spec.ColorKey))
        {
            return spec.ColorKey.ToLowerInvariant() switch
            {
                "ink" => BloubColorId.Ink,
                "brown" => BloubColorId.Brown,
                "red" => BloubColorId.Red,
                "orange" => BloubColorId.Orange,
                "amber" => BloubColorId.Amber,
                "green" => BloubColorId.Green,
                "turquoise" => BloubColorId.Turquoise,
                "blue" => BloubColorId.Blue,
                "purple" => BloubColorId.Purple,
                "pink" => BloubColorId.Pink,
                "gray" => BloubColorId.Gray,
                _ => new ColorValue(spec.ColorHex),
            };
        }

        return new ColorValue(spec.ColorHex);
    }

    public static BloubStateId ToState(string? status) => (status ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "paused" => BloubStateId.Sleep,
        "running" or "working" => BloubStateId.Work,
        "needsyou" or "needs_you" or "waiting" => BloubStateId.Listen,
        "thinking" => BloubStateId.Think,
        "speaking" => BloubStateId.Speak,
        _ => BloubStateId.Idle,
    };

    public static BloubActionId NextGesture(int step) =>
        InteractiveGestures[Math.Abs(step) % InteractiveGestures.Length];
}
