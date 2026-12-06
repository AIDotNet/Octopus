using Avalonia;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using TKCode.Arc.Mobile;

namespace Octopus.App.Common;

public sealed partial class SteppedPillSlider
{
    private Sheet? _hostSheet;

    partial void AttachExternalLifecycleTrackers()
    {
        foreach (var ancestor in this.GetVisualAncestors())
        {
            if (ancestor is Sheet sheet)
            {
                _hostSheet = sheet;
                break;
            }
        }

        if (_hostSheet is null)
        {
            foreach (var logical in this.GetLogicalAncestors())
            {
                if (logical is Sheet sheet)
                {
                    _hostSheet = sheet;
                    break;
                }
            }
        }

        _hostSheet?.PropertyChanged += OnHostSheetChanged;
    }

    partial void DetachExternalLifecycleTrackers()
    {
        _hostSheet?.PropertyChanged -= OnHostSheetChanged;
        _hostSheet = null;
    }

    partial void QueryExternalCanDisplay(ref bool canDisplay)
    {
        if (_hostSheet is { IsOpen: false })
        {
            canDisplay = false;
        }
    }

    private void OnHostSheetChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Sheet.IsOpenProperty)
        {
            UpdateAfterburnerLifecycle();
            ScheduleAfterburnerWarmup();
        }
    }
}
