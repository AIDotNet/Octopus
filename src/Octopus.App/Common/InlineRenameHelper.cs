using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Octopus.App.Common;

/// <summary>
/// Shared keyboard, focus, and IME-preedit helpers for inline rename <see cref="TextBox"/> editors:
/// Enter and focus loss commit, Escape cancels, and focus transitions into another window never commit.
/// </summary>
internal static class InlineRenameHelper
{
    private sealed class VisibilityFocusBinding(Func<object?, string?> titleSelector)
    {
        public Func<object?, string?> TitleSelector { get; set; } = titleSelector;
    }

    private static readonly ConditionalWeakTable<TextBox, VisibilityFocusBinding> VisibilityBindings = [];

    /// <summary>
    /// Ensures <paramref name="box"/> automatically seeds its text, focuses, and selects all whenever it becomes visible.
    /// Safe to call repeatedly across DataContext recycling.
    /// </summary>
    public static void AttachAutoFocusOnVisible(TextBox box, Func<object?, string?> titleSelector)
    {
        if (VisibilityBindings.TryGetValue(box, out var existing))
        {
            existing.TitleSelector = titleSelector;
        }
        else
        {
            var binding = new VisibilityFocusBinding(titleSelector);
            VisibilityBindings.Add(box, binding);
            box.PropertyChanged += (sender, e) =>
            {
                if (e.Property == Visual.IsVisibleProperty
                    && e.GetNewValue<bool>()
                    && sender is TextBox tb
                    && VisibilityBindings.TryGetValue(tb, out var current)
                    && current.TitleSelector(tb.DataContext) is { } title)
                {
                    BeginEdit(tb, title);
                }
            };
        }

        if (box.IsVisible && titleSelector(box.DataContext) is { } visibleTitle)
        {
            BeginEdit(box, visibleTitle);
        }
    }

    public static bool HasImePreedit(TextBox box) =>
        !string.IsNullOrEmpty(box.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault()?.PreeditText);

    public static void BeginEdit(TextBox box, string initialText)
    {
        box.Text = initialText;
        Dispatcher.UIThread.Post(() =>
        {
            if (!box.IsVisible || !box.IsAttachedToVisualTree())
            {
                return;
            }
            box.Focus(NavigationMethod.Pointer);
            box.SelectAll();
        }, DispatcherPriority.Input);
    }

    public static void HandleKeyDown(TextBox box, KeyEventArgs e, Func<bool> isActive, Action<string?> commit, Action cancel)
    {
        if (!isActive() || HasImePreedit(box))
        {
            return;
        }
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            commit(box.Text);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            cancel();
        }
    }

    public static void HandleLostFocus(TextBox box, Func<bool> isActive, Action<string?> commit)
    {
        if (!isActive())
        {
            return;
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (!isActive())
            {
                return;
            }
            if (TopLevel.GetTopLevel(box) is { } top)
            {
                if (top is WindowBase { IsActive: false })
                {
                    return;
                }
                if (top.FocusManager?.GetFocusedElement() is Visual focused
                    && (ReferenceEquals(focused, box) || box.IsVisualAncestorOf(focused)))
                {
                    return;
                }
            }
            commit(box.Text);
        }, DispatcherPriority.Input);
    }
}
