using System.Numerics;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;
using Octopus.Core.Fleet;

namespace Octopus.App.Fleet;

/// <summary>A picture of one asset that fills its box: on cards, in the panels and in the galleries.</summary>
internal sealed class AwFleetLookView : Component
{
    private int _version;
    private string _key = "";
    private bool _wasLively;

    public FleetAsset? Asset { get; set; }

    public FleetDeviceLook? Look { get; set; }

    /// <summary>Rooms only.</summary>
    public IReadOnlyDictionary<string, string>? Colors { get; set; }

    public FleetDrawState State { get; set; } = new(Dark: false);

    public float Width { get; set; } = 44;

    public float Height { get; set; } = 44;

    /// <summary>Set where the machine lives: its lights blink. Galleries stay still; a dozen small moving pictures distract.</summary>
    public FleetPulse? Pulse { get; set; }

    /// <summary>Pixels per device pixel, for pictures that are shown enlarged.</summary>
    public int Detail { get; set; } = 1;

    // Looks are changed in place, so what they said the last time has to be kept to notice it.
    private string LookKey => Asset?.IsRoom == true ? $"{State.Dark}|{FleetPainter.Signature(Colors)}" : FleetPainter.KeyOf(Look, State);

    private bool IsLively => Pulse is not null && FleetMotionPolicy.IsFull && Asset is { IsRoom: false };

    protected override bool PropsEqual(Component other)
    {
        var next = (AwFleetLookView)other;
        return ReferenceEquals(Asset, next.Asset) && ReferenceEquals(Pulse, next.Pulse)
            && (Width, Height, Detail) == (next.Width, next.Height, next.Detail) && _key == next.LookKey && _wasLively == next.IsLively;
    }

    protected override void AdoptProps(Component other)
    {
        var next = (AwFleetLookView)other;
        (Asset, Look, Colors, State) = (next.Asset, next.Look, next.Colors, next.State);
        (Width, Height, Pulse, Detail) = (next.Width, next.Height, next.Pulse, next.Detail);
        _version++;
    }

    protected override Node Build()
    {
        (_key, _wasLively) = (LookKey, IsLively);
        var picture = _wasLively ? FleetPainter.Device(Asset!, Look, State) : null;
        var hasFloating = picture?.Floating is null;
        var still = new DrawingSurface(context => Paint(context, hasFloating ? "" : "|base", new Rect(0, 0, Width, Height), dc =>
        {
            if (picture is null) Draw(dc, Asset!);
            else DrawFitted(dc, picture, () => picture.DrawBase(dc, hasFloating));
        }))
        {
            Width = Width,
            Height = Height,
            PaintVersion = _version,
            Style = FormattableString.Invariant($"display:block;flex-shrink:0;width:{Width:0.##}px;height:{Height:0.##}px;pointer-events:none;"),
        };
        if (picture is not { Parts.Count: > 0 })
        {
            return still;
        }

        var parts = new NodeList { still };
        var fit = Fit(picture.Min, picture.Max);
        // The first missing line knows best what the screen looks like, so its patch lies on top; so does what floats.
        foreach (var part in picture.Parts.OrderBy(static p => p.Motion == FleetMotion.Float).ThenByDescending(static p => p.Order))
        {
            var isFloating = part.Motion == FleetMotion.Float;
            // One more pixel on every side for the soft edge.
            var (min, max) = (Vector2.Transform(part.Min, fit) - Vector2.One, Vector2.Transform(part.Max, fit) + Vector2.One);
            var box = Rect.FromLTRB(
                MathF.Max(0, MathF.Floor(min.X)), MathF.Max(0, MathF.Floor(min.Y)), MathF.Min(MathF.Ceiling(Width), MathF.Ceiling(max.X)), MathF.Min(MathF.Ceiling(Height), MathF.Ceiling(max.Y)));
            if (box.Width <= 0 || box.Height <= 0) continue;
            parts.Add(new AwFleetPartView
            {
                Key = $"{part.Motion}{part.Order}",
                Pulse = Pulse,
                Motion = part.Motion,
                Order = part.Order,
                Box = box,
                LiftScale = fit.M22,
                Version = $"{_key}|{Detail}",
                Paint = context =>
                {
                    if (isFloating) Paint(context, "|floating", box, dc => DrawFitted(dc, picture, () => picture.DrawFloating(dc)));
                    else Paint(context, $"|{part.Motion}{part.Order}", box, dc => DrawFitted(dc, picture, () => picture.DrawBase(dc, hasFloating, (part.Motion, part.Order))));
                },
            });
        }

        return new Div
        {
            Style = FormattableString.Invariant($"position:relative;flex-shrink:0;width:{Width:0.##}px;height:{Height:0.##}px;pointer-events:none;"),
            Children = parts,
        };
    }

    /// <param name="section">The part of the picture's box that is shown here.</param>
    private void Paint(DrawingSurfacePaintContext context, string variant, Rect section, Action<DrawingContext> draw)
    {
        if (Asset is not { } asset)
        {
            return;
        }

        var scale = context.Scale * Detail;
        var size = new PixelSize((int)MathF.Ceiling(section.Width * scale), (int)MathF.Ceiling(section.Height * scale));
        var sprite = FleetPainter.Sprite(asset, _key + variant, size, dc =>
        {
            dc.Transform(Matrix3x2.CreateTranslation(-section.Left, -section.Top) * Matrix3x2.CreateScale(scale));
            draw(dc);
        });
        var box = context.ContentBox;
        var source = new Rect(0, 0, section.Width * scale, section.Height * scale);
        context.DrawingContext.DrawImage(sprite, source, new Rect(box.Left, box.Top, section.Width, section.Height));
    }

    private void DrawFitted(DrawingContext dc, FleetPicture picture, Action draw)
    {
        dc.Transform(Fit(picture.Min, picture.Max));
        draw();
    }

    private void Draw(DrawingContext dc, FleetAsset asset)
    {
        if (asset.IsRoom)
        {
            var room = FleetPainter.Room(asset, Colors, State.Dark);
            dc.FillRect(new Rect(0, 0, Width, Height), FleetPainter.ToColor(FleetRgba.Parse(asset.Outside!.For(State.Dark))));
            dc.Transform(Fit(room.Floor.Min, room.Floor.Max, float.MaxValue));
            room.Floor.Draw(dc);
            foreach (var (_, prop) in room.Props) prop.Draw(dc);
            return;
        }

        var picture = FleetPainter.Device(asset, Look, State);
        DrawFitted(dc, picture, () => picture.Draw(dc));
    }

    private Matrix3x2 Fit(Vector2 min, Vector2 max, float maxScale = 1.6f)
    {
        var size = Vector2.Max(max - min, Vector2.One);
        var scale = Math.Min(maxScale, Math.Min(Width / size.X, Height / size.Y));
        return Matrix3x2.CreateTranslation(-(min + max) / 2) * Matrix3x2.CreateScale(scale) * Matrix3x2.CreateTranslation(Width / 2, Height / 2);
    }
}
