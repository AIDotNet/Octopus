using System.Globalization;
using AwA.Arc;
using AwAUI;
using AwAUI.UI;
using Octopus.App.AwAUI.Common.Icons;
using Octopus.App.AwAUI.Shell;
using Octopus.App.Localization;

namespace Octopus.App.AwAUI.Sidebar;

/// <summary>
/// Leftmost 48px vertical icon rail (<c>data-slot="octopus-rail"</c>):
/// scrollable 32x32 rounded-8px project tiles with left active indicator pill + New Project,
/// separator + Bots entry button (active highlight when <c>IsBotMode</c>) + Plugin Marketplace button,
/// and bottom-aligned Settings gear + Account / Remote Devices switcher button.
/// 1:1 AwAUI counterpart of <c>ProjectRailView</c>.
/// </summary>
public sealed class AwProjectRailView : Component
{
    public AwSidebarState? State { get; set; }

    protected override void OnMount()
    {
        AwShellStyles.EnsureRegistered();
        AwSidebarStyles.EnsureRegistered();
        State?.Changed += OnStateChanged;
    }

    protected override void OnUnmount()
    {
        State?.Changed -= OnStateChanged;
    }

    private void OnStateChanged(object? sender, EventArgs e) => Invalidate();

    protected override Node Build()
    {
        AwSidebarStyles.EnsureRegistered();
        var state = State;

        // 1. Top scrollable project tiles + New Project "+" button
        var projectEntries = new NodeList();
        if (state is not null)
        {
            var visibleProjects = state.VisibleProjectsForCurrentDevice();
            var ungrouped = visibleProjects.Where(static p => string.IsNullOrEmpty(p.GroupId)).ToList();
            foreach (var proj in ungrouped)
            {
                var isActive = !state.IsBotMode && string.Equals(proj.Id, state.CurrentProject?.Id, StringComparison.Ordinal);
                projectEntries.Add(BuildProjectSlot(proj, isActive, state.SelectProject));
            }

            foreach (var group in state.Groups)
            {
                var members = visibleProjects.Where(p => string.Equals(p.GroupId, group.Id, StringComparison.Ordinal)).ToList();
                if (members.Count == 0)
                {
                    continue;
                }

                projectEntries.Add(new AwProjectGroupView
                {
                    Group = group,
                    Members = members,
                    ActiveProjectId = state.IsBotMode ? null : state.CurrentProject?.Id,
                    OnToggleGroup = state.ToggleGroupExpanded,
                    OnSelectProject = state.SelectProject,
                });
            }
        }

        var newProjectLabel = AppLangResources.Get(AppLangResourceKind.NewProject);
        var newProjectBtn = new Div
        {
            Class = "octopus-rail-icon-btn",
            OnClick = _ => state?.RequestNewProject(),
            Children = [new Svg(ArcIcons.Plus) { Style = "width:16px;height:16px;" }],
        };
        newProjectBtn.Attributes["data-slot"] = "rail-new-project-btn";
        newProjectBtn.Attributes["title"] = newProjectLabel;
        newProjectBtn.Attributes["aria-label"] = newProjectLabel;
        projectEntries.Add(WrapInSlot(newProjectBtn, isActive: false));

        // 2. Separator + Bots button + Plugin Marketplace button
        var midSection = new NodeList
        {
            new Div { Class = "octopus-rail-divider" },
        };

        var botActive = state?.IsBotMode == true;
        var hasBots = (state?.BotCount ?? 0) > 0;
        var botTooltip = AppLangResources.Get(AppLangResourceKind.BotRailTooltip);
        var botClass = "octopus-rail-tile bot-chip";
        if (hasBots)
        {
            botClass += " has-bots";
        }

        if (botActive)
        {
            botClass += " active";
        }

        var botChip = new Div
        {
            Class = botClass,
            OnClick = _ => state?.EnterBotMode(),
            Children = [new Svg(AwSidebarStyles.BotIcon) { Style = "width:16px;height:16px;" }],
        };
        botChip.Attributes["data-slot"] = "rail-bot-chip";
        botChip.Attributes["title"] = botTooltip;
        botChip.Attributes["aria-label"] = botTooltip;
        if (botActive)
        {
            botChip.Attributes["data-active"] = "true";
        }

        midSection.Add(WrapInSlot(botChip, isActive: botActive));

        var marketplaceActive = state?.IsPluginMarketplaceActive == true;
        var marketplaceTooltip = AppLangResources.Get(AppLangResourceKind.PluginMarketplace);
        var marketplaceBtn = new Div
        {
            Class = marketplaceActive ? "octopus-rail-icon-btn active" : "octopus-rail-icon-btn",
            OnClick = _ => state?.RequestPluginMarketplace(),
            Children = [new Svg(AwSidebarStyles.BlocksIcon) { Style = "width:16px;height:16px;" }],
        };
        marketplaceBtn.Attributes["data-slot"] = "rail-marketplace-btn";
        marketplaceBtn.Attributes["title"] = marketplaceTooltip;
        marketplaceBtn.Attributes["aria-label"] = marketplaceTooltip;
        if (marketplaceActive)
        {
            marketplaceBtn.Attributes["data-active"] = "true";
        }

        midSection.Add(WrapInSlot(marketplaceBtn, isActive: marketplaceActive));

        // 3. Bottom-aligned utility dock (margin-top: auto): Overflow hidden projects + Settings + Account/Remote Devices
        var bottomChildren = new NodeList
        {
            new Div { Class = "octopus-rail-divider" },
        };

        var hiddenProjects = state?.HiddenProjectsForCurrentDevice() ?? [];
        if (hiddenProjects.Count > 0)
        {
            var overflowBtn = new Div
            {
                Class = state?.IsOverflowOpen == true ? "octopus-rail-icon-btn active" : "octopus-rail-icon-btn",
                OnClick = _ => state?.ToggleOverflow(),
                Children = [new Svg(ArcIcons.Ellipsis) { Style = "width:15px;height:15px;" }],
            };
            overflowBtn.Attributes["data-slot"] = "rail-overflow-btn";
            overflowBtn.Attributes["title"] = $"{hiddenProjects.Count}";
            bottomChildren.Add(overflowBtn);

            if (state?.IsOverflowOpen == true)
            {
                foreach (var hidden in hiddenProjects)
                {
                    bottomChildren.Add(BuildProjectSlot(hidden, false, state.SelectProject));
                }
            }
        }

        var settingsLabel = AppLangResources.Get(AppLangResourceKind.Settings);
        var settingsBtn = new Div
        {
            Class = "octopus-rail-icon-btn",
            OnClick = _ => state?.RequestSettings(),
            Children = [new Svg(ArcIcons.Settings) { Style = "width:16px;height:16px;" }],
        };
        settingsBtn.Attributes["data-slot"] = "rail-settings-btn";
        settingsBtn.Attributes["title"] = settingsLabel;
        settingsBtn.Attributes["aria-label"] = settingsLabel;
        bottomChildren.Add(settingsBtn);

        // Account / Remote Devices badge button
        var currentDevice = state?.CurrentDevice;
        var deviceContent = BuildDeviceAvatarContent(currentDevice);
        var deviceStatusClass = currentDevice?.Status switch
        {
            AwDeviceConnectionStatus.Online => "octopus-status-dot online",
            AwDeviceConnectionStatus.Connecting => "octopus-status-dot waiting",
            AwDeviceConnectionStatus.SshReady => "octopus-status-dot working",
            _ => "octopus-status-dot offline",
        };
        var deviceTip = currentDevice is not null
            ? $"{currentDevice.Name} · {currentDevice.StatusText}"
            : AppLangResources.Get(AppLangResourceKind.DeviceSwitchHeader);
        var deviceChildren = new NodeList
        {
            deviceContent,
            new Div
            {
                Class = "octopus-rail-badge-pip",
                Children = [new Div { Class = deviceStatusClass }],
            },
        };
        var otherWaiting = state?.Devices
            .Where(d => !string.Equals(d.Id, state.ActiveDeviceId, StringComparison.Ordinal))
            .Sum(static d => d.WaitingCount) ?? 0;
        if (otherWaiting > 0)
        {
            deviceChildren.Add(new Div
            {
                Class = "octopus-rail-count-badge",
                Children = [new Text(otherWaiting > 9 ? "9+" : otherWaiting.ToString(CultureInfo.InvariantCulture))],
            });
        }

        var deviceBadge = new Div
        {
            Class = "octopus-rail-tile round",
            Style = $"background-color:{currentDevice?.BackgroundHex ?? "#3B82F6"};color:#FFFFFF;",
            OnClick = _ => state?.RequestAccount(),
            Children = deviceChildren,
        };
        deviceBadge.Attributes["data-slot"] = "rail-device-badge";
        deviceBadge.Attributes["data-account-btn"] = "true";
        deviceBadge.Attributes["title"] = deviceTip;
        deviceBadge.Attributes["aria-label"] = deviceTip;
        bottomChildren.Add(WrapInSlot(deviceBadge, isActive: state?.IsDeviceSwitcherOpen == true));

        var rail = new Div
        {
            Class = "octopus-rail-column",
            Children =
            [
                new Div
                {
                    Class = "octopus-rail-projects-scroll",
                    Children = projectEntries,
                },
                new Div
                {
                    Class = "octopus-rail-section",
                    Children = midSection,
                },
                new Div
                {
                    Class = "octopus-rail-bottom",
                    Children = bottomChildren,
                },
            ],
        };
        rail.Attributes["data-slot"] = "octopus-rail";
        return rail;
    }

    internal static Div BuildProjectSlot(AwProjectChipItem project, bool isActive, Action<string>? onSelect)
    {
        var chip = BuildProjectChip(project, isActive, onSelect);
        return WrapInSlot(chip, isActive);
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
                Class = "octopus-rail-badge-pip",
                Children = [new Div { Class = dotClass }],
            });
        }

        if (project.UnreadCount > 0)
        {
            children.Add(new Div
            {
                Class = "octopus-rail-count-badge",
                Children = [new Text(project.UnreadCount > 9 ? "9+" : project.UnreadCount.ToString(CultureInfo.InvariantCulture))],
            });
        }

        var chip = new Div
        {
            Class = isActive ? "octopus-rail-tile active" : "octopus-rail-tile inactive",
            Style = $"background-color:{project.BackgroundHex};color:#FFFFFF;",
            OnClick = _ => onSelect?.Invoke(project.Id),
            Children = children,
        };
        chip.Attributes["data-project-chip"] = project.Id;
        chip.Attributes["title"] = project.Name;
        chip.Attributes["aria-label"] = project.Name;
        if (isActive)
        {
            chip.Attributes["data-active"] = "true";
        }

        return chip;
    }

    private static Div WrapInSlot(Node tile, bool isActive)
    {
        var children = new NodeList();
        if (isActive)
        {
            var pill = new Div { Class = "octopus-rail-active-pill" };
            pill.Attributes["data-slot"] = "rail-active-pill";
            children.Add(pill);
        }

        children.Add(tile);
        return new Div
        {
            Class = "octopus-rail-slot",
            Children = children,
        };
    }

    private static Node BuildDeviceAvatarContent(AwDeviceEntry? device)
    {
        if (device?.Pixel is { } pixel)
        {
            return new PixelIconView { Icon = pixel, Size = 17, Foreground = Color.White };
        }

        if (device is null)
        {
            return new Svg(ArcIcons.User) { Style = "width:15px;height:15px;color:#FFFFFF;" };
        }

        return new Text(device.Initial) { Style = "font-size:12px;font-weight:700;color:#FFFFFF;" };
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
