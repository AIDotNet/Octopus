using Avalonia;
using Avalonia.Threading;
using AVFoundation;
using CoreMedia;
using CoreVideo;
using TKCode.Arc;

namespace Octopus.Mobile.iOS;

/// <summary>
/// iOS video playback backend for <see cref="VideoPlayer"/> over <c>AVFoundation</c> (<c>AVPlayer</c> +
/// <c>AVPlayerItemVideoOutput</c> in <c>BGRA8888</c>). Runs directly on Apple's managed iOS bindings with zero
/// external native frameworks so both NativeAOT device builds and iOS Simulator work out of the box.
/// </summary>
internal sealed class IosVideoBackend : IVideoBackend
{
    public static IosVideoBackend Instance { get; } = new();

    private IosVideoBackend()
    {
    }

    public string Name => "avfoundation";

    public bool IsReal => true;

    public VideoFrameKinds FrameKinds => VideoFrameKinds.CpuBgra;

    public IReadOnlyList<string> GpuHandleTypes => [];

    public VideoSupport CanPlay(string mediaType)
    {
        if (string.IsNullOrWhiteSpace(mediaType)) return VideoSupport.No;
        var bare = mediaType.Split(';', 2)[0].Trim().ToLowerInvariant();
        return bare switch
        {
            "video/mp4" or "video/quicktime" or "video/x-m4v" or "application/vnd.apple.mpegurl" or "application/x-mpegurl" => VideoSupport.Probably,
            "video/3gpp" or "audio/mp4" or "audio/mpeg" => VideoSupport.Maybe,
            _ => VideoSupport.No,
        };
    }

    public IVideoPlayer CreatePlayer(VideoPlayerOptions? options = null) => new IosVideoPlayer(this);
}

internal sealed class IosVideoPlayer : VideoPlayerBase, IVideoFrameOwner
{
    private static readonly TimeSpan ActivePollInterval = TimeSpan.FromMilliseconds(16);
    private static readonly TimeSpan LoadingPollInterval = TimeSpan.FromMilliseconds(40);
    private const long PositionReportIntervalMs = 250;
    private const long BufferedReportIntervalMs = 500;

    private readonly DispatcherTimer _pollTimer;
    private AVPlayer? _player;
    private AVPlayerItem? _item;
    private AVPlayerItemVideoOutput? _output;
    private NSObject? _endObserver;
    private TaskCompletionSource? _readyTcs;
    private int _loadVersion;
    private bool _isReady;
    private bool _wantPlay;
    private bool _leased;
    private bool _redeliver;
    private bool _hasPixels;
    private bool _awaitingFrame;
    private long _frameToken;
    private byte[] _pixels = [];
    private PixelSize _pixelsSize;
    private TimeSpan _pixelsTime;
    private int _rotationDegrees;
    private long _lastPositionReportTick;
    private long _lastBufferedReportTick;
    private TimeSpan _lastDuration;
    private int _frameWaitProbes;

    public IosVideoPlayer(IosVideoBackend backend) : base(backend)
    {
        _pollTimer = new DispatcherTimer { Interval = ActivePollInterval };
        _pollTimer.Tick += OnPollTick;
    }

    public override TimeSpan Position
    {
        get
        {
            if (IsDisposed || _player is null || !_isReady) return TimeSpan.Zero;
            var seconds = _player.CurrentTime.Seconds;
            if (!double.IsFinite(seconds) || seconds < 0) return TimeSpan.Zero;
            var pos = TimeSpan.FromSeconds(seconds);
            return Duration > TimeSpan.Zero && pos > Duration ? Duration : pos;
        }
    }

    public override async Task LoadAsync(VideoSource source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        var version = ++_loadVersion;
        SetState(VideoPlaybackState.Loading);
        TearDownMedia();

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

        var nsUrl = uri.IsFile ? NSUrl.FromFilename(uri.LocalPath) : NSUrl.FromString(uri.AbsoluteUri);
        if (nsUrl is null)
        {
            Fail(VideoErrorKind.Unsupported, "Invalid media URL.");
            return;
        }

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _readyTcs = ready;

        var attrs = new CVPixelBufferAttributes { PixelFormatType = CVPixelFormatType.CV32BGRA };
        _output = new AVPlayerItemVideoOutput(attrs);
        using var asset = new AVUrlAsset(nsUrl);
        _item = new AVPlayerItem(asset);
        _item.AddOutput(_output);
        _player = new AVPlayer(_item)
        {
            ActionAtItemEnd = AVPlayerActionAtItemEnd.None,
            Volume = (float)EffectiveGain,
            Muted = IsMuted,
        };
        _endObserver = NSNotificationCenter.DefaultCenter.AddObserver(
            AVPlayerItem.DidPlayToEndTimeNotification,
            OnDidPlayToEnd,
            _item);

        _awaitingFrame = true;
        _frameWaitProbes = 0;
        _pollTimer.Interval = LoadingPollInterval;
        _pollTimer.Start();

        using (cancellationToken.Register(static state => ((TaskCompletionSource)state!).TrySetCanceled(), ready))
        {
            try
            {
                await ready.Task.ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                if (version == _loadVersion && !IsDisposed)
                {
                    TearDownMedia();
                    SetState(VideoPlaybackState.Idle);
                }
                throw;
            }
        }
    }

    public override void Play()
    {
        if (IsDisposed) return;
        _wantPlay = true;
        if (!_isReady || _player is null) return;

        ConfigureAudioSession();
        if (State == VideoPlaybackState.Ended)
        {
            _player.Seek(CMTime.Zero);
        }
        _player.Volume = (float)EffectiveGain;
        _player.Muted = IsMuted;
        _player.PlayImmediatelyAtRate((float)PlaybackRate);
        _pollTimer.Interval = ActivePollInterval;
        _pollTimer.Start();
        SetState(_player.TimeControlStatus == AVPlayerTimeControlStatus.WaitingToPlayAtSpecifiedRate
            ? VideoPlaybackState.Buffering
            : VideoPlaybackState.Playing);
        RaisePositionChanged();
    }

    public override void Pause()
    {
        _wantPlay = false;
        if (IsDisposed || _player is null) return;
        _player.Pause();
        if (State is VideoPlaybackState.Playing or VideoPlaybackState.Buffering)
        {
            SetState(VideoPlaybackState.Paused);
        }
        if (!_awaitingFrame) _pollTimer.Stop();
        RaisePositionChanged();
    }

    public override void Seek(TimeSpan position, VideoSeekMode mode = VideoSeekMode.Accurate)
    {
        if (IsDisposed || _player is null || !_isReady) return;
        var clamped = Math.Clamp(position.TotalSeconds, 0, Math.Max(0, Duration.TotalSeconds));
        var target = CMTime.FromSeconds(clamped, 600);
        var tolerance = mode == VideoSeekMode.Accurate ? CMTime.Zero : CMTime.PositiveInfinity;
        _awaitingFrame = true;
        _frameWaitProbes = 0;
        _player.Seek(target, tolerance, tolerance, finished =>
        {
            if (finished && !IsDisposed)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (IsDisposed) return;
                    _frameWaitProbes = 0;
                    if (!_pollTimer.IsEnabled)
                    {
                        _pollTimer.Interval = LoadingPollInterval;
                        _pollTimer.Start();
                    }
                    RaisePositionChanged();
                    RaiseFrameAvailable();
                });
            }
        });
        if (State == VideoPlaybackState.Ended)
        {
            SetState(VideoPlaybackState.Paused);
        }
        RaisePositionChanged();
    }

    public override bool TryAcquireFrame(in VideoFrameRequest request, out VideoFrameLease lease)
    {
        lease = default;
        if (IsDisposed || _leased || (request.Accepted & VideoFrameKinds.CpuBgra) == 0 || _output is null || _player is null)
        {
            return false;
        }
        var copied = TryCopyCurrentFrame(request.TargetSize);
        if (!copied && !(_redeliver && _hasPixels))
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

    protected override void OnOutputGainChanged()
    {
        if (IsDisposed || _player is null) return;
        _player.Volume = (float)EffectiveGain;
        _player.Muted = IsMuted;
    }

    protected override void OnPlaybackRateChanged(double oldRate)
    {
        if (IsDisposed || _player is null || !_isReady) return;
        if (State is VideoPlaybackState.Playing or VideoPlaybackState.Buffering)
        {
            _player.Rate = (float)PlaybackRate;
        }
    }

    protected override void OnFrameTargetChanged() => _redeliver = true;

    protected override void Dispose(bool disposing)
    {
        _loadVersion++;
        _pollTimer.Stop();
        _pollTimer.Tick -= OnPollTick;
        TearDownMedia();
        base.Dispose(disposing);
    }

    private void OnPollTick(object? sender, EventArgs e)
    {
        if (IsDisposed || _item is null || _player is null)
        {
            _pollTimer.Stop();
            return;
        }

        if (!_isReady)
        {
            switch (_item.Status)
            {
                case AVPlayerItemStatus.ReadyToPlay:
                    OnItemReady();
                    break;
                case AVPlayerItemStatus.Failed:
                    var error = _item.Error?.LocalizedDescription ?? "AVPlayer failed to load media.";
                    _pollTimer.Stop();
                    Fail(VideoErrorKind.Decode, error);
                    _readyTcs?.TrySetResult();
                    _readyTcs = null;
                    return;
                default:
                    return;
            }
        }

        var now = Environment.TickCount64;
        if (now - _lastBufferedReportTick >= BufferedReportIntervalMs)
        {
            _lastBufferedReportTick = now;
            UpdateBufferedRanges();
        }

        if (_wantPlay && State is VideoPlaybackState.Playing or VideoPlaybackState.Buffering)
        {
            var next = _player.TimeControlStatus == AVPlayerTimeControlStatus.WaitingToPlayAtSpecifiedRate
                ? VideoPlaybackState.Buffering
                : VideoPlaybackState.Playing;
            if (State != next) SetState(next);

            if (now - _lastPositionReportTick >= PositionReportIntervalMs)
            {
                _lastPositionReportTick = now;
                RaisePositionChanged();
            }
        }

        if (_output is not null && !_leased)
        {
            var itemTime = _output.GetItemTime(CoreAnimation.CAAnimation.CurrentMediaTime());
            var hasFrame = _output.HasNewPixelBufferForItemTime(itemTime)
                || (!_wantPlay && _output.HasNewPixelBufferForItemTime(_player.CurrentTime));
            if (hasFrame)
            {
                RaiseFrameAvailable();
            }
            else if (!_wantPlay)
            {
                if (!_awaitingFrame || ++_frameWaitProbes > 30)
                {
                    _awaitingFrame = false;
                    _pollTimer.Stop();
                }
            }
        }
    }

    private void OnItemReady()
    {
        if (_item is null || _player is null) return;
        _isReady = true;

        var durationSec = _item.Duration.Seconds;
        var duration = double.IsFinite(durationSec) && durationSec > 0 ? TimeSpan.FromSeconds(durationSec) : TimeSpan.Zero;
        _lastDuration = duration;
        SetDuration(duration);
        SetSeekable(duration > TimeSpan.Zero);

        var (naturalSize, rotation) = ReadVideoGeometry(_item);
        _rotationDegrees = rotation;
        if (naturalSize.Width > 0 && naturalSize.Height > 0)
        {
            SetNaturalSize(naturalSize);
        }

        SetState(VideoPlaybackState.Paused);
        _readyTcs?.TrySetResult();
        _readyTcs = null;
        RaiseFrameAvailable();

        if (_wantPlay)
        {
            Play();
        }
    }

    private void OnDidPlayToEnd(NSNotification notification)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (IsDisposed || _player is null) return;
            if (IsLooping)
            {
                _player.Seek(CMTime.Zero);
                _player.PlayImmediatelyAtRate((float)PlaybackRate);
                RaisePositionChanged();
                return;
            }
            _wantPlay = false;
            _pollTimer.Stop();
            SetState(VideoPlaybackState.Ended);
            RaisePositionChanged();
        });
    }

    private unsafe bool TryCopyCurrentFrame(PixelSize target)
    {
        if (_output is null || _player is null) return false;
        var itemTime = _output.GetItemTime(CoreAnimation.CAAnimation.CurrentMediaTime());
        if (!_output.HasNewPixelBufferForItemTime(itemTime))
        {
            itemTime = _player.CurrentTime;
            if (!_output.HasNewPixelBufferForItemTime(itemTime)) return false;
        }

        var displayTime = CMTime.Zero;
        using var buffer = _output.CopyPixelBuffer(itemTime, ref displayTime);
        if (buffer is null) return false;

        if (buffer.Lock(CVPixelBufferLock.ReadOnly) != CVReturn.Success) return false;
        try
        {
            var srcWidth = (int)buffer.Width;
            var srcHeight = (int)buffer.Height;
            var srcStride = (int)buffer.BytesPerRow;
            var baseAddress = buffer.BaseAddress;
            if (srcWidth <= 0 || srcHeight <= 0 || baseAddress == IntPtr.Zero) return false;

            // Swap target axes for 90/270 rotated portrait videos so the frame matches full display resolution.
            var orientedTarget = _rotationDegrees is 90 or 270 ? new PixelSize(target.Height, target.Width) : target;
            var dstSize = Fit(srcWidth, srcHeight, orientedTarget);
            var dstStride = dstSize.Width * 4;
            var totalBytes = dstStride * dstSize.Height;
            if (_pixels.Length < totalBytes) _pixels = new byte[totalBytes];

            var srcPtr = (byte*)baseAddress;
            fixed (byte* dstPtr = _pixels)
            {
                if (dstSize.Width == srcWidth && dstSize.Height == srcHeight)
                {
                    if (srcStride == dstStride)
                    {
                        Buffer.MemoryCopy(srcPtr, dstPtr, totalBytes, totalBytes);
                    }
                    else
                    {
                        for (var y = 0; y < srcHeight; y++)
                        {
                            Buffer.MemoryCopy(srcPtr + y * srcStride, dstPtr + y * dstStride, dstStride, dstStride);
                        }
                    }
                }
                else
                {
                    // 16.16 fixed-point stepping eliminates per-pixel 64-bit divisions on 4K mobile clips.
                    var xStep = ((long)srcWidth << 16) / dstSize.Width;
                    var yStep = ((long)srcHeight << 16) / dstSize.Height;
                    long yPos = 0;
                    for (var y = 0; y < dstSize.Height; y++)
                    {
                        var sy = (int)(yPos >> 16);
                        yPos += yStep;
                        var srcRow = (uint*)(srcPtr + sy * srcStride);
                        var dstRow = (uint*)(dstPtr + y * dstStride);
                        long xPos = 0;
                        for (var x = 0; x < dstSize.Width; x++)
                        {
                            dstRow[x] = srcRow[(int)(xPos >> 16)];
                            xPos += xStep;
                        }
                    }
                }
            }

            _pixelsSize = dstSize;
            var pts = displayTime.Seconds;
            _pixelsTime = double.IsFinite(pts) && pts >= 0 ? TimeSpan.FromSeconds(pts) : Position;
            _hasPixels = true;
            _awaitingFrame = false;
            if (!_wantPlay) _pollTimer.Stop();
            return true;
        }
        finally
        {
            buffer.Unlock(CVPixelBufferLock.ReadOnly);
        }
    }

    private void UpdateBufferedRanges()
    {
        if (_item is null || _lastDuration <= TimeSpan.Zero) return;
        var loaded = _item.LoadedTimeRanges;
        if (loaded is null || loaded.Length == 0) return;
        var ranges = new List<VideoTimeRange>(loaded.Length);
        foreach (var value in loaded)
        {
            var range = value.CMTimeRangeValue;
            var start = range.Start.Seconds;
            var dur = range.Duration.Seconds;
            if (double.IsFinite(start) && double.IsFinite(dur) && dur > 0)
            {
                ranges.Add(new VideoTimeRange(TimeSpan.FromSeconds(Math.Max(0, start)), TimeSpan.FromSeconds(Math.Max(0, start + dur))));
            }
        }
        if (ranges.Count > 0) SetBuffered(ranges);
    }

    private static (PixelSize NaturalSize, int RotationDegrees) ReadVideoGeometry(AVPlayerItem item)
    {
        var size = item.PresentationSize;
        var rotation = 0;
        var videoMediaType = AVMediaTypes.Video.GetConstant();
        foreach (var itemTrack in item.Tracks ?? [])
        {
            if (itemTrack.AssetTrack is not { } track || track.MediaType != videoMediaType) continue;
            var t = track.PreferredTransform;
            if (Math.Abs(t.A) < 0.1 && t.B > 0.5 && t.C < -0.5 && Math.Abs(t.D) < 0.1) rotation = 90;
            else if (Math.Abs(t.A) < 0.1 && t.B < -0.5 && t.C > 0.5 && Math.Abs(t.D) < 0.1) rotation = 270;
            else if (t.A < -0.5 && Math.Abs(t.B) < 0.1 && Math.Abs(t.C) < 0.1 && t.D < -0.5) rotation = 180;

            if (size.Width <= 0 || size.Height <= 0)
            {
                var ns = track.NaturalSize;
                size = rotation is 90 or 270 ? new CoreGraphics.CGSize(ns.Height, ns.Width) : ns;
            }
            break;
        }
        return (new PixelSize(Math.Max(0, (int)Math.Round(size.Width)), Math.Max(0, (int)Math.Round(size.Height))), rotation);
    }

    private static PixelSize Fit(int width, int height, PixelSize target)
    {
        var scale = 1.0;
        if (target.Width > 0 && target.Width < width) scale = (double)target.Width / width;
        if (target.Height > 0 && target.Height < height) scale = Math.Min(scale, (double)target.Height / height);
        return new PixelSize(Math.Max(1, (int)(width * scale + 0.5)), Math.Max(1, (int)(height * scale + 0.5)));
    }

    private static void ConfigureAudioSession()
    {
        try
        {
            var session = AVAudioSession.SharedInstance();
            session.SetCategory(AVAudioSessionCategory.Playback, default(AVAudioSessionCategoryOptions), out _);
            session.SetActive(true, out _);
        }
        catch
        {
            // Ignore audio session activation errors in Simulator or restricted environments.
        }
    }

    private void TearDownMedia()
    {
        _pollTimer.Stop();
        _readyTcs?.TrySetCanceled();
        _readyTcs = null;
        _isReady = false;
        _wantPlay = false;
        _hasPixels = false;
        _awaitingFrame = false;
        _pixels = [];
        _rotationDegrees = 0;
        _lastDuration = TimeSpan.Zero;
        _lastBufferedReportTick = 0;
        if (_endObserver is not null)
        {
            NSNotificationCenter.DefaultCenter.RemoveObserver(_endObserver);
            _endObserver.Dispose();
            _endObserver = null;
        }
        if (_player is not null)
        {
            _player.Pause();
            _player.ReplaceCurrentItemWithPlayerItem(null);
            _player.Dispose();
            _player = null;
        }
        if (_item is not null && _output is not null)
        {
            _item.RemoveOutput(_output);
        }
        _output?.Dispose();
        _output = null;
        _item?.Dispose();
        _item = null;
        SetDuration(TimeSpan.Zero);
        SetBuffered([]);
        SetSeekable(false);
    }
}
