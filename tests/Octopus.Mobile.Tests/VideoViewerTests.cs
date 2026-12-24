using AwA.Arc.Video;
using AwAUI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Files;
using Octopus.Mobile.Workspace;
using Xunit;

namespace Octopus.Mobile.Tests;

public class VideoViewerTests
{
    [Theory]
    [InlineData(0, 3, "123456")]
    [InlineData(90, 2, "415263")]
    [InlineData(180, 3, "654321")]
    [InlineData(270, 2, "362514")]
    public void Video_frames_preserve_orientation_and_are_retained_after_lease_disposal(int rotation, int width, string expected)
    {
        using var player = new FrameProbe();
        var pixels = new byte[6 * 4];
        for (var i = 0; i < 6; i++) pixels[i * 4] = (byte)('1' + i);
        var frame = player.Frame(pixels, rotation);
        var bitmap = frame.CpuBitmap;
        frame.Dispose();
        Assert.NotNull(bitmap);
        Assert.False(bitmap.IsDisposed);
        Assert.Equal(width, bitmap.Width);
        Assert.Equal(6 / width, bitmap.Height);
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.Equal((byte)expected[i], bitmap.GetRow(i / width)[i % width * 4]);
        }
    }

    private sealed class FrameProbe() : MobileVideoPlayer(SimulatedVideoBackend.Instance)
    {
        public VideoFrameLease Frame(byte[] pixels, int rotation) => PresentFrame(1, TimeSpan.Zero, new PixelSize(3, 2), pixels, rotation);
        public override TimeSpan Position => TimeSpan.Zero;
        public override Task LoadAsync(VideoSource source, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public override void Play() => throw new NotSupportedException();
        public override void Pause() => throw new NotSupportedException();
        public override void Seek(TimeSpan position, VideoSeekMode mode = VideoSeekMode.Accurate) => throw new NotSupportedException();
        public override bool TryAcquireFrame(in VideoFrameRequest request, out VideoFrameLease? lease) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData("demo.mp4", true)]
    [InlineData("recording.MOV", true)]
    [InlineData("clip.webm#t=10", true)]
    [InlineData("assets/screen.mkv", true)]
    [InlineData("sample.m4v", true)]
    [InlineData("archive.avi", true)]
    [InlineData("photo.png", false)]
    [InlineData("notes.md", false)]
    [InlineData("Program.cs", false)]
    public void MobileFileLinks_recognizes_video_extensions(string path, bool expected) =>
        Assert.Equal(expected, MobileFileLinks.IsVideoExtension(path));

    [Fact]
    public void Files_row_classifies_video_files_as_non_editable_video_items()
    {
        var row = new FileRowViewModel(
            new RemoteFileEntry("demo.mp4", "/proj/assets/demo.mp4", IsDirectory: false, IsHidden: false),
            _ => { });

        Assert.Equal(FileVisualKind.Video, row.VisualKind);
        Assert.True(row.IsVideoKind);
        Assert.False(row.CanEdit);
        Assert.Contains("MP4", row.TypeLabel);
        Assert.Contains("视频", row.TypeLabel);
    }

    [Fact]
    public async Task Opening_a_video_file_streams_to_cache_renders_Arc_VideoPlayer_pauses_on_background_and_cleans_up()
    {
        using var phone = new Phone();
        var project = phone.Workspace.Hosts[0].Projects[0];
        var videoPath = project.Path + "/assets/demo.mp4";
        await phone.Workspace.CreateFileAsync(project, videoPath, new string('A', 2048), TestContext.Current.CancellationToken);

        phone.Shell.ShowFile(project, videoPath, "assets");
        var page = phone.Top<FileViewerPage>();
        var viewModel = (FileViewerViewModel)page.Model();

        try
        {
            Assert.True(Phone.Until(() => !viewModel.IsLoading && viewModel.ShowVideo));
            Assert.True(viewModel.IsVideo);
            Assert.False(viewModel.HasMessage);
            Assert.False(viewModel.CanEdit);
            Assert.False(viewModel.CanCopyContent);
            Assert.False(viewModel.ShowWrapButton);
            Assert.False(viewModel.ShowPreviewToggle);
            Assert.Equal("MP4", viewModel.VideoFormatName);
            Assert.Contains("MP4", viewModel.MetaText);
            Assert.Contains("2 KB", viewModel.MetaText);

            var stage = phone.Screen.Part<VideoStage>("VideoPlayerControl");
            var player = Assert.IsAssignableFrom<IVideoPlayer>(stage.Player);
            var cachedFile = Assert.IsType<UriVideoSource>(stage.Source).Uri.LocalPath;
            Assert.True(File.Exists(cachedFile));

            // Arc's simulated backend loads under MobileSetup's selective video registration and updates metadata.
            Assert.True(Phone.Until(() => player.Duration > TimeSpan.Zero));
            Assert.True(viewModel.VideoDuration > TimeSpan.Zero);
            Assert.True(viewModel.VideoWidth > 0);
            Assert.True(viewModel.VideoHeight > 0);

            // Start playback, then background the mobile app -> player pauses automatically.
            player.Play();
            Assert.True(Phone.Until(() => player.State == VideoPlaybackState.Playing));
            MobileHost.NotifyBackgrounded(force: true);
            Assert.True(Phone.Until(() => player.State != VideoPlaybackState.Playing));
            MobileHost.NotifyForegrounded();

            // Navigating back closes the page, detaches source, and removes the temp cache file.
            phone.Shell.Back();
            Assert.True(Phone.Until(() => viewModel.VideoSource is null));
            Assert.False(File.Exists(cachedFile));
        }
        finally
        {
            MobileHost.NotifyForegrounded();
        }
    }

    [Fact]
    public async Task Empty_and_oversized_videos_show_clear_messages_without_loading_player()
    {
        using var phone = new Phone();
        var project = phone.Workspace.Hosts[0].Projects[0];

        // Empty video file -> FileVideoInvalid notice.
        var emptyPath = project.Path + "/assets/empty.mp4";
        await phone.Workspace.CreateFileAsync(project, emptyPath, "", TestContext.Current.CancellationToken);
        phone.Shell.ShowFile(project, emptyPath, "assets");
        var emptyVm = (FileViewerViewModel)phone.Top<FileViewerPage>().Model();
        Assert.True(Phone.Until(() => !emptyVm.IsLoading && emptyVm.HasMessage));
        Assert.False(emptyVm.ShowVideo);
        Assert.Contains("视频文件", emptyVm.Message);
        phone.Shell.Back();

        // Oversized video file -> FileTooLarge notice.
        var hugePath = project.Path + "/assets/huge.mov";
        await phone.Workspace.CreateFileAsync(project, hugePath, "x", TestContext.Current.CancellationToken);
        phone.Workspace.SimulatedFileSizes["assets/huge.mov"] = FileViewerViewModel.MaxVideoBytes + 1024 * 1024;
        phone.Shell.ShowFile(project, hugePath, "assets");
        var bigVm = (FileViewerViewModel)phone.Top<FileViewerPage>().Model();
        Assert.True(Phone.Until(() => !bigVm.IsLoading && bigVm.HasMessage));
        Assert.False(bigVm.ShowVideo);
        Assert.Contains("100 MB", bigVm.Message);
        phone.Shell.Back();
    }

    [Fact]
    public async Task Downloading_an_open_video_reuses_the_cached_file_without_redownloading()
    {
        using var phone = new Phone();
        var project = phone.Workspace.Hosts[0].Projects[0];
        var videoPath = project.Path + "/assets/cached.mp4";
        await phone.Workspace.CreateFileAsync(project, videoPath, new string('B', 1024), TestContext.Current.CancellationToken);

        var previousSaver = MobileHost.SaveDownloadedFile;
        string? savedSourcePath = null;
        string? savedMime = null;
        MobileHost.SaveDownloadedFile = (_, sourcePath, fileName, mimeType, _) =>
        {
            savedSourcePath = sourcePath;
            savedMime = mimeType;
            return Task.FromResult(new SavedFileResult(SavedFileOutcome.Saved, fileName));
        };

        try
        {
            phone.Shell.ShowFile(project, videoPath, "assets");
            var viewModel = (FileViewerViewModel)phone.Top<FileViewerPage>().Model();
            Assert.True(Phone.Until(() => !viewModel.IsLoading && viewModel.ShowVideo));
            Assert.Single(phone.Workspace.Downloads);

            await viewModel.DownloadCommand.ExecuteAsync(null);
            // Exported directly from the local video cache: no second DownloadFileAsync call.
            Assert.Single(phone.Workspace.Downloads);
            Assert.NotNull(savedSourcePath);
            Assert.Equal("video/mp4", savedMime);
            phone.Shell.Back();
        }
        finally
        {
            MobileHost.SaveDownloadedFile = previousSaver;
        }
    }
}
