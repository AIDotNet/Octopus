using System.Globalization;
using AwA.Arc;
using AwAUI;
using AwAUI.UI;
using Octopus.App.Account;
using Octopus.App.Bots;
using Octopus.App.Common.Icons;
using Octopus.App.Localization;
using Octopus.App.Remote;
using Octopus.App.Settings;
using Octopus.App.Shell;
using Octopus.Remote.Relay;

namespace Octopus.App.Sidebar;

/// <summary>
/// Merged Account + multi-device / cloud host / SSH host switcher popover (1:1 AwAUI counterpart of
/// <c>ShellView.DevicePopover</c> combining <c>AccountMenuHeaderView</c>, <c>DeviceSwitcherView</c>,
/// compact wallet summary, and compact footer actions).
/// </summary>
public sealed class AwDeviceSwitcherView : Component
{
    private ICoWorkWalletService? _subscribedWallet;
    private CancellationTokenSource? _walletCts;
    private bool _walletLoading;
    private bool _walletRefreshRequested;

    public AwSidebarState? State { get; set; }

    public ICoWorkWalletService? WalletService { get; set; }

    public bool? IsAccountSignedIn { get; set; }

    public string? AccountDisplayName { get; set; }

    public string? AccountEmail { get; set; }

    public string? AccountAvatarUrl { get; set; }

    public string? AccountRelayState { get; set; }

    public string? AccountPlanName { get; set; }

    public bool? AccountIsPaidPlan { get; set; }

    public string? WalletSummaryText { get; set; }

    public Action? OnSignIn { get; set; }

    public Action? OnSignOut { get; set; }

    public Action? OnOpenAccountSettings { get; set; }

    public Action? OnOpenWallet { get; set; }

    public Action? OnManageRemoteHosts { get; set; }

    public Action? OnManageSshHosts { get; set; }

    public Action<AwDeviceEntry>? OnCustomizeDevice { get; set; }

    private ICoWorkWalletService? EffectiveWallet => AwSettingsServices.Resolve(WalletService);

    protected override void OnMount()
    {
        AwShellStyles.EnsureRegistered();
        AwSidebarStyles.EnsureRegistered();
        State?.Changed += OnStateChanged;
        AppLangResources.LanguageChanged += OnLanguageChanged;
        AttachWalletService();
        MaybeRefreshWallet();
    }

    protected override void OnUnmount()
    {
        State?.Changed -= OnStateChanged;
        AppLangResources.LanguageChanged -= OnLanguageChanged;
        DetachWalletService();
        CancelWalletRefresh();
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        MaybeRefreshWallet();
        Invalidate();
    }

    private void OnLanguageChanged(object? sender, string _) => Invalidate();

    private void AttachWalletService()
    {
        var wallet = EffectiveWallet;
        if (ReferenceEquals(_subscribedWallet, wallet))
        {
            return;
        }

        DetachWalletService();
        _subscribedWallet = wallet;
        _subscribedWallet?.Changed += OnWalletChanged;
    }

    private void DetachWalletService()
    {
        _subscribedWallet?.Changed -= OnWalletChanged;
        _subscribedWallet = null;
    }

    private void CancelWalletRefresh()
    {
        if (_walletCts is not null)
        {
            _walletCts.Cancel();
            _walletCts.Dispose();
            _walletCts = null;
        }
    }

    private void OnWalletChanged(object? sender, EventArgs e) =>
        AwSettingsUiThread.Post(() =>
        {
            if (IsMounted)
            {
                Invalidate();
            }
        });

    private void MaybeRefreshWallet()
    {
        if (_walletRefreshRequested
            || !string.IsNullOrWhiteSpace(WalletSummaryText)
            || !IsSignedInEffective())
        {
            return;
        }

        var wallet = _subscribedWallet;
        if (wallet is null || !wallet.IsSignedIn || wallet.BillingSummary is not null || wallet.Status is not null)
        {
            return;
        }

        _walletRefreshRequested = true;
        _walletLoading = true;
        CancelWalletRefresh();
        _walletCts = new CancellationTokenSource();
        var ct = _walletCts.Token;
        _ = RefreshWalletInBackgroundAsync(wallet, ct);
    }

    private async Task RefreshWalletInBackgroundAsync(ICoWorkWalletService wallet, CancellationToken ct)
    {
        try
        {
            await wallet.RefreshStatusAsync(autoSyncProviders: false, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or RelayException)
        {
            // Keep the popover responsive when offline or when the relay does not expose billing endpoints.
        }
        finally
        {
            AwSettingsUiThread.Post(() =>
            {
                _walletLoading = false;
                if (IsMounted)
                {
                    Invalidate();
                }
            });
        }
    }

    private bool IsSignedInEffective() => IsAccountSignedIn ?? State?.IsAccountSignedIn ?? false;

    protected override Node Build()
    {
        AwSidebarStyles.EnsureRegistered();
        var state = State;
        if (state is null)
        {
            return new Fragment([]);
        }

        var isSignedIn = IsAccountSignedIn ?? state.IsAccountSignedIn;
        var accountName = !string.IsNullOrWhiteSpace(AccountDisplayName) ? AccountDisplayName : state.AccountName;
        var accountEmail = !string.IsNullOrWhiteSpace(AccountEmail) ? AccountEmail : state.AccountEmail;
        var avatarPath = !string.IsNullOrWhiteSpace(AccountAvatarUrl) ? AccountAvatarUrl : state.AccountAvatarPath;
        var relayState = !string.IsNullOrWhiteSpace(AccountRelayState)
            ? AccountRelayState
            : (state.IsRelayOnline ? "online" : state.IsRelayConnecting ? "connecting" : "off");

        var orderedDevices = AwDeviceOrdering.OnlineFirst(state.Devices);
        var local = orderedDevices.Where(static d => d.Kind == AwDeviceKind.Local).ToList();
        var remote = orderedDevices.Where(static d => d.Kind is AwDeviceKind.Remote or AwDeviceKind.Cloud).ToList();
        var ssh = orderedDevices.Where(static d => d.Kind == AwDeviceKind.Ssh).ToList();

        var sections = new NodeList();
        if (local.Count > 0)
        {
            AppendSection(sections, AppLangResources.Get(AppLangResourceKind.DeviceSectionLocal), local, state);
        }

        if (remote.Count > 0)
        {
            if (sections.Count > 0)
            {
                sections.Add(new Div { Class = "octopus-device-popover-divider", Style = "margin:2px 4px;" });
            }

            AppendSection(sections, AppLangResources.Get(AppLangResourceKind.DeviceSectionRemote), remote, state);
        }

        if (ssh.Count > 0)
        {
            if (sections.Count > 0)
            {
                sections.Add(new Div { Class = "octopus-device-popover-divider", Style = "margin:2px 4px;" });
            }

            AppendSection(sections, AppLangResources.Get(AppLangResourceKind.DeviceSectionSsh), ssh, state);
        }

        var children = new NodeList
        {
            BuildAccountHeader(isSignedIn, accountName, accountEmail, avatarPath, relayState, state),
            new Div { Class = "octopus-device-popover-divider" },
            new Div
            {
                Class = "octopus-device-popover-scroll",
                Children = sections,
            },
            new Div { Class = "octopus-device-popover-divider" },
            BuildFooterButtons(isSignedIn),
        };

        var root = new Div
        {
            Class = "octopus-device-popover",
            Children = children,
        };
        root.Attributes["data-slot"] = "device-switcher";
        return root;
    }

    private Div BuildAccountHeader(
        bool isSignedIn,
        string accountName,
        string accountEmail,
        string? avatarPath,
        string relayState,
        AwSidebarState state)
    {
        if (!isSignedIn)
        {
            var signInTitle = AppLangResources.Get(AppLangResourceKind.AccountLogin);
            var signInSubtitle = AppLangResources.Format(AppLangResourceKind.AccountCapsuleTooltipSignedOut, "octoterm.si");
            var row = new Div
            {
                Class = "octopus-device-popover-account-row",
                OnClick = _ =>
                {
                    state.CloseDeviceSwitcher();
                    OnSignIn?.Invoke();
                },
                Children =
                [
                    new Div
                    {
                        Class = "octopus-device-popover-account-avatar",
                        Children = [new Svg(ArcIcons.User) { Style = "width:15px;height:15px;" }],
                    },
                    new Div
                    {
                        Style = "display:flex;flex-direction:column;flex:1;min-width:0;gap:2px;",
                        Children =
                        [
                            new Text(signInTitle)
                            {
                                Style = "font-size:13px;font-weight:600;color:var(--arc-foreground);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;",
                            },
                            new Text(signInSubtitle)
                            {
                                Style = "font-size:11px;color:var(--arc-text-muted);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;",
                            },
                        ],
                    },
                    new Svg(ArcIcons.ChevronRight) { Style = "width:14px;height:14px;color:var(--arc-text-muted);flex-shrink:0;" },
                ],
            };
            row.Attributes["data-slot"] = "device-popover-signin";
            return row;
        }

        var displayName = string.IsNullOrWhiteSpace(accountName) ? "Octopus" : accountName;
        var initial = char.ConvertFromUtf32(char.ConvertToUtf32(displayName.Trim(), 0)).ToUpperInvariant();
        var acctImage = AwSidebarStyles.TryLoadIconImage(avatarPath);
        var isRemoteAvatar = acctImage is null
            && !string.IsNullOrWhiteSpace(avatarPath)
            && Uri.TryCreate(avatarPath, UriKind.Absolute, out var avatarUri)
            && avatarUri.Scheme is "http" or "https";
        Node avatarNode = isRemoteAvatar
            ? new AwAccountAvatarView
            {
                DisplayName = displayName,
                Initials = initial,
                AvatarUrl = avatarPath,
                ShowPresence = false,
                Size = ControlSize.Small,
            }
            : new Div
            {
                Class = "octopus-device-popover-account-avatar signed-in",
                Children =
                [
                    acctImage is not null
                        ? new Image { Source = acctImage, Alt = displayName, Class = "octopus-rail-chip-img" }
                        : new Text(initial),
                ],
            };

        var normalizedRelayState = relayState.Trim().ToLowerInvariant();
        var (relayClass, relayLabel) = normalizedRelayState switch
        {
            "online" or "connected" => (
                "octopus-device-relay-pill online",
                AppLangResources.Get(AppLangResourceKind.AccountStatusOnline)),
            "connecting" or "reconnecting" => (
                "octopus-device-relay-pill connecting",
                AppLangResources.Get(AppLangResourceKind.AccountStatusConnecting)),
            "off" or "relay_off" => (
                "octopus-device-relay-pill offline",
                AppLangResources.Get(AppLangResourceKind.AccountStatusRelayOff)),
            _ => (
                "octopus-device-relay-pill offline",
                AppLangResources.Get(AppLangResourceKind.DeviceStatusOffline)),
        };

        var relayPill = new Div
        {
            Class = relayClass,
            Children = [new Text(relayLabel)],
        };
        relayPill.Attributes["data-slot"] = "device-popover-relay-pill";

        var wallet = EffectiveWallet;
        var billing = wallet?.BillingSummary;
        var cowork = wallet?.Status;
        var planName = !string.IsNullOrWhiteSpace(AccountPlanName) ? AccountPlanName.Trim() : billing?.EffectivePlanName;
        var isPaidPlan = AccountIsPaidPlan ?? billing?.IsPaidPlan ?? false;

        var titleRowChildren = new NodeList
        {
            new Text(displayName)
            {
                Style = "font-size:13px;font-weight:600;color:var(--arc-foreground);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;min-width:0;",
            },
        };
        if (!string.IsNullOrWhiteSpace(planName))
        {
            var planPill = new Div
            {
                Class = isPaidPlan ? "octopus-device-plan-pill paid" : "octopus-device-plan-pill",
                Children = [new Text(planName)],
            };
            planPill.Attributes["data-slot"] = "device-popover-plan-pill";
            titleRowChildren.Add(planPill);
        }

        titleRowChildren.Add(relayPill);

        var teamName = cowork?.SelectedTeamName?.Trim();
        var baseSubtitle = string.IsNullOrWhiteSpace(accountEmail)
            ? AppLangResources.Get(AppLangResourceKind.AccountOpenAccountDevices)
            : accountEmail;
        var subtitle = !string.IsNullOrWhiteSpace(teamName) && !string.IsNullOrWhiteSpace(accountEmail)
            ? $"{baseSubtitle} · {teamName}"
            : baseSubtitle;

        var accountTip = AppLangResources.Get(AppLangResourceKind.AccountOpenAccountDevices);
        var signedInRow = new Div
        {
            Class = "octopus-device-popover-account-row",
            OnClick = _ =>
            {
                state.CloseDeviceSwitcher();
                OnOpenAccountSettings?.Invoke();
            },
            Children =
            [
                avatarNode,
                new Div
                {
                    Style = "display:flex;flex-direction:column;flex:1;min-width:0;gap:2px;",
                    Children =
                    [
                        new Div
                        {
                            Style = "display:flex;flex-direction:row;align-items:center;gap:5px;min-width:0;",
                            Children = titleRowChildren,
                        },
                        new Text(subtitle)
                        {
                            Style = "font-size:11px;color:var(--arc-text-muted);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;",
                        },
                    ],
                },
                new Svg(ArcIcons.ChevronRight) { Style = "width:14px;height:14px;color:var(--arc-text-muted);flex-shrink:0;" },
            ],
        };
        signedInRow.Attributes["data-slot"] = "device-popover-account";
        signedInRow.Attributes["title"] = accountTip;

        var walletRow = BuildWalletStrip(billing, cowork, state);
        return new Div
        {
            Class = "octopus-device-popover-account-block",
            Children = [signedInRow, walletRow],
        };
    }

    private Div BuildWalletStrip(BillingSummaryInfo? billing, CoWorkIntegrationStatus? cowork, AwSidebarState state)
    {
        var summary = !string.IsNullOrWhiteSpace(WalletSummaryText)
            ? WalletSummaryText.Trim()
            : FormatWalletSummary(billing, cowork);
        var hasValue = !string.IsNullOrWhiteSpace(summary);
        var valueText = hasValue
            ? summary!
            : (_walletLoading ? "…" : AppLangResources.Get(AppLangResourceKind.DevicePopoverWalletView));

        var walletValueNode = new Text(valueText)
        {
            Class = hasValue ? "octopus-device-popover-wallet-value" : "octopus-device-popover-wallet-hint",
        };
        walletValueNode.Attributes["data-slot"] = "device-popover-wallet-value";

        var walletLabel = AppLangResources.Get(AppLangResourceKind.DevicePopoverWallet);
        var walletStrip = new Div
        {
            Class = "octopus-device-popover-wallet-row",
            OnClick = _ =>
            {
                state.CloseDeviceSwitcher();
                if (OnOpenWallet is not null)
                {
                    OnOpenWallet.Invoke();
                }
                else
                {
                    OnOpenAccountSettings?.Invoke();
                }
            },
            Children =
            [
                new Svg(ArcIcons.CreditCard) { Style = "width:12px;height:12px;color:var(--arc-text-muted);flex-shrink:0;" },
                new Text(walletLabel) { Class = "octopus-device-popover-wallet-label" },
                new Div { Style = "flex:1;min-width:4px;" },
                walletValueNode,
                new Svg(ArcIcons.ChevronRight) { Style = "width:12px;height:12px;color:var(--arc-text-muted);flex-shrink:0;" },
            ],
        };
        walletStrip.Attributes["data-slot"] = "device-popover-wallet";
        walletStrip.Attributes["title"] = walletLabel;
        return walletStrip;
    }

    private Div BuildFooterButtons(bool isSignedIn)
    {
        var remoteBtn = new Div
        {
            Class = "octopus-device-popover-footer-btn",
            OnClick = _ =>
            {
                State?.CloseDeviceSwitcher();
                OnManageRemoteHosts?.Invoke();
            },
            Children =
            [
                new Svg(ArcIcons.Monitor) { Style = "width:12px;height:12px;flex-shrink:0;" },
                new Text(AppLangResources.Get(AppLangResourceKind.DeviceManageRemoteHosts)) { Style = "white-space:nowrap;" },
            ],
        };
        remoteBtn.Attributes["data-slot"] = "device-manage-remote-btn";

        var sshBtn = new Div
        {
            Class = "octopus-device-popover-footer-btn",
            OnClick = _ =>
            {
                State?.CloseDeviceSwitcher();
                OnManageSshHosts?.Invoke();
            },
            Children =
            [
                new Svg(ArcIcons.Server) { Style = "width:12px;height:12px;flex-shrink:0;" },
                new Text(AppLangResources.Get(AppLangResourceKind.DeviceManageSshHosts)) { Style = "white-space:nowrap;" },
            ],
        };
        sshBtn.Attributes["data-slot"] = "device-manage-ssh-btn";

        var footerChildren = new NodeList { remoteBtn, sshBtn };
        if (isSignedIn)
        {
            var signOutLabel = AppLangResources.Get(AppLangResourceKind.AccountSignOut);
            var signOutBtn = new Div
            {
                Class = "octopus-device-popover-footer-btn danger",
                OnClick = _ =>
                {
                    State?.CloseDeviceSwitcher();
                    OnSignOut?.Invoke();
                },
                Children =
                [
                    new Svg(ArcIcons.LogOut) { Style = "width:12px;height:12px;flex-shrink:0;" },
                    new Text(signOutLabel) { Style = "white-space:nowrap;" },
                ],
            };
            signOutBtn.Attributes["data-slot"] = "device-popover-signout";
            signOutBtn.Attributes["title"] = signOutLabel;
            footerChildren.Add(new Div { Style = "flex:1;" });
            footerChildren.Add(signOutBtn);
        }

        var footer = new Div
        {
            Class = "octopus-device-popover-footer",
            Children = footerChildren,
        };
        footer.Attributes["data-slot"] = "device-popover-footer";
        return footer;
    }

    internal static string? FormatWalletSummary(BillingSummaryInfo? billing, CoWorkIntegrationStatus? cowork)
    {
        string? creditsText = null;
        if (billing is not null && (billing.TotalCredits > 0m || billing.RemainingCredits > 0m))
        {
            var creditsNum = billing.RemainingCredits == decimal.Truncate(billing.RemainingCredits)
                ? string.Create(CultureInfo.InvariantCulture, $"{billing.RemainingCredits:N0}")
                : string.Create(CultureInfo.InvariantCulture, $"{billing.RemainingCredits:N2}");
            creditsText = $"{creditsNum} Credits";
        }

        string? moneyText = null;
        if (billing?.Wallet is { Bound: true } billingWallet)
        {
            moneyText = FormatMoney(billingWallet.Currency, billingWallet.AvailableBalance);
        }
        else if (cowork?.Wallet is { } coworkWallet)
        {
            moneyText = FormatMoney(coworkWallet.Currency, coworkWallet.AvailableBalance);
        }

        if (creditsText is not null && moneyText is not null)
        {
            return $"{creditsText} · {moneyText}";
        }

        return creditsText ?? moneyText;
    }

    private static string FormatMoney(string? currency, decimal amount)
    {
        var symbol = currency?.ToUpperInvariant() switch
        {
            "CNY" or "JPY" => "¥",
            "EUR" => "€",
            "GBP" => "£",
            "HKD" => "HK$",
            _ => "$",
        };
        return string.Create(CultureInfo.InvariantCulture, $"{symbol}{amount:0.00}");
    }

    private void AppendSection(NodeList target, string header, IReadOnlyList<AwDeviceEntry> devices, AwSidebarState state)
    {
        target.Add(new Text(header) { Class = "octopus-device-section-header" });
        foreach (var device in devices)
        {
            var captured = device;
            var isCurrent = string.Equals(state.ActiveDeviceId, captured.Id, StringComparison.Ordinal);
            var dotClass = captured.Status switch
            {
                AwDeviceConnectionStatus.Online => "octopus-status-dot online",
                AwDeviceConnectionStatus.Connecting => "octopus-status-dot waiting",
                AwDeviceConnectionStatus.SshReady => "octopus-status-dot",
                _ => "octopus-status-dot offline",
            };
            var dotStyle = captured.Status switch
            {
                AwDeviceConnectionStatus.SshReady => "width:6px;height:6px;background-color:var(--arc-accent);",
                AwDeviceConnectionStatus.Offline => "width:6px;height:6px;opacity:0.55;",
                _ => "width:6px;height:6px;",
            };

            var deviceImage = AwSidebarStyles.TryLoadIconImage(captured.IconImagePath, "device-" + captured.Id);
            var avatarContent = BuildDeviceAvatarNode(captured, deviceImage);
            var avatarBg = deviceImage is not null || captured.EffectiveBloubIcon is not null ? "transparent" : captured.BackgroundHex;
            var avatarOpacity = captured.Status == AwDeviceConnectionStatus.Offline ? "opacity:0.58;" : string.Empty;

            var rightNodes = new NodeList();
            if (captured.WaitingCount > 0)
            {
                rightNodes.Add(new Div
                {
                    Style = "min-width:16px;height:16px;padding:0 4px;border-radius:8px;background-color:var(--arc-warning);color:var(--octopus-warning-badge-foreground, #1C1405);font-size:10px;font-weight:700;display:flex;align-items:center;justify-content:center;",
                    Children = [new Text(captured.WaitingCount > 9 ? "9+" : captured.WaitingCount.ToString(CultureInfo.InvariantCulture))],
                });
            }
            else if (captured.IsWorking)
            {
                rightNodes.Add(AwSidebarStyles.BuildCalmRing(11));
            }

            rightNodes.Add(new Text(captured.ProjectCount.ToString(CultureInfo.InvariantCulture))
            {
                Style = "font-size:11px;color:var(--arc-text-muted);",
            });

            if (isCurrent)
            {
                rightNodes.Add(new Svg(ArcIcons.Check) { Style = "width:13px;height:13px;color:var(--arc-accent);flex-shrink:0;" });
            }

            var localizedSubtitle = LocalizeSubtitle(captured);
            var mainRow = new Div
            {
                Class = isCurrent ? "octopus-device-row selected" : "octopus-device-row",
                OnClick = _ => state.SelectDevice(captured.Id),
                Children =
                [
                    new Div
                    {
                        Class = "octopus-device-avatar-wrap",
                        Children =
                        [
                            new Div
                            {
                                Class = "octopus-device-avatar",
                                Style = $"background-color:{avatarBg};{avatarOpacity}",
                                Children = [avatarContent],
                            },
                            new Div
                            {
                                Class = "octopus-device-status-ring",
                                Children = [new Div { Class = dotClass, Style = dotStyle }],
                            },
                        ],
                    },
                    new Div
                    {
                        Style = "display:flex;flex-direction:column;flex:1;min-width:0;gap:1px;",
                        Children =
                        [
                            new Div
                            {
                                Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:4px;min-width:0;",
                                Children =
                                [
                                    new Text(captured.Name)
                                    {
                                        Style = "font-size:12.5px;font-weight:600;color:var(--arc-foreground);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;flex:1;min-width:0;",
                                    },
                                    new Div
                                    {
                                        Class = "octopus-device-status-pill",
                                        Children = [new Text(captured.StatusText)],
                                    },
                                ],
                            },
                            new Text(localizedSubtitle)
                            {
                                Style = "font-size:11px;color:var(--arc-text-muted);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;",
                            },
                        ],
                    },
                    new Div
                    {
                        Style = "display:flex;flex-direction:row;align-items:center;gap:5px;flex-shrink:0;",
                        Children = rightNodes,
                    },
                ],
            };
            mainRow.Attributes["data-device-row"] = captured.Id;

            var customizeTip = AppLangResources.Get(AppLangResourceKind.DeviceChangeIcon);
            var customizeBtn = new Div
            {
                Class = "octopus-device-customize-btn",
                OnClick = e =>
                {
                    e.StopPropagation();
                    if (OnCustomizeDevice is not null)
                    {
                        state.CloseDeviceSwitcher();
                        OnCustomizeDevice.Invoke(captured);
                    }
                    else
                    {
                        state.RequestCustomizeDevice(captured);
                    }
                },
                Children = [new Svg(ArcIcons.Palette) { Style = "width:12px;height:12px;" }],
            };
            customizeBtn.Attributes["data-device-customize"] = captured.Id;
            customizeBtn.Attributes["title"] = customizeTip;
            customizeBtn.Attributes["aria-label"] = customizeTip;

            target.Add(new Div
            {
                Class = "octopus-device-row-wrap",
                Children = captured.IsCollabAllowed is { } isAllowed
                    ? [mainRow, BuildCollabToggle(state, captured, isAllowed), customizeBtn]
                    : [mainRow, customizeBtn],
            });
        }
    }

    private static Div BuildCollabToggle(AwSidebarState state, AwDeviceEntry device, bool isAllowed)
    {
        var tip = AppLangResources.Get(isAllowed
            ? AppLangResourceKind.DeviceCollabMentionAllowedTip
            : AppLangResourceKind.DeviceCollabMentionAllowTip);
        var button = new Div
        {
            Class = isAllowed ? "octopus-device-customize-btn octopus-device-collab-btn-on" : "octopus-device-customize-btn",
            OnClick = e =>
            {
                e.StopPropagation();
                state.RequestToggleDeviceCollab(device);
            },
            Children = [new Svg(ArcIcons.AtSign) { Style = isAllowed ? "width:12px;height:12px;" : "width:12px;height:12px;opacity:0.55;" }],
        };
        button.Attributes["data-device-collab"] = device.Id;
        button.Attributes["title"] = tip;
        button.Attributes["aria-label"] = tip;
        button.Attributes["aria-pressed"] = isAllowed ? "true" : "false";
        return button;
    }

    internal static Node BuildDeviceAvatarNode(AwDeviceEntry device, ImageSource? image)
    {
        if (image is not null)
        {
            return new Image
            {
                Source = image,
                Alt = device.Name,
                Class = "octopus-rail-chip-img",
            };
        }

        if (device.EffectiveBloubIcon is { } bloubIcon)
        {
            return new AwBotAvatarView
            {
                BotId = "device-" + device.Id,
                Name = device.Name,
                Color = device.BackgroundHex,
                Icon = bloubIcon,
                Size = 22f,
                CornerRadius = 11f,
            };
        }

        if (device.Pixel is { } pixel)
        {
            return new PixelIconView { Icon = pixel, Size = 16, Foreground = Color.White };
        }

        if (AwSidebarStyles.ResolveProjectLucideIcon(device.EffectiveLucideIconName) is { } explicitSvg)
        {
            return new Svg(explicitSvg) { Style = "width:14px;height:14px;color:#FFFFFF;" };
        }

        if (device.HasCustomAppearance)
        {
            return new Text(device.Initial) { Style = "font-size:11px;font-weight:700;color:#FFFFFF;" };
        }

        var defaultSvg = device.Kind switch
        {
            AwDeviceKind.Local => AwSidebarStyles.LaptopIcon,
            AwDeviceKind.Cloud => ArcIcons.Cloud,
            AwDeviceKind.Ssh => ArcIcons.Terminal,
            _ => ArcIcons.Monitor,
        };
        return new Svg(defaultSvg) { Style = "width:14px;height:14px;color:#FFFFFF;" };
    }

    internal static string LocalizeSubtitle(AwDeviceEntry device)
    {
        var raw = device.Subtitle?.Trim() ?? string.Empty;
        if (device.Kind == AwDeviceKind.Local)
        {
            var localLabel = AppLangResources.Get(AppLangResourceKind.DeviceStatusLocal);
            if (string.IsNullOrEmpty(raw)
                || string.Equals(raw, "This machine", StringComparison.OrdinalIgnoreCase)
                || string.Equals(raw, "Local machine", StringComparison.OrdinalIgnoreCase)
                || string.Equals(raw, "Local", StringComparison.OrdinalIgnoreCase))
            {
                return localLabel;
            }

            const string lanPrefix = "This machine · LAN";
            if (raw.StartsWith(lanPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return $"{localLabel} · {AppLangResources.Get(AppLangResourceKind.DeviceStatusLan)}{raw[lanPrefix.Length..]}";
            }

            return raw;
        }

        if (device.Kind is AwDeviceKind.Remote or AwDeviceKind.Cloud)
        {
            if (device.Kind == AwDeviceKind.Cloud
                && (string.IsNullOrEmpty(raw)
                    || string.Equals(raw, "Cloud", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(raw, "Octopus Cloud", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(raw, "云主机", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(raw, "云端主机", StringComparison.OrdinalIgnoreCase)))
            {
                return AppLangResources.Get(AppLangResourceKind.AccountCloudDeviceBadge);
            }

            if (device.Kind == AwDeviceKind.Remote
                && (device.IsThroughRelay
                    || string.Equals(raw, "Through the relay", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(raw, "经中转", StringComparison.OrdinalIgnoreCase)))
            {
                return AppLangResources.Get(AppLangResourceKind.SettingsRemoteHostsViaRelay);
            }

            if (string.IsNullOrEmpty(raw)
                || raw.Contains("Desktop ·", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("Connected ·", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("Paired ·", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("Offline", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("Online", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("Connecting", StringComparison.OrdinalIgnoreCase))
            {
                return device.StatusText;
            }
        }

        return string.IsNullOrEmpty(raw) ? device.StatusText : raw;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwDeviceSwitcherView o
        && ReferenceEquals(o.State, State)
        && ReferenceEquals(o.WalletService, WalletService)
        && o.IsAccountSignedIn == IsAccountSignedIn
        && string.Equals(o.AccountDisplayName, AccountDisplayName, StringComparison.Ordinal)
        && string.Equals(o.AccountEmail, AccountEmail, StringComparison.Ordinal)
        && string.Equals(o.AccountAvatarUrl, AccountAvatarUrl, StringComparison.Ordinal)
        && string.Equals(o.AccountRelayState, AccountRelayState, StringComparison.Ordinal)
        && string.Equals(o.AccountPlanName, AccountPlanName, StringComparison.Ordinal)
        && o.AccountIsPaidPlan == AccountIsPaidPlan
        && string.Equals(o.WalletSummaryText, WalletSummaryText, StringComparison.Ordinal);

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

        WalletService = o.WalletService;
        IsAccountSignedIn = o.IsAccountSignedIn;
        AccountDisplayName = o.AccountDisplayName;
        AccountEmail = o.AccountEmail;
        AccountAvatarUrl = o.AccountAvatarUrl;
        AccountRelayState = o.AccountRelayState;
        AccountPlanName = o.AccountPlanName;
        AccountIsPaidPlan = o.AccountIsPaidPlan;
        WalletSummaryText = o.WalletSummaryText;
        OnSignIn = o.OnSignIn;
        OnSignOut = o.OnSignOut;
        OnOpenAccountSettings = o.OnOpenAccountSettings;
        OnOpenWallet = o.OnOpenWallet;
        OnManageRemoteHosts = o.OnManageRemoteHosts;
        OnManageSshHosts = o.OnManageSshHosts;
        OnCustomizeDevice = o.OnCustomizeDevice;

        if (IsMounted)
        {
            AttachWalletService();
            MaybeRefreshWallet();
        }
    }
}
