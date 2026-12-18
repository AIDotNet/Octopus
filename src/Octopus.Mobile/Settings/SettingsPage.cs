using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using MobileSwitch = AwA.Arc.Mobile.Switch;

namespace Octopus.Mobile.Settings;

/// <summary>
/// Unified mobile Settings Center built on <see cref="ListGroup"/>, <see cref="Segmented"/>,
/// <see cref="AwA.Arc.Mobile.Switch"/>, and <see cref="TouchSlider"/>: Appearance, Language (live EN/ZH switch across
/// all 1,579 units), Terminal, Notifications, Anti-freeze background recovery, and Updates.
/// </summary>
public sealed class SettingsPage : Component
{
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    protected override void OnMount()
    {
        MobilePreferences.Current.Changed += OnChanged;
        MobileLangResources.LanguageChanged += OnLanguageChanged;
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
    }

    protected override void OnUnmount()
    {
        MobilePreferences.Current.Changed -= OnChanged;
        MobileLangResources.LanguageChanged -= OnLanguageChanged;
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
    }

    private void OnChanged() { if (IsMounted) Invalidate(); }
    private void OnLanguageChanged(object? sender, string language) { if (IsMounted) Invalidate(); }
    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }

    protected override Node Build()
    {
        var prefs = MobilePreferences.Current;

        var themeValue = prefs.ThemeMode switch
        {
            MobileThemeMode.Dark => "dark",
            MobileThemeMode.Light => "light",
            _ => "system",
        };

        var langValue = prefs.LanguageMode switch
        {
            MobileLanguageMode.ZhCN => "zh-CN",
            MobileLanguageMode.EnUS => "en-US",
            _ => "system",
        };

        var tierValue = prefs.NotificationTier switch
        {
            MobileNotificationTier.ActionRequiredOnly => "action",
            MobileNotificationTier.Silent => "silent",
            _ => "all",
        };

        return new Page
        {
            Title = MobileLangResources.Get(MobileLangResourceKind.SettingsTitle),
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.SettingsTitle),
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.TabMe),
                OnBack = () => Navigator?.Back(),
            },
            Children =
            [
                new Div
                {
                    Class = "mob-body",
                    Children =
                    [
                        new ListGroup
                        {
                            Header = MobileLangResources.Get(MobileLangResourceKind.SettingsSectionAppearance),
                            Inset = true,
                            Children =
                            [
                                new ListCell
                                {
                                    Title = MobileLangResources.Get(MobileLangResourceKind.SettingsTheme),
                                    Children =
                                    [
                                        new Segmented
                                        {
                                            Value = themeValue,
                                            FullWidth = true,
                                            ValueChanged = v =>
                                            {
                                                prefs.ThemeMode = v switch
                                                {
                                                    "dark" => MobileThemeMode.Dark,
                                                    "light" => MobileThemeMode.Light,
                                                    _ => MobileThemeMode.System,
                                                };
                                            },
                                            Items =
                                            [
                                                new SegmentedItem("system", MobileLangResources.Get(MobileLangResourceKind.SettingsThemeSystem)),
                                                new SegmentedItem("light", MobileLangResources.Get(MobileLangResourceKind.SettingsThemeLight)),
                                                new SegmentedItem("dark", MobileLangResources.Get(MobileLangResourceKind.SettingsThemeDark)),
                                            ],
                                        },
                                    ],
                                },
                                new ListCell
                                {
                                    Title = MobileLangResources.Get(MobileLangResourceKind.SettingsLanguage),
                                    Children =
                                    [
                                        new Segmented
                                        {
                                            Value = langValue,
                                            FullWidth = true,
                                            ValueChanged = v =>
                                            {
                                                prefs.LanguageMode = v switch
                                                {
                                                    "zh-CN" => MobileLanguageMode.ZhCN,
                                                    "en-US" => MobileLanguageMode.EnUS,
                                                    _ => MobileLanguageMode.System,
                                                };
                                            },
                                            Items =
                                            [
                                                new SegmentedItem("system", MobileLangResources.Get(MobileLangResourceKind.SettingsLanguageSystem)),
                                                new SegmentedItem("zh-CN", "简体中文"),
                                                new SegmentedItem("en-US", "English"),
                                            ],
                                        },
                                    ],
                                },
                                new ListCell
                                {
                                    Title = MobileLangResources.Get(MobileLangResourceKind.SettingsCompactDensity),
                                    Subtitle = MobileLangResources.Get(MobileLangResourceKind.SettingsCompactDensityHint),
                                    Trailing = new MobileSwitch
                                    {
                                        Checked = prefs.CompactDensity,
                                        CheckedChanged = v => prefs.CompactDensity = v,
                                    },
                                },
                            ],
                        },
                        new ListGroup
                        {
                            Header = MobileLangResources.Get(MobileLangResourceKind.SettingsSectionTerminal),
                            Inset = true,
                            Children =
                            [
                                new ListItem
                                {
                                    Title = MobileLangResources.Get(MobileLangResourceKind.MeVoiceInput),
                                    Description = MobileHost.Voice.Engine.ToString(),
                                    Icon = ArcIcons.Mic,
                                    ShowChevron = true,
                                    OnClick = _ => Navigator?.ShowVoiceSettings(),
                                },
                                new ListCell
                                {
                                    Title = MobileLangResources.Get(MobileLangResourceKind.SettingsTerminalFontSize),
                                    Children =
                                    [
                                        new TouchSlider
                                        {
                                            Label = MobileLangResources.Get(MobileLangResourceKind.SettingsTerminalFontSize),
                                            Min = 8,
                                            Max = 20,
                                            Step = 1,
                                            Value = prefs.TerminalFontSize,
                                            ShowValue = true,
                                            ValueChanged = v => prefs.TerminalFontSize = v,
                                        },
                                    ],
                                },
                                new ListCell
                                {
                                    Title = MobileLangResources.Get(MobileLangResourceKind.SettingsTerminalPasteConfirm),
                                    Subtitle = MobileLangResources.Get(MobileLangResourceKind.SettingsTerminalPasteConfirmHint),
                                    Trailing = new MobileSwitch
                                    {
                                        Checked = prefs.TerminalPasteConfirm,
                                        CheckedChanged = v => prefs.TerminalPasteConfirm = v,
                                    },
                                },
                            ],
                        },
                        new ListGroup
                        {
                            Header = MobileLangResources.Get(MobileLangResourceKind.SettingsSectionNotifications),
                            Inset = true,
                            Children =
                            [
                                new ListCell
                                {
                                    Title = MobileLangResources.Get(MobileLangResourceKind.SettingsBackgroundNotifications),
                                    Subtitle = MobileLangResources.Get(MobileLangResourceKind.SettingsBackgroundNotificationsHint),
                                    Trailing = new MobileSwitch
                                    {
                                        Checked = prefs.BackgroundNotificationsEnabled,
                                        CheckedChanged = v => prefs.BackgroundNotificationsEnabled = v,
                                    },
                                },
                                new ListCell
                                {
                                    Title = "Notification Tier",
                                    Children =
                                    [
                                        new Segmented
                                        {
                                            Value = tierValue,
                                            FullWidth = true,
                                            ValueChanged = v =>
                                            {
                                                prefs.NotificationTier = v switch
                                                {
                                                    "action" => MobileNotificationTier.ActionRequiredOnly,
                                                    "silent" => MobileNotificationTier.Silent,
                                                    _ => MobileNotificationTier.All,
                                                };
                                            },
                                            Items =
                                            [
                                                new SegmentedItem("all", "All"),
                                                new SegmentedItem("action", "Action Only"),
                                                new SegmentedItem("silent", "Silent"),
                                            ],
                                        },
                                    ],
                                },
                            ],
                        },
                        new ListGroup
                        {
                            Header = MobileLangResources.Get(MobileLangResourceKind.SettingsSectionUpdates),
                            Inset = true,
                            Children =
                            [
                                new ListItem
                                {
                                    Title = MobileLangResources.Get(MobileLangResourceKind.UpdateRowTitle),
                                    Description = $"v{MobileHost.Updater.InstalledVersion}",
                                    Icon = ArcIcons.Download,
                                    ShowChevron = true,
                                    OnClick = _ => Navigator?.ShowUpdates(),
                                },
                            ],
                        },
                    ],
                },
            ],
        };
    }
}
