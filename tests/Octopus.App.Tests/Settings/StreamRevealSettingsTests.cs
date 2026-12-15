using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.App.AgentGui;
using Octopus.App.Appearance;
using Octopus.App.Composition;
using Octopus.App.Settings.Appearance;
using Octopus.Core.Settings;
using Octopus.Storage;
using StreamMark.Avalonia;
using StreamMark.Core.Pacing;
using TKCode.Arc.Motion;
using Xunit;

namespace Octopus.App.Tests.Settings;

public sealed class StreamRevealSettingsTests
{
    public StreamRevealSettingsTests() => SettingsTestSupport.Reset();

    [Fact]
    public void Normalization_maps_aliases_and_falls_back_to_defaults()
    {
        Assert.Equal(StreamRevealEffectValues.Fade, StreamRevealEffectValues.Normalize(null));
        Assert.Equal(StreamRevealEffectValues.Fade, StreamRevealEffectValues.Normalize("unknown"));
        Assert.Equal(StreamRevealEffectValues.SoftEdge, StreamRevealEffectValues.Normalize("soft-edge"));
        Assert.Equal(StreamRevealEffectValues.Decode, StreamRevealEffectValues.Normalize("DECODE"));
        Assert.Equal(StreamRevealEffectValues.PixelTrail, StreamRevealEffectValues.Normalize("pixel_trail"));
        Assert.Equal(StreamRevealEffectValues.BlurIn, StreamRevealEffectValues.Normalize("blurIn"));
        Assert.Equal(StreamRevealEffectValues.Rise, StreamRevealEffectValues.Normalize("rise"));
        Assert.Equal(StreamRevealEffectValues.None, StreamRevealEffectValues.Normalize("none"));

        Assert.Equal(StreamRevealUnitValues.Character, StreamRevealUnitValues.Normalize(null));
        Assert.Equal(StreamRevealUnitValues.Character, StreamRevealUnitValues.Normalize("bogus"));
        Assert.Equal(StreamRevealUnitValues.Word, StreamRevealUnitValues.Normalize("WORD"));
        Assert.Equal(StreamRevealUnitValues.Phrase, StreamRevealUnitValues.Normalize("phrase"));
    }

    [AvaloniaFact]
    public void ResolveRevealOptions_respects_motion_level()
    {
        var host = new Border();
        var window = new Window { Width = 320, Height = 160, Content = host };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            ArcMotion.SetLevel(host, ArcMotionLevel.Full);
            var full = StreamRevealPreferences.ResolveRevealOptions(StreamRevealEffectValues.SoftEdge, host);
            Assert.Equal(StreamRevealEffect.SoftEdge, full.Effect);

            ArcMotion.SetLevel(host, ArcMotionLevel.Reduced);
            var reduced = StreamRevealPreferences.ResolveRevealOptions(StreamRevealEffectValues.PixelTrail, host);
            Assert.Equal(StreamRevealEffect.Fade, reduced.Effect);
            Assert.Equal(ArcMotionPresets.Fast, reduced.EffectiveDuration);

            ArcMotion.SetLevel(host, ArcMotionLevel.Off);
            var off = StreamRevealPreferences.ResolveRevealOptions(StreamRevealEffectValues.Rise, host);
            Assert.Equal(StreamRevealEffect.None, off.Effect);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ThemeService_persists_stream_reveal_and_updates_attached_BoundMarkdown_live()
    {
        var themeService = AppHost.Get<ThemeService>();
        var settings = AppHost.Get<ISettingsStore>();

        themeService.SetStreamRevealEffect(StreamRevealEffectValues.Decode);
        themeService.SetStreamRevealUnit(StreamRevealUnitValues.Word);

        Assert.Equal(StreamRevealEffectValues.Decode, settings.Current.Appearance.StreamRevealEffect);
        Assert.Equal(StreamRevealUnitValues.Word, settings.Current.Appearance.StreamRevealUnit);
        Assert.Equal(StreamRevealEffectValues.Decode, ThemeService.CurrentStreamRevealEffect);
        Assert.Equal(StreamRevealUnitValues.Word, ThemeService.CurrentStreamRevealUnit);
        Assert.Equal(RevealUnit.Word, StreamRevealPreferences.ResolvePacerOptions().Unit);

        using var block = new MarkdownBlockViewModel("Streaming ");
        var bound = new BoundMarkdown { Block = block };
        ArcMotion.SetLevel(bound, ArcMotionLevel.Full);
        var window = new Window { Width = 480, Height = 200, Content = bound };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            Assert.NotNull(block.Stream);
            Assert.Equal(StreamRevealEffect.Decode, block.Stream.Reveal.Effect);

            // Live change while streaming updates the active stream immediately.
            themeService.SetStreamRevealEffect(StreamRevealEffectValues.Rise);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(StreamRevealEffect.Rise, block.Stream.Reveal.Effect);
        }
        finally
        {
            window.Close();
            themeService.SetStreamRevealEffect(StreamRevealEffectValues.Fade);
            themeService.SetStreamRevealUnit(StreamRevealUnitValues.Character);
        }
    }

    [AvaloniaFact]
    public void Appearance_page_switches_effect_and_unit_and_replays_preview_cleanly()
    {
        var themeService = AppHost.Get<ThemeService>();
        var settings = AppHost.Get<ISettingsStore>();
        using var vm = new AppearanceSettingsViewModel(themeService);
        var page = new AppearancePageView { DataContext = vm };
        var window = new Window { Width = 720, Height = 640, Content = page };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            Assert.Equal(7, vm.StreamRevealEffectOptions.Count);
            Assert.NotNull(vm.StreamRevealPreviewStream);

            var initialStream = vm.StreamRevealPreviewStream;
            vm.StreamRevealEffect = StreamRevealEffectValues.SoftEdge;
            vm.StreamRevealUnit = StreamRevealUnitValues.Phrase;
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(StreamRevealEffectValues.SoftEdge, settings.Current.Appearance.StreamRevealEffect);
            Assert.Equal(StreamRevealUnitValues.Phrase, settings.Current.Appearance.StreamRevealUnit);
            Assert.NotSame(initialStream, vm.StreamRevealPreviewStream);
            Assert.Equal(StreamRevealEffect.SoftEdge, vm.StreamRevealPreviewStream!.Reveal.Effect);

            var beforeReplay = vm.StreamRevealPreviewStream;
            vm.ReplayStreamPreviewCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.NotSame(beforeReplay, vm.StreamRevealPreviewStream);
        }
        finally
        {
            window.Close();
            themeService.SetStreamRevealEffect(StreamRevealEffectValues.Fade);
            themeService.SetStreamRevealUnit(StreamRevealUnitValues.Character);
        }
    }
}
