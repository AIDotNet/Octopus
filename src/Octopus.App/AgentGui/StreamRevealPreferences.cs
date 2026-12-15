using Avalonia;
using Octopus.App.Appearance;
using Octopus.Core.Settings;
using StreamMark.Avalonia;
using StreamMark.Avalonia.Extensions;
using StreamMark.Core.Pacing;
using TKCode.Arc.Motion;

namespace Octopus.App.AgentGui;

/// <summary>
/// Maps persisted Octopus streaming reveal settings (<see cref="StreamRevealEffectValues"/> and
/// <see cref="StreamRevealUnitValues"/>) into StreamMark's <see cref="StreamRevealOptions"/> and
/// <see cref="StreamPacerOptions"/>, respecting the active <see cref="ArcMotionLevel"/>.
/// </summary>
public static class StreamRevealPreferences
{
    public static StreamRevealEffect ParseEffect(string? key) => StreamRevealEffectValues.Normalize(key) switch
    {
        StreamRevealEffectValues.None => StreamRevealEffect.None,
        StreamRevealEffectValues.SoftEdge => StreamRevealEffect.SoftEdge,
        StreamRevealEffectValues.Decode => StreamRevealEffect.Decode,
        StreamRevealEffectValues.PixelTrail => StreamRevealEffect.PixelTrail,
        StreamRevealEffectValues.BlurIn => StreamRevealEffect.BlurIn,
        StreamRevealEffectValues.Rise => StreamRevealEffect.Rise,
        _ => StreamRevealEffect.Fade,
    };

    public static RevealUnit ParseUnit(string? key) => StreamRevealUnitValues.Normalize(key) switch
    {
        StreamRevealUnitValues.Word => RevealUnit.Word,
        StreamRevealUnitValues.Phrase => RevealUnit.Phrase,
        _ => RevealUnit.Character,
    };

    public static StreamRevealOptions ResolveRevealOptions(string? effectKey = null, Visual? visual = null)
    {
        var effect = ParseEffect(effectKey ?? ThemeService.CurrentStreamRevealEffect);
        if (effect == StreamRevealEffect.None)
        {
            return StreamRevealOptions.None;
        }

        if (visual is not null)
        {
            var level = ArcMotion.GetEffectiveLevel(visual);
            if (level == ArcMotionLevel.Off)
            {
                return StreamRevealOptions.None;
            }
            if (level == ArcMotionLevel.Reduced)
            {
                return StreamRevealOptions.Default with
                {
                    Effect = StreamRevealEffect.Fade,
                    Duration = ArcMotionPresets.Fast,
                };
            }
        }

        return effect == StreamRevealEffect.Fade
            ? StreamRevealOptions.Default
            : StreamRevealOptions.Default with { Effect = effect };
    }

    public static StreamPacerOptions ResolvePacerOptions(string? unitKey = null)
    {
        var unit = ParseUnit(unitKey ?? ThemeService.CurrentStreamRevealUnit);
        return unit == RevealUnit.Character
            ? StreamPacerOptions.Default
            : StreamPacerOptions.Default with { Unit = unit };
    }

    public static MarkdownStream CreateStream(MarkdownServices services, string? effectKey = null, string? unitKey = null)
    {
        var pacing = ResolvePacerOptions(unitKey);
        var reveal = ResolveRevealOptions(effectKey);
        var stream = services.CreateStream(pacing, smooth: true, reveal);
        stream.ShowCaret = false;
        return stream;
    }
}
