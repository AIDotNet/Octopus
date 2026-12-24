using Octopus.Mobile.Common;

namespace Octopus.Mobile.Hosts;

/// <summary>Picks a folder of a computer for a new project.</summary>
public partial class FolderPickerPage
{
    protected override void OnOpened() => Vm.LoadAsync().SafeFireAndForget("FILES");

    private static FolderRowView FolderRow(object? item) => new() { Vm = (FolderRowViewModel)item!, Key = item };
}
