using AwA.Arc;
using AwAUI.Svg;
using AwAUI.UI;
using Octopus.Mobile.Localization;
using Button = AwAUI.UI.Button;

namespace Octopus.Mobile.Common.Ui;

/// <summary>A note inside a page: an icon in the color of its tone, a title, a text, and content below.</summary>
public sealed partial class MAlert : Component
{
    public AlertTone Tone { get; set; } = AlertTone.Info;
    public string? Title { get; set; }
    public string? Text { get; set; }
    public bool IsOpen { get; set; } = true;
    public bool IsDismissible { get; set; }
    public Action? OnDismiss { get; set; }
    public string? Style { get; set; }
    public string? Name { get; set; }
    public NodeList? Children { get; set; }

    protected override Node Build()
    {
        if (!IsOpen) return new Fragment();
        var body = new NodeList();
        if (!string.IsNullOrEmpty(Title)) body.Add(new Text(Title) { Class = "m-alert-title" });
        if (!string.IsNullOrEmpty(Text)) body.Add(new Text(Text) { Class = "m-alert-text" });
        if (Children is { Count: > 0 }) body.Add(new Div { Class = "m-alert-content", Children = Children });
        var icon = Tone switch
        {
            AlertTone.Success => ArcIcons.CircleCheck,
            AlertTone.Warning => ArcIcons.TriangleAlert,
            AlertTone.Danger => ArcIcons.CircleAlert,
            _ => ArcIcons.Info,
        };
        var parts = new NodeList
        {
            KitParts.Icon(icon, "m-alert-icon"),
            new Div { Class = "m-alert-body", Children = body },
        };
        if (IsDismissible)
        {
            parts.Add(new Button
            {
                AriaLabel = MobileLangResources.Get(MobileLangResourceKind.Cancel),
                OnPointerDown = KitParts.PreserveFocusOnPointerDown,
                OnClick = _ => OnDismiss?.Invoke(),
                Children = [KitParts.Icon(ArcIcons.X, "glyph")],
            }.With("tap m-alert-close"));
        }
        return new Div { Role = Role.Alert, Children = parts }
            .With("m-alert " + Tone.ToString().ToLowerInvariant(), null, Name, Style);
    }
}

/// <summary>A small pill that names a state.</summary>
public sealed partial class MBadge : Component
{
    public string? Text { get; set; }
    public BadgeVariant Variant { get; set; } = BadgeVariant.Default;
    public bool IsSmall { get; set; }
    public string? Style { get; set; }
    public string? Name { get; set; }

    protected override Node Build() => new Div { Children = [KitParts.Label(Text ?? "", "")] }
        .With("m-badge " + Variant.ToString().ToLowerInvariant(), IsSmall ? "small" : null, Name, Style);
}

/// <summary>What a page shows when there is nothing to list, and what can be done about it.</summary>
public sealed partial class MEmptyState : Component
{
    public SvgDocument? Icon { get; set; }
    public string? Title { get; set; }
    public string? Description { get; set; }
    public string? Style { get; set; }
    public string? Name { get; set; }

    /// <summary>The action below the text, if any.</summary>
    public NodeList? Children { get; set; }

    protected override Node Build()
    {
        var parts = new NodeList();
        if (Icon is not null) parts.Add(new Div { Class = "m-empty-icon", Children = [KitParts.Icon(Icon, "glyph")] });
        if (!string.IsNullOrEmpty(Title)) parts.Add(new Text(Title) { Class = "m-empty-title" });
        if (!string.IsNullOrEmpty(Description)) parts.Add(new Text(Description) { Class = "m-empty-text" });
        if (Children is { Count: > 0 }) parts.Add(new Div { Class = "m-empty-action", Children = Children });
        return new Div { Children = parts }.With("m-empty", null, Name, Style);
    }
}

/// <summary>Copies a text and says so on itself for a moment.</summary>
public sealed partial class MCopyButton : Component
{
    private static readonly TimeSpan CopiedDuration = TimeSpan.FromMilliseconds(1900);
    private IDisposable? _reset;
    private bool _copied;

    public string? Value { get; set; }
    public string? Label { get; set; }
    public string? CopiedLabel { get; set; }
    public string? Style { get; set; }
    public string? Name { get; set; }

    protected override void OnUnmount()
    {
        _reset?.Dispose();
        _reset = null;
        base.OnUnmount();
    }

    protected override Node Build() => new Button
    {
        AriaLabel = Label,
        OnPointerDown = KitParts.PreserveFocusOnPointerDown,
        OnClick = _ => CopyAsync().SafeFireAndForget("CLIPBOARD"),
        Children =
        [
            new Div
            {
                Class = "h m-copy-row",
                Children =
                [
                    KitParts.Icon(_copied ? ArcIcons.Check : ArcIcons.Copy, _copied ? "glyph done" : "glyph"),
                    KitParts.Label((_copied ? CopiedLabel : null) ?? Label ?? "", ""),
                ],
            },
        ],
    }.With("tap m-copy", null, Name, Style);

    private async Task CopyAsync()
    {
        if (string.IsNullOrEmpty(Value) || !await this.CopyTextAsync(Value) || !IsMounted) return;
        _copied = true;
        _reset?.Dispose();
        _reset = UiTimer.RunOnce(() =>
        {
            _copied = false;
            if (IsMounted) Invalidate();
        }, CopiedDuration);
        Invalidate();
    }
}

/// <summary>Pulsing lines in the place of text that is on its way.</summary>
public sealed partial class MSkeleton : Component
{
    public int Lines { get; set; } = 3;
    public bool IsActive { get; set; } = true;
    public string? Name { get; set; }

    protected override Node Build()
    {
        var count = Math.Clamp(Lines, 1, 6);
        var lines = new NodeList();
        for (var i = 0; i < count; i++)
        {
            var width = i == count - 1 ? 72 : i == 0 ? 48 : 100;
            lines.Add(new Div
            {
                Class = i == 0 ? "m-bone first" : "m-bone",
                Style = FormattableString.Invariant($"width: {width}%; animation-delay: {i * 0.12:0.##}s;"),
            });
        }
        return new Div { Children = lines }.With(IsActive ? "m-bones" : "m-bones still", null, Name);
    }
}

/// <summary>A thin progress bar; <see cref="Value"/> goes from 0 to 100.</summary>
public sealed partial class Meter : Component
{
    public double Value { get; set; }
    public string? Class { get; set; }
    public string? Style { get; set; }
    public string? Name { get; set; }

    protected override Node Build()
    {
        var value = double.IsNaN(Value) ? 0 : Math.Clamp(Value, 0, 100);
        return new Div
        {
            Role = Role.ProgressBar,
            Children = [new Div { Class = "m-meter-fill", Style = FormattableString.Invariant($"width: {value:0.##}%;") }],
        }.With("m-meter", Class, Name, Style);
    }
}

/// <summary>How much of an allowance is used up: the number, the bar, and both parts named below.</summary>
public sealed partial class MUsageMeter : Component
{
    public string? Label { get; set; }

    /// <summary>The part used, 0 to 100.</summary>
    public double Percent { get; set; }

    /// <summary>From this share on the badge warns.</summary>
    public double WarnAt { get; set; } = 85;

    protected override Node Build()
    {
        var used = Math.Clamp(Math.Round(Percent), 0, 100);
        var free = 100 - used;
        var near = used >= WarnAt;
        var badge = near
            ? MobileLangResources.Get(MobileLangResourceKind.UsageMeterNearBadge)
            : MobileLangResources.Format(MobileLangResourceKind.UsageMeterFreeBadge, FormattableString.Invariant($"{free} %"));
        return new Div
        {
            Class = near ? "m-usage near" : "m-usage",
            Children =
            [
                new Div
                {
                    Class = "m-usage-top",
                    Children =
                    [
                        new Text(Label ?? "") { Class = "m-usage-title" },
                        new Div { Class = "m-usage-badge", Children = [KitParts.Label(badge, "")] },
                    ],
                },
                new Div
                {
                    Class = "m-usage-amount",
                    Children =
                    [
                        KitParts.Label(FormattableString.Invariant($"{used}"), "m-usage-number"),
                        KitParts.Label(MobileLangResources.Format(MobileLangResourceKind.UsageMeterCaption, "%", "100 %"), "m-usage-caption"),
                    ],
                },
                new Div
                {
                    Class = "m-usage-bar",
                    Children = [new Div { Class = "m-usage-fill", Style = FormattableString.Invariant($"width: {used}%;") }],
                },
                new Div
                {
                    Class = "m-usage-legend",
                    Children = [Part(Label ?? "", used, "used"), Part(MobileLangResources.Get(MobileLangResourceKind.UsageMeterFree), free, "free")],
                },
            ],
        };
    }

    private static Div Part(string label, double value, string kind) => new()
    {
        Class = "m-usage-part",
        Children =
        [
            new Div
            {
                Class = "m-usage-key",
                Children = [new Div { Class = "m-usage-dot " + kind }, KitParts.Label(label, "trim")],
            },
            new Div
            {
                Class = "m-usage-value",
                Children = [KitParts.Label(FormattableString.Invariant($"{value}"), "m-usage-count"), KitParts.Label("%", "")],
            },
        ],
    };
}
