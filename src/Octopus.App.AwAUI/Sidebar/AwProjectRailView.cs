using AwA.Arc;
using AwAUI;
using AwAUI.UI;
using Octopus.App.AwAUI.Common.Icons;
using Octopus.App.AwAUI.Shell;
using ArcButton = AwA.Arc.Button;

namespace Octopus.App.AwAUI.Sidebar;

/// <summary>
/// Leftmost project icon rail (<c>data-slot="octopus-rail"</c>): circular device switcher badge (integrated with
/// <see cref="PixelIconView"/>), Bot entry chip, scrollable project chips &amp; <see cref="AwProjectGroupView"/> folders,
/// hidden-projects overflow drawer, New Project, and Settings triggers.
/// 1:1 AwAUI counterpart of <c>ProjectRailView</c>.
/// </summary>
public sealed class AwProjectRailView : Component
{
    public AwSidebarState? State { get; set; }

    protected override void OnMount()
    {
        AwShellStyles.EnsureRegistered();
        State?.Changed += OnStateChanged;
    }

    protected override void OnUnmount()
    {
        State?.Changed -= OnStateChanged;
    }

    private void OnStateChanged(object? sender, EventArgs e) => Invalidate();

    protected override Node Build()
    {
        var state = State;
        var topChildren = new NodeList();

        // 1. Device badge
        var currentDevice = state?.CurrentDevice;
        var deviceContent = BuildDeviceAvatarContent(currentDevice);
        var deviceStatusClass = currentDevice?.Status switch
        {
            AwDeviceConnectionStatus.Online => "octopus-status-dot online",
            AwDeviceConnectionStatus.Connecting => "octopus-status-dot waiting",
            AwDeviceConnectionStatus.SshReady => "octopus-status-dot working",
            _ => "octopus-status-dot offline",
        };
        var deviceBadge = new Div
        {
            Class = "octopus-rail-chip round",
            Style = $"background-color:{currentDevice?.BackgroundHex ?? "#3B82F6"};color:#FFFFFF;",
            OnClick = _ => state?.ToggleDeviceSwitcher(),
            Children =
            [
                deviceContent,
                new Div
                {
                    Class = deviceStatusClass,
                    Style = "position:absolute;right:-1px;bottom:-1px;border:1.5px solid var(--arc-surface-muted);",
                },
            ],
        };
        deviceBadge.Attributes["data-slot"] = "rail-device-badge";
        topChildren.Add(deviceBadge);

        // 2. Bot entry chip
        var botActive = state?.IsBotMode == true;
        var botChip = new Div
        {
            Class = botActive ? "octopus-rail-chip active" : "octopus-rail-chip",
            OnClick = _ => state?.EnterBotMode(),
            Children = [new Svg(ArcIcons.Sparkles) { Style = "width:16px;height:16px;color:var(--arc-accent-strong);" }],
        };
        botChip.Attributes["data-slot"] = "rail-bot-chip";
        topChildren.Add(botChip);

        topChildren.Add(new Div { Style = "width:24px;height:1px;background-color:var(--arc-border);" });

        // 3. Scrollable project chips & groups
        var entries = new NodeList();
        if (state is not null)
        {
            var visibleProjects = state.VisibleProjectsForCurrentDevice();
            var ungrouped = visibleProjects.Where(static p => string.IsNullOrEmpty(p.GroupId)).ToList();
            foreach (var proj in ungrouped)
            {
                var isActive = !state.IsBotMode && string.Equals(proj.Id, state.CurrentProject?.Id, StringComparison.Ordinal);
                entries.Add(BuildProjectChip(proj, isActive, state.SelectProject));
            }

            foreach (var group in state.Groups)
            {
                var members = visibleProjects.Where(p => string.Equals(p.GroupId, group.Id, StringComparison.Ordinal)).ToList();
                if (members.Count == 0)
                {
                    continue;
                }

                entries.Add(new AwProjectGroupView
                {
                    Group = group,
                    Members = members,
                    ActiveProjectId = state.IsBotMode ? null : state.CurrentProject?.Id,
                    OnToggleGroup = state.ToggleGroupExpanded,
                    OnSelectProject = state.SelectProject,
                });
            }
        }
        else
        {
            entries.Add(new AgentIcon { AgentId = "claude", AgentName = "Claude", Size = 20 });
            entries.Add(new AgentIcon { AgentId = "codex", AgentName = "Codex", Size = 20 });
            entries.Add(new AgentIcon { AgentId = "gemini", AgentName = "Gemini", Size = 20 });
        }

        entries.Add(new ArcButton
        {
            Variant = ButtonVariant.Ghost,
            Size = ControlSize.Small,
            OnClick = _ => state?.RequestNewProject(),
            Children = [new Svg(ArcIcons.Plus) { Style = "width:15px;height:15px;" }],
        });

        // 4. Bottom utility dock: overflow hidden projects + settings
        var bottomChildren = new NodeList();
        var hiddenProjects = state?.HiddenProjectsForCurrentDevice() ?? [];
        if (hiddenProjects.Count > 0)
        {
            bottomChildren.Add(new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => state?.ToggleOverflow(),
                Children = [new Svg(ArcIcons.Ellipsis) { Style = "width:15px;height:15px;" }],
            });

            if (state?.IsOverflowOpen == true)
            {
                foreach (var hidden in hiddenProjects)
                {
                    bottomChildren.Add(BuildProjectChip(hidden, false, state.SelectProject));
                }
            }
        }

        bottomChildren.Add(new ArcButton
        {
            Variant = ButtonVariant.Ghost,
            Size = ControlSize.Small,
            OnClick = _ => state?.RequestSettings(),
            Children = [new Svg(ArcIcons.Settings) { Style = "width:15px;height:15px;" }],
        });

        var rail = new Div
        {
            Class = "octopus-rail-column",
            Children =
            [
                new Div
                {
                    Style = "display:flex;flex-direction:column;align-items:center;gap:6px;",
                    Children = topChildren,
                },
                new Div
                {
                    Style = "display:flex;flex-direction:column;align-items:center;gap:5px;flex:1;overflow:hidden;",
                    Children = entries,
                },
                new Div
                {
                    Style = "display:flex;flex-direction:column;align-items:center;gap:4px;",
                    Children = bottomChildren,
                },
            ],
        };
        rail.Attributes["data-slot"] = "octopus-rail";
        return rail;
    }

    internal static Div BuildProjectChip(AwProjectChipItem project, bool isActive, Action<string>? onSelect)
    {
        Node iconNode;
        if (project.Pixel is { } pixel)
        {
            iconNode = new PixelIconView { Icon = pixel, Size = 18, Foreground = Color.White };
        }
        else
        {
            iconNode = new Text(project.Initial) { Style = "font-size:12px;font-weight:700;color:#FFFFFF;" };
        }

        var children = new NodeList { iconNode };
        if (project.Activity != AwSessionActivity.Idle)
        {
            var dotClass = project.Activity switch
            {
                AwSessionActivity.Waiting => "octopus-status-dot waiting",
                AwSessionActivity.Working => "octopus-status-dot working",
                AwSessionActivity.Error => "octopus-status-dot danger",
                _ => "octopus-status-dot online",
            };
            children.Add(new Div
            {
                Class = dotClass,
                Style = "position:absolute;right:-1px;bottom:-1px;border:1.5px solid var(--arc-surface-muted);",
            });
        }

        var chip = new Div
        {
            Class = isActive ? "octopus-rail-chip active" : "octopus-rail-chip",
            Style = $"background-color:{project.BackgroundHex};color:#FFFFFF;",
            OnClick = _ => onSelect?.Invoke(project.Id),
            Children = children,
        };
        chip.Attributes["data-project-chip"] = project.Id;
        if (isActive)
        {
            chip.Attributes["data-active"] = "true";
        }

        return chip;
    }

    private static Node BuildDeviceAvatarContent(AwDeviceEntry? device)
    {
        if (device?.Pixel is { } pixel)
        {
            return new PixelIconView { Icon = pixel, Size = 18, Foreground = Color.White };
        }

        if (PixelIcons.All.Count > 0 && device is null)
        {
            return new PixelIconView { Icon = PixelIcons.All[0], Size = 18, Foreground = Color.White };
        }

        return new Text(device?.Initial ?? "L") { Style = "font-size:12px;font-weight:700;color:#FFFFFF;" };
    }

    protected override bool PropsEqual(Component other) =>
        other is AwProjectRailView o && ReferenceEquals(o.State, State);

    protected override void AdoptProps(Component other)
    {
        var o = (AwProjectRailView)other;
        if (!ReferenceEquals(State, o.State))
        {
            if (IsMounted && State is not null)
            {
                State.Changed -= OnStateChanged;
            }

            State = o.State;
            if (IsMounted && State is not null)
            {
                State.Changed += OnStateChanged;
            }
        }
    }
}
