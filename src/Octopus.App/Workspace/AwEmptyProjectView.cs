using System.Globalization;
using AwA.Arc;
using AwA.Bloub;
using AwAUI.Svg;
using AwAUI.UI;
using Octopus.App.Bots;
using Octopus.App.Localization;
using Octopus.App.Sidebar;
using ArcButton = AwA.Arc.Button;

namespace Octopus.App.Workspace;

/// <summary>
/// Empty project landing view shown inside <see cref="AwWorkspaceView"/> when the active project has no open tabs.
/// 1:1 AwAUI counterpart of <c>EmptyProjectView</c>.
/// </summary>
public sealed class AwEmptyProjectView : Component
{
    public Action? OnNewTerminal { get; set; }

    public Action? OnNewAgent { get; set; }

    /// <summary>Invoked with viewport anchor coordinates (left, bottom) so the caller can open the launcher menu right beside the tile.</summary>
    public Action<double, double>? OnNewAgentAnchored { get; set; }

    public Action? OnOpenFile { get; set; }

    public Action? OnStarOnGitHub { get; set; }

    internal UIClock? ClockOverride { get; set; }

    protected override Node Build()
    {
        var tiles = new NodeList
        {
            BuildTile(ArcIcons.Terminal, AppLangResources.Get(AppLangResourceKind.NewTerminal), OnNewTerminal, "empty-new-terminal"),
            BuildAgentTile(),
        };
        if (OnOpenFile is not null)
        {
            tiles.Add(BuildTile(ArcIcons.FileText, AppLangResources.Get(AppLangResourceKind.OpenFile), OnOpenFile, "empty-open-file"));
        }

        var root = new Div
        {
            Style = "display:flex;flex-direction:column;align-items:center;justify-content:center;width:100%;height:100%;padding:24px;gap:12px;",
            Children =
            [
                new AwEmptyProjectMascot { ClockOverride = ClockOverride },
                new Text(AppLangResources.Get(AppLangResourceKind.EmptyProjectTitle))
                {
                    Style = "font-size:var(--arc-type-lg);font-weight:600;color:var(--arc-foreground);margin-top:2px;",
                },
                new Text(AppLangResources.Get(AppLangResourceKind.EmptyProjectBody))
                {
                    Style = "font-size:var(--arc-type-sm);color:var(--arc-text-secondary);max-width:380px;",
                },
                new Div
                {
                    Style = "display:flex;flex-direction:row;gap:10px;margin-top:12px;",
                    Children = tiles,
                },
                ..BuildFooterActions(),
            ],
        };
        root.Attributes["data-slot"] = "empty-project-view";
        return root;
    }

    private Node[] BuildFooterActions()
    {
        if (OnStarOnGitHub is null)
        {
            return [];
        }

        return
        [
            new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => OnStarOnGitHub?.Invoke(),
                Rest = new AttributeDictionary { ["data-action"] = "empty-star-github", ["style"] = "margin-top:8px;" },
                Children =
                [
                    new Div
                    {
                        Style = "display:inline-flex;flex-direction:row;align-items:center;gap:6px;",
                        Children =
                        [
                            new Svg(ArcIcons.Star) { Style = "width:13px;height:13px;" },
                            new Text(AppLangResources.Get(AppLangResourceKind.StarOnGitHub)) { Style = "font-size:12px;" },
                        ],
                    },
                ],
            },
        ];
    }

    private ArcButton BuildAgentTile() =>
        BuildTile(
            AwSidebarStyles.BotIcon,
            AppLangResources.Get(AppLangResourceKind.NewAgent),
            onClick: null,
            "empty-new-agent",
            e =>
            {
                if (OnNewAgentAnchored is not null && e.CurrentTarget is { } el)
                {
                    var rect = el.GetBoundingRect();
                    if (rect.Width > 0 && rect.Height > 0)
                    {
                        OnNewAgentAnchored(rect.Left, rect.Bottom + 6.0);
                        return;
                    }
                }

                OnNewAgent?.Invoke();
            });

    private static ArcButton BuildTile(
        SvgDocument icon,
        string label,
        Action? onClick,
        string slot,
        Action<PointerEvent>? onPointerClick = null) =>
        new()
        {
            Variant = ButtonVariant.Secondary,
            Size = ControlSize.Large,
            OnClick = e =>
            {
                if (onPointerClick is not null)
                {
                    onPointerClick(e);
                }
                else
                {
                    onClick?.Invoke();
                }
            },
            Rest = new AttributeDictionary { ["data-action"] = slot },
            Children =
            [
                new Div
                {
                    Style = "display:flex;flex-direction:column;align-items:center;justify-content:center;gap:8px;width:120px;height:84px;padding:8px;",
                    Children =
                    [
                        new Svg(icon) { Style = "width:22px;height:22px;" },
                        new Text(label) { Style = "font-size:12px;" },
                    ],
                },
            ],
        };

    protected override bool PropsEqual(Component other) =>
        other is AwEmptyProjectView o
        && (OnOpenFile is not null) == (o.OnOpenFile is not null)
        && (OnStarOnGitHub is not null) == (o.OnStarOnGitHub is not null)
        && ReferenceEquals(ClockOverride, o.ClockOverride);

    protected override void AdoptProps(Component other)
    {
        var o = (AwEmptyProjectView)other;
        OnNewTerminal = o.OnNewTerminal;
        OnNewAgent = o.OnNewAgent;
        OnNewAgentAnchored = o.OnNewAgentAnchored;
        OnOpenFile = o.OnOpenFile;
        OnStarOnGitHub = o.OnStarOnGitHub;
        ClockOverride = o.ClockOverride;
    }
}

/// <summary>
/// Plush <c>AwA.Bloub</c> Octopus mascot for <see cref="AwEmptyProjectView"/> that smoothly cycles through resting
/// expressions on the UI clock so only the mascot invalidates on each transition.
/// </summary>
internal sealed class AwEmptyProjectMascot : Component
{
    internal const float MascotSize = 104f;
    internal static readonly TimeSpan AutoExpressionInterval = TimeSpan.FromSeconds(4.2);

    internal static readonly BloubExpressionId[] AutoExpressions =
    [
        BloubExpressionId.Natural,
        BloubExpressionId.Smile,
        BloubExpressionId.Curious,
        BloubExpressionId.Surprise,
        BloubExpressionId.Focus,
        BloubExpressionId.Unsure,
        BloubExpressionId.Drowsy,
        BloubExpressionId.Firm,
        BloubExpressionId.Concern,
    ];

    private static readonly MaterialValue PlushInteractiveMaterial = BloubMaterials.Plush(brush: true);
    private static readonly MaterialValue PlushStaticMaterial = BloubMaterials.Plush(brush: false);

    private BloubBot? _bloubBot;
    private IDisposable? _expressionTimer;
    private int _expressionIndex;
    private int _gestureIndex;
    private ArcAppearance _appearance = ArcThemeManager.Current.Appearance;
    private ArcMotionLevel _motion = ArcThemeManager.MotionLevel;

    internal UIClock? ClockOverride { get; set; }

    protected override void OnMount()
    {
        _appearance = ArcThemeManager.Current.Appearance;
        _motion = ArcThemeManager.MotionLevel;
        ArcThemeManager.Changed += OnThemeChanged;
        SyncAutoExpressionTimer();
    }

    protected override void OnUnmount()
    {
        ArcThemeManager.Changed -= OnThemeChanged;
        StopAutoExpressionTimer();
        _bloubBot = null;
    }

    private void OnThemeChanged(ArcThemeState state)
    {
        var nextMotion = ArcThemeManager.MotionLevel;
        if (state.Appearance == _appearance && nextMotion == _motion)
        {
            return;
        }

        _appearance = state.Appearance;
        _motion = nextMotion;
        SyncAutoExpressionTimer();
        Invalidate();
    }

    protected override bool PropsEqual(Component other) =>
        other is AwEmptyProjectMascot o && ReferenceEquals(ClockOverride, o.ClockOverride);

    protected override void AdoptProps(Component other)
    {
        var o = (AwEmptyProjectMascot)other;
        ClockOverride = o.ClockOverride;
    }

    protected override Node Build()
    {
        UseEffect(() =>
        {
            SyncAutoExpressionTimer();
            return null;
        }, _motion, ClockOverride);

        var allowMotion = _motion != ArcMotionLevel.Off;
        var expression = AutoExpressions[_expressionIndex];
        var theme = _appearance == ArcAppearance.Dark ? BloubTheme.Dark : BloubTheme.Light;

        var bloub = new BloubBot
        {
            Shape = BloubShapeId.Octopus,
            Material = allowMotion ? PlushInteractiveMaterial : PlushStaticMaterial,
            Color = BloubColorId.Orange,
            Expression = expression,
            View = BloubView.Auto,
            State = BloubStateId.Idle,
            Theme = theme,
            Size = MascotSize,
            Follow = allowMotion,
            Paused = !allowMotion,
            OnClick = allowMotion ? HandleClick : null,
        };
        _bloubBot ??= bloub;

        var host = new Div
        {
            Style = string.Create(
                CultureInfo.InvariantCulture,
                $"display:inline-flex;align-items:center;justify-content:center;width:{MascotSize:0.##}px;height:{MascotSize:0.##}px;flex-shrink:0;"),
            Children = [bloub],
        };
        host.Attributes["data-slot"] = "empty-project-mascot";
        host.Attributes["data-shape"] = "octopus";
        host.Attributes["data-material"] = "plush";
        host.Attributes["data-expression"] = expression.ToString().ToLowerInvariant();
        return host;
    }

    private void HandleClick(PointerEvent _)
    {
        if (_motion == ArcMotionLevel.Off)
        {
            return;
        }

        _bloubBot?.Play(BotBloubMapper.NextGesture(_gestureIndex++));
    }

    private void SyncAutoExpressionTimer()
    {
        if (!IsMounted || _motion == ArcMotionLevel.Off)
        {
            StopAutoExpressionTimer();
            return;
        }

        if (_expressionTimer is not null)
        {
            return;
        }

        var clock = ClockOverride ?? Root?.Clock;
        if (clock is null)
        {
            return;
        }

        _expressionTimer = clock.Schedule(AutoExpressionInterval, OnAutoExpressionTick);
    }

    private void OnAutoExpressionTick()
    {
        _expressionTimer = null;
        if (!IsMounted || _motion == ArcMotionLevel.Off)
        {
            return;
        }

        _expressionIndex = (_expressionIndex + 1) % AutoExpressions.Length;
        Invalidate();
        SyncAutoExpressionTimer();
    }

    private void StopAutoExpressionTimer()
    {
        _expressionTimer?.Dispose();
        _expressionTimer = null;
    }
}
