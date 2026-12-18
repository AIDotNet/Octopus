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
using MobileTextArea = AwA.Arc.Mobile.TextArea;

namespace Octopus.Mobile.Hosts;

/// <summary>
/// Single host overview showing projects, active sessions, and a bottom <see cref="Sheet"/> to start new sessions.
/// </summary>
public sealed class HostPage : Component
{
    private bool _newSessionOpen;
    private string _sessionKind = "agent";
    private string _prompt = string.Empty;

    public required RemoteHost Host { get; set; }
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
        var children = new List<Node>();

        if (Host.Projects.Count == 0)
        {
            children.Add(new Div
            {
                Class = "mob-card",
                Children =
                [
                    new Text(MobileLangResources.Get(MobileLangResourceKind.HostEmpty)) { Class = "mob-card-muted" },
                ],
            });
        }
        else
        {
            var projRows = new List<Node>();
            foreach (var project in Host.Projects)
            {
                var captured = project;
                projRows.Add(new ListItem
                {
                    Title = captured.Name,
                    Description = $"{captured.Path} · {captured.Sessions.Count} sessions",
                    Leading = MobileAssets.BuildAgentBadge(null, captured.Name, captured.Color, 30),
                    ShowChevron = true,
                    OnClick = _ => Navigator?.ShowProjectHub(captured),
                });
            }
            children.Add(new ListGroup
            {
                Header = MobileLangResources.Get(MobileLangResourceKind.GlobalSearchProjectsHeader),
                Inset = true,
                Children = [.. projRows],
            });

            var sessionRows = new List<Node>();
            foreach (var session in Host.Projects.SelectMany(static p => p.Sessions).OrderByDescending(static s => s.LastActivityAt))
            {
                var captured = session;
                sessionRows.Add(new ListItem
                {
                    Title = captured.Title,
                    Description = $"{captured.Project.Name} · {captured.Summary ?? captured.Subtitle}",
                    Leading = MobileAssets.BuildAgentBadge(captured.AgentId, captured.Title, captured.Project.Color, 28),
                    Trailing = ActivityTabView.BuildActivityPill(captured.Activity),
                    ShowChevron = true,
                    OnClick = _ => Navigator?.ShowSession(captured),
                });
            }
            if (sessionRows.Count > 0)
            {
                children.Add(new ListGroup
                {
                    Header = MobileLangResources.Get(MobileLangResourceKind.GlobalSearchSessionsHeader),
                    Inset = true,
                    Children = [.. sessionRows],
                });
            }
        }

        var sheet = new Sheet
        {
            Open = _newSessionOpen,
            OpenChanged = open =>
            {
                _newSessionOpen = open;
                if (IsMounted) Invalidate();
            },
            Title = MobileLangResources.Get(MobileLangResourceKind.NewSession),
            ShowGrabber = true,
            Detents = [0.65],
            Children =
            [
                new Div
                {
                    Class = "mob-body",
                    Children =
                    [
                        new Segmented
                        {
                            Value = _sessionKind,
                            ValueChanged = v =>
                            {
                                _sessionKind = v;
                                if (IsMounted) Invalidate();
                            },
                            FullWidth = true,
                            Items =
                            [
                                new SegmentedItem("agent", "Agent", ArcIcons.Sparkles),
                                new SegmentedItem("terminal", MobileLangResources.Get(MobileLangResourceKind.Terminal), ArcIcons.Terminal),
                            ],
                        },
                        new MobileTextArea
                        {
                            Label = MobileLangResources.Get(MobileLangResourceKind.NewSessionPrompt),
                            Placeholder = MobileLangResources.Get(MobileLangResourceKind.NewSessionPromptPlaceholder),
                            Value = _prompt,
                            ValueChanged = v =>
                            {
                                _prompt = v;
                                if (IsMounted) Invalidate();
                            },
                            Rows = 3,
                        },
                        new MobileButton
                        {
                            Label = MobileLangResources.Get(MobileLangResourceKind.NewSessionStart),
                            Variant = MobileButtonVariant.Filled,
                            FullWidth = true,
                            Class = "mob-btn-stretch",
                            OnClick = _ => StartNewSession(workspace),
                        },
                    ],
                },
            ],
        };

        return new Page
        {
            Title = Host.Name,
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = Host.Name,
                Subtitle = Host.Link == HostLink.Lan
                    ? MobileLangResources.Get(MobileLangResourceKind.LinkLan)
                    : Host.Link == HostLink.Relay
                        ? MobileLangResources.Get(MobileLangResourceKind.LinkRelay)
                        : MobileLangResources.Get(MobileLangResourceKind.LinkOffline),
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
                Trailing = new IconButton
                {
                    Icon = ArcIcons.Plus,
                    Variant = IconButtonVariant.Tinted,
                    AriaLabel = MobileLangResources.Get(MobileLangResourceKind.NewSession),
                    OnClick = ev =>
                    {
                        _newSessionOpen = true;
                        if (IsMounted) Invalidate();
                    },
                },
            },
            Overlay = sheet,
            Children = [new Div { Class = "mob-body", Children = [.. children] }],
        };
    }

    private void StartNewSession(IRemoteWorkspace workspace)
    {
        if (Host.Projects.Count == 0) return;
        var project = Host.Projects[0];
        var kind = _sessionKind == "terminal" ? SessionKind.Terminal : SessionKind.Agent;
        var agentId = kind == SessionKind.Agent ? Host.Agents.FirstOrDefault()?.Id ?? "claude" : null;
        var created = workspace.CreateSessionAsync(project, new NewSessionRequest(kind, agentId, Prompt: _prompt)).GetAwaiter().GetResult();
        _prompt = string.Empty;
        _newSessionOpen = false;
        if (IsMounted) Invalidate();
        Navigator?.ShowSession(created);
    }
}
