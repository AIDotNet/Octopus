using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.Localization;
using Octopus.App.Sidebar;

namespace Octopus.App.AgentGui;

/// <summary>A computer a new session can run on; <see cref="HostId"/> is empty for this one.</summary>
public sealed record AwSessionDeviceOption(
    string HostId,
    string Name,
    string Subtitle,
    AwDeviceKind Kind,
    bool IsOnline = true);

/// <summary>
/// The computer a conversation runs on, shown below the composer. A session that has not started yet can move to another
/// one; afterwards the picker is only a label.
/// </summary>
public sealed partial class AwComposerDevicePickerState : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChoose))]
    private bool _isVisible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChoose))]
    private bool _isLocked;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOtherDevice), nameof(ShowUncommittedChoice))]
    private string _selectedHostId = string.Empty;

    [ObservableProperty]
    private string _selectedName = string.Empty;

    [ObservableProperty]
    private AwDeviceKind _selectedKind = AwDeviceKind.Local;

    [ObservableProperty]
    private IReadOnlyList<AwSessionDeviceOption> _options = [];

    /// <summary>Why no other computer can be chosen (the project has no commits to send); null when one can.</summary>
    [ObservableProperty]
    private string? _unavailableReason;

    [ObservableProperty]
    private bool _isBusy;

    /// <summary>What is being done, or what went wrong when <see cref="IsError"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private bool _isError;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUncommittedChoice), nameof(UncommittedText))]
    private int _uncommittedCount;

    [ObservableProperty]
    private bool _includeUncommitted;

    public bool CanChoose => IsVisible && !IsLocked;

    public bool IsOtherDevice => SelectedHostId.Length > 0;

    public bool HasStatus => !string.IsNullOrWhiteSpace(StatusText);

    public bool ShowUncommittedChoice => IsOtherDevice && UncommittedCount > 0;

    public string UncommittedText => AppLangResources.Format(AppLangResourceKind.SessionDeviceIncludeUncommitted, UncommittedCount);

    /// <summary>Asked for a fresh list of computers each time the picker opens.</summary>
    public Action? Opening { get; set; }

    /// <summary>The user chose the computer with this id (empty: this one).</summary>
    public Action<string>? DeviceChosen { get; set; }

    public void ShowStatus(string text, bool isBusy, bool isError = false)
    {
        StatusText = text;
        IsBusy = isBusy;
        IsError = isError;
    }

    /// <summary>Shows where a session runs without offering a choice.</summary>
    public void ShowFixed(string hostId, string name, AwDeviceKind kind)
    {
        SelectedHostId = hostId;
        SelectedName = name;
        SelectedKind = kind;
        IsLocked = true;
        IsVisible = true;
    }
}
