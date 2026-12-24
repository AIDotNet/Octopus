using Octopus.Mobile.Common;
using Octopus.Mobile.Common.Ui;

namespace Octopus.Mobile.Files;

/// <summary>The files and folders of a project or of a Bot.</summary>
public partial class FilesPage
{
    protected override void OnOpened()
    {
        Vm.StorageProvider = () => Root?.Platform.Files;
        Vm.ToastRequested += OnToastRequested;
        Vm.CopyTextRequested += OnCopyTextRequested;
        Vm.LoadAsync().SafeFireAndForget("FILES");
    }

    public override void OnRevealed() => Vm.RefreshSilentlyAsync().SafeFireAndForget("FILES");

    protected override void Close()
    {
        Vm.ToastRequested -= OnToastRequested;
        Vm.CopyTextRequested -= OnCopyTextRequested;
        Vm.StorageProvider = null;
    }

    private FileRowView EntryRow(object? item) =>
        new() { Vm = (FileRowViewModel)item!, IsDownloading = Vm.IsDownloading, Key = item };

    private void OnToastRequested(string message) => Toasts.Show(message);

    private void OnCopyTextRequested(string text) => this.CopyTextAsync(text).SafeFireAndForget("CLIPBOARD");
}
