
namespace Octopus.Mobile.Common;

/// <summary>What <see cref="SessionActionsViewModel"/> opens over a page: the menu of a session, renaming, the confirmations, notices.</summary>
public partial class SessionActionOverlays
{
    private bool _isMenuOpen;
    private string _menuTitle = "";
    private string? _menuMessage;
    private IReadOnlyList<SessionMenuEntry> _menu = [];

    internal bool IsMenuOpen => _isMenuOpen;

    /// <summary>The rows of the menu as shown last.</summary>
    internal IReadOnlyList<string> MenuLabels => [.. _menu.Select(entry => entry.Label)];

    protected override void OnMount()
    {
        base.OnMount();
        Vm.MenuRequested += OnMenuRequested;
        Vm.Notice += OnNotice;
    }

    protected override void OnUnmount()
    {
        Vm.MenuRequested -= OnMenuRequested;
        Vm.Notice -= OnNotice;
        base.OnUnmount();
    }

    private void OnMenuRequested(string title, string? message, IReadOnlyList<SessionMenuEntry> entries)
    {
        _menuTitle = title;
        _menuMessage = message;
        _menu = entries;
        SetMenuOpen(open: true);
    }

    private void SetMenuOpen(bool open)
    {
        _isMenuOpen = open;
        Refresh();
    }

    private void OnNotice(string text) => Toasts.Show(text);
}
