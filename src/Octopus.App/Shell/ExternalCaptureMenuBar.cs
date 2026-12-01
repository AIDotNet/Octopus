using Avalonia.Threading;
using Octopus.App.Localization;
using Octopus.App.Settings;
using Octopus.Storage;
using TKCode.Arc.Localization;

namespace Octopus.App.Shell;

/// <summary>The separate macOS status item for incoming captures.</summary>
internal sealed class ExternalCaptureMenuBar : IDisposable
{
    private readonly ISettingsStore _settings;
    private readonly IExternalCaptureStatusItem _item;
    private readonly Action _showWindow;
    private readonly ISettingsNavigator _navigator;
    private readonly DispatcherTimer _restore = new() { Interval = TimeSpan.FromSeconds(1.75) };
    private bool _visible;

    internal static ExternalCaptureMenuBar? Create(ISettingsStore settings, Action showWindow, ISettingsNavigator navigator) =>
        OperatingSystem.IsMacOS()
            ? new(settings, showWindow, navigator, new MacExternalCaptureStatusItem())
            : null;

    internal ExternalCaptureMenuBar(ISettingsStore settings, Action showWindow, ISettingsNavigator navigator,
        IExternalCaptureStatusItem item)
    {
        _settings = settings;
        _item = item;
        _showWindow = showWindow;
        _navigator = navigator;
        _item.ToggleRequested += Toggle;
        _item.SettingsRequested += OpenSettings;
        _restore.Tick += (_, _) => RestoreReady();
        ArcLanguage.Changed += OnLanguageChanged;
        RefreshLabels();
        SetListening(false);
    }

    private void Toggle() => _settings.Update(s => s.AcceptExternalCaptures = !s.AcceptExternalCaptures);

    private void OpenSettings()
    {
        _showWindow();
        _navigator.OpenSettings(SettingsView.ExternalCaptureSection);
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e) => RefreshLabels();

    private void RefreshLabels()
    {
        _item.SetLabels(AppLangResources.Get(AppLangResourceKind.SettingsAcceptExternalCaptures),
            AppLangResources.Get(AppLangResourceKind.TrayOpenCaptureSettings));
    }

    internal void SetListening(bool listening)
    {
        var enabled = _settings.Current.AcceptExternalCaptures;
        _visible = enabled && listening;
        if (!_visible) RestoreReady();
        _item.SetListening(_visible, enabled);
    }

    internal void FlashAccepted()
    {
        if (!_visible) return;
        _restore.Stop();
        _item.SetAccepted(true);
        _restore.Start();
    }

    private void RestoreReady()
    {
        _restore.Stop();
        _item.SetAccepted(false);
    }

    public void Dispose()
    {
        ArcLanguage.Changed -= OnLanguageChanged;
        _restore.Stop();
        _item.ToggleRequested -= Toggle;
        _item.SettingsRequested -= OpenSettings;
        _item.Dispose();
    }
}

internal interface IExternalCaptureStatusItem : IDisposable
{
    event Action? ToggleRequested;
    event Action? SettingsRequested;
    void SetLabels(string receive, string openSettings);
    void SetListening(bool visible, bool enabled);
    void SetAccepted(bool accepted);
}
