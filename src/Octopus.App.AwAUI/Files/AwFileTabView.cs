using System.ComponentModel;
using System.Globalization;
using AwA.Arc;
using AwA.Arc.Editor;
using AwAUI.Media;
using AwAUI.Svg;
using AwAUI.UI;
using StreamMark.AwAUI.Extensions;
using StreamMark.AwAUI.Plugins;
using StreamMark.Mermaid;
using StreamMark.RaTeX;
using ArcButton = AwA.Arc.Button;
using ArcInput = AwA.Arc.Input;
using Component = AwAUI.UI.Component;
using MediaAudio = AwAUI.Media.Audio;
using MediaVideo = AwAUI.Media.Video;

namespace Octopus.App.AwAUI.Files;

/// <summary>
/// Full AwAUI file tab component dispatching by <see cref="AwFileKind"/>:
/// <see cref="CodeEditor"/> (syntax highlighting, git-gutter, LSP), <see cref="Markdown"/> (StreamMark + Mermaid + RaTeX),
/// raster <see cref="Image"/> / <see cref="SvgDocument"/> preview, and <see cref="MediaVideo"/> / <see cref="MediaAudio"/>
/// playback with aspect-ratio fitting.
/// </summary>
public sealed class AwFileTabView : Component
{
    private static readonly Lazy<MarkdownServices> SharedMarkdownServices = new(static () => new MarkdownServices
    {
        Plugins = new IMarkdownPlugin[]
        {
            new MarkdownHighlightPlugin(),
            new MermaidPlugin(),
            new RaTeXPlugin(),
        },
        ContextMenu = true,
    });

    private AwFileTabState? _subscribedState;
    private CodeEditor? _codeEditor;
    private MediaVideo? _videoPlayer;
    private bool _syncingEditorText;

    public AwFileTabState State { get; set; } = new(AwFileLocation.Of("untitled.txt"));

    public IReadOnlyList<Node>? PluginHeaderActions { get; set; }

    public IReadOnlyList<Node>? PluginBannerNodes { get; set; }

    public Action<CodeEditor>? OnCodeEditorReady { get; set; }

    public Action? OnPreviewHtml { get; set; }

    public Action? OnCopyPath { get; set; }

    public Action? OnOpenExternal { get; set; }

    public Action? OnReveal { get; set; }

    public float VideoViewportWidth { get; set; } = 720f;

    public float VideoViewportHeight { get; set; } = 420f;

    /// <summary>Live <see cref="CodeEditor"/> instance once mounted and ready (null for non-code files).</summary>
    public CodeEditor? ActiveCodeEditor => _codeEditor;

    /// <summary>Live <see cref="MediaVideo"/> instance when rendering a video file.</summary>
    public MediaVideo? ActiveVideoPlayer => _videoPlayer;

    protected override void OnMount()
    {
        SubscribeState(State);
    }

    protected override void OnUnmount()
    {
        UnsubscribeState();
        _codeEditor = null;
        _videoPlayer = null;
    }

    protected override Node Build()
    {
        SubscribeState(State);

        var trailing = BuildKindTrailingControls();
        var header = new AwFileHeaderBar
        {
            Folder = State.Location.Folder,
            FileName = State.Location.Label,
            FullPath = State.Location.DisplayPath,
            IsRemoteFile = State.IsRemoteFile,
            IsRefreshing = State.IsRefreshing,
            IsReadOnly = State.IsReadOnly,
            ReadOnlyReason = State.ReadOnlyReason,
            HasUnsavedChanges = State.HasUnsavedChanges,
            CanSave = State.CanSave,
            CursorStatusText = State.Kind == AwFileKind.Code ? State.CursorStatusText : null,
            MetaText = BuildMetaText(),
            ShowHtmlPreviewButton = State.ShowHtmlPreviewButton,
            ShowGoToLineButton = State.Kind == AwFileKind.Code && !State.HasNotice,
            ShowWrapButton = State.Kind == AwFileKind.Code && !State.HasNotice,
            WordWrap = State.WordWrap,
            HasRemoteConflict = State.HasRemoteConflict,
            RemoteConflictMessage = State.RemoteConflictMessage,
            SaveError = State.SaveError,
            TrailingNodes = trailing,
            PluginHeaderActions = PluginHeaderActions,
            OnRefreshRemote = () => _ = State.RefreshRemoteAsync(),
            OnSave = () => _ = State.SaveAsync(),
            OnGoToLine = ToggleGoToLine,
            OnToggleWrap = ToggleWordWrap,
            OnPreviewHtml = OnPreviewHtml,
            OnCopyPath = OnCopyPath,
            OnOpenExternal = OnOpenExternal,
            OnReveal = OnReveal,
            OnReloadFromRemoteConflict = HandleReloadFromRemoteConflict,
            OnKeepMineOnConflict = () => State.KeepMineOnConflict(),
        };

        var root = new Div
        {
            Attributes =
            {
                ["data-slot"] = "file-tab-view",
                ["data-file-kind"] = State.Kind.ToString().ToLowerInvariant(),
                ["data-language"] = State.LanguageId,
            },
            Style = "display: flex; flex-direction: column; width: 100%; height: 100%; "
                + "background-color: var(--arc-background); min-height: 0;",
            Children = { header },
        };

        if (PluginBannerNodes is { Count: > 0 })
        {
            var bannerSlot = new Div
            {
                Attributes = { ["data-slot"] = "editor.banner" },
                Style = "display: flex; flex-direction: column; gap: 4px; padding: 6px 12px 0 12px;",
            };
            foreach (var banner in PluginBannerNodes)
            {
                bannerSlot.Children.Add(banner);
            }

            root.Children.Add(bannerSlot);
        }

        if (State.IsGoToLineOpen && State.Kind == AwFileKind.Code)
        {
            root.Children.Add(BuildGoToLineBar());
        }

        var body = State.HasNotice
            ? BuildNoticeBody(State.Notice!)
            : State.Kind switch
            {
                AwFileKind.Code => BuildCodeBody(),
                AwFileKind.Markdown => BuildMarkdownBody(),
                AwFileKind.Image => BuildImageBody(),
                AwFileKind.Svg => BuildSvgBody(),
                AwFileKind.Video => BuildVideoBody(),
                AwFileKind.Audio => BuildAudioBody(),
                _ => BuildCodeBody(),
            };

        root.Children.Add(new Div
        {
            Attributes = { ["data-slot"] = "file-tab-body" },
            Style = "display: flex; flex-direction: column; flex: 1; min-height: 0; width: 100%;",
            Children = { body },
        });

        return root;
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwFileTabView)other;
        State = o.State;
        PluginHeaderActions = o.PluginHeaderActions;
        PluginBannerNodes = o.PluginBannerNodes;
        OnCodeEditorReady = o.OnCodeEditorReady;
        OnPreviewHtml = o.OnPreviewHtml;
        OnCopyPath = o.OnCopyPath;
        OnOpenExternal = o.OnOpenExternal;
        OnReveal = o.OnReveal;
        VideoViewportWidth = o.VideoViewportWidth;
        VideoViewportHeight = o.VideoViewportHeight;
        SubscribeState(State);
    }

    private IReadOnlyList<Node>? BuildKindTrailingControls()
    {
        if (State.Kind == AwFileKind.Markdown)
        {
            return
            [
                new ArcButton
                {
                    Variant = State.ShowMarkdownSource ? ButtonVariant.Secondary : ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => State.ShowMarkdownSource = !State.ShowMarkdownSource,
                    Rest = new AttributeDictionary { ["data-slot"] = "markdown-toggle-source" },
                    Children = new NodeList { new Text(State.ShowMarkdownSource ? "Preview" : "Source") },
                },
            ];
        }

        if (State.Kind == AwFileKind.Svg)
        {
            return
            [
                new ArcButton
                {
                    Variant = State.ShowSvgSource ? ButtonVariant.Secondary : ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => State.ShowSvgSource = !State.ShowSvgSource,
                    Rest = new AttributeDictionary { ["data-slot"] = "svg-toggle-source" },
                    Children = new NodeList { new Text(State.ShowSvgSource ? "Preview" : "Source") },
                },
            ];
        }

        if (State.Kind == AwFileKind.Image)
        {
            return
            [
                new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => State.MediaZoom = Math.Clamp(State.MediaZoom - 0.25, 0.25, 4.0),
                    Children = new NodeList { new Icon { Document = ArcIcons.ZoomOut, Size = "14px" } },
                },
                new Span
                {
                    Style = "font-size: var(--arc-type-xs); color: var(--arc-text-secondary);",
                    Children = { new Text(string.Create(CultureInfo.InvariantCulture, $"{Math.Round(State.MediaZoom * 100):0}%")) },
                },
                new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => State.MediaZoom = Math.Clamp(State.MediaZoom + 0.25, 0.25, 4.0),
                    Children = new NodeList { new Icon { Document = ArcIcons.ZoomIn, Size = "14px" } },
                },
            ];
        }

        return null;
    }

    private string? BuildMetaText()
    {
        return State.Kind switch
        {
            AwFileKind.Code => State.LanguageId,
            AwFileKind.Video => string.Create(CultureInfo.InvariantCulture, $"{State.VideoPixelWidth}x{State.VideoPixelHeight}"),
            _ => null,
        };
    }

    private Node BuildGoToLineBar()
    {
        return new Div
        {
            Attributes = { ["data-slot"] = "goto-line-bar" },
            Style = "display: flex; flex-direction: row; align-items: center; justify-content: flex-end; gap: 6px; "
                + "padding: 6px 12px; background-color: var(--arc-surface-muted); "
                + "border-bottom: 1px solid var(--arc-border-subtle);",
            Children =
            {
                new ArcInput
                {
                    Size = ControlSize.Small,
                    Value = State.GoToLineInput,
                    Placeholder = "line[:column]",
                    ValueChanged = v => State.GoToLineInput = v,
                    OnSubmit = _ => State.TrySubmitGoToLineInput(),
                    Rest = new AttributeDictionary { ["data-slot"] = "goto-line-input" },
                },
                new ArcButton
                {
                    Variant = ButtonVariant.Primary,
                    Size = ControlSize.Small,
                    OnClick = _ => State.TrySubmitGoToLineInput(),
                    Rest = new AttributeDictionary { ["data-slot"] = "goto-line-submit" },
                    Children = new NodeList { new Text("Go") },
                },
                new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => State.IsGoToLineOpen = false,
                    Children = new NodeList { new Icon { Document = ArcIcons.X, Size = "13px" } },
                },
            },
        };
    }

    private Node BuildNoticeBody(string notice)
    {
        return new Div
        {
            Style = "display: flex; align-items: center; justify-content: center; flex: 1; padding: 24px;",
            Children =
            {
                new EmptyState
                {
                    Icon = ArcIcons.FileText,
                    Description = notice,
                },
            },
        };
    }

    private Node BuildCodeBody()
    {
        return new CodeEditor
        {
            Text = State.Text,
            LanguageId = State.LanguageId,
            IsReadOnly = State.IsReadOnly,
            WordWrap = State.WordWrap,
            ShowLineNumbers = true,
            ShowIndentGuides = true,
            ShowMinimap = State.ShowMinimap,
            StickyScroll = true,
            SemanticHighlighting = true,
            Borderless = true,
            FontSize = State.FontSize,
            Class = "h-full w-full",
            InlineStyle = "flex: 1; min-height: 0; width: 100%; height: 100%;",
            OnReady = HandleCodeEditorReady,
            OnTextChanged = HandleEditorTextChanged,
            OnCursorPositionChanged = HandleCursorPositionChanged,
        };
    }

    private Node BuildMarkdownBody()
    {
        if (State.ShowMarkdownSource)
        {
            return BuildCodeBody();
        }

        return new Div
        {
            Attributes = { ["data-slot"] = "markdown-preview" },
            Style = "display: flex; flex: 1; min-height: 0; width: 100%;",
            Children =
            {
                new ScrollArea
                {
                    Orientation = ScrollOrientation.Vertical,
                    ShowFadeMask = false,
                    Class = "flex-1 w-full",
                    Children = new NodeList
                    {
                        new Div
                        {
                            Style = "padding: 16px 20px; width: 100%;",
                            Children =
                            {
                                new Markdown
                                {
                                    Text = State.Text,
                                    Services = SharedMarkdownServices.Value,
                                    Class = "w-full",
                                },
                            },
                        },
                    },
                },
            },
        };
    }

    private Node BuildImageBody()
    {
        ImageSource? source = null;
        if (State.ImageBytes is { Length: > 0 } bytes)
        {
            source = ImageSource.FromBytes(bytes, State.Location.DisplayPath);
        }
        else if (!string.IsNullOrWhiteSpace(State.Location.FilePath) && File.Exists(State.Location.FilePath))
        {
            source = ImageSource.FromFile(State.Location.FilePath);
        }

        if (source is null)
        {
            return BuildNoticeBody("Image source unavailable.");
        }

        var size = (float)Math.Clamp(360.0 * State.MediaZoom, 64.0, 2400.0);
        return new Div
        {
            Attributes = { ["data-slot"] = "image-preview" },
            Style = "display: flex; align-items: center; justify-content: center; flex: 1; overflow: auto; padding: 16px;",
            Children =
            {
                new Image
                {
                    Source = source,
                    Alt = State.Location.Label,
                    Width = size,
                    Height = size,
                },
            },
        };
    }

    private Node BuildSvgBody()
    {
        if (State.ShowSvgSource)
        {
            return BuildCodeBody();
        }

        var svgText = State.Text;
        if (string.IsNullOrWhiteSpace(svgText)
            && !string.IsNullOrWhiteSpace(State.Location.FilePath)
            && File.Exists(State.Location.FilePath))
        {
            svgText = File.ReadAllText(State.Location.FilePath);
        }

        if (string.IsNullOrWhiteSpace(svgText))
        {
            return BuildNoticeBody("Empty SVG document.");
        }

        try
        {
            var doc = SvgDocument.Parse(svgText);
            var side = (float)Math.Clamp(320.0 * State.MediaZoom, 64.0, 2000.0);
            return new Div
            {
                Attributes = { ["data-slot"] = "svg-preview" },
                Style = "display: flex; align-items: center; justify-content: center; flex: 1; overflow: auto; padding: 16px;",
                Children =
                {
                    new Image
                    {
                        Source = ImageSource.FromSvg(doc),
                        Alt = State.Location.Label,
                        Width = side,
                        Height = side,
                    },
                },
            };
        }
        catch (SvgParseException ex)
        {
            return BuildNoticeBody($"Invalid SVG: {ex.Message}");
        }
    }

    private Node BuildVideoBody()
    {
        var source = ResolveMediaSource();
        var (fitW, fitH) = AwFileTabState.ComputeAspectFitSize(
            State.VideoPixelWidth,
            State.VideoPixelHeight,
            VideoViewportWidth,
            VideoViewportHeight);

        var video = new MediaVideo
        {
            Source = source,
            Controller = State.MediaController,
            Backend = State.MediaBackend,
            Stretch = VideoStretch.Uniform,
            ShowControls = true,
            Width = fitW,
            Height = fitH,
            AriaLabel = State.Location.Label,
            OnVideoSizeChanged = args =>
            {
                if (args.Size.Width > 0 && args.Size.Height > 0)
                {
                    State.VideoPixelWidth = args.Size.Width;
                    State.VideoPixelHeight = args.Size.Height;
                }
            },
        };
        _videoPlayer = video;

        return new Div
        {
            Attributes =
            {
                ["data-slot"] = "video-preview",
                ["data-aspect-fit"] = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(fitW):0}x{Math.Round(fitH):0}"),
            },
            Style = "display: flex; align-items: center; justify-content: center; flex: 1; padding: 16px; "
                + "background-color: var(--arc-surface-muted);",
            Children =
            {
                new Div
                {
                    Attributes = { ["data-slot"] = "video-aspect-box" },
                    Style = string.Create(
                        CultureInfo.InvariantCulture,
                        $"width: {fitW:0}px; height: {fitH:0}px; display: flex; align-items: center; justify-content: center; border-radius: var(--arc-radius-control); overflow: hidden; background-color: #000000;"),
                    Children = { video },
                },
            },
        };
    }

    private Node BuildAudioBody()
    {
        var source = ResolveMediaSource();
        return new Div
        {
            Attributes = { ["data-slot"] = "audio-preview" },
            Style = "display: flex; flex-direction: column; align-items: center; justify-content: center; flex: 1; padding: 24px; gap: 12px;",
            Children =
            {
                new Icon { Document = ArcIcons.Music, Size = "32px" },
                new MediaAudio
                {
                    Source = source,
                    Controller = State.MediaController,
                    Backend = State.MediaBackend,
                    ShowControls = true,
                    Title = State.Location.Label,
                    AriaLabel = State.Location.Label,
                },
            },
        };
    }

    private MediaSource? ResolveMediaSource()
    {
        if (State.MediaSource is not null)
        {
            return State.MediaSource;
        }

        return !string.IsNullOrWhiteSpace(State.Location.FilePath)
            ? MediaSource.FromFile(State.Location.FilePath)
            : null;
    }

    private void HandleCodeEditorReady(CodeEditor editor)
    {
        _codeEditor = editor;
        if (State.GitLineChanges.Count > 0)
        {
            editor.SetGitLineChanges(State.GitLineChanges);
        }

        if (State.LanguageClient is not null)
        {
            State.AttachLanguageClientTo(editor);
        }

        OnCodeEditorReady?.Invoke(editor);
    }

    private void HandleEditorTextChanged(string updated)
    {
        if (_syncingEditorText)
        {
            return;
        }

        State.ApplyEditorText(updated);
    }

    private void HandleCursorPositionChanged(CodeEditorCursorPositionChangedEventArgs args)
    {
        State.CursorLine = args.Position.LineNumber;
        State.CursorColumn = args.Position.Column;
    }

    private void ToggleGoToLine()
    {
        State.IsGoToLineOpen = !State.IsGoToLineOpen;
        if (State.IsGoToLineOpen)
        {
            State.GoToLineInput = State.CursorLine.ToString(CultureInfo.InvariantCulture);
        }
    }

    private void ToggleWordWrap()
    {
        State.WordWrap = !State.WordWrap;
    }

    private void HandleReloadFromRemoteConflict()
    {
        State.ReloadFromRemoteConflict();
        SyncCodeEditorTextFromState();
    }

    private void SyncCodeEditorTextFromState()
    {
        if (_codeEditor is null)
        {
            return;
        }

        if (string.Equals(_codeEditor.GetText(), State.Text, StringComparison.Ordinal))
        {
            return;
        }

        _syncingEditorText = true;
        try
        {
            _codeEditor.SetText(State.Text);
        }
        finally
        {
            _syncingEditorText = false;
        }
    }

    private void HandleLineNavigation(int line, int? column)
    {
        if (_codeEditor is null)
        {
            return;
        }

        var pos = new TextPosition(Math.Max(1, line), Math.Max(1, column ?? 1));
        _codeEditor.SetPosition(pos, "octopus.gotoLine");
        _codeEditor.RevealPositionInCenter(pos);
    }

    private void HandleStatePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_codeEditor is not null)
        {
            if (e.PropertyName == nameof(AwFileTabState.GitLineChanges))
            {
                _codeEditor.SetGitLineChanges(State.GitLineChanges);
            }
            else if (e.PropertyName == nameof(AwFileTabState.Text))
            {
                SyncCodeEditorTextFromState();
            }
            else if (e.PropertyName == nameof(AwFileTabState.LanguageClient))
            {
                State.AttachLanguageClientTo(_codeEditor);
            }
        }

        Invalidate();
    }

    private void SubscribeState(AwFileTabState target)
    {
        if (ReferenceEquals(_subscribedState, target))
        {
            return;
        }

        UnsubscribeState();
        _subscribedState = target;
        _subscribedState.PropertyChanged += HandleStatePropertyChanged;
        _subscribedState.LineNavigationRequested += HandleLineNavigation;
    }

    private void UnsubscribeState()
    {
        if (_subscribedState is null)
        {
            return;
        }

        _subscribedState.PropertyChanged -= HandleStatePropertyChanged;
        _subscribedState.LineNavigationRequested -= HandleLineNavigation;
        _subscribedState = null;
    }
}
