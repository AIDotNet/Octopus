using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Files;

/// <summary>Git working-tree changes &amp; diff viewer for a remote project.</summary>
public sealed class ChangesPage : Component
{
    public required RemoteProject Project { get; set; }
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
        var changes = workspace.GetChangesAsync(Project).GetAwaiter().GetResult();

        var children = new List<Node>();
        if (changes.Count == 0)
        {
            children.Add(new Div
            {
                Class = "mob-card",
                Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.ChangesEmpty)) { Class = "mob-card-muted" }],
            });
        }
        else
        {
            foreach (var change in changes)
            {
                children.Add(new Div
                {
                    Class = "mob-card",
                    Children =
                    [
                        new Div
                        {
                            Class = "mob-row",
                            Children =
                            [
                                new Text(change.Path) { Class = "mob-card-title mob-col" },
                                new Span { Class = "mob-pill mob-pill-success", Children = [new Text($"+{change.AddedLines} -{change.RemovedLines}")] },
                            ],
                        },
                        new Div { Class = "mob-code-view", Children = [new Text(change.DiffPreview)] },
                    ],
                });
            }
        }

        return new Page
        {
            Title = MobileLangResources.Get(MobileLangResourceKind.ChangesTitle),
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.ChangesTitle),
                Subtitle = Project.Name,
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
            },
            Children = [new Div { Class = "mob-body", Children = [.. children] }],
        };
    }
}
