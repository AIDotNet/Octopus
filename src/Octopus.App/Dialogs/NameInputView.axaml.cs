using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using TKCode.Arc;

namespace Octopus.App.Dialogs;

/// <summary>A single name in a dialog: a new file, a new folder or a rename.</summary>
public partial class NameInputView : UserControl
{
    public NameInputView() : this("", null)
    {
    }

    public NameInputView(string label, string? initial, bool password = false, string? errorText = null)
    {
        InitializeComponent();
        // The label is set here, not in markup, so that nothing rebinds it to another text later.
        NameInput.Label = label;
        NameInput.Text = initial ?? "";
        if (password) NameInput.PasswordChar = '•';
        ErrorText.Text = errorText ?? "";
        ErrorText.IsVisible = !string.IsNullOrEmpty(errorText);
        NameInput.AddHandler(KeyDownEvent, OnNameInputKeyDown, RoutingStrategies.Tunnel);
    }

    /// <summary>What was typed, trimmed.</summary>
    public new string Name => (NameInput.Text ?? "").Trim();

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        NameInput.Focus();
        if (NameInput.GetVisualDescendants().OfType<TextBox>().FirstOrDefault() is { } textBox)
        {
            textBox.SelectAll();
        }
    }

    private void OnNameInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }
        var preedit = NameInput.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault()?.PreeditText;
        if (!string.IsNullOrEmpty(preedit))
        {
            return;
        }
        foreach (var ancestor in this.GetLogicalAncestors())
        {
            if (ancestor is ModalOverlay modal)
            {
                e.Handled = true;
                modal.Close(true);
                return;
            }
        }
    }
}
