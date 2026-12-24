using AwAUI.UI;

namespace Octopus.Mobile.Common.Ui;

/// <summary>
/// A plain block that hears presses before anything in it does (the capture phase), which markup has no attribute for:
/// scroll containers that must not move under a finger, rows that can be held, chips that must not take the focus.
/// </summary>
public sealed partial class MArea : Component
{
    public string? Class { get; set; }
    public string? Style { get; set; }
    public string? Name { get; set; }
    public Ref<Element>? Ref { get; set; }

    /// <summary>Any press inside, first.</summary>
    public Action<PointerEvent>? OnPress { get; set; }

    /// <summary>Any move inside, first.</summary>
    public Action<PointerEvent>? OnMove { get; set; }

    /// <summary>Any release inside, first.</summary>
    public Action<PointerEvent>? OnRelease { get; set; }

    public Action<PointerEvent>? OnCancel { get; set; }

    /// <summary>Only comes from an element with a recognizer for it (<see cref="HoldArea"/>).</summary>
    public Action<LongPressEvent>? OnLongPress { get; set; }

    /// <summary>What is held when it is nothing in particular inside (<see cref="HoldArea"/>).</summary>
    public string? HoldKey { get; set; }

    public NodeList? Children { get; set; }

    protected override Node Build()
    {
        var area = new Div
        {
            OnPointerDownCapture = OnPress,
            OnPointerMoveCapture = OnMove,
            OnPointerUpCapture = OnRelease,
            OnPointerCancel = OnCancel,
            OnLongPress = OnLongPress,
            Children = Children ?? [],
        }.With(Class ?? "", null, Name, Style);
        if (Ref is not null) area.Ref = Ref;
        if (HoldKey is not null) area.Attributes["data-hold"] = HoldKey;
        return area;
    }
}
