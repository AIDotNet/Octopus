using AwAUI.Platform;

namespace Octopus.App.AgentGui;

internal enum AwPromptTocCommand
{
    None,
    Toggle,
    Previous,
    Next,
}

/// <summary>
/// Keys of the prompt TOC. Option types characters on macOS (Option+O is "ø") and moves the caret by paragraph, so
/// the Mac bindings add Command. Elsewhere plain Alt is free, while Ctrl+Alt would collide with AltGr.
/// </summary>
internal static class AwPromptTocShortcuts
{
    public static AwPromptTocCommand Resolve(PhysicalKey physicalKey, string? key, KeyModifiers modifiers, bool useMacConventions)
    {
        const KeyModifiers relevant = KeyModifiers.Shift | KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta | KeyModifiers.AltGraph;
        var expected = useMacConventions ? KeyModifiers.Alt | KeyModifiers.Meta : KeyModifiers.Alt;
        if ((modifiers & relevant) != expected)
        {
            return AwPromptTocCommand.None;
        }

        if (physicalKey == PhysicalKey.KeyO || string.Equals(key, "o", StringComparison.OrdinalIgnoreCase))
        {
            return AwPromptTocCommand.Toggle;
        }

        if (physicalKey == PhysicalKey.ArrowUp || string.Equals(key, "ArrowUp", StringComparison.Ordinal))
        {
            return AwPromptTocCommand.Previous;
        }

        return physicalKey == PhysicalKey.ArrowDown || string.Equals(key, "ArrowDown", StringComparison.Ordinal)
            ? AwPromptTocCommand.Next
            : AwPromptTocCommand.None;
    }

    /// <summary>The gesture as the shortcuts page writes it, for example <c>Alt+O</c>.</summary>
    public static string Gesture(string key, bool useMacConventions) => useMacConventions ? $"Mod+Alt+{key}" : $"Alt+{key}";
}
