using AwA.Arc;
using AwAUI.UI;
using Button = AwAUI.UI.Button;

namespace Octopus.Mobile.Common.Ui;

/// <summary>
/// A full screen: a bar at the top, the content, a bar at the bottom, and overlays above all of it. It stays inside the
/// safe area, which includes the soft keyboard while that is up.
/// </summary>
public sealed partial class MPage : Component
{
    public bool Scrollable { get; set; } = true;

    /// <summary>False for a page inside another one, which already keeps clear of the screen's edges.</summary>
    public bool KeepsSafeArea { get; set; } = true;

    public string? Class { get; set; }
    public string? Style { get; set; }
    public string? Name { get; set; }
    public Ref<Element>? ScrollRef { get; set; }
    public NodeList? Header { get; set; }
    public NodeList? Footer { get; set; }
    public NodeList? Overlay { get; set; }
    public NodeList? Children { get; set; }

    protected override Node Build()
    {
        var safe = new NodeList();
        if (Header is { Count: > 0 }) safe.Add(new Div { Class = "m-page-header", Children = Header });
        var body = new Div { Class = Scrollable ? "m-page-body scrolls" : "m-page-body", Children = Children ?? [] };
        if (ScrollRef is not null) body.Ref = ScrollRef;
        safe.Add(body);
        if (Footer is { Count: > 0 }) safe.Add(new Div { Class = "m-page-footer", Children = Footer });

        var parts = new NodeList { new Div { Class = KeepsSafeArea ? "m-page-safe" : "m-page-safe inner", Children = safe } };
        if (Overlay is { Count: > 0 }) parts.Add(new Div { Class = "m-page-overlay", Children = Overlay });
        return new Div { Children = parts }.With("m-page", Class, Name, Style);
    }
}

/// <summary>The bar at the top of a page: back, a centered title, and actions at the end.</summary>
public sealed partial class MNavbar : Component
{
    public string? Title { get; set; }
    public bool ShowBack { get; set; }
    public string? BackText { get; set; }
    public Action? OnBack { get; set; }
    public string? Class { get; set; }
    public string? Style { get; set; }
    public string? Name { get; set; }
    public NodeList? Leading { get; set; }
    public NodeList? Trailing { get; set; }

    protected override Node Build()
    {
        var leading = new NodeList();
        if (ShowBack)
        {
            var back = new NodeList { KitParts.Icon(ArcIcons.ChevronLeft, "m-icon") };
            if (!string.IsNullOrEmpty(BackText)) back.Add(new Text(BackText));
            leading.Add(new Button
            {
                AriaLabel = Localization.MobileLangResources.Get(Localization.MobileLangResourceKind.Back),
                OnPointerDown = KitParts.PreserveFocusOnPointerDown,
                OnClick = e =>
                {
                    KitParts.CommitActiveComposition(e);
                    OnBack?.Invoke();
                },
                Children = [new Div { Class = "m-nav-back", Children = back }],
            }.With("tap m-btn plain", null, "PART_Back"));
        }
        if (Leading is { Count: > 0 })
        {
            foreach (var node in KitParts.Copy(Leading)) leading.Add(node);
        }
        return new Div
        {
            Children =
            [
                new Div { Class = "m-nav-side", Children = leading },
                KitParts.Label(Title ?? "", "m-nav-title"),
                new Div { Class = "m-nav-side end", Children = Trailing ?? [] },
            ],
        }.With("m-nav", Class, Name, Style);
    }
}
