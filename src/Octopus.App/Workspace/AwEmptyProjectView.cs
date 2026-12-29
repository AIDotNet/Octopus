using System.Globalization;
using AwA.Arc;
using AwA.Bloub;
using AwAUI.Svg;
using AwAUI.UI;
using Octopus.App.Bots;
using Octopus.App.Localization;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using ArcButton = AwA.Arc.Button;

namespace Octopus.App.Workspace;

/// <summary>
/// Empty project landing view shown inside <see cref="AwWorkspaceView"/> when the active project has no open tabs.
/// </summary>
public sealed class AwEmptyProjectView : Component
{
    public Action? OnNewTerminal { get; set; }

    public Action? OnNewAgent { get; set; }

    /// <summary>Invoked with viewport anchor coordinates (left, bottom) so the caller can open the launcher menu right beside the button.</summary>
    public Action<double, double>? OnNewAgentAnchored { get; set; }

    public Action? OnOpenFile { get; set; }

    public Action? OnStarOnGitHub { get; set; }

    internal UIClock? ClockOverride { get; set; }

    protected override void OnMount() => AwShellStyles.EnsureRegistered();

    protected override Node Build()
    {
        var actions = new NodeList
        {
            BuildAction(ArcIcons.Terminal, AppLangResourceKind.NewTerminal, "empty-new-terminal", _ => OnNewTerminal?.Invoke()),
            BuildAction(AwSidebarStyles.BotIcon, AppLangResourceKind.NewAgent, "empty-new-agent", OpenAgentLauncher, ButtonVariant.Primary),
        };
        if (OnOpenFile is not null)
        {
            actions.Add(BuildAction(ArcIcons.FileText, AppLangResourceKind.OpenFile, "empty-open-file", _ => OnOpenFile?.Invoke()));
        }

        var content = new Div
        {
            Class = "octopus-empty-project-content",
            Children =
            [
                new AwEmptyProjectMascot { ClockOverride = ClockOverride },
                new Text(AppLangResources.Get(AppLangResourceKind.EmptyProjectTitle)) { Class = "octopus-empty-project-title" },
                new Div { Class = "octopus-empty-project-actions", Children = actions },
            ],
        };
        if (OnStarOnGitHub is not null)
        {
            content.Children.Add(BuildAction(ArcIcons.Star, AppLangResourceKind.StarOnGitHub, "empty-star-github",
                _ => OnStarOnGitHub?.Invoke(), ButtonVariant.Text));
        }

        return new Div
        {
            Class = "octopus-empty-project",
            Attributes = { ["data-slot"] = "empty-project-view" },
            Children = [content],
        };
    }

    private void OpenAgentLauncher(PointerEvent e)
    {
        if (OnNewAgentAnchored is not null && e.CurrentTarget?.GetBoundingRect() is { Width: > 0, Height: > 0 } rect)
        {
            OnNewAgentAnchored(rect.Left, rect.Bottom + 6.0);
            return;
        }

        OnNewAgent?.Invoke();
    }

    private static ArcButton BuildAction(
        SvgDocument icon,
        AppLangResourceKind label,
        string action,
        Action<PointerEvent> onClick,
        ButtonVariant variant = ButtonVariant.Secondary) =>
        new()
        {
            Variant = variant,
            Size = variant == ButtonVariant.Text ? ControlSize.Small : ControlSize.Medium,
            OnClick = onClick,
            Rest = new AttributeDictionary { ["data-action"] = action },
            Children =
            [
                new Svg(icon),
                new Text(AppLangResources.Get(label)),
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
