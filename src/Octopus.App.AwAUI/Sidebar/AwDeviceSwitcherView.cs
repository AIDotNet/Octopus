using AwA.Arc;
using AwAUI;
using AwAUI.UI;
using Octopus.App.AwAUI.Common.Icons;
using Octopus.App.AwAUI.Shell;
using Octopus.App.Localization;
using ArcButton = AwA.Arc.Button;

namespace Octopus.App.AwAUI.Sidebar;

/// <summary>
/// Multi-device / cloud host / SSH host switcher grouped by Local, Remote, and SSH sections.
/// 1:1 AwAUI counterpart of <c>DeviceSwitcherView</c>.
/// </summary>
public sealed class AwDeviceSwitcherView : Component
{
    public AwSidebarState? State { get; set; }

    public Action? OnManageRemoteHosts { get; set; }

    public Action? OnManageSshHosts { get; set; }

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
        if (state is null)
        {
            return new Fragment([]);
        }

        var local = state.Devices.Where(static d => d.Kind == AwDeviceKind.Local).ToList();
        var remote = state.Devices.Where(static d => d.Kind is AwDeviceKind.Remote or AwDeviceKind.Cloud).ToList();
        var ssh = state.Devices.Where(static d => d.Kind == AwDeviceKind.Ssh).ToList();

        var sections = new NodeList();
        AppendSection(sections, AppLangResources.Get(AppLangResourceKind.DeviceSectionLocal), local, state);
        if (remote.Count > 0)
        {
            AppendSection(sections, AppLangResources.Get(AppLangResourceKind.DeviceSectionRemote), remote, state);
        }

        if (ssh.Count > 0)
        {
            AppendSection(sections, AppLangResources.Get(AppLangResourceKind.DeviceSectionSsh), ssh, state);
        }

        var footer = new Div
        {
            Style = "display:flex;flex-direction:row;gap:6px;padding-top:6px;border-top:1px solid var(--arc-border-subtle);",
            Children =
            [
                new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => OnManageRemoteHosts?.Invoke(),
                    Children =
                    [
                        new Svg(ArcIcons.Monitor) { Style = "width:12px;height:12px;margin-right:4px;" },
                        new Text(AppLangResources.Get(AppLangResourceKind.DeviceManageRemoteHosts)),
                    ],
                },
                new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => OnManageSshHosts?.Invoke(),
                    Children =
                    [
                        new Svg(ArcIcons.Server) { Style = "width:12px;height:12px;margin-right:4px;" },
                        new Text(AppLangResources.Get(AppLangResourceKind.DeviceManageSshHosts)),
                    ],
                },
            ],
        };

        var root = new Div
        {
            Style = "display:flex;flex-direction:column;gap:8px;padding:10px;width:320px;border-radius:10px;background-color:var(--arc-surface);border:1px solid var(--arc-border);",
            Children =
            [
                new ScrollArea
                {
                    MaxHeight = "280px",
                    Children =
                    [
                        new Div
                        {
                            Style = "display:flex;flex-direction:column;gap:6px;",
                            Children = sections,
                        },
                    ],
                },
                footer,
            ],
        };
        root.Attributes["data-slot"] = "device-switcher";
        return root;
    }

    private static void AppendSection(NodeList target, string header, IReadOnlyList<AwDeviceEntry> devices, AwSidebarState state)
    {
        target.Add(new Text(header) { Style = "font-size:11px;font-weight:600;color:var(--arc-text-muted);padding:2px 4px;" });
        foreach (var device in devices)
        {
            var isCurrent = string.Equals(state.ActiveDeviceId, device.Id, StringComparison.Ordinal);
            var dotClass = device.Status switch
            {
                AwDeviceConnectionStatus.Online => "octopus-status-dot online",
                AwDeviceConnectionStatus.Connecting => "octopus-status-dot waiting",
                AwDeviceConnectionStatus.SshReady => "octopus-status-dot working",
                _ => "octopus-status-dot offline",
            };

            Node avatarContent = device.Pixel is { } pixel
                ? new PixelIconView { Icon = pixel, Size = 16, Foreground = Color.White }
                : new Text(device.Initial) { Style = "font-size:11px;font-weight:700;color:#FFFFFF;" };

            var rightNodes = new NodeList
            {
                new Text(device.ProjectCount.ToString(System.Globalization.CultureInfo.InvariantCulture))
                {
                    Style = "font-size:11px;color:var(--arc-text-muted);",
                },
            };
            if (isCurrent)
            {
                rightNodes.Add(new Svg(ArcIcons.Check) { Style = "width:13px;height:13px;color:var(--arc-accent);" });
            }

            var row = new Div
            {
                Class = isCurrent ? "octopus-row selected" : "octopus-row",
                Style = "padding:6px 8px;gap:8px;",
                OnClick = _ => state.SelectDevice(device.Id),
                Children =
                [
                    new Div
                    {
                        Style = $"position:relative;display:flex;align-items:center;justify-content:center;width:28px;height:28px;border-radius:14px;background-color:{device.BackgroundHex};flex-shrink:0;",
                        Children =
                        [
                            avatarContent,
                            new Div { Class = dotClass, Style = "position:absolute;right:-1px;bottom:-1px;border:1.5px solid var(--arc-surface);" },
                        ],
                    },
                    new Div
                    {
                        Style = "display:flex;flex-direction:column;flex:1;min-width:0;gap:1px;",
                        Children =
                        [
                            new Text(device.Name) { Style = "font-size:12.5px;font-weight:600;color:var(--arc-foreground);" },
                            new Text(device.Subtitle) { Style = "font-size:11px;color:var(--arc-text-muted);" },
                        ],
                    },
                    new Div
                    {
                        Style = "display:flex;flex-direction:row;align-items:center;gap:6px;flex-shrink:0;",
                        Children = rightNodes,
                    },
                ],
            };
            row.Attributes["data-device-row"] = device.Id;
            target.Add(row);
        }
    }

    protected override bool PropsEqual(Component other) =>
        other is AwDeviceSwitcherView o && ReferenceEquals(o.State, State);

    protected override void AdoptProps(Component other)
    {
        var o = (AwDeviceSwitcherView)other;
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

        OnManageRemoteHosts = o.OnManageRemoteHosts;
        OnManageSshHosts = o.OnManageSshHosts;
    }
}
