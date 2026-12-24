using System.Windows.Input;
using AwAUI.UI;
using Octopus.Mobile.Common.Ui;
using StreamMark.AwAUI;
using StreamMark.AwAUI.Rendering;
using ArcMarkdown = AwA.Arc.Markdown;

namespace Octopus.Mobile.Common;

/// <summary>
/// Markdown as the phone shows it. While an answer comes in, its new text is appended to an open document at a limited
/// rate instead of parsing the whole of it each time, and nothing is laid out while the app is in the background.
/// </summary>
public sealed partial class MobileMarkdownView : Component
{
    private const int StreamingThrottleMs = 120;

    private MarkdownStream? _stream;
    private UiTimer? _throttle;
    private MobileMarkdownImageContext? _appliedContext;
    private string? _source;
    private string _applied = "";
    private string _text = "";
    private bool _streamOpen;
    private bool _pendingFlush;
    private long _lastApplyTick;

    public AwAUI.Size? ImageMaxSize { get; set; }
    public string? Markdown { get; set; }
    public bool IsStreaming { get; set; }

    /// <summary>Opens web links; gets a <see cref="Uri"/>.</summary>
    public ICommand? LinkCommand { get; set; }

    /// <summary>Opens any target, also files of the host; gets the target's text.</summary>
    public ICommand? LinkTargetCommand { get; set; }

    /// <summary>Where relative pictures are found.</summary>
    public MobileMarkdownImageContext? ImageContext { get; set; }

    public string? Style { get; set; }
    public string? Name { get; set; }

    internal int AppendCount { get; private set; }

    internal int RestartCount { get; private set; }

    internal bool IsStreamOpen => _streamOpen;

    protected override void OnMount()
    {
        base.OnMount();
        MobileHost.Foregrounded += OnForegrounded;
    }

    protected override void OnUnmount()
    {
        MobileHost.Foregrounded -= OnForegrounded;
        _throttle?.Stop();
        _stream?.Dispose();
        _stream = null;
        // It may be mounted again: then it starts from its whole text.
        _streamOpen = false;
        _source = null;
        _applied = _text = "";
        _lastApplyTick = 0;
        base.OnUnmount();
    }

    protected override Node Build()
    {
        Sync();
        var pipeline = MobileMarkdownImagePipeline.Resolve(ImageContext?.Workspace);
        string? baseUri = null;
        if (ImageContext?.Project is { } project)
        {
            pipeline.RegisterProject(project);
            baseUri = MobileMarkdownImageUri.BuildBaseUri(project, ImageContext.BaseDirectory);
        }
        return new Div
        {
            Children =
            [
                new ArcMarkdown
                {
                    Text = _stream is null ? _text : null,
                    Stream = _stream,
                    Services = pipeline.Services,
                    ImageBaseUri = baseUri,
                    ImageMaxSize = ImageMaxSize,
                    OpensLinks = false,
                    IsPaced = false,
                    RevealFadeInReducedMotion = false,
                    FontSize = 13.5,
                    LineHeight = 21,
                    BlockSpacing = 8,
                    OnLinkClicked = OnLinkClicked,
                },
            ],
        }.With("markdown-view", null, Name, Style);
    }

    /// <summary>Brings the shown document up to the text, or leaves that to the timer while text streams in quickly.</summary>
    private void Sync()
    {
        var isCurrent = _source is not null
            && string.Equals(_source, Markdown ?? "", StringComparison.Ordinal)
            && Equals(_appliedContext, ImageContext);
        if (isCurrent && !IsStreaming && _streamOpen)
        {
            _stream?.Complete();
            _streamOpen = false;
        }
        if (isCurrent) return;

        if (IsStreaming)
        {
            if (MobileHost.IsBackgrounded && MobilePreferences.Current.SuspendStreamInBackground)
            {
                _pendingFlush = true;
                _throttle?.Stop();
                return;
            }
            var wait = _lastApplyTick == 0 ? 0 : StreamingThrottleMs - (Environment.TickCount64 - _lastApplyTick);
            if (wait > 0)
            {
                _throttle ??= new UiTimer(TimeSpan.FromMilliseconds(StreamingThrottleMs), OnThrottleTick);
                if (!_throttle.IsEnabled) _throttle.Start();
                return;
            }
        }
        _throttle?.Stop();
        Apply();
    }

    private void Apply()
    {
        _source = Markdown ?? "";
        _appliedContext = ImageContext;
        _pendingFlush = false;
        _lastApplyTick = Environment.TickCount64;
        var next = Prepare(_source);
        var continues = _streamOpen && _stream is not null && next.StartsWith(_applied, StringComparison.Ordinal);
        if (continues)
        {
            if (next.Length > _applied.Length)
            {
                _stream!.Push(next[_applied.Length..]);
                AppendCount++;
            }
            if (!IsStreaming)
            {
                _stream!.Complete();
                _streamOpen = false;
            }
        }
        else
        {
            _stream?.Dispose();
            _stream = null;
            _streamOpen = false;
            if (IsStreaming && next.Length > 0)
            {
                _stream = new MarkdownStream(pacing: null, smooth: false) { ShowCaret = true };
                _stream.Push(next);
                _streamOpen = true;
                RestartCount++;
            }
            else
            {
                _text = next;
            }
        }
        _applied = next;
    }

    private string Prepare(string markdown) => ImageContext?.Project is { } project
        ? MobileMarkdownImageUri.RewriteHostImageTargets(markdown, project, ImageContext.BaseDirectory)
        : markdown;

    private void OnThrottleTick()
    {
        _throttle?.Stop();
        if (IsMounted) Invalidate();
    }

    private void OnForegrounded() => UiDispatcher.Post(() =>
    {
        if (!IsMounted || !_pendingFlush) return;
        _lastApplyTick = 0;
        Invalidate();
    });

    private void OnLinkClicked(LinkClickedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(e.Url)) return;
        var target = e.Url;
        if (Uri.TryCreate(target, UriKind.Absolute, out var parsed)
            && MobileMarkdownImageUri.TryParseHostPath(parsed, out _, out var hostPath))
        {
            target = hostPath;
        }
        if (Open(target)) e.Handled = true;
    }

    private bool Open(string target)
    {
        if (LinkTargetCommand?.CanExecute(target) == true)
        {
            LinkTargetCommand.Execute(target);
            return true;
        }
        if (LinkCommand is not null
            && Uri.TryCreate(target, UriKind.Absolute, out var uri)
            && uri.Scheme is "https" or "http"
            && LinkCommand.CanExecute(uri))
        {
            LinkCommand.Execute(uri);
            return true;
        }
        return false;
    }
}
