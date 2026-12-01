using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.App.Settings;
using Octopus.App.Shell;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class ExternalCaptureMenuBarTests
{
    [AvaloniaFact]
    public void Shows_only_after_the_enabled_receiver_binds_and_hides_when_toggled_off()
    {
        var settings = new InMemorySettingsStore();
        var item = new StatusItem();
        using var menu = new ExternalCaptureMenuBar(settings, () => { }, new Navigator(), item);
        using var profile = new TemporaryDirectory();
        var captureDirectory = Path.Combine(profile.Path, "capture");
        // A regular file in the socket directory's place forces a real bind failure.
        File.WriteAllText(captureDirectory, "");
        using var receiver = ExternalCaptureDraftReceiver.Track(profile.Path, new Window(), () => { }, settings, menu);

        Assert.False(item.Visible);
        settings.Update(s => s.AcceptExternalCaptures = true);
        Assert.False(item.Visible);

        File.Delete(captureDirectory);
        settings.Update(s => s.AcceptExternalCaptures = true);
        Assert.Equal(OperatingSystem.IsMacOS(), item.Visible);
        Assert.Equal(OperatingSystem.IsMacOS(), item.Checked);

        item.RequestToggle();
        Assert.False(settings.Current.AcceptExternalCaptures);
        Assert.False(item.Visible);
        Assert.False(item.Checked);
    }

    [AvaloniaFact]
    public async Task Accepted_capture_flashes_then_restores_and_hiding_clears_it()
    {
        var settings = new InMemorySettingsStore();
        var item = new StatusItem();
        using var menu = new ExternalCaptureMenuBar(settings, () => { }, new Navigator(), item);
        menu.FlashAccepted();
        Assert.False(item.Accepted);
        settings.Update(s => s.AcceptExternalCaptures = true);
        menu.SetListening(true);

        menu.FlashAccepted();
        Assert.True(item.Accepted);
        await item.Restored.Task.WaitAsync(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);
        Assert.False(item.Accepted);
        Assert.True(item.Visible);

        menu.FlashAccepted();
        Assert.True(item.Accepted);
        menu.SetListening(false);
        Assert.False(item.Accepted);
        Assert.False(item.Visible);
    }

    [AvaloniaFact]
    public void Menu_uses_localized_labels_and_opens_the_capture_setting()
    {
        var settings = new InMemorySettingsStore();
        var item = new StatusItem();
        var actions = new List<string>();
        using var menu = new ExternalCaptureMenuBar(settings, () => actions.Add("show"), new Navigator(actions), item);

        Assert.Equal(AppLangResources.Get(AppLangResourceKind.SettingsAcceptExternalCaptures), item.ReceiveLabel);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.TrayOpenCaptureSettings), item.SettingsLabel);
        Assert.NotEqual(item.ReceiveLabel, item.SettingsLabel);
        item.RequestSettings();
        Assert.Equal(["show", SettingsView.ExternalCaptureSection], actions);
        item.RequestToggle();
        Assert.True(settings.Current.AcceptExternalCaptures);
    }

    private sealed class Navigator(List<string>? actions = null) : ISettingsNavigator
    {
        public void OpenSettings(string? section = null) => actions?.Add(section!);
    }

    private sealed class StatusItem : IExternalCaptureStatusItem
    {
        public event Action? ToggleRequested;
        public event Action? SettingsRequested;
        public bool Visible { get; private set; }
        public bool Checked { get; private set; }
        public bool Accepted { get; private set; }
        public string? ReceiveLabel { get; private set; }
        public string? SettingsLabel { get; private set; }
        public TaskCompletionSource Restored { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void SetLabels(string receive, string openSettings)
        {
            ReceiveLabel = receive;
            SettingsLabel = openSettings;
        }

        public void SetListening(bool visible, bool enabled)
        {
            Visible = visible;
            Checked = enabled;
        }

        public void SetAccepted(bool accepted)
        {
            if (Accepted && !accepted) Restored.TrySetResult();
            Accepted = accepted;
        }

        public void RequestToggle() => ToggleRequested?.Invoke();
        public void RequestSettings() => SettingsRequested?.Invoke();
        public void Dispose() { }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("octocap-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
