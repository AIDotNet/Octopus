using System.ComponentModel;
using System.Globalization;
using AwA.Arc;
using AwA.Bloub;
using AwAUI.Graphics;
using AwAUI.UI;
using Octopus.App.Bots;
using Octopus.Core.Bots;
using Octopus.Mobile.Common.Ui;
using Octopus.Mobile.Workspace;
using Component = AwAUI.UI.Component;

namespace Octopus.Mobile.Common;

/// <summary>
/// Renders a Bot's avatar across Mobile surfaces: synced custom host image when available, otherwise an
/// <c>AwA.Bloub</c> character resolved from <see cref="BotAvatarSpec"/>.
/// </summary>
public sealed partial class BotAvatarView : Component
{
    private RemoteBot? _watched;
    private BloubBot? _bloubBot;
    private int _gestureIndex;
    private ArcAppearance _appearance = ArcThemeManager.Appearance;
    private ArcMotionLevel _motion = ArcThemeManager.MotionLevel;

    public RemoteBot? Bot { get; set; }
    public string? BotId { get; set; }
    public string? Name { get; set; }
    public string? Slug { get; set; }
    public string? Color { get; set; }
    public string? Icon { get; set; }
    public Bitmap? ImageBitmap { get; set; }
    public float Size { get; set; } = 44f;
    public float CornerRadius { get; set; } = -1f;
    public BloubTheme? ThemeOverride { get; set; }
    public bool IsWorking { get; set; }
    public bool IsPaused { get; set; }
    public bool NeedsAttention { get; set; }
    public bool Animate { get; set; }
    public bool Interactive { get; set; }
    public string? DataName { get; set; }
    public string? Class { get; set; }
    public string? Style { get; set; }

    protected override void OnMount()
    {
        base.OnMount();
        _appearance = ArcThemeManager.Appearance;
        _motion = ArcThemeManager.MotionLevel;
        ArcThemeManager.Changed += OnThemeChanged;
        Watch(Bot);
    }

    protected override void OnUnmount()
    {
        Watch(null);
        ArcThemeManager.Changed -= OnThemeChanged;
        _bloubBot = null;
        base.OnUnmount();
    }

    protected override Node Build()
    {
        if (IsMounted)
        {
            Watch(Bot);
        }

        var sizePx = float.IsFinite(Size) && Size > 0f ? Size : 44f;
        var radiusPx = CornerRadius >= 0f ? CornerRadius : sizePx * 0.5f;

        var bot = Bot;
        var effectiveBitmap = ImageBitmap ?? bot?.ImageBitmap;
        var effectiveId = BotId ?? bot?.Id;
        var effectiveName = Name ?? bot?.Name;
        var effectiveSlug = Slug ?? bot?.Slug;
        var effectiveColor = Color ?? bot?.Color;
        var effectiveIcon = Icon ?? bot?.Icon;
        var effectivePaused = IsPaused || (bot?.IsPaused ?? false);
        var effectiveWorking = IsWorking || (bot is not null && bot.Host.IsOnline && bot.IsWorking);
        var effectiveNeeds = NeedsAttention || (bot is not null && bot.NeedsAttentionCount > 0);

        var children = new NodeList();
        string baseStyle;
        if (effectiveBitmap is not null)
        {
            _bloubBot = null;
            baseStyle = string.Create(
                CultureInfo.InvariantCulture,
                $"display:inline-flex;align-items:center;justify-content:center;width:{sizePx:0.##}px;height:{sizePx:0.##}px;border-radius:{radiusPx:0.##}px;overflow:hidden;flex-shrink:0;");
            children.Add(new Image
            {
                Source = ImageSource.FromBitmap(effectiveBitmap),
                Alt = string.IsNullOrWhiteSpace(effectiveName) ? "Bot" : effectiveName,
                Style = "width: 100%; height: 100%; object-fit: cover; display: block;",
            });
        }
        else
        {
            var spec = BotAvatarSpec.Resolve(effectiveIcon, effectiveColor, effectiveId, effectiveName, effectiveSlug);
            var effectiveTheme = ThemeOverride ?? (_appearance == ArcAppearance.Dark ? BloubTheme.Dark : BloubTheme.Light);
            var allowMotion = (Animate || Interactive) && !MobileHost.PreferReducedMotion && _motion != ArcMotionLevel.Off;
            var state = effectivePaused
                ? BloubStateId.Sleep
                : effectiveWorking
                    ? BloubStateId.Work
                    : effectiveNeeds
                        ? BloubStateId.Listen
                        : BloubStateId.Idle;
            var material = sizePx < 20f
                ? new MaterialValue(BloubMaterialId.Flat)
                : BotBloubMapper.ToMaterial(spec.Material, allowBrush: Interactive && allowMotion);

            Action<PointerEvent>? bloubClick = Interactive ? HandleBloubClick : null;
            var bloub = new BloubBot
            {
                Shape = BotBloubMapper.ToShape(spec.Shape),
                Material = material,
                Color = BotBloubMapper.ToColor(spec),
                Expression = BotBloubMapper.ToExpression(spec.Expression),
                State = state,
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
                $"display:inline-flex;align-items:center;justify-content:center;width:{sizePx:0.##}px;height:{sizePx:0.##}px;flex-shrink:0;");
            children.Add(bloub);
        }

        var root = new Div { Children = children }.With(
            "bot-bloub-avatar",
            Class,
            DataName,
            string.IsNullOrWhiteSpace(Style) ? baseStyle : $"{baseStyle} {Style}");
        root.Attributes["data-slot"] = effectiveBitmap is not null ? "mobile-bot-avatar-image" : "mobile-bot-avatar-bloub";
        return root;
    }

    private void HandleBloubClick(PointerEvent _) =>
        _bloubBot?.Play(BotBloubMapper.NextGesture(_gestureIndex++));

    private void Watch(RemoteBot? bot)
    {
        if (ReferenceEquals(_watched, bot))
        {
            return;
        }

        _watched?.PropertyChanged -= OnBotChanged;
        _watched = bot;
        _watched?.PropertyChanged += OnBotChanged;
    }

    private void OnBotChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(RemoteBot.Icon) or nameof(RemoteBot.Color) or nameof(RemoteBot.ImageKey)
            or nameof(RemoteBot.ImageBitmap) or nameof(RemoteBot.IsPaused) or nameof(RemoteBot.Name) or nameof(RemoteBot.Slug)))
        {
            return;
        }

        UiDispatcher.Run(() =>
        {
            if (IsMounted)
            {
                Invalidate();
            }
        });
    }

    private void OnThemeChanged(ArcThemeState state)
    {
        if (state.Appearance == _appearance && ArcThemeManager.MotionLevel == _motion)
        {
            return;
        }

        _appearance = state.Appearance;
        _motion = ArcThemeManager.MotionLevel;
        UiDispatcher.Run(() =>
        {
            if (IsMounted)
            {
                Invalidate();
            }
        });
    }
}
