using Avalonia;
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
/// with the mouse. The items are rebuilt on every right click so their enabled state follows the live selection, and Paste
/// is enabled only when the clipboard actually holds something to paste.
/// </summary>
public static class TextInputContextMenu
{
    /// <summary>Attaches the menu to <paramref name="box"/>; safe to call once per text box.</summary>
    public static void Attach(TextBox box) =>
        box.AddHandler(InputElement.ContextRequestedEvent, (_, e) => OnContextRequested(box, e), RoutingStrategies.Tunnel);

    private static void OnContextRequested(TextBox box, ContextRequestedEventArgs e)
    {
        e.Handled = true;
        var point = e.TryGetPosition(box, out var position) ? position : (Point?)null;
        _ = ShowAsync(box, point);
    }

    private static async Task ShowAsync(TextBox box, Point? point)
    {
        var canPaste = await ClipboardHasTextAsync(box);
        var menu = Build(box, canPaste);
        if (point is { } at)
        {
            menu.OpenAt(box, at, MenuOpenFocus.None);
        }
        else
        {
            menu.Open(box, MenuOpenFocus.First);
        }
    }

    internal static MenuSurface Build(TextBox box, bool canPaste)
    {
        var hasSelection = box.SelectionStart != box.SelectionEnd;
        var hasText = !string.IsNullOrEmpty(box.Text);
        var menu = new MenuSurface { Variant = MenuSurfaceVariant.Context, ClosesOnViewportChange = true };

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
            canPaste,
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

    /// <summary>True when the clipboard holds text the text box can paste.</summary>
    private static async Task<bool> ClipboardHasTextAsync(TextBox box)
    {
        try
        {
            if (TopLevel.GetTopLevel(box)?.Clipboard is not { } clipboard) return false;
            using var data = await clipboard.TryGetDataAsync();
            return data is not null && data.Formats.Contains(DataFormat.Text);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // A clipboard another process holds open, or one this platform cannot read, leaves Paste disabled instead of
            // opening a menu whose Paste would silently do nothing.
            return false;
        }
    }

    private static MenuEntry Row(string header, bool enabled, Action action, Geometry? icon)
    {
        var row = new MenuEntry { Header = header, IsEnabled = enabled, Icon = icon };
        row.Click += (_, _) => action();
        return row;
    }
}
