using Avalonia.Controls;
using Avalonia.Input.Platform;
using Octopus.Mobile.Shell;
using Page = TKCode.Arc.Mobile.Page;

namespace Octopus.Mobile.Files;

/// <summary>Browses and manages the files and folders of a project or Bot workspace on the host.</summary>
public partial class FilesPage : Page, IClosablePage
{
    private readonly FilesViewModel _viewModel;
    private bool _closed;

    public FilesPage(FilesViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        viewModel.TopLevelProvider = () => TopLevel.GetTopLevel(this);
        viewModel.ToastRequested += OnToastRequested;
        viewModel.CopyTextRequested += OnCopyTextRequested;
        _ = viewModel.LoadAsync();
    }

    public void OnRevealed()
    {
        if (!_closed)
        {
            _ = _viewModel.RefreshSilentlyAsync();
        }
    }

    private void OnToastRequested(string message) => FilesToast.Show(message);

    private async void OnCopyTextRequested(string text)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null)
            {
                await clipboard.SetTextAsync(text);
            }
        }
        catch
        {
            // Clipboard unavailable on headless or restricted platforms.
        }
    }

    public void OnClosed()
    {
        _closed = true;
        _viewModel.ToastRequested -= OnToastRequested;
        _viewModel.CopyTextRequested -= OnCopyTextRequested;
        _viewModel.TopLevelProvider = null;
        _viewModel.Dispose();
    }
}
