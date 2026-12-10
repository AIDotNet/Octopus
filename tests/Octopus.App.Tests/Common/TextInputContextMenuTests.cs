using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Octopus.App.Common;
using Octopus.App.Localization;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests.Common;

/// <summary>Issue #304: chat and text inputs answer a right click with cut, copy, paste and select all.</summary>
public sealed class TextInputContextMenuTests
{
    [AvaloniaFact]
    public void Composer_menu_offers_cut_copy_paste_and_select_all()
    {
        var box = new TextBox { Text = "hello composer" };
        var menu = TextInputContextMenu.Build(box, canPaste: true);

        var headers = menu.Items.OfType<MenuEntry>().Select(e => e.Header as string).ToList();
        Assert.Equal(
            [
                AppLangResources.Get(AppLangResourceKind.TextMenuCut),
                AppLangResources.Get(AppLangResourceKind.TextMenuCopy),
                AppLangResources.Get(AppLangResourceKind.TextMenuPaste),
                AppLangResources.Get(AppLangResourceKind.TextMenuSelectAll),
            ],
            headers);
        // A right-click menu, not a dropdown: it follows the context-menu geometry and closes when the viewport moves.
        Assert.Equal(MenuSurfaceVariant.Context, menu.Variant);
        Assert.True(menu.ClosesOnViewportChange);
    }

    [AvaloniaFact]
    public void Cut_and_copy_follow_the_selection_and_select_all_needs_text()
    {
        var box = new TextBox { Text = "hello composer" };
        var empty = TextInputContextMenu.Build(box, canPaste: true).Items.OfType<MenuEntry>().ToList();
        Assert.False(empty[0].IsEnabled);
        Assert.False(empty[1].IsEnabled);
        Assert.True(empty[2].IsEnabled);
        Assert.True(empty[3].IsEnabled);

        box.SelectAll();
        var selected = TextInputContextMenu.Build(box, canPaste: true).Items.OfType<MenuEntry>().ToList();
        Assert.True(selected[0].IsEnabled);
        Assert.True(selected[1].IsEnabled);

        box.Text = "";
        var cleared = TextInputContextMenu.Build(box, canPaste: true).Items.OfType<MenuEntry>().ToList();
        Assert.False(cleared[3].IsEnabled);
    }

    [AvaloniaFact]
    public void Paste_is_disabled_when_the_clipboard_has_nothing_to_paste()
    {
        var box = new TextBox { Text = "hello composer" };

        var withoutClipboard = TextInputContextMenu.Build(box, canPaste: false).Items.OfType<MenuEntry>().ToList();
        Assert.False(withoutClipboard[2].IsEnabled);

        var withClipboard = TextInputContextMenu.Build(box, canPaste: true).Items.OfType<MenuEntry>().ToList();
        Assert.True(withClipboard[2].IsEnabled);
    }
}
