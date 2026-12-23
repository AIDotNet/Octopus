using System.Text.Json.Nodes;
using AwA.Arc;
using AwAUI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.Composition;
using Octopus.App.Plugins.Live;
using Octopus.App.Runtime;
using Octopus.App.Terminals;
using Octopus.Core.Plugins;
using Octopus.Core.Terminals;
using Octopus.Platform;
using Octopus.Storage;
using Octopus.Terminal;
using Octopus.Terminal.AwAUI;
using Xunit;

namespace Octopus.App.Tests;

public sealed class TerminalThemeTests
{
    private sealed class FakeSystemAppearance(bool initialDark) : ISystemAppearance
    {
        private bool _prefersDark = initialDark;

        public bool PrefersDark => _prefersDark;

        public event Action<bool>? PrefersDarkChanged;

        public void SetPrefersDark(bool value)
        {
            if (_prefersDark == value)
            {
                return;
            }

            _prefersDark = value;
            PrefersDarkChanged?.Invoke(value);
        }

        public void Dispose()
        {
        }
    }

    private sealed class NoopConnectionFactory : ITerminalConnectionFactory
    {
        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows) =>
            throw new InvalidOperationException("Connection start not expected in this test.");
    }

    [Fact]
    public async Task WorkbenchRuntime_SystemAppearanceChange_UpdatesOpenTerminalStates()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHostEnv();
        var projectDir = Path.Combine(env.Root, "proj-theme-sync");
        Directory.CreateDirectory(projectDir);
        using var systemAppearance = new FakeSystemAppearance(initialDark: false);

        try
        {
            env.ConfigureHost(extraOverrides: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<ISystemAppearance>(systemAppearance));
                services.Replace(ServiceDescriptor.Singleton<ITerminalConnectionFactory>(new NoopConnectionFactory()));
            });

            var settings = AwAppHost.Get<ISettingsStore>();
            settings.Update(static s => s.Appearance.Theme = "system");

            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);
            await runtime.AddProjectAsync(projectDir, "Theme Project", activate: true, ct);

            Assert.False(runtime.ThemeService.IsDark);

            var pane = runtime.OpenTerminalTab();
            Assert.NotNull(pane);
            var termView = Assert.IsType<AwTerminalTabView>(pane!.Content);
            Assert.False(termView.State.IsDarkTheme);

            // Simulate OS appearance change from Light -> Dark while ThemeMode remains "system" (no settings.json change).
            systemAppearance.SetPrefersDark(true);
            Assert.True(runtime.ThemeService.IsDark);
            Assert.True(termView.State.IsDarkTheme);

            // And back from Dark -> Light.
            systemAppearance.SetPrefersDark(false);
            Assert.False(runtime.ThemeService.IsDark);
            Assert.False(termView.State.IsDarkTheme);

            runtime.Dispose();
        }
        finally
        {
            AwAppHost.Reset();
            ArcThemeManager.Apply(ArcThemeState.Default);
        }
    }

    [Fact]
    public void TerminalTabView_FollowsArcThemeChanges_AndDoesNotRevertOnOtherStateUpdates()
    {
        using var session = AwTestApp.Fresh();
        ArcThemeManager.Apply(static b => b.Light());

        var state = new AwTerminalTabState
        {
            TabId = "remote-bot-term",
            Title = "Bot Terminal",
            IsDarkTheme = false,
        };
        var view = new AwTerminalTabView { State = state };

        using var handle = session.MountNode(view, new Size(640, 360));
        Assert.False(view.State.IsDarkTheme);
        Assert.False(view.Terminal.IsDarkTheme);

        // Switch global Arc theme to Dark without any runtime updating state directly.
        ArcThemeManager.Apply(static b => b.Dark());
        session.PumpFrames(2);

        Assert.True(view.State.IsDarkTheme);
        Assert.True(view.Terminal.IsDarkTheme);

        // Mutating an unrelated state property must not revert the terminal back to Light.
        state.Title = "Bot Terminal (Updated)";
        session.PumpFrames(2);

        Assert.True(view.State.IsDarkTheme);
        Assert.True(view.Terminal.IsDarkTheme);

        // Switch back to Light.
        ArcThemeManager.Apply(static b => b.Light());
        session.PumpFrames(2);

        Assert.False(view.State.IsDarkTheme);
        Assert.False(view.Terminal.IsDarkTheme);
    }

    [Fact]
    public async Task PluginThemesHost_AppliesCustomTerminalPaletteOverridesAndResetsOnBuiltinDefault()
    {
        using var session = AwTestApp.Fresh();
        try
        {
            await using var pluginHost = new AwPluginRuntimeHost(new AwPluginRuntimeHostOptions
            {
                Paths = session.Paths,
                Settings = session.Settings,
                ThemeService = session.ThemeService,
            });

            var themeJson = JsonNode.Parse("""
                {
                  "name": "Night Owl",
                  "appearance": "dark",
                  "colors": {
                    "Background": "#011627",
                    "Surface": "#0B253A",
                    "Foreground": "#D6DEEB",
                    "Accent": "#82AAFF"
                  },
                  "terminal": {
                    "background": "#011627",
                    "foreground": "#D6DEEB",
                    "cursor": "#80A4C2",
                    "selection": "#1D3B53"
                  }
                }
                """);

            pluginHost.Themes.Register("demo.theme", "night-owl", themeJson, "Night Owl");
            pluginHost.Themes.Choose(ThemeAppearance.Dark, "demo.theme/night-owl");

            var darkPalette = TerminalPalettes.For(dark: true);
            Assert.Equal((byte)0x01, darkPalette.Background.R);
            Assert.Equal((byte)0x16, darkPalette.Background.G);
            Assert.Equal((byte)0x27, darkPalette.Background.B);
            Assert.Equal((byte)0xD6, darkPalette.Foreground.R);
            Assert.Equal((byte)0xDE, darkPalette.Foreground.G);
            Assert.Equal((byte)0xEB, darkPalette.Foreground.B);

            var selection = TerminalPalettes.SelectionColorFor(dark: true);
            Assert.NotEqual(TerminalPalettes.DefaultSelectionColor, selection);

            // Explicitly choosing the built-in default terminal restores TerminalPalettes.Dark.
            pluginHost.StateStore.Update(static d => d.Themes.TerminalDark = "__default__");
            pluginHost.Themes.Apply();

            var reverted = TerminalPalettes.For(dark: true);
            Assert.Equal(TerminalPalettes.Dark.Background, reverted.Background);
            Assert.Equal(TerminalPalettes.DefaultSelectionColor, TerminalPalettes.SelectionColorFor(dark: true));
        }
        finally
        {
            TerminalPalettes.SetCustomOverrides(null, null);
        }
    }
}
