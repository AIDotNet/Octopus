using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Bots;

/// <summary>
/// Bot Space page with <see cref="Segmented"/> navigation across Home/Soul, Channels, Schedules, and Settings.
/// </summary>
public sealed class BotDetailPage : Component
{
    private string _activeTab = "home";

    public required RemoteBot Bot { get; set; }
    public BotDetailTab InitialTab { get; set; } = BotDetailTab.Home;
    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    protected override void OnMount()
    {
        _activeTab = InitialTab switch
        {
            BotDetailTab.Channels => "channels",
            BotDetailTab.Settings => "settings",
            BotDetailTab.Sessions => "sessions",
            _ => "home",
        };
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
    }

    protected override void OnUnmount()
    {
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
    }

    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }

    protected override Node Build()
    {
        var body = _activeTab switch
        {
            "channels" => BuildChannelsView(),
            "settings" => BuildSettingsView(),
            "sessions" => BuildSessionsView(),
            _ => BuildHomeView(),
        };

        return new Page
        {
            Title = Bot.Name,
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = Bot.Name,
                Subtitle = $"{Bot.Host.Name} · {Bot.AgentId}",
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
                Trailing = new IconButton
                {
                    Icon = ArcIcons.CalendarDays,
                    Variant = IconButtonVariant.Plain,
                    AriaLabel = MobileLangResources.Get(MobileLangResourceKind.BotCalendarTitle),
                    OnClick = _ => Navigator?.ShowBotCalendar(Bot),
                },
            },
            Children =
            [
                new Div
                {
                    Class = "mob-body",
                    Children =
                    [
                        new Segmented
                        {
                            Value = _activeTab,
                            ValueChanged = v =>
                            {
                                _activeTab = v;
                                if (IsMounted) Invalidate();
                            },
                            FullWidth = true,
                            Items =
                            [
                                new SegmentedItem("home", "Space"),
                                new SegmentedItem("sessions", "Chats"),
                                new SegmentedItem("channels", "Channels"),
                                new SegmentedItem("settings", MobileLangResources.Get(MobileLangResourceKind.SettingsTitle)),
                            ],
                        },
                        body,
                    ],
                },
            ],
        };
    }

    private Node BuildHomeView() =>
        new Div
        {
            Class = "mob-card",
            Children =
            [
                new Div
                {
                    Class = "mob-row",
                    Children =
                    [
                        MobileAssets.BuildAgentBadge(Bot.AgentId, Bot.Name, Bot.Color, 36),
                        new Div
                        {
                            Class = "mob-col",
                            Children =
                            [
                                new Text(Bot.Name) { Class = "mob-card-title" },
                                new Text(Bot.RoleSummary) { Class = "mob-card-muted" },
                            ],
                        },
                    ],
                },
                MobileMarkdownRenderer.Build(string.IsNullOrWhiteSpace(Bot.SoulMarkdown) ? Bot.RoleSummary : Bot.SoulMarkdown),
            ],
        };

    private Node BuildSessionsView()
    {
        if (Bot.Sessions.Count == 0)
        {
            return new Div
            {
                Class = "mob-card",
                Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.ConversationEmpty)) { Class = "mob-card-muted" }],
            };
        }

        var rows = new List<Node>();
        foreach (var session in Bot.Sessions)
        {
            var captured = session;
            rows.Add(new ListItem
            {
                Title = captured.Title,
                Description = captured.Summary,
                ShowChevron = true,
                OnClick = _ => Navigator?.ShowSession(captured),
            });
        }
        return new ListGroup { Inset = true, Children = [.. rows] };
    }

    private Node BuildChannelsView()
    {
        if (Bot.Channels.Count == 0)
        {
            return new Div
            {
                Class = "mob-card",
                Children = [new Text("No channel connectors bound.") { Class = "mob-card-muted" }],
            };
        }

        var rows = new List<Node>();
        foreach (var channel in Bot.Channels)
        {
            rows.Add(new ListCell
            {
                Title = channel.ChannelName,
                Subtitle = channel.AppId,
                Value = channel.Status,
                Icon = ArcIcons.Link2,
            });
        }
        return new ListGroup { Header = "Channels", Inset = true, Children = [.. rows] };
    }

    private Node BuildSettingsView() =>
        new Div
        {
            Class = "mob-card",
            Children =
            [
                new Text($"Agent: {Bot.AgentId} · Host: {Bot.Host.Name}") { Class = "mob-card-muted" },
                new MobileButton
                {
                    Label = MobileLangResources.Get(MobileLangResourceKind.BotCalendarTitle),
                    Icon = ArcIcons.Clock,
                    Variant = MobileButtonVariant.Tinted,
                    FullWidth = true,
                    Class = "mob-btn-stretch",
                    OnClick = _ => Navigator?.ShowBotCalendar(Bot),
                },
            ],
        };
}
