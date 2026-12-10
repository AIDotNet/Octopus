using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Octopus.App.Localization;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.Common;

/// <summary>
/// Right-click menu for chat and other text inputs: cut, copy, paste and select all (#304). Avalonia's text box shows none of
/// these on its own once a view takes over the pointer, so a person who selected text in the composer had no way to copy it
/// with the mouse. The items are rebuilt on every right click so their enabled state follows the live selection.
/// </summary>
public static class TextInputContextMenu
{
    /// <summary>Attaches the menu to <paramref name="box"/>; safe to call once per text box.</summary>
    public static void Attach(TextBox box) =>
        box.AddHandler(InputElement.ContextRequestedEvent, (_, e) => Show(box, e), RoutingStrategies.Tunnel);

    private static void Show(TextBox box, ContextRequestedEventArgs e)
    {
        e.Handled = true;
        var menu = Build(box);
        if (e.TryGetPosition(box, out var point))
        {
            menu.OpenAt(box, point, MenuOpenFocus.None);
        }
        else
        {
            menu.Open(box, MenuOpenFocus.First);
        }
    }

    internal static MenuSurface Build(TextBox box)
    {
        var hasSelection = box.SelectionStart != box.SelectionEnd;
        var hasText = !string.IsNullOrEmpty(box.Text);
        var menu = new MenuSurface();

        menu.Items.Add(Row(
            AppLangResources.Get(AppLangResourceKind.TextMenuCut),
            hasSelection,
            box.Cut,
            Lucide.Geometry(LucideIconKind.Scissors)));
        menu.Items.Add(Row(
            AppLangResources.Get(AppLangResourceKind.TextMenuCopy),
            hasSelection,
            box.Copy,
            ArcIcons.Copy));

        var paste = Row(
            AppLangResources.Get(AppLangResourceKind.TextMenuPaste),
            enabled: true,
            box.Paste,
            Lucide.Geometry(LucideIconKind.ClipboardPaste));
        paste.HasSeparatorBefore = true;
        menu.Items.Add(paste);

        menu.Items.Add(Row(
            AppLangResources.Get(AppLangResourceKind.TextMenuSelectAll),
            hasText,
            box.SelectAll,
            Lucide.Geometry(LucideIconKind.TextSelect)));

        return menu;
    }

    private static MenuEntry Row(string header, bool enabled, Action action, Geometry? icon)
    {
        var row = new MenuEntry { Header = header, IsEnabled = enabled, Icon = icon };
        row.Click += (_, _) => action();
        return row;
    }
}
