using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Bots;

/// <summary>Bot Calendar &amp; scheduled task agenda page with inline enable/disable switches.</summary>
public sealed class BotCalendarPage : Component
{
    public RemoteBot? ScopeBot { get; set; }
    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    protected override void OnMount()
    {
        Workspace?.Changed += OnChanged;
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
    }

    protected override void OnUnmount()
    {
        Workspace?.Changed -= OnChanged;
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
    }

    private void OnChanged() { if (IsMounted) Invalidate(); }
    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }

    protected override Node Build()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        var entries = (ScopeBot is not null
            ? ScopeBot.Schedules.AsEnumerable()
            : workspace.Hosts.SelectMany(static h => h.Bots).SelectMany(static b => b.Schedules))
            .OrderBy(static s => s.NextRunAt)
            .ToList();

        Node content;
        if (entries.Count == 0)
        {
            content = new Div
            {
                Class = "mob-card",
                Children = [new Text("No scheduled bot tasks.") { Class = "mob-card-muted" }],
            };
        }
        else
        {
            var rows = new List<Node>();
            foreach (var entry in entries)
            {
                var captured = entry;
                rows.Add(new ListCell
                {
                    Title = captured.Title,
                    Subtitle = $"{captured.BotName} · {captured.CronSummary}",
                    Trailing = new Switch
                    {
                        Checked = captured.IsEnabled,
                        CheckedChanged = enabled => _ = workspace.ToggleScheduleAsync(captured, enabled),
                    },
                });
            }
            content = new ListGroup { Inset = true, Children = [.. rows] };
        }

        return new Page
        {
            Title = MobileLangResources.Get(MobileLangResourceKind.BotCalendarTitle),
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.BotCalendarTitle),
                Subtitle = ScopeBot?.Name,
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
            },
            Children = [new Div { Class = "mob-body", Children = [content] }],
        };
    }
}
