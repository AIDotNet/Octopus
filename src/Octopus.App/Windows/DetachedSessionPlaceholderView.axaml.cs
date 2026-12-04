using Avalonia.Controls;
using Avalonia.Interactivity;
using Octopus.App.Localization;

namespace Octopus.App.Windows;

/// <summary>
/// Lightweight placeholder displayed inside a main-window dock pane while the session's live control
/// is hosted in a standalone <see cref="DetachedSessionWindow"/>.
/// </summary>
public partial class DetachedSessionPlaceholderView : UserControl
{
    private readonly Action _focusWindow;

    public DetachedSessionPlaceholderView()
        : this("", static () => { })
    {
    }

    public DetachedSessionPlaceholderView(string sessionTitle, Action focusWindow)
    {
        _focusWindow = focusWindow;
        InitializeComponent();
        UpdateTitle(sessionTitle);
    }

    public void UpdateTitle(string sessionTitle)
    {
        var baseText = AppLangResources.Get(AppLangResourceKind.DetachedPlaceholderTitle);
        TitleText.Text = string.IsNullOrWhiteSpace(sessionTitle)
            ? baseText
            : $"{sessionTitle} · {baseText}";
    }

    private void OnFocusWindowClick(object? sender, RoutedEventArgs e) => _focusWindow();
}
