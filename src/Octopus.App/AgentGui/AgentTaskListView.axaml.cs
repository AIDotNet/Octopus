using System.Collections;
using Avalonia;
using Avalonia.Controls;

namespace Octopus.App.AgentGui;

/// <summary>Shared workflow task list rendered identically in local and cross-device/cloud sessions.</summary>
public partial class AgentTaskListView : UserControl
{
    public static readonly StyledProperty<IEnumerable?> ItemsSourceProperty =
        AvaloniaProperty.Register<AgentTaskListView, IEnumerable?>(nameof(ItemsSource));

    public AgentTaskListView()
    {
        InitializeComponent();
    }

    public IEnumerable? ItemsSource
    {
        get => GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ItemsSourceProperty)
        {
            TaskItemsControl.ItemsSource = change.GetNewValue<IEnumerable?>();
        }
    }
}
