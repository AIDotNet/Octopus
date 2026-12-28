using Octopus.Core.Settings;

namespace Octopus.App.Appearance;

/// <summary>Normalized chat typography overrides for agent conversations (null fields follow defaults/inheritance).</summary>
public sealed record AwAgentChatTypographySpec(string? FontFamily, double? FontSize)
{
    public static AwAgentChatTypographySpec Default { get; } = new(null, null);

    public bool HasCustomFontFamily => !string.IsNullOrWhiteSpace(FontFamily);

    public bool HasCustomFontSize => FontSize is not null;

    public bool IsDefault => !HasCustomFontFamily && !HasCustomFontSize;

    /// <summary>Markdown font size used by Arc Markdown views; defaults to Arc's built-in 14px.</summary>
    public double MarkdownFontSize { get; } = AppearanceSettings.NormalizeFontSize(FontSize) ?? AwUiTypography.DefaultAgentChatFontSize;

    /// <summary>Ordered font families for Arc Markdown views, or null to keep Arc defaults.</summary>
    public IReadOnlyList<string>? MarkdownFontFamilies { get; } = AwUiTypography.BuildAgentChatMarkdownFontFamilies(FontFamily);

    public bool Equals(AwAgentChatTypographySpec? other) =>
        other is not null
        && string.Equals(FontFamily, other.FontFamily, StringComparison.Ordinal)
        && Nullable.Equals(FontSize, other.FontSize);

    public override int GetHashCode() => HashCode.Combine(FontFamily, FontSize);

    public static AwAgentChatTypographySpec From(AppearanceSettings? appearance) =>
        appearance is null
            ? Default
            : new(
                AppearanceSettings.NormalizeFontFamily(appearance.AgentChatFontFamily),
                AppearanceSettings.NormalizeFontSize(appearance.AgentChatFontSize));
}

/// <summary>Process-wide observable snapshot of agent chat typography for live UI updates.</summary>
public static class AwAgentChatTypographyRuntime
{
    private static AwAgentChatTypographySpec s_current = AwAgentChatTypographySpec.Default;

    /// <summary>Current normalized agent chat typography overrides.</summary>
    public static AwAgentChatTypographySpec Current => Volatile.Read(ref s_current);

    /// <summary>Raised when the effective agent chat typography changes.</summary>
    public static event EventHandler? Changed;

    internal static void Apply(AwAgentChatTypographySpec next)
    {
        ArgumentNullException.ThrowIfNull(next);
        var previous = Interlocked.Exchange(ref s_current, next);
        if (!previous.Equals(next))
        {
            Changed?.Invoke(null, EventArgs.Empty);
        }
    }
}
