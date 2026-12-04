using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.App.Appearance;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Settings.Terminal;
using Octopus.Platform;
using Octopus.Storage;
using TKCode.Arc;
using TKCode.Arc.Localization;
using Xunit;

namespace Octopus.App.Tests.Settings;

public sealed class TerminalFontPickerTests
{
    public TerminalFontPickerTests() => SettingsTestSupport.Reset();

    [AvaloniaFact]
    public void Font_options_prioritize_windows_terminal_fonts_and_keep_custom_stacks()
    {
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Terminal.FontFamily = "JetBrainsMonoNL Nerd Font Mono, monospace");
        using var model = new TerminalSettingsViewModel(
            settings,
            new TestShellResolver(),
            fontCatalog: new FakeFontCatalog(["Fira Code", "Menlo", "Ubuntu Mono"]),
            windowsTerminalFontCatalog: new FakeWindowsTerminalFontCatalog(
            [
                "JetBrainsMono Nerd Font Mono",
                "JetBrainsMonoNL Nerd Font Mono",
                "Ubuntu Mono",
            ]));

        Assert.Equal(
        [
            "",
            "JetBrainsMonoNL Nerd Font Mono, monospace",
            "JetBrainsMono Nerd Font Mono",
            "JetBrainsMonoNL Nerd Font Mono",
            "Ubuntu Mono",
            "Fira Code",
            "Menlo",
            "Geist Mono",
        ], model.FontOptions.Select(o => o.Value));
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.SettingsFontPlaceholder), model.FontOptions[0].Label);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.SettingsFontStack), model.FontOptions[1].Subtitle);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.SettingsFontWindowsTerminal), model.FontOptions[2].Subtitle);
        Assert.Equal("JetBrainsMonoNL Nerd Font Mono, monospace", model.SelectedFontFamily);
        Assert.Equal("JetBrainsMonoNL Nerd Font Mono, monospace", model.FontFamily);
    }

    [AvaloniaFact]
    public void Unavailable_saved_font_is_kept_selectable_and_labelled_as_not_installed()
    {
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Terminal.FontFamily = "Missing Mono, monospace");
        using var model = new TerminalSettingsViewModel(
            settings,
            new TestShellResolver(),
            fontCatalog: new FakeFontCatalog(["Fira Code"]),
            windowsTerminalFontCatalog: new FakeWindowsTerminalFontCatalog([]));

        var custom = Assert.Single(model.FontOptions, o => o.Value == "Missing Mono, monospace");
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.SettingsUiFontUnavailable), custom.Subtitle);
        Assert.Equal("Missing Mono, monospace", model.SelectedFontFamily);
    }

    [AvaloniaFact]
    public void Bundled_default_font_is_offered_even_when_it_is_not_installed_on_the_system()
    {
        var settings = AppHost.Get<ISettingsStore>();
        using var model = new TerminalSettingsViewModel(
            settings,
            new TestShellResolver(),
            fontCatalog: new FakeFontCatalog(["Fira Code"]),
            windowsTerminalFontCatalog: new FakeWindowsTerminalFontCatalog([]));

        Assert.Equal(TerminalSettingsViewModel.DefaultTerminalFontName, model.FontOptions[^1].Value);
        model.SelectedFontFamily = TerminalSettingsViewModel.DefaultTerminalFontName;
        Assert.Equal(TerminalSettingsViewModel.DefaultTerminalFontName, model.FontFamily);
        model.FlushPending();
        Assert.Equal(TerminalSettingsViewModel.DefaultTerminalFontName, settings.Current.Terminal.FontFamily);
    }

    [AvaloniaFact]
    public void Font_picker_and_custom_stack_input_stay_in_sync_and_persist_the_choice()
    {
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Terminal.FontFamily = "fira code");
        using var model = new TerminalSettingsViewModel(
            settings,
            new TestShellResolver(),
            fontCatalog: new FakeFontCatalog(["Fira Code", "Menlo"]),
            windowsTerminalFontCatalog: new FakeWindowsTerminalFontCatalog([]));
        var page = new TerminalPageView { DataContext = model };
        var window = new Window { Width = 1100, Height = 700, Content = page };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var picker = page.FindControl<SearchableSelect>("TerminalFontSelect")!;
            var input = page.FindControl<Input>("TerminalFontInput")!;
            Assert.NotNull(picker);
            Assert.NotNull(input);
            Assert.Equal("Fira Code", picker.SelectedValue);
            Assert.Equal("fira code", input.Text);
            Assert.Equal("fira code", settings.Current.Terminal.FontFamily);

            input.Text = "JetBrains Mono, Cascadia Code, monospace";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("JetBrains Mono, Cascadia Code, monospace", model.FontFamily);
            Assert.Equal("JetBrains Mono, Cascadia Code, monospace", picker.SelectedValue);
            model.FlushPending();
            Assert.Equal("JetBrains Mono, Cascadia Code, monospace", settings.Current.Terminal.FontFamily);

            picker.SetCurrentValue(SearchableSelect.SelectedValueProperty, "Fira Code");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("Fira Code", model.FontFamily);
            Assert.Equal("Fira Code", input.Text);
            model.FlushPending();
            Assert.Equal("Fira Code", settings.Current.Terminal.FontFamily);

            picker.SetCurrentValue(SearchableSelect.SelectedValueProperty, "");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("", model.FontFamily);
            Assert.Equal("", input.Text);
            model.FlushPending();
            Assert.Null(settings.Current.Terminal.FontFamily);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Language_change_refreshes_custom_stack_label_without_losing_the_selection()
    {
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Terminal.FontFamily = "Fira Code, monospace");
        using var model = new TerminalSettingsViewModel(
            settings,
            new TestShellResolver(),
            fontCatalog: new FakeFontCatalog(["Fira Code"]),
            windowsTerminalFontCatalog: new FakeWindowsTerminalFontCatalog([]));
        var previous = ArcLanguage.Current;
        try
        {
            ArcLanguage.Set(LanguageTags.EnUS);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("Custom font stack", model.FontOptions[1].Subtitle);
            Assert.Equal("Fira Code, monospace", model.SelectedFontFamily);
            Assert.Equal("Fira Code, monospace", model.FontFamily);

            ArcLanguage.Set(LanguageTags.ZhCN);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("自定义字体链", model.FontOptions[1].Subtitle);
            Assert.Equal("Fira Code, monospace", model.SelectedFontFamily);
            Assert.Equal("Fira Code, monospace", model.FontFamily);
        }
        finally
        {
            ArcLanguage.Set(previous);
        }
    }

    private sealed class FakeFontCatalog(IReadOnlyList<string> fonts) : ISystemFontCatalog
    {
        public IReadOnlyList<string> GetInstalledFontFamilies() => fonts;
        public IReadOnlyList<string> GetMonospacedFontFamilies() => fonts;
    }

    private sealed class FakeWindowsTerminalFontCatalog(IReadOnlyList<string> fonts) : IWindowsTerminalFontCatalog
    {
        public IReadOnlyList<string> GetPreferredFontFamilies() => fonts;
    }

    private sealed class TestShellResolver : IShellResolver
    {
        private readonly ShellInfo _shell = new(@"C:\shells\pwsh.exe", "pwsh", ShellKind.PowerShell);
        public ShellInfo GetDefaultShell() => _shell;
        public ShellInfo? Describe(string path) => string.Equals(path, _shell.Path, StringComparison.OrdinalIgnoreCase) ? _shell : null;
        public IReadOnlyList<ShellInfo> GetAvailableShells() => [_shell];
        public IReadOnlyList<string> GetInteractiveArguments(ShellInfo info) => [];
        public IReadOnlyList<string> GetCommandArguments(ShellInfo info, string commandLine) => [commandLine];
    }
}
