using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Common.Ui;
using Octopus.Mobile.Localization;

namespace Octopus.Mobile.Bots;

/// <summary>The room of a group of Bots: its threads, the transcript, approvals, and the composer.</summary>
public partial class BotGroupDetailPage
{
    private const double LoadEarlierOffset = 64;

    private readonly Ref<Element> _transcriptScroll = new();
    private readonly PinnedScroll _pin = new();
    private readonly HoldArea _hold;
    private bool _areActionsOpen;
    private string _heldText = "";
    private bool _isSelectTextOpen;
    private string _selectText = "";

    public BotGroupDetailPage()
    {
        _hold = new HoldArea(OnTranscriptHeld, TimeSpan.FromMilliseconds(650), ignoreControls: true, edgeGuard: 16);
        _pin.Changed += Refresh;
        _pin.Scrolled += _hold.Scrolled;
        _pin.ScrolledUp += OnScrolledUp;
    }

    internal bool IsFollowingLatest => _pin.IsPinned;
    internal bool AreMessageActionsOpen => _areActionsOpen;
    internal bool IsSelectTextSheetOpen => _isSelectTextOpen;

    protected override void OnOpened() => Vm.ScrollToBottomRequested += _pin.ToEnd;

    protected override void Close() => Vm.ScrollToBottomRequested -= _pin.ToEnd;

    protected override void OnUnmount()
    {
        _pin.Detach();
        _hold.Attach(null);
        base.OnUnmount();
    }

    protected override void OnModelChanged(object? sender, string? propertyName)
    {
        if (propertyName == nameof(BotGroupDetailViewModel.CurrentThreadId)) UiDispatcher.Post(_pin.ToEnd);
    }

    /// <summary>Called after every build.</summary>
    private Action? Attach()
    {
        _pin.Attach(_transcriptScroll.Current);
        _hold.Attach(_transcriptScroll.Current);
        return null;
    }

    private void OnTranscriptPressed(PointerEvent e)
    {
        _pin.OnPointerDownCapture(e);
        _hold.OnPointerDownCapture(e);
    }

    private void OnScrolledUp()
    {
        Vm.KeepVisibleHistory();
        if (_pin.Offset > LoadEarlierOffset || !Vm.HasEarlier) return;
        // Not from within the scroll itself: a demo workspace answers at once and rows come in right away.
        UiDispatcher.Post(() =>
        {
            if (IsMounted && !_pin.IsPinned && _pin.Offset <= LoadEarlierOffset) Execute(Vm.LoadEarlierCommand);
        });
    }

    // ---- what holding a finger on a message offers

    private void OnTranscriptHeld(string key)
    {
        if (CopyableText(key) is { } text) ShowMessageActions(text);
    }

    /// <summary>The text of a message (<c>e:id</c>) or of one Bot's answer in it (<c>t:entry:turn</c>).</summary>
    internal string? CopyableText(string key)
    {
        foreach (var entry in Vm.Entries)
        {
            for (var i = 0; i < entry.Turns.Count; i++)
            {
                if (KeyOf(entry, i) == key) return TextOf(entry.Turns[i]);
            }
            if (KeyOf(entry) != key) continue;
            if (!string.IsNullOrWhiteSpace(entry.Text)) return entry.Text;
            var turns = entry.Turns.Select(TextOf).Where(text => text is not null).ToList();
            return turns.Count > 0 ? string.Join("\n\n", turns) : null;
        }
        return null;
    }

    private static string? TextOf(BotGroupTurnCardViewModel turn) =>
        !string.IsNullOrWhiteSpace(turn.BodyText) ? turn.BodyText
        : !string.IsNullOrWhiteSpace(turn.ErrorText) ? turn.ErrorText
        : null;

    private static string KeyOf(BotGroupEntryItemViewModel entry) => $"e:{entry.Entry.Id}";

    private static string KeyOf(BotGroupEntryItemViewModel entry, int turn) => FormattableString.Invariant($"t:{entry.Entry.Id}:{turn}");

    internal void ShowMessageActions(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        MobileHost.Haptic(Voice.HapticKind.Light);
        _heldText = text;
        SetActionsOpen(true);
    }

    private void SetActionsOpen(bool open)
    {
        _areActionsOpen = open;
        Refresh();
    }

    private void OpenSelectText()
    {
        _selectText = _heldText;
        SetSelectTextOpen(true);
    }

    private void SetSelectTextOpen(bool open)
    {
        _isSelectTextOpen = open;
        Refresh();
    }

    private void CopySelectText()
    {
        if (_selectText.Length == 0) return;
        SetSelectTextOpen(false);
        Copy(_selectText);
    }

    private void Copy(string text) => CopyAsync(text).SafeFireAndForget("CLIPBOARD");

    private async Task CopyAsync(string text) => Toasts.Show(L(await this.CopyTextAsync(text)
        ? MobileLangResourceKind.DiagnosticsCopiedShort
        : MobileLangResourceKind.DiagnosticsCopyUnavailable));
}
