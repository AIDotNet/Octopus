using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Localization;
using TKCode.Arc;

namespace Octopus.App.Files.Videos;

/// <summary>
/// A video file tab: validates existence and readability on a worker thread, exposes a <see cref="VideoSource"/> for
/// Arc's <see cref="VideoPlayer"/> to stream directly from disk, discovers sidecar WebVTT/SRT subtitle tracks, and
/// formats container/resolution/duration/size facts for the header bar.
/// </summary>
public sealed partial class VideoViewerModel : FileViewerModel
{
    private int _version;
    private string? _loadedPath;
    private long _loadedLength;
    private DateTime _loadedWriteUtc;

    public VideoViewerModel(FileViewerContext context) : base(context)
    {
    }

    protected override long MaxRemoteRefreshBytes => Octopus.App.Services.RemoteFiles.MaxVideoCopyBytes;

    /// <summary>The loaded source handed to <see cref="VideoPlayer"/>; null while missing, unreadable, or disposed.</summary>
    [ObservableProperty] public partial VideoSource? Source { get; private set; }

    /// <summary>Sidecar .vtt / .srt subtitle files found next to the video.</summary>
    [ObservableProperty] public partial IReadOnlyList<VideoTextTrack> SidecarTracks { get; private set; } = [];

    /// <summary>Whether playback loops at the end.</summary>
    [ObservableProperty] public partial bool IsLooping { get; set; }

    [ObservableProperty] public partial long FileSize { get; private set; }
    [ObservableProperty] public partial int VideoWidth { get; private set; }
    [ObservableProperty] public partial int VideoHeight { get; private set; }
    [ObservableProperty] public partial TimeSpan Duration { get; private set; }
    [ObservableProperty] public partial int LoadVersion { get; private set; }

    /// <summary>Raised when the file on disk changed and the view should reload the player even if the path is unchanged.</summary>
    public event EventHandler? ReloadRequested;

    public bool ShowPlayer => HasContent && Source is not null;

    /// <summary>"MP4 · 1,920 × 1,080 · 1:24 · 14.2 MB": quiet facts shown in the header bar.</summary>
    public string MetaText
    {
        get
        {
            var format = FormatLabel(Path);
            var resolution = VideoWidth > 0 && VideoHeight > 0 ? $"{VideoWidth:N0} × {VideoHeight:N0}" : null;
            var duration = Duration > TimeSpan.Zero ? FormatDuration(Duration) : null;
            var size = FileSize > 0 ? FileReader.FormatSize(FileSize) : null;
            return string.Join(" · ", new[] { format, resolution, duration, size }.Where(s => !string.IsNullOrEmpty(s)));
        }
    }

    public string LoopTooltip => AppLangResources.Get(IsLooping ? AppLangResourceKind.VideoLoopOn : AppLangResourceKind.VideoLoopOff);

    [RelayCommand]
    private void ToggleLoop() => IsLooping = !IsLooping;

    /// <summary>Updates resolution and duration reported by <see cref="VideoPlayer"/> once media metadata is ready.</summary>
    public void UpdateMediaInfo(int width, int height, TimeSpan duration)
    {
        if (Disposed) return;
        VideoWidth = width;
        VideoHeight = height;
        Duration = duration > TimeSpan.Zero ? duration : TimeSpan.Zero;
    }

    public override Task LoadAsync() => LoadCoreAsync(skipIfUnchanged: false);

    public override Task OnFileChangedAsync() => LoadCoreAsync(skipIfUnchanged: true);

    private async Task LoadCoreAsync(bool skipIfUnchanged)
    {
        var version = ++_version;
        var path = Path;
        var probe = await Task.Run(() => ProbeFile(path));
        if (version != _version || Disposed) return;

        if (probe.Problem is { } problem)
        {
            _loadedPath = null;
            _loadedLength = 0;
            _loadedWriteUtc = default;
            Source = null;
            SidecarTracks = [];
            FileSize = probe.Size;
            VideoWidth = 0;
            VideoHeight = 0;
            Duration = TimeSpan.Zero;
            Notice = AppLangResources.Get(problem);
            LoadVersion = version;
            ReloadRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        // Ignore spurious watcher events (e.g. macOS FSEvents metadata touches) so active playback does not restart.
        if (skipIfUnchanged
            && Source is not null
            && string.Equals(_loadedPath, path, StringComparison.Ordinal)
            && _loadedLength == probe.Size
            && _loadedWriteUtc == probe.LastWriteUtc)
        {
            return;
        }

        _loadedPath = path;
        _loadedLength = probe.Size;
        _loadedWriteUtc = probe.LastWriteUtc;
        FileSize = probe.Size;
        VideoWidth = 0;
        VideoHeight = 0;
        Duration = TimeSpan.Zero;
        // VideoTextTrack derives from AvaloniaObject and must be instantiated on the UI thread.
        SidecarTracks = probe.SidecarFiles.Select((s, index) => new VideoTextTrack
        {
            Kind = VideoTextTrackKind.Subtitles,
            Language = s.Language,
            Label = s.Label,
            Source = s.Source,
            IsDefault = index == 0,
        }).ToArray();
        Notice = null;
        Source = VideoSource.FromFile(path);
        LoadVersion = version;
        ReloadRequested?.Invoke(this, EventArgs.Empty);
    }

    public override void Dispose()
    {
        if (Disposed) return;
        base.Dispose();
        _loadedPath = null;
        Source = null;
        SidecarTracks = [];
        ReloadRequested?.Invoke(this, EventArgs.Empty);
    }

    protected override void NoticeChanged() => OnPropertyChanged(nameof(ShowPlayer));
    partial void OnSourceChanged(VideoSource? value) => OnPropertyChanged(nameof(ShowPlayer));
    partial void OnFileSizeChanged(long value) => OnPropertyChanged(nameof(MetaText));
    partial void OnVideoWidthChanged(int value) => OnPropertyChanged(nameof(MetaText));
    partial void OnVideoHeightChanged(int value) => OnPropertyChanged(nameof(MetaText));
    partial void OnDurationChanged(TimeSpan value) => OnPropertyChanged(nameof(MetaText));
    partial void OnIsLoopingChanged(bool value) => OnPropertyChanged(nameof(LoopTooltip));

    internal static string? FormatLabel(string path)
    {
        var ext = System.IO.Path.GetExtension(path);
        return string.IsNullOrWhiteSpace(ext) ? null : ext.TrimStart('.').ToUpperInvariant();
    }

    internal static string FormatDuration(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero) return "0:00";
        var totalSeconds = (long)duration.TotalSeconds;
        var hours = totalSeconds / 3600;
        var minutes = (totalSeconds % 3600) / 60;
        var seconds = totalSeconds % 60;
        return hours > 0
            ? $"{hours}:{minutes:00}:{seconds:00}"
            : $"{minutes}:{seconds:00}";
    }

    internal static IReadOnlyList<SidecarSubtitle> DiscoverSidecarSubtitles(string videoPath)
    {
        var dir = System.IO.Path.GetDirectoryName(videoPath);
        var stem = System.IO.Path.GetFileNameWithoutExtension(videoPath);
        if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(stem) || !Directory.Exists(dir))
        {
            return [];
        }

        var tracks = new List<SidecarSubtitle>();
        try
        {
            // Prefix filter avoids scanning thousands of unrelated entries in large folders such as Downloads.
            var options = new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive };
            foreach (var file in Directory.EnumerateFiles(dir, stem + ".*", options))
            {
                var ext = System.IO.Path.GetExtension(file);
                if (!ext.Equals(".vtt", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".srt", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var fileStem = System.IO.Path.GetFileNameWithoutExtension(file);
                string? language = null;
                if (fileStem.Equals(stem, StringComparison.OrdinalIgnoreCase))
                {
                    language = null;
                }
                else if (fileStem.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase))
                {
                    language = fileStem[(stem.Length + 1)..];
                }
                else
                {
                    continue;
                }

                tracks.Add(new SidecarSubtitle(
                    string.IsNullOrWhiteSpace(language) ? null : language,
                    string.IsNullOrWhiteSpace(language) ? System.IO.Path.GetFileName(file) : language,
                    new Uri(System.IO.Path.GetFullPath(file))));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
        return tracks;
    }

    private static FileProbe ProbeFile(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return new FileProbe(0, default, AppLangResourceKind.FileMissing, []);
            var info = new FileInfo(path);
            if (!info.Exists) return new FileProbe(0, default, AppLangResourceKind.FileMissing, []);
            if (info.Length == 0) return new FileProbe(0, info.LastWriteTimeUtc, AppLangResourceKind.VideoFileEmpty, []);
            // Verify read access without buffering the whole video into memory.
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                Span<byte> probe = stackalloc byte[1];
                _ = stream.Read(probe);
            }
            return new FileProbe(info.Length, info.LastWriteTimeUtc, null, DiscoverSidecarSubtitles(path));
        }
        catch (FileNotFoundException)
        {
            return new FileProbe(0, default, AppLangResourceKind.FileMissing, []);
        }
        catch (DirectoryNotFoundException)
        {
            return new FileProbe(0, default, AppLangResourceKind.FileMissing, []);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new FileProbe(0, default, AppLangResourceKind.FileUnreadable, []);
        }
    }

    internal sealed record SidecarSubtitle(string? Language, string Label, Uri Source);

    private sealed record FileProbe(long Size, DateTime LastWriteUtc, AppLangResourceKind? Problem, IReadOnlyList<SidecarSubtitle> SidecarFiles);
}
