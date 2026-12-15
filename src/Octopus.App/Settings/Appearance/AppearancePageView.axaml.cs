using Avalonia;
using Avalonia.Controls;

namespace Octopus.App.Settings.Appearance;

public partial class AppearancePageView : UserControl
{
    private AppearanceSettingsViewModel? _activePreviewVm;
    private bool _attached;

    public AppearancePageView()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        SyncPreviewOwner();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _attached = false;
        SyncPreviewOwner();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        SyncPreviewOwner();
    }

    private void SyncPreviewOwner()
    {
        var next = _attached ? DataContext as AppearanceSettingsViewModel : null;
        if (ReferenceEquals(_activePreviewVm, next))
        {
            return;
        }
        _activePreviewVm?.SetPreviewActive(false);
        _activePreviewVm = next;
        _activePreviewVm?.SetPreviewActive(true);
    }
}
