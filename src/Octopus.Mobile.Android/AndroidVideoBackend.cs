using Android.Graphics;
using Android.Media;
using Android.OS;
using Android.Runtime;
using Avalonia;
using TKCode.Arc;
using OperationCanceledException = System.OperationCanceledException;
using VideoSource = TKCode.Arc.VideoSource;

namespace Octopus.Mobile.Android;

/// <summary>
/// Android video playback backend for <see cref="VideoPlayer"/> over <c>android.media.MediaPlayer</c> and
/// <c>ImageReader</c> (<c>YUV_420_888</c> converted to BGRA via <see cref="VideoYuv"/>). Registered at startup in
/// <see cref="AndroidApp"/> because the published <c>TKCode.Arc.Video.Native</c> package ships desktop shims only.
/// </summary>
internal sealed class AndroidVideoBackend : IVideoBackend
{
    public static AndroidVideoBackend Instance { get; } = new();

    private AndroidVideoBackend()
    {
    }

    public string Name => "mediaplayer";

    public bool IsReal => true;

    public VideoFrameKinds FrameKinds => VideoFrameKinds.CpuBgra;

    public IReadOnlyList<string> GpuHandleTypes => [];

    public VideoSupport CanPlay(string mediaType)
    {
        if (string.IsNullOrWhiteSpace(mediaType)) return VideoSupport.No;
        var bare = mediaType.Split(';', 2)[0].Trim().ToLowerInvariant();
        if (bare is not ("video/mp4" or "video/webm" or "video/3gpp" or "video/x-matroska" or "video/mp2t" or "video/quicktime" or "audio/mp4" or "audio/mpeg"))
        {
            return VideoSupport.No;
        }
        return bare == "video/mp4" && HasDecoder(MediaFormat.MimetypeVideoAvc) ? VideoSupport.Probably : VideoSupport.Maybe;
    }

    public IVideoPlayer CreatePlayer(VideoPlayerOptions? options = null) => new AndroidVideoPlayer(this);

    private static bool HasDecoder(string mime)
    {
        try
        {
            using var list = new MediaCodecList(MediaCodecListKind.RegularCodecs);
            foreach (var info in list.GetCodecInfos() ?? [])
            {
                if (info.IsEncoder) continue;
                foreach (var type in info.GetSupportedTypes() ?? [])
                {
                    if (string.Equals(type, mime, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
        }
        catch (Java.Lang.Throwable)
        {
            return true;
        }
        return false;
    }
}

internal sealed class AndroidVideoPlayer : VideoPlayerBase, IVideoFrameOwner, IVideoEmbeddedTextTracks
{
    private const int MaxImages = 3;
    private static readonly TimeSpan PositionTick = TimeSpan.FromMilliseconds(250);
    private const int MediaInfoBufferingStart = 701;
    private const int MediaInfoBufferingEnd = 702;

    private readonly MediaPlayer _player = new();
    private readonly Timer _ticker;
    private readonly Handler? _looperHandler;
    private readonly ImageAvailableListener _imageListener;
    private ImageReader? _reader;
    private PixelSize _readerSize;
    private TaskCompletionSource? _prepared;
    private int _loadVersion;
    private bool _isPrepared;
    private bool _wantPlay;
    private bool _buffering;
    private bool _leased;
    private bool _frameFailureTraced;
    private TimeSpan _lastPosition;
    private bool _redeliver;
    private long _frameToken;
    private byte[] _pixels = [];
    private PixelSize _pixelsSize;
    private bool _hasPixels;
    private TimeSpan _pixelsTime;
    private int _rotationDegrees;
    private int[] _textIndexes = [];
    private int _selectedText = -1;
    private IReadOnlyList<VideoEmbeddedTextTrackInfo> _textTracks = [];

    public AndroidVideoPlayer(AndroidVideoBackend backend) : base(backend)
    {
        var looper = Looper.MyLooper() ?? Looper.MainLooper;
        _looperHandler = looper is not null ? new Handler(looper) : null;
        _imageListener = new ImageAvailableListener(this);
        _ticker = new Timer(static state => ((AndroidVideoPlayer)state!).RaisePositionChanged(), this, Timeout.Infinite, Timeout.Infinite);
        _player.Prepared += OnPrepared;
        _player.Error += OnError;
        _player.Completion += OnCompletion;
        _player.Info += OnInfo;
        _player.BufferingUpdate += OnBufferingUpdate;
        _player.SeekComplete += OnSeekComplete;
        _player.VideoSizeChanged += OnVideoSizeChanged;
        _player.TimedText += OnTimedText;
    }

    public override TimeSpan Position
    {
        get
        {
            if (IsDisposed || !_isPrepared) return TimeSpan.Zero;
            try
            {
                _lastPosition = TimeSpan.FromMilliseconds(Math.Max(0, _player.CurrentPosition));
            }
            catch (Exception exception) when (IsPlatformFailure(exception))
            {
            }
            return Duration > TimeSpan.Zero && _lastPosition > Duration ? Duration : _lastPosition;
        }
    }

    public IReadOnlyList<VideoEmbeddedTextTrackInfo> EmbeddedTextTracks => _textTracks;

    public event EventHandler? EmbeddedTextTracksChanged;

    public event EventHandler<VideoEmbeddedCueEventArgs>? EmbeddedCue;

    public override async Task LoadAsync(VideoSource source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        var version = ++_loadVersion;
        SetState(VideoPlaybackState.Loading);
        ResetMedia();

        Uri uri;
        try
        {
            uri = await VideoSourceFiles.MaterializeAsync(source, cancellationToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            if (version == _loadVersion && !IsDisposed) SetState(VideoPlaybackState.Idle);
            throw;
        }
        catch (Exception exception)
        {
            if (version == _loadVersion && !IsDisposed)
            {
                Fail(exception is NotSupportedException ? VideoErrorKind.Unsupported : VideoErrorKind.Network, exception.Message, exception);
            }
            return;
        }

        if (version != _loadVersion || IsDisposed) return;

        var dataSource = uri.IsFile ? uri.LocalPath : uri.AbsoluteUri;
        // MediaMetadataRetriever opens and parses the container; keep it off the UI thread.
        _rotationDegrees = uri.IsFile
            ? await Task.Run(() => ReadRotationDegrees(dataSource), cancellationToken).ConfigureAwait(true)
            : 0;
        if (version != _loadVersion || IsDisposed) return;

        var prepared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _prepared = prepared;
        try
        {
            _player.SetDataSource(dataSource);
            _player.Looping = IsLooping;
            ApplyGain();
            _player.PrepareAsync();
        }
        catch (Exception exception) when (IsPlatformFailure(exception))
        {
            _prepared = null;
            Fail(VideoErrorKind.Network, exception.Message, exception);
            return;
        }

        using (cancellationToken.Register(static state => ((TaskCompletionSource)state!).TrySetCanceled(), prepared))
        {
            try
            {
                await prepared.Task.ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                if (version == _loadVersion && !IsDisposed)
                {
                    ResetMedia();
                    SetState(VideoPlaybackState.Idle);
                }
                throw;
            }
        }
    }

    public override void Play()
    {
        if (IsDisposed || !_isPrepared)
        {
            _wantPlay = true;
            return;
        }
        _wantPlay = true;
        try
        {
            if (State == VideoPlaybackState.Ended)
            {
                _player.SeekTo(0);
            }
            ApplyRate();
            _player.Start();
        }
        catch (Exception exception) when (IsPlatformFailure(exception))
        {
            FailPlayback(VideoErrorKind.Decode, exception);
            return;
        }
        _ticker.Change(PositionTick, PositionTick);
        SetState(_buffering ? VideoPlaybackState.Buffering : VideoPlaybackState.Playing);
        RaisePositionChanged();
    }

    public override void Pause()
    {
        _wantPlay = false;
        if (IsDisposed || !_isPrepared) return;
        try
        {
            if (_player.IsPlaying)
            {
                _player.Pause();
            }
        }
        catch (Exception exception) when (IsPlatformFailure(exception))
        {
            TraceFailure("pausing", exception);
        }
        _ticker.Change(Timeout.Infinite, Timeout.Infinite);
        if (State is VideoPlaybackState.Playing or VideoPlaybackState.Buffering)
        {
            SetState(VideoPlaybackState.Paused);
        }
        RaisePositionChanged();
    }

    public override void Seek(TimeSpan position, VideoSeekMode mode = VideoSeekMode.Accurate)
    {
        if (IsDisposed || !_isPrepared) return;
        var ms = (long)Math.Clamp(position.TotalMilliseconds, 0, Math.Max(0, Duration.TotalMilliseconds));
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(26))
            {
                _player.SeekTo(ms, mode == VideoSeekMode.Accurate ? MediaPlayerSeekMode.Closest : MediaPlayerSeekMode.PreviousSync);
            }
            else
            {
                _player.SeekTo((int)ms);
            }
        }
        catch (Exception exception) when (IsPlatformFailure(exception))
        {
            TraceFailure("seeking", exception);
            return;
        }
        if (State == VideoPlaybackState.Ended)
        {
            SetState(VideoPlaybackState.Paused);
        }
        RaisePositionChanged();
    }

    public override bool TryAcquireFrame(in VideoFrameRequest request, out VideoFrameLease lease)
    {
        lease = default;
        if (IsDisposed || _leased || (request.Accepted & VideoFrameKinds.CpuBgra) == 0 || _reader is null)
        {
            return false;
        }
        var converted = ConvertLatest(request.TargetSize);
        if (!converted && !(_redeliver && _hasPixels))
        {
            return false;
        }
        _redeliver = false;
        _leased = true;
        var length = _pixelsSize.Width * _pixelsSize.Height * 4;
        lease = new VideoFrameLease(this, ++_frameToken, _pixelsSize, _pixelsTime, _pixels.AsSpan(0, length), _pixelsSize.Width * 4, _rotationDegrees);
        return true;
    }

    void IVideoFrameOwner.ReleaseFrame(long token) => _leased = false;

    public void SelectEmbeddedTextTrack(int index)
    {
        if (IsDisposed || !_isPrepared || index == _selectedText || index >= _textIndexes.Length || index < -1)
        {
            return;
        }
        try
        {
            if (_selectedText >= 0) _player.DeselectTrack(_textIndexes[_selectedText]);
            if (index >= 0) _player.SelectTrack(_textIndexes[index]);
            _selectedText = index;
        }
        catch (Exception exception) when (IsPlatformFailure(exception))
        {
            TraceFailure($"selecting text track {index}", exception);
        }
    }

    protected override void OnOutputGainChanged() => ApplyGain();

    protected override void OnLoopingChanged()
    {
        if (IsDisposed) return;
        try
        {
            _player.Looping = IsLooping;
        }
        catch (Exception exception) when (IsPlatformFailure(exception))
        {
            TraceFailure("setting looping", exception);
        }
    }

    protected override void OnPlaybackRateChanged(double oldRate)
    {
        if (!IsDisposed && _isPrepared && _player.IsPlaying)
        {
            ApplyRate();
        }
    }

    protected override void OnFrameTargetChanged() => _redeliver = true;

    protected override void Dispose(bool disposing)
    {
        _loadVersion++;
        _ticker.Dispose();
        _prepared?.TrySetCanceled();
        _prepared = null;
        _player.Prepared -= OnPrepared;
        _player.Error -= OnError;
        _player.Completion -= OnCompletion;
        _player.Info -= OnInfo;
        _player.BufferingUpdate -= OnBufferingUpdate;
        _player.SeekComplete -= OnSeekComplete;
        _player.VideoSizeChanged -= OnVideoSizeChanged;
        _player.TimedText -= OnTimedText;
        try { _player.Release(); }
        catch (Java.Lang.Throwable) { }
        _player.Dispose();
        if (_reader is not null)
        {
            try { _reader.SetOnImageAvailableListener(null, null); }
            catch (Java.Lang.Throwable) { }
            try { _reader.Close(); }
            catch (Java.Lang.Throwable) { }
            _reader.Dispose();
            _reader = null;
        }
        _imageListener.Dispose();
        _looperHandler?.Dispose();
        _pixels = [];
        base.Dispose(disposing);
    }

    private void OnImageAvailable()
    {
        if (!IsDisposed && !_leased) RaiseFrameAvailable();
    }

    private void OnPrepared(object? sender, EventArgs e)
    {
        if (IsDisposed) return;
        try
        {
            _isPrepared = true;
            var duration = _player.Duration;
            SetDuration(duration > 0 ? TimeSpan.FromMilliseconds(duration) : TimeSpan.Zero);
            SetSeekable(duration > 0);
            if (_player.VideoWidth > 0 && _player.VideoHeight > 0)
            {
                EnsureReader(_player.VideoWidth, _player.VideoHeight);
            }
            ReadTextTracks();
            SetState(VideoPlaybackState.Paused);
            _prepared?.TrySetResult();
            _prepared = null;
            RaiseFrameAvailable();
        }
        catch (Exception exception) when (IsPlatformFailure(exception))
        {
            FailPlayback(VideoErrorKind.Unsupported, exception);
            return;
        }
        if (_wantPlay) Play();
    }

    private void OnError(object? sender, MediaPlayer.ErrorEventArgs e)
    {
        e.Handled = true;
        if (IsDisposed) return;
        var kind = e.Extra switch
        {
            -1004 or -110 => VideoErrorKind.Network,
            -1007 => VideoErrorKind.Decode,
            -1010 => VideoErrorKind.Unsupported,
            _ => (int)e.What == 100 ? VideoErrorKind.Aborted : VideoErrorKind.Decode,
        };
        _isPrepared = false;
        Fail(kind, $"MediaPlayer error {(int)e.What} ({e.Extra}).");
        _prepared?.TrySetResult();
        _prepared = null;
    }

    private void OnCompletion(object? sender, EventArgs e)
    {
        if (IsDisposed || IsLooping) return;
        _wantPlay = false;
        _ticker.Change(Timeout.Infinite, Timeout.Infinite);
        SetState(VideoPlaybackState.Ended);
        RaisePositionChanged();
    }

    private void OnInfo(object? sender, MediaPlayer.InfoEventArgs e)
    {
        if (IsDisposed) return;
        switch ((int)e.What)
        {
            case MediaInfoBufferingStart:
                _buffering = true;
                if (State == VideoPlaybackState.Playing) SetState(VideoPlaybackState.Buffering);
                break;
            case MediaInfoBufferingEnd:
                _buffering = false;
                if (State == VideoPlaybackState.Buffering) SetState(VideoPlaybackState.Playing);
                break;
        }
    }

    private void OnBufferingUpdate(object? sender, MediaPlayer.BufferingUpdateEventArgs e)
    {
        if (!IsDisposed && Duration > TimeSpan.Zero)
        {
            SetBuffered([new VideoTimeRange(TimeSpan.Zero, Duration * Math.Clamp(e.Percent, 0, 100) / 100.0)]);
        }
    }

    private void OnSeekComplete(object? sender, EventArgs e)
    {
        if (!IsDisposed)
        {
            RaisePositionChanged();
            RaiseFrameAvailable();
        }
    }

    private void OnVideoSizeChanged(object? sender, MediaPlayer.VideoSizeChangedEventArgs e)
    {
        if (IsDisposed || e.Width <= 0 || e.Height <= 0) return;
        try
        {
            EnsureReader(e.Width, e.Height);
        }
        catch (Exception exception) when (IsPlatformFailure(exception))
        {
            FailPlayback(VideoErrorKind.Unsupported, exception);
        }
    }

    private void OnTimedText(object? sender, MediaPlayer.TimedTextEventArgs e)
    {
        if (IsDisposed || _selectedText < 0) return;
        string text;
        try
        {
            text = e.Text?.Text ?? "";
        }
        catch (Exception exception) when (IsPlatformFailure(exception))
        {
            TraceFailure("reading a timed text cue", exception);
            return;
        }
        var markup = text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);
        EmbeddedCue?.Invoke(this, new VideoEmbeddedCueEventArgs(_selectedText, Position, null, markup));
    }

    private void EnsureReader(int width, int height)
    {
        var size = new PixelSize(width, height);
        if (_reader is not null && _readerSize == size) return;
        var old = _reader;
        _reader = ImageReader.NewInstance(width, height, ImageFormatType.Yuv420888, MaxImages);
        _reader.SetOnImageAvailableListener(_imageListener, _looperHandler);
        _readerSize = size;
        _player.SetSurface(_reader.Surface);
        if (old is not null)
        {
            try { old.SetOnImageAvailableListener(null, null); }
            catch (Java.Lang.Throwable) { }
            old.Close();
            old.Dispose();
        }
        var natural = _rotationDegrees is 90 or 270 ? new PixelSize(height, width) : size;
        SetNaturalSize(natural);
    }

    private unsafe bool ConvertLatest(PixelSize target)
    {
        Image? image = null;
        try
        {
            image = _reader!.AcquireLatestImage();
            if (image is null) return false;
            var planes = image.GetPlanes();
            if (planes is not { Length: >= 3 }) return false;
            var width = image.Width;
            var height = image.Height;
            var y = PlaneSpan(planes[0]);
            var u = PlaneSpan(planes[1]);
            var v = PlaneSpan(planes[2]);
            var yRowStride = planes[0].RowStride;
            var chromaRowStride = planes[1].RowStride;
            var chromaPixelStride = planes[1].PixelStride;
            if (!AndroidVideoYuv.PlanesFit(width, height, y.Length, yRowStride, u.Length, v.Length, chromaRowStride, chromaPixelStride))
            {
                TraceFrameFailure("an image whose planes are smaller than its size");
                return false;
            }
            // Swap target axes when the video carries 90/270 rotation so portrait clips keep full display resolution.
            var orientedTarget = _rotationDegrees is 90 or 270 ? new PixelSize(target.Height, target.Width) : target;
            var size = Fit(width, height, orientedTarget);
            var length = size.Width * size.Height * 4;
            if (_pixels.Length < length) _pixels = new byte[length];
            AndroidVideoYuv.ToBgra(y, yRowStride, u, v, chromaRowStride, chromaPixelStride, width, height, _pixels, size.Width, size.Height);
            _pixelsSize = size;
            _pixelsTime = Position;
            _hasPixels = true;
            return true;
        }
        catch (Exception exception) when (IsPlatformFailure(exception))
        {
            TraceFrameFailure(exception.Message);
            return false;
        }
        finally
        {
            try
            {
                image?.Close();
                image?.Dispose();
            }
            catch (Exception exception) when (IsPlatformFailure(exception))
            {
                TraceFrameFailure(exception.Message);
            }
        }
    }

    private void TraceFrameFailure(string message)
    {
        if (!_frameFailureTraced)
        {
            _frameFailureTraced = true;
            System.Diagnostics.Trace.TraceWarning($"Octopus.AndroidVideo: a video frame could not be read: {message}");
        }
    }

    private static unsafe ReadOnlySpan<byte> PlaneSpan(Image.Plane plane)
    {
        var buffer = plane.Buffer!;
        var address = JNIEnv.GetDirectBufferAddress(buffer.Handle);
        return address == 0 ? [] : new ReadOnlySpan<byte>((void*)address, buffer.Capacity());
    }

    private static PixelSize Fit(int width, int height, PixelSize target)
    {
        var scale = 1.0;
        if (target.Width > 0 && target.Width < width) scale = (double)target.Width / width;
        if (target.Height > 0 && target.Height < height) scale = Math.Min(scale, (double)target.Height / height);
        return new PixelSize(Math.Max(1, (int)(width * scale + 0.5)), Math.Max(1, (int)(height * scale + 0.5)));
    }

    private static int ReadRotationDegrees(string dataSource)
    {
        try
        {
            using var retriever = new MediaMetadataRetriever();
            retriever.SetDataSource(dataSource);
            var raw = retriever.ExtractMetadata(MetadataKey.VideoRotation);
            return int.TryParse(raw, out var deg) && deg is 0 or 90 or 180 or 270 ? deg : 0;
        }
        catch (Exception exception) when (IsPlatformFailure(exception) || exception is IOException)
        {
            return 0;
        }
    }

    private void ReadTextTracks()
    {
        var indexes = new List<int>();
        var infos = new List<VideoEmbeddedTextTrackInfo>();
        try
        {
            var tracks = _player.GetTrackInfo() ?? [];
            for (var i = 0; i < tracks.Length; i++)
            {
                if (tracks[i].TrackType != MediaTrackType.Timedtext) continue;
                var language = tracks[i].Language;
                infos.Add(new VideoEmbeddedTextTrackInfo(infos.Count, VideoTextTrackKind.Subtitles,
                    string.IsNullOrEmpty(language) || language == "und" ? null : language, null));
                indexes.Add(i);
            }
        }
        catch (Exception exception) when (IsPlatformFailure(exception))
        {
            TraceFailure("listing the tracks", exception);
            indexes.Clear();
            infos.Clear();
        }
        _textIndexes = [.. indexes];
        _selectedText = -1;
        if (infos.Count > 0 || _textTracks.Count > 0)
        {
            _textTracks = infos;
            EmbeddedTextTracksChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void ResetMedia()
    {
        _prepared?.TrySetCanceled();
        _prepared = null;
        _isPrepared = false;
        _wantPlay = false;
        _buffering = false;
        _hasPixels = false;
        _pixels = [];
        _rotationDegrees = 0;
        _lastPosition = TimeSpan.Zero;
        _ticker.Change(Timeout.Infinite, Timeout.Infinite);
        try
        {
            _player.Reset();
            if (_reader is not null) _player.SetSurface(_reader.Surface);
        }
        catch (Exception exception) when (IsPlatformFailure(exception))
        {
            TraceFailure("resetting the player", exception);
        }
        SetDuration(TimeSpan.Zero);
        SetBuffered([]);
        SetSeekable(false);
        _textIndexes = [];
        _selectedText = -1;
        if (_textTracks.Count > 0)
        {
            _textTracks = [];
            EmbeddedTextTracksChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void ApplyGain()
    {
        if (IsDisposed) return;
        try
        {
            var gain = (float)EffectiveGain;
            _player.SetVolume(gain, gain);
        }
        catch (Exception exception) when (IsPlatformFailure(exception))
        {
            TraceFailure("setting the volume", exception);
        }
    }

    private void ApplyRate()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(23)) return;
        try
        {
            _player.PlaybackParams = (_player.PlaybackParams ?? new PlaybackParams()).SetSpeed((float)PlaybackRate)!;
        }
        catch (Exception exception) when (IsPlatformFailure(exception))
        {
            TraceFailure($"setting the playback rate {PlaybackRate}", exception);
        }
    }

    private void FailPlayback(VideoErrorKind kind, Exception exception)
    {
        _isPrepared = false;
        _wantPlay = false;
        _ticker.Change(Timeout.Infinite, Timeout.Infinite);
        Fail(kind, exception.Message, exception);
        _prepared?.TrySetResult();
        _prepared = null;
    }

    private static bool IsPlatformFailure(Exception exception) =>
        exception is Java.Lang.Throwable or InvalidOperationException or ArgumentException or NotSupportedException;

    private static void TraceFailure(string what, Exception exception) =>
        System.Diagnostics.Trace.TraceWarning($"Octopus.AndroidVideo: {what} failed: {exception.Message}");

    private sealed class ImageAvailableListener(AndroidVideoPlayer owner) : Java.Lang.Object, ImageReader.IOnImageAvailableListener
    {
        public void OnImageAvailable(ImageReader? reader) => owner.OnImageAvailable();
    }
}

/// <summary>Converts Android <c>YUV_420_888</c> planes to opaque BGRA8888 with single-pass downscaling (BT.709 for HD, BT.601 for SD).</summary>
internal static class AndroidVideoYuv
{
    public static bool PlanesFit(int width, int height, int yLength, int yRowStride, int uLength, int vLength, int chromaRowStride, int chromaPixelStride)
    {
        if (width <= 0 || height <= 0 || yRowStride <= 0 || chromaRowStride <= 0 || chromaPixelStride <= 0) return false;
        var lastY = (long)(height - 1) * yRowStride + (width - 1);
        if (lastY >= yLength) return false;
        var chromaW = (width + 1) / 2;
        var chromaH = (height + 1) / 2;
        var lastChroma = (long)(chromaH - 1) * chromaRowStride + (long)(chromaW - 1) * chromaPixelStride;
        return lastChroma < uLength && lastChroma < vLength;
    }

    public static unsafe void ToBgra(
        ReadOnlySpan<byte> yPlane,
        int yRowStride,
        ReadOnlySpan<byte> uPlane,
        ReadOnlySpan<byte> vPlane,
        int chromaRowStride,
        int chromaPixelStride,
        int width,
        int height,
        Span<byte> dst,
        int targetWidth,
        int targetHeight)
    {
        if (targetWidth <= 0 || targetHeight <= 0 || dst.Length < targetWidth * targetHeight * 4) return;

        // Limited-range fixed-point coefficients (scaled by 1024): BT.709 for HD (>= 720p), BT.601 for SD.
        var hd = width >= 1280 || height >= 720;
        var rv = hd ? 1836 : 1634;
        var gu = hd ? -218 : -401;
        var gv = hd ? -546 : -833;
        var bu = hd ? 2163 : 2066;

        // 16.16 fixed-point stepping eliminates per-pixel 64-bit divisions on every frame.
        var xStep = ((long)width << 16) / targetWidth;
        var yStep = ((long)height << 16) / targetHeight;
        var oneToOne = targetWidth == width && targetHeight == height;

        fixed (byte* yPtr = yPlane, uPtr = uPlane, vPtr = vPlane, dstBytes = dst)
        {
            var dstPixels = (uint*)dstBytes;
            long yPos = 0;
            for (var dy = 0; dy < targetHeight; dy++)
            {
                var sy = oneToOne ? dy : (int)(yPos >> 16);
                yPos += yStep;
                var yRow = yPtr + sy * yRowStride;
                var cOffset = (sy >> 1) * chromaRowStride;
                var uRow = uPtr + cOffset;
                var vRow = vPtr + cOffset;
                var outRow = dstPixels + dy * targetWidth;

                if (oneToOne)
                {
                    for (var dx = 0; dx < targetWidth; dx++)
                    {
                        var c = 1192 * Math.Max(0, yRow[dx] - 16);
                        var cIdx = (dx >> 1) * chromaPixelStride;
                        var d = uRow[cIdx] - 128;
                        var e = vRow[cIdx] - 128;

                        uint b = ClampByte((c + bu * d + 512) >> 10);
                        uint g = ClampByte((c + gu * d + gv * e + 512) >> 10);
                        uint r = ClampByte((c + rv * e + 512) >> 10);
                        outRow[dx] = b | (g << 8) | (r << 16) | 0xFF000000u;
                    }
                }
                else
                {
                    long xPos = 0;
                    for (var dx = 0; dx < targetWidth; dx++)
                    {
                        var sx = (int)(xPos >> 16);
                        xPos += xStep;
                        var c = 1192 * Math.Max(0, yRow[sx] - 16);
                        var cIdx = (sx >> 1) * chromaPixelStride;
                        var d = uRow[cIdx] - 128;
                        var e = vRow[cIdx] - 128;

                        uint b = ClampByte((c + bu * d + 512) >> 10);
                        uint g = ClampByte((c + gu * d + gv * e + 512) >> 10);
                        uint r = ClampByte((c + rv * e + 512) >> 10);
                        outRow[dx] = b | (g << 8) | (r << 16) | 0xFF000000u;
                    }
                }
            }
        }
    }

    private static byte ClampByte(int value) => value <= 0 ? (byte)0 : value >= 255 ? (byte)255 : (byte)value;
}
