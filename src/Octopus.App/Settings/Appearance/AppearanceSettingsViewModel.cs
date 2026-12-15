using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.AgentGui;
using Octopus.App.Appearance;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.Core.Settings;
using StreamMark.Avalonia;
using TKCode.Arc;
using TKCode.Arc.Localization;

namespace Octopus.App.Settings.Appearance;

/// <summary>
/// The appearance page: theme, accent, interface layout style (compact vs. comfortable), and interface typography
/// (custom local font family and base font size 8–24).
/// </summary>
public sealed partial class AppearanceSettingsViewModel : ObservableObject, IDisposable
{
    private readonly ThemeService _themeService;
    private readonly IReadOnlyList<string> _installedFonts;
    private string? _lastOptionsFont;
    private bool _syncingTypography;
    private bool _syncingStreamReveal;
    private bool _previewActive;
    private DispatcherTimer? _previewTimer;
    private string _previewSample = "";
    private int _previewOffset;
    private int _previewChunkSize = 1;

    [ObservableProperty]
    private string _theme;

    [ObservableProperty]
    private string _density;

    [ObservableProperty]
    private IReadOnlyList<SearchableSelectOption> _fontOptions = [];

    [ObservableProperty]
    private string _selectedFontFamily = "";

    [ObservableProperty]
    private bool _hasCustomFontFamily;

    [ObservableProperty]
    private decimal _fontSize;

    [ObservableProperty]
    private double _fontSizeSlider;

    [ObservableProperty]
    private bool _hasCustomFontSize;

    [ObservableProperty]
    private IReadOnlyList<SelectOption> _streamRevealEffectOptions = [];

    [ObservableProperty]
    private string _streamRevealEffect;

    [ObservableProperty]
    private string _streamRevealUnit;

    [ObservableProperty]
    private string _streamRevealEffectDescription = "";

    [ObservableProperty]
    private MarkdownStream? _streamRevealPreviewStream;

    public AppearanceSettingsViewModel(
        ThemeService? themeService = null,
        ISystemFontCatalog? fontCatalog = null,
        Shell.LayoutCustomizerViewModel? layoutCustomizer = null)
    {
        LayoutCustomizer = layoutCustomizer;
        _themeService = themeService ?? AppHost.Get<ThemeService>();
        var catalog = fontCatalog ?? AppHost.Get<ISystemFontCatalog>();
        _installedFonts = catalog.GetInstalledFontFamilies();
        _theme = ThemeService.Format(ArcTheme.State.Appearance);
        _density = _themeService.Density;
        _streamRevealEffect = _themeService.StreamRevealEffect;
        _streamRevealUnit = _themeService.StreamRevealUnit;
        Accents = [.. Enum.GetValues<ArcAccentPreset>().Select(p => new AccentChoiceViewModel(p))];
        UpdateAccentSelection();
        SyncTypographyFromService();
        RebuildStreamRevealOptions();
        ArcTheme.Manager.StateChanged += OnArcThemeChanged;
        _themeService.DensityChanged += OnDensityServiceChanged;
        _themeService.TypographyChanged += OnTypographyServiceChanged;
        _themeService.StreamRevealChanged += OnStreamRevealServiceChanged;
        ArcLanguage.Changed += OnLanguageChanged;
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e) =>
        UiContext.Run(() =>
        {
            foreach (var accent in Accents)
            {
                accent.RefreshName();
            }
            RebuildFontOptions();
            RebuildStreamRevealOptions();
            if (_previewActive)
            {
                StartPreviewPlayback();
            }
        });

    public IReadOnlyList<AccentChoiceViewModel> Accents { get; }

    /// <summary>The workbench layout customizer embedded at the bottom of this page; null in tests that build the page by hand.</summary>
    public Shell.LayoutCustomizerViewModel? LayoutCustomizer { get; }

    public bool HasLayoutCustomizer => LayoutCustomizer is not null;

    partial void OnThemeChanged(string value)
    {
        var appearance = ThemeService.Parse(value);
        if (appearance != ArcTheme.State.Appearance)
        {
            ArcTheme.Apply(t => t.Appearance(appearance));
        }
    }

    partial void OnDensityChanged(string value)
    {
        var normalized = UiDensityMetrics.Normalize(value);
        if (normalized != value)
        {
            Density = normalized;
            return;
        }
        if (normalized != _themeService.Density)
        {
            _themeService.SetDensity(normalized);
        }
    }

    partial void OnSelectedFontFamilyChanged(string value)
    {
        if (_syncingTypography)
        {
            return;
        }
        var normalized = AppearanceSettings.NormalizeFontFamily(value);
        _themeService.SetFontFamily(normalized);
        SyncTypographyFromService();
    }

    partial void OnFontSizeChanged(decimal value)
    {
        if (_syncingTypography)
        {
            return;
        }
        var clamped = AppearanceSettings.NormalizeFontSize((double)value)!.Value;
        if (!_themeService.FontSize.HasValue && Math.Abs(clamped - _themeService.EffectiveFontSize) < 0.01)
        {
            return;
        }
        _themeService.SetFontSize(clamped);
        SyncTypographyFromService();
    }

    partial void OnFontSizeSliderChanged(double value)
    {
        if (_syncingTypography || !double.IsFinite(value))
        {
            return;
        }
        var clamped = AppearanceSettings.NormalizeFontSize(value)!.Value;
        var stepped = AppearanceSettings.NormalizeFontSize(Math.Round(clamped, 0, MidpointRounding.AwayFromZero))!.Value;
        if (_themeService.FontSize == stepped)
        {
            return;
        }
        if (!_themeService.FontSize.HasValue && Math.Abs(clamped - _themeService.EffectiveFontSize) < 0.05)
        {
            return;
        }
        _themeService.SetFontSize(stepped);
        SyncTypographyFromService();
    }

    [RelayCommand]
    private void SelectAccent(AccentChoiceViewModel? choice)
    {
        if (choice is not null)
        {
            ArcTheme.Apply(t => t.Accent(choice.Preset));
        }
    }

    [RelayCommand]
    private void ResetFontFamily()
    {
        _themeService.SetFontFamily(null);
        SyncTypographyFromService();
    }

    [RelayCommand]
    private void ResetFontSize()
    {
        _themeService.SetFontSize(null);
        SyncTypographyFromService();
    }

    [RelayCommand]
    private void ReplayStreamPreview() => StartPreviewPlayback();

    partial void OnStreamRevealEffectChanged(string value)
    {
        if (_syncingStreamReveal)
        {
            return;
        }
        var normalized = StreamRevealEffectValues.Normalize(value);
        if (normalized != value)
        {
            StreamRevealEffect = normalized;
            return;
        }
        StreamRevealEffectDescription = ResolveStreamRevealDescription(normalized);
        if (!string.Equals(normalized, _themeService.StreamRevealEffect, StringComparison.Ordinal))
        {
            _themeService.SetStreamRevealEffect(normalized);
        }
        if (_previewActive)
        {
            StartPreviewPlayback();
        }
    }

    partial void OnStreamRevealUnitChanged(string value)
    {
        if (_syncingStreamReveal)
        {
            return;
        }
        var normalized = StreamRevealUnitValues.Normalize(value);
        if (normalized != value)
        {
            StreamRevealUnit = normalized;
            return;
        }
        if (!string.Equals(normalized, _themeService.StreamRevealUnit, StringComparison.Ordinal))
        {
            _themeService.SetStreamRevealUnit(normalized);
        }
        if (_previewActive)
        {
            StartPreviewPlayback();
        }
    }

    internal void SetPreviewActive(bool active)
    {
        if (_previewActive == active)
        {
            return;
        }
        _previewActive = active;
        if (active)
        {
            StartPreviewPlayback();
        }
        else
        {
            StopPreviewPlayback();
        }
    }

    private void StartPreviewPlayback()
    {
        StopPreviewPlayback();
        _previewSample = AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealSampleText);
        _previewOffset = 0;
        var stream = StreamRevealPreferences.CreateStream(
            AgentMarkdownLinks.DefaultServices,
            StreamRevealEffect,
            StreamRevealUnit);
        StreamRevealPreviewStream = stream;

        if (string.IsNullOrEmpty(_previewSample))
        {
            stream.Complete();
            return;
        }

        // Keep total preview playback around ~2 seconds for both CJK (~36 ch/s) and Latin (~110 ch/s)
        // so every entrance effect and granularity (letter / word / phrase) unfolds clearly across wrapped lines.
        var isCjkSample = ContainsCjk(_previewSample);
        var intervalMs = isCjkSample ? 28 : 27;
        _previewChunkSize = isCjkSample ? 1 : 3;
        _previewTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(intervalMs), DispatcherPriority.Normal, OnPreviewTick);
        _previewTimer.Start();
        OnPreviewTick(null, EventArgs.Empty);
    }

    private void OnPreviewTick(object? sender, EventArgs e)
    {
        var stream = StreamRevealPreviewStream;
        if (stream is null || _previewOffset >= _previewSample.Length)
        {
            StopPreviewPlayback();
            stream?.Complete();
            return;
        }
        var next = Math.Min(_previewSample.Length, _previewOffset + _previewChunkSize);
        if (next < _previewSample.Length && char.IsHighSurrogate(_previewSample[next - 1]))
        {
            next++;
        }
        stream.Push(_previewSample[_previewOffset..next]);
        _previewOffset = next;
        if (_previewOffset >= _previewSample.Length)
        {
            StopPreviewPlayback();
            stream.Complete();
        }
    }

    private static bool ContainsCjk(string text)
    {
        foreach (var ch in text)
        {
            if (ch >= 0x2E80)
            {
                return true;
            }
        }
        return false;
    }

    private void StopPreviewPlayback()
    {
        if (_previewTimer is not null)
        {
            _previewTimer.Stop();
            _previewTimer.Tick -= OnPreviewTick;
            _previewTimer = null;
        }
    }

    private void OnStreamRevealServiceChanged(object? sender, EventArgs e)
    {
        _syncingStreamReveal = true;
        try
        {
            StreamRevealEffect = _themeService.StreamRevealEffect;
            StreamRevealUnit = _themeService.StreamRevealUnit;
            StreamRevealEffectDescription = ResolveStreamRevealDescription(StreamRevealEffect);
        }
        finally
        {
            _syncingStreamReveal = false;
        }
    }

    private void RebuildStreamRevealOptions()
    {
        _syncingStreamReveal = true;
        try
        {
            StreamRevealEffectOptions =
            [
                new SelectOption(StreamRevealEffectValues.Fade, AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectFade)),
                new SelectOption(StreamRevealEffectValues.SoftEdge, AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectSoftEdge)),
                new SelectOption(StreamRevealEffectValues.Decode, AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectDecode)),
                new SelectOption(StreamRevealEffectValues.PixelTrail, AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectPixelTrail)),
                new SelectOption(StreamRevealEffectValues.BlurIn, AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectBlurIn)),
                new SelectOption(StreamRevealEffectValues.Rise, AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectRise)),
                new SelectOption(StreamRevealEffectValues.None, AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectNone)),
            ];
            StreamRevealEffect = _themeService.StreamRevealEffect;
            StreamRevealUnit = _themeService.StreamRevealUnit;
            StreamRevealEffectDescription = ResolveStreamRevealDescription(StreamRevealEffect);
        }
        finally
        {
            _syncingStreamReveal = false;
        }
    }

    private static string ResolveStreamRevealDescription(string effectKey) => StreamRevealEffectValues.Normalize(effectKey) switch
    {
        StreamRevealEffectValues.None => AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectNoneDesc),
        StreamRevealEffectValues.SoftEdge => AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectSoftEdgeDesc),
        StreamRevealEffectValues.Decode => AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectDecodeDesc),
        StreamRevealEffectValues.PixelTrail => AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectPixelTrailDesc),
        StreamRevealEffectValues.BlurIn => AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectBlurInDesc),
        StreamRevealEffectValues.Rise => AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectRiseDesc),
        _ => AppLangResources.Get(AppLangResourceKind.SettingsStreamRevealEffectFadeDesc),
    };

    private void OnArcThemeChanged(object? sender, ArcThemeChangedEventArgs e)
    {
        Theme = ThemeService.Format(e.NewState.Appearance);
        UpdateAccentSelection();
    }

    private void OnDensityServiceChanged(object? sender, UiDensityMetrics metrics)
    {
        Density = metrics.Key;
        SyncTypographyFromService();
    }

    private void OnTypographyServiceChanged(object? sender, UiTypographySpec typography) =>
        SyncTypographyFromService();

    private void SyncTypographyFromService()
    {
        _syncingTypography = true;
        try
        {
            var savedFont = _themeService.FontFamily;
            var savedSize = _themeService.FontSize;
            var effectiveSize = _themeService.EffectiveFontSize;

            if (FontOptions.Count == 0 || !string.Equals(_lastOptionsFont, savedFont, StringComparison.Ordinal))
            {
                RebuildFontOptionsCore(savedFont);
            }
            SelectedFontFamily = CanonicalizeSelectedFont(savedFont);
            HasCustomFontFamily = savedFont is not null;
            FontSize = (decimal)effectiveSize;
            FontSizeSlider = effectiveSize;
            HasCustomFontSize = savedSize is not null;
        }
        finally
        {
            _syncingTypography = false;
        }
    }

    private void RebuildFontOptions()
    {
        _syncingTypography = true;
        try
        {
            var savedFont = _themeService.FontFamily;
            RebuildFontOptionsCore(savedFont);
            SelectedFontFamily = CanonicalizeSelectedFont(savedFont);
        }
        finally
        {
            _syncingTypography = false;
        }
    }

    private void RebuildFontOptionsCore(string? savedFont)
    {
        var defaultLabel = AppLangResources.Get(AppLangResourceKind.SettingsUiFontThemeDefault);
        var options = new List<SearchableSelectOption>(_installedFonts.Count + 2)
        {
            new("", defaultLabel, Keywords: "default theme auto 默认 主题 跟随主题"),
        };

        var savedIsInstalled = savedFont is null
            || _installedFonts.Any(f => string.Equals(f, savedFont, StringComparison.OrdinalIgnoreCase));
        if (savedFont is not null && !savedIsInstalled)
        {
            options.Add(new SearchableSelectOption(
                savedFont,
                savedFont,
                Subtitle: AppLangResources.Get(AppLangResourceKind.SettingsUiFontUnavailable)));
        }

        foreach (var font in _installedFonts)
        {
            options.Add(new SearchableSelectOption(font, font));
        }
        _lastOptionsFont = savedFont;
        FontOptions = options;
    }

    private string CanonicalizeSelectedFont(string? savedFont)
    {
        if (savedFont is null) return "";
        foreach (var installed in _installedFonts)
        {
            if (string.Equals(installed, savedFont, StringComparison.OrdinalIgnoreCase))
            {
                return installed;
            }
        }
        return savedFont;
    }

    private void UpdateAccentSelection()
    {
        var name = ThemeChoices.AccentName(ArcTheme.State.Accent);
        foreach (var accent in Accents)
        {
            accent.IsSelected = accent.Preset.ToString() == name;
        }
    }

    public void Dispose()
    {
        StopPreviewPlayback();
        ArcTheme.Manager.StateChanged -= OnArcThemeChanged;
        _themeService.DensityChanged -= OnDensityServiceChanged;
        _themeService.TypographyChanged -= OnTypographyServiceChanged;
        _themeService.StreamRevealChanged -= OnStreamRevealServiceChanged;
        ArcLanguage.Changed -= OnLanguageChanged;
        LayoutCustomizer?.Dispose();
    }
}
