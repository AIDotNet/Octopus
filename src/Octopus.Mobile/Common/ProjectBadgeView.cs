using System.ComponentModel;
using AwAUI.UI;
using Component = AwAUI.UI.Component;
using Octopus.App.Common.Icons;
using Octopus.Core.Bots;
using Octopus.Mobile.Common.Ui;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Common;

/// <summary>A project's mark: its picture, pixel icon or line icon on its color, else its first letter.</summary>
public sealed partial class ProjectBadgeView : Component
{
    private static readonly AwAUI.Color White = AwAUI.Color.FromRgb(255, 255, 255);
    private RemoteProject? _watched;

    public RemoteProject? Project { get; set; }
    public double BadgeSize { get; set; } = 38;
    public double BadgeCornerRadius { get; set; } = 10;
    public double IconSize { get; set; } = 18;
    public double PixelSize { get; set; } = 22;
    public double InitialFontSize { get; set; } = 15;
    public string? Style { get; set; }

    protected override void OnMount()
    {
        base.OnMount();
        Watch(Project);
    }

    protected override void OnUnmount()
    {
        Watch(null);
        base.OnUnmount();
    }

    protected override Node Build()
    {
        if (IsMounted) Watch(Project);
        var isBloub = Project is { ImageBitmap: null } && BotAvatarSpec.IsBloubIcon(Project.Icon);
        var fill = Project is null || isBloub ? UiBrush.Transparent : MobileProjectIcons.BrushOf(Project);
        return new Div { Children = Project is null ? [] : [Mark(Project)] }.With(
            "project-badge",
            null,
            null,
            FormattableString.Invariant($"width: {BadgeSize}px; height: {BadgeSize}px; border-radius: {BadgeCornerRadius}px; background: {fill.Css};")
            + Style);
    }

    private Node Mark(RemoteProject project)
    {
        if (project.ImageBitmap is { } bitmap)
        {
            return new Image { Source = ImageSource.FromBitmap(bitmap), Alt = "", Class = "project-badge-image" };
        }
        if (BotAvatarSpec.IsBloubIcon(project.Icon))
        {
            return new BotAvatarView
            {
                BotId = "project-" + project.Id,
                Name = project.Name,
                Color = project.Color,
                Icon = project.Icon,
                Size = (float)BadgeSize,
                CornerRadius = (float)BadgeCornerRadius,
            };
        }
        if (MobileProjectIcons.ParsePixel(project.Icon) is { } pixel)
        {
            return new PixelIconView { Icon = pixel, Size = PixelSize, Foreground = White };
        }
        if (MobileProjectIcons.ParseLucide(project.Icon) is { } icon)
        {
            return new Glyph { Icon = icon, Size = IconSize };
        }
        return new Text(MobileProjectIcons.InitialOf(project.Name))
        {
            Class = "t project-badge-initial",
            Style = FormattableString.Invariant($"font-size: {InitialFontSize}px;"),
        };
    }

    private void Watch(RemoteProject? project)
    {
        if (ReferenceEquals(_watched, project)) return;
        _watched?.PropertyChanged -= OnProjectChanged;
        _watched = project;
        _watched?.PropertyChanged += OnProjectChanged;
    }

    private void OnProjectChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(RemoteProject.ImageBitmap) or nameof(RemoteProject.ImageKey)
            or nameof(RemoteProject.Icon) or nameof(RemoteProject.Color)))
        {
            return;
        }
        UiDispatcher.Run(() =>
        {
            if (IsMounted) Invalidate();
        });
    }
}

/// <summary>A group of projects: the marks of its first four on the group's color, and a dot for what is going on.</summary>
public sealed partial class ProjectGroup2x2View : Component
{
    private static readonly UiColor DefaultColor = UiColor.FromRgb(0x5B, 0x5B, 0xD6);

    public string? GroupColor { get; set; }
    public IReadOnlyList<RemoteProject>? Members { get; set; }
    public bool HasWaiting { get; set; }
    public bool HasError { get; set; }
    public bool HasWorking { get; set; }

    protected override Node Build()
    {
        var color = UiColor.TryParse(GroupColor, out var parsed) ? parsed : DefaultColor;
        var slots = new NodeList();
        for (var i = 0; i < 4; i++)
        {
            if (Members is not { } members || i >= members.Count)
            {
                slots.Add(new Div { Class = "project-group-slot" });
                continue;
            }
            var project = members[i];
            slots.Add(project.ImageBitmap is { } bitmap
                ? new Image { Source = ImageSource.FromBitmap(bitmap), Alt = "", Class = "project-group-slot" }
                : BotAvatarSpec.IsBloubIcon(project.Icon)
                    ? new Div
                    {
                        Class = "project-group-slot",
                        Style = "background: transparent;",
                        Children =
                        [
                            new BotAvatarView
                            {
                                Key = $"proj-group-bloub-{i}-{project.Id}",
                                BotId = "project-" + project.Id,
                                Name = project.Name,
                                Color = project.Color,
                                Icon = project.Icon,
                                Size = 14f,
                                CornerRadius = 3f,
                            },
                        ],
                    }
                    : new Div
                    {
                        Class = "project-group-slot",
                        Style = $"background: {MobileProjectIcons.BrushOf(project).Css};",
                        Children = [KitParts.Label(MobileProjectIcons.InitialOf(project.Name), "")],
                    });
        }
        var parts = new NodeList
        {
            new Div
            {
                Class = "project-group-frame",
                Style = $"background: {color.WithAlpha(62)}; border-color: {color.WithAlpha(96)};",
                Children = slots,
            },
        };
        var state = HasWaiting ? "waiting" : HasError ? "error" : HasWorking ? "working" : null;
        if (state is not null) parts.Add(new Div { Class = "project-group-dot " + state });
        return new Div { Class = "project-group", Children = parts };
    }
}
