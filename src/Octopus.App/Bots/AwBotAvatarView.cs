using System.Globalization;
using AwA.Arc;
using AwA.Bloub;
using AwAUI.UI;
using Octopus.App.Sidebar;
using Octopus.Core.Bots;

namespace Octopus.App.Bots;

/// <summary>
/// Renders a Bot's avatar across Desktop surfaces: custom uploaded image when configured, otherwise an
/// <c>AwA.Bloub</c> animated character resolved from <see cref="BotAvatarSpec"/>.
/// </summary>
public sealed class AwBotAvatarView : Component
{
    private BloubBot? _bloubBot;
    private int _gestureIndex;
    private ArcAppearance _appearance = ArcThemeManager.Current.Appearance;
    private ArcMotionLevel _motion = ArcThemeManager.MotionLevel;

    public string? BotId { get; set; }
    public string? Name { get; set; }
    public string? Slug { get; set; }
    public string? Color { get; set; }
    public string? Icon { get; set; }
    public string? Image { get; set; }
    public float Size { get; set; } = 24f;
    public float CornerRadius { get; set; } = -1f;
    public string? Status { get; set; }
    public BloubTheme? ThemeOverride { get; set; }
    public bool Animate { get; set; }
    public bool Interactive { get; set; }
    public bool ShowEditOverlay { get; set; }
    public string? Class { get; set; }
    public string? Style { get; set; }
    public Action<PointerEvent>? OnClick { get; set; }

    protected override void OnMount()
    {
        _appearance = ArcThemeManager.Current.Appearance;
        _motion = ArcThemeManager.MotionLevel;
        ArcThemeManager.Changed += OnThemeChanged;
    }

    protected override void OnUnmount()
    {
        ArcThemeManager.Changed -= OnThemeChanged;
        _bloubBot = null;
    }

    private void OnThemeChanged(ArcThemeState state)
    {
        if (state.Appearance == _appearance && ArcThemeManager.MotionLevel == _motion)
        {
            return;
        }

        _appearance = state.Appearance;
        _motion = ArcThemeManager.MotionLevel;
        Invalidate();
    }

    protected override bool PropsEqual(Component other) =>
        other is AwBotAvatarView o
        && string.Equals(o.BotId, BotId, StringComparison.Ordinal)
        && string.Equals(o.Name, Name, StringComparison.Ordinal)
        && string.Equals(o.Slug, Slug, StringComparison.Ordinal)
        && string.Equals(o.Color, Color, StringComparison.Ordinal)
        && string.Equals(o.Icon, Icon, StringComparison.Ordinal)
        && string.Equals(o.Image, Image, StringComparison.Ordinal)
        && Math.Abs(o.Size - Size) < 0.01f
        && Math.Abs(o.CornerRadius - CornerRadius) < 0.01f
        && string.Equals(o.Status, Status, StringComparison.Ordinal)
        && o.ThemeOverride == ThemeOverride
        && o.Animate == Animate
        && o.Interactive == Interactive
        && o.ShowEditOverlay == ShowEditOverlay
        && string.Equals(o.Class, Class, StringComparison.Ordinal)
        && string.Equals(o.Style, Style, StringComparison.Ordinal)
        && ReferenceEquals(o.OnClick, OnClick);

    protected override void AdoptProps(Component other)
    {
        var o = (AwBotAvatarView)other;
        BotId = o.BotId;
        Name = o.Name;
        Slug = o.Slug;
        Color = o.Color;
        Icon = o.Icon;
        Image = o.Image;
        Size = o.Size;
        CornerRadius = o.CornerRadius;
        Status = o.Status;
        ThemeOverride = o.ThemeOverride;
        Animate = o.Animate;
        Interactive = o.Interactive;
        ShowEditOverlay = o.ShowEditOverlay;
        Class = o.Class;
        Style = o.Style;
        OnClick = o.OnClick;
    }

    protected override Node Build()
    {
        var sizePx = float.IsFinite(Size) && Size > 0f ? Size : 24f;
        var radiusPx = CornerRadius >= 0f ? CornerRadius : Math.Clamp(sizePx * 0.27f, 3f, 14f);
        var cacheKey = string.IsNullOrWhiteSpace(BotId) ? null : "bot-" + BotId;
        var customImage = AwSidebarStyles.TryLoadIconImage(Image, cacheKey);

        var children = new NodeList();
        string baseStyle;
        if (customImage is not null)
        {
            _bloubBot = null;
            baseStyle = string.Create(
                CultureInfo.InvariantCulture,
                $"position:relative;display:inline-flex;align-items:center;justify-content:center;width:{sizePx:0.##}px;height:{sizePx:0.##}px;border-radius:{radiusPx:0.##}px;overflow:hidden;flex-shrink:0;");
            children.Add(new Image
            {
                Source = customImage,
                Alt = string.IsNullOrWhiteSpace(Name) ? "Bot" : Name,
                Class = "octo-bot-avatar-img",
            });
        }
        else
        {
            var spec = BotAvatarSpec.Resolve(Icon, Color, BotId, Name, Slug);
            var effectiveTheme = ThemeOverride ?? (_appearance == ArcAppearance.Dark ? BloubTheme.Dark : BloubTheme.Light);
            var allowMotion = (Animate || Interactive) && _motion != ArcMotionLevel.Off;
            var effectiveMaterial = sizePx < 20f
                ? new MaterialValue(BloubMaterialId.Flat)
                : BotBloubMapper.ToMaterial(spec.Material, allowBrush: Interactive && allowMotion);

            Action<PointerEvent>? bloubClick = Interactive ? HandleBloubClick : null;
            var bloub = new BloubBot
            {
                Shape = BotBloubMapper.ToShape(spec.Shape),
                Material = effectiveMaterial,
                Color = BotBloubMapper.ToColor(spec),
                Expression = BotBloubMapper.ToExpression(spec.Expression),
                State = BotBloubMapper.ToState(Status),
                Theme = effectiveTheme,
                Size = sizePx,
                Follow = Interactive && allowMotion,
                Paused = !allowMotion,
                Style = Interactive ? null : "pointer-events: none;",
                OnClick = bloubClick,
            };
            _bloubBot = bloub;

            baseStyle = string.Create(
                CultureInfo.InvariantCulture,
                $"position:relative;display:inline-flex;align-items:center;justify-content:center;width:{sizePx:0.##}px;height:{sizePx:0.##}px;flex-shrink:0;");
            children.Add(bloub);
        }

        if (ShowEditOverlay)
        {
            var iconPx = sizePx >= 40f ? "15px" : "13px";
            children.Add(new Div
            {
                Class = "octo-avatar-edit-overlay",
                Style = string.Create(CultureInfo.InvariantCulture, $"border-radius:{radiusPx:0.##}px;"),
                Children = [new Icon { Document = ArcIcons.Pencil, Size = iconPx }],
            });
        }

        var root = new Div
        {
            Class = string.IsNullOrWhiteSpace(Class) ? "octo-bot-bloub-host" : $"octo-bot-bloub-host {Class}",
            Style = string.IsNullOrWhiteSpace(Style) ? baseStyle : $"{baseStyle} {Style}",
            OnClick = customImage is not null || !Interactive ? OnClick : null,
            Children = children,
        };
        root.Attributes["data-slot"] = customImage is not null ? "bot-avatar-image" : "bot-avatar-bloub";
        return root;
    }

    private void HandleBloubClick(PointerEvent e)
    {
        _bloubBot?.Play(BotBloubMapper.NextGesture(_gestureIndex++));
        OnClick?.Invoke(e);
    }
}
