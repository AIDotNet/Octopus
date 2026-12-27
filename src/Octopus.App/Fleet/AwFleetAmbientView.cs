using AwAUI;
using AwAUI.UI;

namespace Octopus.App.Fleet;

/// <summary>Hands the moving parts of the room from the surface that paints them to the view that moves them.</summary>
internal sealed class FleetAmbience
{
    public event Action? Changed;

    public IReadOnlyList<FleetRoomSprite> Sprites { get; private set; } = [];

    /// <summary>Raises <see cref="Changed"/> also when nothing moves: there is a new picture.</summary>
    public void Show(IReadOnlyList<FleetRoomSprite> sprites)
    {
        Sprites = sprites;
        Changed?.Invoke();
    }
}

/// <summary>What moves by itself in the room, laid over its picture. A new picture brings new parts; only this view is built again then.</summary>
internal sealed partial class AwFleetAmbientView : Component
{
    private IReadOnlyList<FleetRoomSprite> _shown = [];

    public FleetPulse? Pulse { get; set; }

    public FleetAmbience? Ambience { get; set; }

    protected override bool PropsEqual(Component other) =>
        ReferenceEquals(Pulse, ((AwFleetAmbientView)other).Pulse) && ReferenceEquals(Ambience, ((AwFleetAmbientView)other).Ambience);

    protected override void OnMount() => Ambience?.Changed += OnSprites;

    protected override void OnUnmount() => Ambience?.Changed -= OnSprites;

    private void OnSprites()
    {
        if (!ReferenceEquals(_shown, Ambience!.Sprites)) Invalidate();
    }

    protected override Node Build()
    {
        _shown = Ambience?.Sprites ?? [];
        return new Div
        {
            Attributes = { ["data-slot"] = "fleet-ambient", ["aria-hidden"] = "true" },
            Style = "position:absolute;left:0;top:0;width:0;height:0;pointer-events:none;",
            Children = [.. _shown.Select(PartOf)],
        };
    }

    private AwFleetPartView PartOf(FleetRoomSprite sprite)
    {
        var place = sprite.Place;
        var box = Rect.FromLTRB(
            (float)Math.Floor(place.X), (float)Math.Floor(place.Y), (float)Math.Ceiling(place.Right), (float)Math.Ceiling(place.Bottom));
        return new AwFleetPartView
        {
            Key = sprite.Part.Key,
            Pulse = Pulse,
            Motion = sprite.Part.Motion,
            Order = sprite.Part.Order,
            Ahead = sprite.Part.Ahead,
            Box = box,
            Version = sprite.Version.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Paint = context =>
            {
                var origin = context.ContentBox;
                context.DrawingContext.DrawImage(sprite.Sheet, sprite.Source, new Rect(
                    (float)(origin.Left + place.X - box.Left), (float)(origin.Top + place.Y - box.Top), (float)place.Width, (float)place.Height));
            },
        };
    }
}
