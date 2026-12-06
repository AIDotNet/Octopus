using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using TKCode.Arc.Mobile;

namespace Octopus.Mobile.Bots;

public sealed partial class BotDetailPage : TKCode.Arc.Mobile.Page, IClosablePage
{
    private readonly BotDetailViewModel _model;

    public BotDetailPage(BotDetailViewModel model)
    {
        InitializeComponent();
        _model = model;
        DataContext = model;
        _model.CopyShareLinkRequested += OnCopyShareLinkRequested;
        _model.ErrorNoticeRequested += OnErrorNoticeRequested;
        _model.OpenUrlRequested += OnOpenUrlRequested;
        DefaultAgentSheet.PropertyChanged += (_, e) =>
        {
            if (e.Property == Sheet.IsOpenProperty && !DefaultAgentSheet.IsOpen)
                DefaultModelMenu.IsOpen = false;
        };
    }

    private async void OnCopyShareLinkRequested(string link)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null)
            {
                await clipboard.SetTextAsync(link);
                BotDetailToast.Show(MobileLangResources.Get(MobileLangResourceKind.DiagnosticsCopiedShort));
            }
        }
        catch
        {
            // Clipboard unavailable on headless or restricted platforms.
        }
    }

    private void OnErrorNoticeRequested(string message)
    {
        if (!string.IsNullOrWhiteSpace(message))
        {
            BotDetailToast.Show(message);
        }
    }

    private async void OnOpenUrlRequested(string url)
    {
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;
            var launcher = TopLevel.GetTopLevel(this)?.Launcher;
            if (launcher is not null)
            {
                await launcher.LaunchUriAsync(uri);
            }
        }
        catch
        {
            // Browser launcher unavailable on headless or restricted platforms.
        }
    }

    private void OpenDefaultModelMenu(object? sender, RoutedEventArgs e)
    {
        if (!_model.CanOpenDefaultModelPicker) return;
        DefaultModelMenu.PlacementTarget = DefaultModelButton;
        DefaultModelMenu.Width = DefaultModelButton.Bounds.Width;
        DefaultModelMenu.DataContext = DataContext;
        DefaultModelMenu.IsOpen = true;
        if (DefaultModelOptions.SelectedIndex >= 0)
            DefaultModelOptions.ScrollIntoView(DefaultModelOptions.SelectedIndex);
    }

    private void OnDefaultModelTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is not Control source) return;
        var item = source as ListBoxItem ?? source.FindAncestorOfType<ListBoxItem>();
        if (item is null) return;
        DefaultModelOptions.SelectedIndex = DefaultModelOptions.IndexFromContainer(item);
        DefaultModelMenu.IsOpen = false;
    }

    private void OnDefaultModelKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Escape)
        {
            DefaultModelMenu.IsOpen = false;
            DefaultModelButton.Focus();
            e.Handled = true;
        }
    }

    public void OnClosed()
    {
        _model.CopyShareLinkRequested -= OnCopyShareLinkRequested;
        _model.ErrorNoticeRequested -= OnErrorNoticeRequested;
        _model.OpenUrlRequested -= OnOpenUrlRequested;
        (DataContext as IDisposable)?.Dispose();
    }
}
