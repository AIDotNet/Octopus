using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Common.Ui;
using Octopus.Mobile.Localization;

namespace Octopus.Mobile.Bots;

/// <summary>Everything about one Bot: its persona, memory, skills, connectors, channels and settings.</summary>
public partial class BotDetailPage
{
    private readonly Ref<Element> _modelButton = new();
    private bool _isModelMenuOpen;

    internal bool IsModelMenuOpen => _isModelMenuOpen;

    protected override void OnOpened()
    {
        Vm.CopyShareLinkRequested += OnCopyShareLinkRequested;
        Vm.ErrorNoticeRequested += OnErrorNoticeRequested;
        Vm.OpenUrlRequested += OnOpenUrlRequested;
    }

    protected override void Close()
    {
        Vm.CopyShareLinkRequested -= OnCopyShareLinkRequested;
        Vm.ErrorNoticeRequested -= OnErrorNoticeRequested;
        Vm.OpenUrlRequested -= OnOpenUrlRequested;
    }

    protected override void OnModelChanged(object? sender, string? propertyName)
    {
        // The menu belongs to the sheet it opened from.
        if (propertyName == nameof(BotDetailViewModel.IsDefaultAgentPickerOpen) && !Vm.IsDefaultAgentPickerOpen) _isModelMenuOpen = false;
    }

    private void SetModelMenuOpen(bool open)
    {
        if (open && !Vm.CanOpenDefaultModelPicker) return;
        _isModelMenuOpen = open;
        Refresh();
    }

    private void ChooseModel(int index)
    {
        Vm.SelectedDefaultModelIndex = index;
        SetModelMenuOpen(false);
    }

    private void OnCopyShareLinkRequested(string link) => BotLinks.CopyAsync(this, link, Toasts).SafeFireAndForget("CLIPBOARD");

    private void OnErrorNoticeRequested(string message)
    {
        if (!string.IsNullOrWhiteSpace(message)) Toasts.Show(message);
    }

    private void OnOpenUrlRequested(string url) => BotLinks.Open(url);
}

/// <summary>What the pages of a Bot do with its links.</summary>
internal static class BotLinks
{
    public static async Task CopyAsync(Component page, string link, ToastQueue toasts)
    {
        if (await page.CopyTextAsync(link)) toasts.Show(MobileLangResources.Get(MobileLangResourceKind.DiagnosticsCopiedShort));
    }

    public static void Open(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri)) MobileHost.OpenBrowser(uri);
    }
}
