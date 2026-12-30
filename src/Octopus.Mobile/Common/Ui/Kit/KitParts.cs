using AwAUI.Svg;
using AwAUI.UI;

namespace Octopus.Mobile.Common.Ui;

/// <summary>
/// What the phone controls share. They follow the look of the first phone app (its sizes, colors and motion), which the
/// general Arc phone controls do not have; behaviour (haptics, back navigation, gestures) still comes from Arc.
/// </summary>
internal static class KitParts
{
    public static T With<T>(this T node, string cls, string? extra = null, string? name = null, string? style = null) where T : ElementNode
    {
        node.Class = string.IsNullOrEmpty(extra) ? cls : cls + " " + extra;
        if (!string.IsNullOrEmpty(name)) node.Attributes["data-name"] = name;
        if (!string.IsNullOrEmpty(style)) node.Style = style;
        return node;
    }

    public static Svg Icon(SvgDocument icon, string cls)
    {
        var svg = new Svg(icon) { Class = cls };
        svg.Attributes["aria-hidden"] = "true";
        return svg;
    }

    public static Text Label(string text, string cls) => new(text) { Class = "t " + cls };

    public static NodeList Copy(NodeList? children)
    {
        var list = new NodeList();
        if (children is null) return list;
        for (var i = 0; i < children.Count; i++) list.Add(children[i]);
        return list;
    }

    /// <summary>
    /// Keeps focus on the active text input during <c>pointerdown</c> on a button. On mobile, moving focus off an
    /// input on <c>pointerdown</c> dismisses the soft keyboard and shrinks <c>env(safe-area-inset-bottom)</c> before
    /// <c>pointerup</c>, sliding buttons above the keyboard out from under the finger so <c>click</c> never fires.
    /// </summary>
    public static void PreserveFocusOnPointerDown(PointerEvent e)
    {
        if (e.CurrentTarget?.Root?.Input.ActiveTextInputElement is not null)
        {
            e.PreventDefault();
        }
    }

    /// <summary>
    /// Flushes any in-progress IME composition on the focused text input before a button's click handler runs,
    /// so tapping Send or Submit never drops uncommitted composing text.
    /// </summary>
    public static void CommitActiveComposition(PointerEvent e)
    {
        if (e.CurrentTarget?.Root?.FocusManager.FocusedElement is InputElement { IsComposing: true } input)
        {
            var caret = input.CompositionStart + input.CompositionText.Length;
            input.SetSelectionRange(caret, caret);
        }
    }
}
