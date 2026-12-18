using AwA.Arc;
using AwAUI.Svg;
using Octopus.App.AwAUI.Composition;
using Octopus.App.Localization;
using Octopus.Core.Settings;
using StreamMark.AwAUI;
using StreamMark.AwAUI.Extensions;
using StreamMark.AwAUI.Rendering;
using StreamMark.Core.Pacing;

namespace Octopus.App.AwAUI.Settings;

/// <summary>
/// Resolves optional store/service parameters passed to Settings pages, falling back to <see cref="AwAppHost"/>
/// only when the host container has already been initialized (never bootstrapping disk stores in isolated unit tests).
/// </summary>
public static class AwSettingsServices
{
    public static T? Resolve<T>(T? explicitInstance) where T : class =>
        explicitInstance ?? (AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<T>() : null);
}

/// <summary>
/// Localization helpers for AwAUI Settings views. Always prefers <see cref="AppLangResources.Get(AppLangResourceKind)"/>
/// and falls back to <see cref="AppLangResources.CurrentLanguage"/> bilingual copy for catalog items without a resource key.
/// </summary>
public static class AwSettingsText
{
    public static bool IsChinese =>
        AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

    public static string Get(AppLangResourceKind key) => AppLangResources.Get(key);

    public static string Format(AppLangResourceKind key, params object?[] args) =>
        AppLangResources.Format(key, args);

    public static string Bi(string zh, string en) => IsChinese ? zh : en;
}

/// <summary>Device scope option shown in the Settings target-device switcher.</summary>
public sealed record AwSettingsDeviceOption(
    string Key,
    string Name,
    string Subtitle,
    string BadgeText,
    bool IsLocal,
    bool IsCloud,
    bool IsOnline,
    bool IsConnecting = false)
{
    public const string LocalKey = "local";

    public static string RemoteKey(string hostId) => $"remote:{hostId}";

    public BadgeVariant BadgeVariant => this switch
    {
        { IsLocal: true } => BadgeVariant.Secondary,
        { IsCloud: true, IsOnline: true } => BadgeVariant.Accent,
        { IsOnline: true } => BadgeVariant.Success,
        { IsConnecting: true } => BadgeVariant.Warning,
        _ => BadgeVariant.Outline,
    };
}

/// <summary>One navigation section entry in the Settings sidebar.</summary>
public sealed record AwSettingsNavItem(
    string Key,
    Func<string> TitleFactory,
    SvgDocument Icon,
    bool IsDeviceScoped,
    string Keywords)
{
    public string Title => TitleFactory();
}

/// <summary>One grouped navigation section in the Settings sidebar.</summary>
public sealed record AwSettingsNavGroup(
    string Header,
    bool IsDeviceScoped,
    IReadOnlyList<AwSettingsNavItem> Items);

/// <summary>One clickable search match returned by <see cref="AwSettingsSearchCatalog"/>.</summary>
public sealed record AwSettingsSearchResult(
    string SectionKey,
    string SectionTitle,
    string Title,
    string Description,
    SvgDocument Icon);

/// <summary>Bilingual search catalog covering all Settings Center pages and key options.</summary>
public static class AwSettingsSearchCatalog
{
    public static IReadOnlyList<AwSettingsSearchResult> Search(
        string? query,
        IReadOnlyList<AwSettingsNavItem> sections)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var needle = query.Trim();
        var results = new List<AwSettingsSearchResult>();
        foreach (var section in sections)
        {
            var title = section.Title;
            if (title.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || section.Key.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || section.Keywords.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(new AwSettingsSearchResult(
                    section.Key,
                    title,
                    title,
                    section.Keywords,
                    section.Icon));
            }
        }

        return results;
    }
}

/// <summary>
/// Maps Octopus streaming text reveal settings (<see cref="StreamRevealEffectValues"/> and
/// <see cref="StreamRevealUnitValues"/>) to AwAUI <see cref="StreamRevealOptions"/> and
/// <see cref="StreamPacerOptions"/> for the Appearance three-sentence lighthouse live preview.
/// </summary>
public static class AwStreamRevealHelper
{
    public static MarkdownServices CreatePreviewServices() => new()
    {
        Plugins = [new MarkdownHighlightPlugin()],
        ContextMenu = false,
    };

    public static StreamRevealUnit ParseUnit(string? unitKey) => StreamRevealUnitValues.Normalize(unitKey) switch
    {
        StreamRevealUnitValues.Word => StreamRevealUnit.Word,
        StreamRevealUnitValues.Phrase => StreamRevealUnit.Phrase,
        _ => StreamRevealUnit.Letter,
    };

    public static StreamRevealOptions ResolveRevealOptions(string? effectKey, string? unitKey)
    {
        var unit = ParseUnit(unitKey);
        return StreamRevealEffectValues.Normalize(effectKey) switch
        {
            StreamRevealEffectValues.None => StreamRevealOptions.None,
            StreamRevealEffectValues.SoftEdge => StreamRevealOptions.SoftEdge(unit: unit),
            StreamRevealEffectValues.Decode => StreamRevealOptions.Decode(unit: unit),
            StreamRevealEffectValues.PixelTrail => StreamRevealOptions.PixelTrail(unit: unit),
            StreamRevealEffectValues.BlurIn => StreamRevealOptions.BlurIn(unit: unit),
            StreamRevealEffectValues.Rise => StreamRevealOptions.Rise(unit: unit),
            _ => StreamRevealOptions.DefaultFade with { Unit = unit },
        };
    }

    public static StreamPacerOptions ResolvePacerOptions(string? unitKey)
    {
        var unit = ParseUnit(unitKey);
        return StreamPacerOptions.Default with { Unit = unit };
    }

    public static MarkdownStream CreatePreviewStream(
        MarkdownServices services,
        string? effectKey,
        string? unitKey)
    {
        ArgumentNullException.ThrowIfNull(services);
        var pacing = ResolvePacerOptions(unitKey);
        var reveal = ResolveRevealOptions(effectKey, unitKey);
        var stream = services.CreateStream(pacing, smooth: true);
        stream.RevealOptions = reveal;
        stream.ShowCaret = false;
        return stream;
    }

    public static string ResolveDescription(string? effectKey) => StreamRevealEffectValues.Normalize(effectKey) switch
    {
        StreamRevealEffectValues.None => AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectNoneDesc),
        StreamRevealEffectValues.SoftEdge => AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectSoftEdgeDesc),
        StreamRevealEffectValues.Decode => AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectDecodeDesc),
        StreamRevealEffectValues.PixelTrail => AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectPixelTrailDesc),
        StreamRevealEffectValues.BlurIn => AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectBlurInDesc),
        StreamRevealEffectValues.Rise => AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectRiseDesc),
        _ => AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectFadeDesc),
    };
}
