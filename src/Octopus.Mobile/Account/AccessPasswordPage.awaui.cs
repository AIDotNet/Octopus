using AwAUI.UI;

namespace Octopus.Mobile.Account;

/// <summary>
/// The access password of a computer, typed once. It is formatted as it is typed (<c>ABCD-EFGH</c>), and the caret has to
/// stay after what was just typed rather than land before the dash that was put in.
/// </summary>
public partial class AccessPasswordPage
{
    private readonly Ref<Element> _field = new();
    private int? _caret;

    private void OnTyped(string typed)
    {
        var caret = _field.Current is InputElement input ? Math.Clamp(input.SelectionEnd, 0, typed.Length) : typed.Length;
        var kept = typed[..caret].Count(char.IsAsciiLetterOrDigit);
        Vm.Password = typed;
        if (Vm.Password == typed) return;
        _caret = CaretAfter(Vm.Password, kept);
        // Formatting may give back what was there before; the field still shows what was typed.
        Refresh();
    }

    // The field puts its caret at the end when its text is set, so this comes after the build that sets it.
    private Action? PlaceCaret()
    {
        if (_caret is { } caret && _field.Current is InputElement input && input.Value == Vm.Password)
        {
            _caret = null;
            input.SetSelectionRange(caret, caret);
        }
        return null;
    }

    /// <summary>Right after the <paramref name="kept"/>th letter or digit of the formatted text.</summary>
    internal static int CaretAfter(string shown, int kept)
    {
        if (kept <= 0) return 0;
        var seen = 0;
        for (var i = 0; i < shown.Length; i++)
        {
            if (char.IsAsciiLetterOrDigit(shown[i]) && ++seen == kept) return i + 1;
        }
        return shown.Length;
    }
}
