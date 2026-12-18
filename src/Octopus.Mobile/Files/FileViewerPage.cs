using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.Media;
using AwAUI.UI;
using Octopus.App.Files.Images;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;
using MobileTextArea = AwA.Arc.Mobile.TextArea;

namespace Octopus.Mobile.Files;

/// <summary>
/// Multi-format remote file viewer:
/// - Code / Text with edit &amp; save support.
/// - Markdown via <see cref="AwA.Arc.Markdown"/> + <see cref="StreamMark.Mermaid.MermaidPlugin"/>.
/// - Image inspection via <see cref="ImageProbe"/> header parsing.
/// - Video playback via cross-platform <see cref="AwAUI.Media.Video"/> (<see cref="MediaController"/>).
/// </summary>
public sealed class FileViewerPage : Component
{
    private RemoteFileContent? _content;
    private bool _isEditing;
    private string _editDraft = string.Empty;

    public required RemoteProject Project { get; set; }
    public required string FilePath { get; set; }
    public bool InitialEditMode { get; set; }
    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }
    public MediaBackend? MediaBackendOverride { get; set; }

    public RemoteFileContent? LoadedContent => _content;

    protected override void OnMount()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        _content = workspace.ReadFileAsync(Project, FilePath).GetAwaiter().GetResult();
        _editDraft = _content.Text ?? string.Empty;
        _isEditing = InitialEditMode && _content.Kind is RemoteFileKind.Text or RemoteFileKind.Markdown;
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
    }

    protected override void OnUnmount()
    {
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
    }

    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }

    protected override Node Build()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        var content = _content ?? workspace.ReadFileAsync(Project, FilePath).GetAwaiter().GetResult();
        var canEdit = content.Kind is RemoteFileKind.Text or RemoteFileKind.Markdown;

        var body = content.Kind switch
        {
            RemoteFileKind.Markdown when !_isEditing => new Div
            {
                Class = "mob-card",
                Children = [MobileMarkdownRenderer.Build(content.Text ?? string.Empty)],
            },
            RemoteFileKind.Image => BuildImagePreview(content),
            RemoteFileKind.Video => BuildVideoPreview(content),
            _ when _isEditing => BuildEditor(workspace, content),
            _ => new Div
            {
                Class = "mob-code-view",
                Children = [new Text(content.Text ?? "(binary file)")],
            },
        };

        return new Page
        {
            Title = content.Name,
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = content.Name,
                Subtitle = content.Path,
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
                Trailing = canEdit
                    ? new IconButton
                    {
                        Icon = _isEditing ? ArcIcons.Eye : ArcIcons.Pencil,
                        Variant = IconButtonVariant.Plain,
                        AriaLabel = _isEditing ? "Preview" : "Edit",
                        OnClick = ev =>
                        {
                            _isEditing = !_isEditing;
                            if (IsMounted) Invalidate();
                        },
                    }
                    : null,
            },
            Children = [new Div { Class = "mob-body", Children = [body] }],
        };
    }

    private Node BuildEditor(IRemoteWorkspace workspace, RemoteFileContent content) =>
        new Div
        {
            Class = "mob-card",
            Children =
            [
                new MobileTextArea
                {
                    Value = _editDraft,
                    ValueChanged = v =>
                    {
                        _editDraft = v;
                        if (IsMounted) Invalidate();
                    },
                    Rows = 12,
                },
                new MobileButton
                {
                    Label = MobileLangResources.Get(MobileLangResourceKind.Save),
                    Variant = MobileButtonVariant.Filled,
                    FullWidth = true,
                    Class = "mob-btn-stretch",
                    OnClick = ev =>
                    {
                        _ = workspace.SaveFileAsync(Project, content.Path, _editDraft);
                        _content = content with { Text = _editDraft };
                        _isEditing = false;
                        if (IsMounted) Invalidate();
                    },
                },
            ],
        };

    private static Node BuildImagePreview(RemoteFileContent content)
    {
        var meta = "Image";
        if (content.Bytes is { Length: > 0 } bytes && ImageProbe.TryRead(bytes) is { } info)
        {
            meta = $"{ImageProbe.FormatName(info.Format)} · {info.Width} × {info.Height} px · {bytes.Length} B";
        }
        else if (content.Bytes is { Length: > 0 } raw)
        {
            meta = $"{content.MimeType ?? "image"} · {raw.Length} B";
        }

        var card = new Div
        {
            Class = "mob-card",
            Children =
            [
                new Text(content.Name) { Class = "mob-card-title" },
                new Text(meta) { Class = "mob-card-muted" },
            ],
        };
        card.Attributes["data-testid"] = "file-image-preview";
        return card;
    }

    private Node BuildVideoPreview(RemoteFileContent content)
    {
        var source = content.MediaUri is not null
            ? MediaSource.FromUri(content.MediaUri)
            : MediaSource.FromFile(content.Path);

        var video = new Video
        {
            Source = source,
            Backend = MediaBackendOverride,
            ShowControls = true,
            AutoPlay = false,
            Stretch = VideoStretch.Uniform,
            Height = 220,
            AriaLabel = content.Name,
        };

        var card = new Div
        {
            Class = "mob-card",
            Children =
            [
                new Text(content.Name) { Class = "mob-card-title" },
                video,
                new Text(content.MimeType ?? "video/mp4") { Class = "mob-card-muted" },
            ],
        };
        card.Attributes["data-testid"] = "file-video-preview";
        return card;
    }
}
