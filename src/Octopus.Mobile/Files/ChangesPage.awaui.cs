using Octopus.Mobile.Common;

namespace Octopus.Mobile.Files;

/// <summary>The uncommitted changes of a project or branch workspace.</summary>
public partial class ChangesPage
{
    protected override void OnOpened() => Vm.LoadAsync().SafeFireAndForget("CHANGES");

    private static ChangeRowView ChangeRow(object? item) => new() { Vm = (ChangeRowViewModel)item!, Key = item };
}
