using Avalonia;
using Avalonia.Headless.XUnit;
using Octopus.App.Files;
using Octopus.App.Files.Videos;
using Octopus.App.Localization;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests.Files;

public class VideoViewerTests
{
    private static VideoViewerModel Video(FileTabHarness h) => Assert.IsType<VideoViewerModel>(h.Tab.Viewer);
    private static VideoViewerView VideoView(FileTabHarness h) => Assert.IsType<VideoViewerView>(h.View.ViewerView);

    private static async Task<FileTabHarness> OpenVideoAsync(byte[] bytes, string name = "clip.mp4", Action<string>? beforeOpen = null)
    {
        var h = await FileTabHarness.OpenAsync(bytes, name, beforeOpen: beforeOpen);
        await FileTabHarness.WaitUntil(() => Video(h).Source is not null || Video(h).HasNotice);
        h.Settle(80);
        return h;
    }

    [AvaloniaFact]
    public async Task A_video_file_opens_in_the_Arc_video_player_with_header_metadata()
    {
        var payload = new byte[4096];
        payload[0] = 0x00;
        payload[4] = (byte)'f';
        payload[5] = (byte)'t';
        payload[6] = (byte)'y';
        payload[7] = (byte)'p';

        using var h = await OpenVideoAsync(payload, "demo.mp4");
        var model = Video(h);
        var view = VideoView(h);

        Assert.Equal(FileKind.Video, h.Tab.Kind);
        Assert.True(model.ShowPlayer);
        Assert.False(model.HasNotice);
        Assert.NotNull(model.Source);
        Assert.Equal(payload.Length, model.FileSize);
        Assert.Contains("MP4", model.MetaText);
        Assert.Contains("4 KB", model.MetaText);
        Assert.NotNull(view.VideoControl.Source);

        // Simulated backend loads metadata and propagates natural size & duration back to the header bar.
        await FileTabHarness.WaitUntil(() => view.VideoControl.Duration > TimeSpan.Zero);
        Assert.True(model.Duration > TimeSpan.Zero);
        Assert.True(model.VideoWidth > 0);
        Assert.True(model.VideoHeight > 0);
        Assert.Contains("×", model.MetaText);

        // Header loop toggle binds two-way with Arc's VideoPlayer.
        Assert.False(model.IsLooping);
        Assert.False(view.VideoControl.IsLooping);
        model.ToggleLoopCommand.Execute(null);
        Assert.True(model.IsLooping);
        Assert.True(view.VideoControl.IsLooping);
    }

    [AvaloniaFact]
    public async Task Sidecar_vtt_and_srt_subtitles_are_discovered_and_attached_to_the_player()
    {
        using var h = await OpenVideoAsync(
            [1, 2, 3, 4],
            "talk.mp4",
            beforeOpen: dir =>
            {
                File.WriteAllText(Path.Combine(dir, "talk.vtt"), "WEBVTT\n\n00:00:00.000 --> 00:00:02.000\nHello\n");
                File.WriteAllText(Path.Combine(dir, "talk.zh-CN.srt"), "1\n00:00:00,000 --> 00:00:02,000\n你好\n");
                File.WriteAllText(Path.Combine(dir, "other.vtt"), "WEBVTT\n");
            });

        var model = Video(h);
        var view = VideoView(h);

        Assert.Equal(2, model.SidecarTracks.Count);
        Assert.Equal(2, view.VideoControl.TextTracks.Count);
        Assert.Contains(model.SidecarTracks, t => t.Language == "zh-CN");
        Assert.DoesNotContain(model.SidecarTracks, t => t.Source?.LocalPath.EndsWith("other.vtt", StringComparison.OrdinalIgnoreCase) == true);
    }

    [AvaloniaFact]
    public async Task An_empty_video_file_shows_a_notice_and_leaves_the_player_unloaded()
    {
        using var h = await OpenVideoAsync([], "empty.mp4");
        var model = Video(h);
        var view = VideoView(h);

        Assert.True(model.HasNotice);
        Assert.False(model.ShowPlayer);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.VideoFileEmpty), model.Notice);
        Assert.Null(model.Source);
        Assert.Null(view.VideoControl.Source);
    }

    [AvaloniaFact]
    public async Task Removing_the_video_file_on_disk_clears_the_player_and_shows_missing_notice()
    {
        using var h = await OpenVideoAsync([1, 2, 3, 4], "clip.webm");
        var model = Video(h);
        var view = VideoView(h);

        Assert.True(model.ShowPlayer);
        File.Delete(h.Path);
        await model.OnFileChangedAsync();
        await FileTabHarness.WaitUntil(() => model.HasNotice);

        Assert.Equal(AppLangResources.Get(AppLangResourceKind.FileMissing), model.Notice);
        Assert.False(model.ShowPlayer);
        Assert.Null(view.VideoControl.Source);
    }

    [AvaloniaFact]
    public async Task Unchanged_watcher_notification_does_not_reload_active_video()
    {
        using var h = await OpenVideoAsync([1, 2, 3, 4], "clip.mp4");
        var model = Video(h);
        var initialVersion = model.LoadVersion;

        await model.OnFileChangedAsync();
        Assert.Equal(initialVersion, model.LoadVersion);

        // Actual content change triggers a reload.
        File.WriteAllBytes(h.Path, [1, 2, 3, 4, 5, 6, 7, 8]);
        File.SetLastWriteTimeUtc(h.Path, new DateTime(2025, 6, 7, 8, 9, 10, DateTimeKind.Utc));
        await model.OnFileChangedAsync();
        Assert.True(model.LoadVersion > initialVersion);
        Assert.Equal(8, model.FileSize);
    }

    [AvaloniaFact]
    public void VideoFitBox_fits_tall_video_within_available_height_without_clipping()
    {
        var box = new VideoFitBox
        {
            Child = new VideoPlayer { AspectRatio = 9.0 / 16.0 },
        };

        box.Measure(new Size(1000, 400));
        Assert.True(box.DesiredSize.Height <= 400.5);
        Assert.True(box.DesiredSize.Width < 300);
    }
}
