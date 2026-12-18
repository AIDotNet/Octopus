using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Files;

/// <summary>Remote project file browser supporting directory traversal, search filtering, and multi-format preview.</summary>
public sealed class FilesPage : Component
{
    private string _query = string.Empty;

    public required RemoteProject Project { get; set; }
    public string? Folder { get; set; }
    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    protected override void OnMount()
    {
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
        var entries = workspace.ListFilesAsync(Project, Folder).GetAwaiter().GetResult()
            .Where(e => string.IsNullOrWhiteSpace(_query) || e.Name.Contains(_query, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(static e => e.IsDirectory)
            .ThenBy(static e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var children = new List<Node>
        {
            new Searchbar
            {
                Value = _query,
                ValueChanged = v =>
                {
                    _query = v;
                    if (IsMounted) Invalidate();
                },
                Placeholder = MobileLangResources.Get(MobileLangResourceKind.GlobalSearchPlaceholder),
                Clearable = true,
            },
        };

        if (entries.Count == 0)
        {
            children.Add(new Div
            {
                Class = "mob-card",
                Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.FilesEmpty)) { Class = "mob-card-muted" }],
            });
        }
        else
        {
            var rows = new List<Node>();
            foreach (var entry in entries)
            {
                var captured = entry;
                var icon = captured.IsDirectory
                    ? ArcIcons.Folder
                    : captured.Kind switch
                    {
                        RemoteFileKind.Markdown => ArcIcons.BookOpen,
                        RemoteFileKind.Image => ArcIcons.FileImage,
                        RemoteFileKind.Video => ArcIcons.FilePlay,
                        _ => ArcIcons.FileCode,
                    };
                rows.Add(new ListItem
                {
                    Title = captured.Name,
                    Description = captured.IsDirectory ? captured.Path : $"{captured.Kind} · {captured.SizeBytes} B",
                    Icon = icon,
                    ShowChevron = true,
                    OnClick = ev =>
                    {
                        if (captured.IsDirectory)
                        {
                            Navigator?.ShowFiles(Project, captured.Path);
                        }
                        else
                        {
                            Navigator?.ShowFile(Project, captured.Path);
                        }
                    },
                });
            }
            children.Add(new ListGroup { Inset = true, Children = [.. rows] });
        }

        return new Page
        {
            Title = Folder ?? Project.Name,
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = Folder ?? MobileLangResources.Get(MobileLangResourceKind.FilesBrowse),
                Subtitle = Project.Name,
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
            },
            Children = [new Div { Class = "mob-body", Children = [.. children] }],
        };
    }
}
