using AwAUI.Platform;
using AwAUI.UI;

namespace Octopus.App.AwAUI.Shell;

public enum AwShellShortcutCommand
{
    None,
    OpenQuickJump,
    OpenQuickJumpCommands,
    ToggleSettings,
    ToggleLeftSidebar,
    ToggleRightPanel,
    NewTab,
    CloseActiveTab,
    SplitWorkspaceRight,
    Escape,
}

public enum AwShellOverlayKind
{
    None,
    BotModal,
    SignInOverlay,
    QuickJumpPalette,
    LayoutCustomizer,
    AccountMenu,
    DeviceSwitcher,
    Launcher,
    QrPairing,
    Settings,
}

/// <summary>
/// Action callbacks invoked by <see cref="AwShellKeyboardDispatcher"/> when a global workbench shortcut matches.
/// </summary>
public sealed class AwShellShortcutActions
{
    public Action? OpenQuickJump { get; init; }

    public Action? OpenQuickJumpCommands { get; init; }

    public Action? ToggleSettings { get; init; }

    public Action? ToggleLeftSidebar { get; init; }

    public Action? ToggleRightPanel { get; init; }

    public Action? NewTab { get; init; }

    public Action? CloseActiveTab { get; init; }

    public Action? SplitWorkspaceRight { get; init; }

    public Func<bool>? DismissTopmostOverlay { get; init; }
}

/// <summary>
/// Snapshot of active shell overlay states used by <see cref="AwShellKeyboardDispatcher.ResolveTopmostOverlay"/>
/// to enforce the deterministic Escape dismissal priority stack.
/// </summary>
public readonly record struct AwShellOverlaySnapshot(
    bool HasActiveBotModal = false,
    bool IsSignInOverlayOpen = false,
    bool IsQuickJumpOpen = false,
    bool IsLayoutCustomizerOpen = false,
    bool IsAccountMenuOpen = false,
    bool IsDeviceSwitcherOpen = false,
    bool IsLauncherOpen = false,
    bool IsQrPairingOpen = false,
    bool IsSettingsOpen = false);

/// <summary>
/// Global keyboard shortcut resolver and dispatcher for <see cref="OctopusAwShell"/>.
/// Uses the OS primary modifier (<see cref="KeyModifiers.Meta"/> on macOS, <see cref="KeyModifiers.Control"/> on Windows/Linux)
/// and enforces strict Escape overlay dismissal priority.
/// </summary>
public static class AwShellKeyboardDispatcher
{
    public static AwShellShortcutCommand ResolveCommand(KeyEvent keyEvent, bool? useMacConventions = null)
    {
        ArgumentNullException.ThrowIfNull(keyEvent);
        if (keyEvent.DefaultPrevented || keyEvent.IsRepeat)
        {
            return AwShellShortcutCommand.None;
        }

        return ResolveCommand(keyEvent.PhysicalKey, keyEvent.Key, keyEvent.Modifiers, useMacConventions);
    }

    public static AwShellShortcutCommand ResolveCommand(
        PhysicalKey physicalKey,
        string? key,
        KeyModifiers modifiers,
        bool? useMacConventions = null)
    {
        var isMac = useMacConventions ?? Shortcuts.UseMacConventions;
        var primary = isMac ? KeyModifiers.Meta : KeyModifiers.Control;
        var disallowed = (isMac ? KeyModifiers.Control : KeyModifiers.Meta) | KeyModifiers.AltGraph;

        if ((physicalKey == PhysicalKey.Escape || string.Equals(key, "Escape", StringComparison.OrdinalIgnoreCase))
            && (modifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta | KeyModifiers.AltGraph)) == KeyModifiers.None)
        {
            return AwShellShortcutCommand.Escape;
        }

        if ((modifiers & primary) == KeyModifiers.None || (modifiers & disallowed) != KeyModifiers.None)
        {
            return AwShellShortcutCommand.None;
        }

        var hasShift = (modifiers & KeyModifiers.Shift) != KeyModifiers.None;
        var hasAlt = (modifiers & KeyModifiers.Alt) != KeyModifiers.None;
        var effectiveKey = Shortcuts.ShortcutKey(physicalKey, key);

        if (effectiveKey == PhysicalKey.KeyP || string.Equals(key, "p", StringComparison.OrdinalIgnoreCase))
        {
            if (hasAlt)
            {
                return AwShellShortcutCommand.None;
            }

            return hasShift ? AwShellShortcutCommand.OpenQuickJumpCommands : AwShellShortcutCommand.OpenQuickJump;
        }

        if (physicalKey == PhysicalKey.Comma || string.Equals(key, ",", StringComparison.Ordinal))
        {
            return !hasShift && !hasAlt ? AwShellShortcutCommand.ToggleSettings : AwShellShortcutCommand.None;
        }

        if (effectiveKey == PhysicalKey.KeyB || string.Equals(key, "b", StringComparison.OrdinalIgnoreCase))
        {
            return hasShift || hasAlt ? AwShellShortcutCommand.ToggleRightPanel : AwShellShortcutCommand.ToggleLeftSidebar;
        }

        if (effectiveKey == PhysicalKey.KeyT || string.Equals(key, "t", StringComparison.OrdinalIgnoreCase))
        {
            return !hasShift && !hasAlt ? AwShellShortcutCommand.NewTab : AwShellShortcutCommand.None;
        }

        if (effectiveKey == PhysicalKey.KeyW || string.Equals(key, "w", StringComparison.OrdinalIgnoreCase))
        {
            return !hasShift && !hasAlt ? AwShellShortcutCommand.CloseActiveTab : AwShellShortcutCommand.None;
        }

        if (physicalKey == PhysicalKey.Backslash || string.Equals(key, "\\", StringComparison.Ordinal))
        {
            return !hasShift && !hasAlt ? AwShellShortcutCommand.SplitWorkspaceRight : AwShellShortcutCommand.None;
        }

        return AwShellShortcutCommand.None;
    }

    /// <summary>
    /// Returns the topmost open overlay according to the strict Escape priority order:
    /// BotModal → SignInOverlay → QuickJumpPalette → LayoutCustomizer → AccountMenu →
    /// DeviceSwitcher → Launcher → QrPairing → Settings.
    /// </summary>
    public static AwShellOverlayKind ResolveTopmostOverlay(in AwShellOverlaySnapshot snapshot)
    {
        if (snapshot.HasActiveBotModal) return AwShellOverlayKind.BotModal;
        if (snapshot.IsSignInOverlayOpen) return AwShellOverlayKind.SignInOverlay;
        if (snapshot.IsQuickJumpOpen) return AwShellOverlayKind.QuickJumpPalette;
        if (snapshot.IsLayoutCustomizerOpen) return AwShellOverlayKind.LayoutCustomizer;
        if (snapshot.IsAccountMenuOpen) return AwShellOverlayKind.AccountMenu;
        if (snapshot.IsDeviceSwitcherOpen) return AwShellOverlayKind.DeviceSwitcher;
        if (snapshot.IsLauncherOpen) return AwShellOverlayKind.Launcher;
        if (snapshot.IsQrPairingOpen) return AwShellOverlayKind.QrPairing;
        if (snapshot.IsSettingsOpen) return AwShellOverlayKind.Settings;
        return AwShellOverlayKind.None;
    }

    public static bool Dispatch(KeyEvent keyEvent, AwShellShortcutActions actions, bool? useMacConventions = null)
    {
        ArgumentNullException.ThrowIfNull(keyEvent);
        ArgumentNullException.ThrowIfNull(actions);

        var command = ResolveCommand(keyEvent, useMacConventions);
        if (!Execute(command, actions))
        {
            return false;
        }

        keyEvent.PreventDefault();
        keyEvent.StopPropagation();
        return true;
    }

    public static bool Dispatch(
        PhysicalKey physicalKey,
        string? key,
        KeyModifiers modifiers,
        AwShellShortcutActions actions,
        bool? useMacConventions = null)
    {
        ArgumentNullException.ThrowIfNull(actions);
        var command = ResolveCommand(physicalKey, key, modifiers, useMacConventions);
        return Execute(command, actions);
    }

    public static bool Execute(AwShellShortcutCommand command, AwShellShortcutActions actions)
    {
        ArgumentNullException.ThrowIfNull(actions);
        switch (command)
        {
            case AwShellShortcutCommand.OpenQuickJump:
                if (actions.OpenQuickJump is null) return false;
                actions.OpenQuickJump();
                return true;

            case AwShellShortcutCommand.OpenQuickJumpCommands:
                if (actions.OpenQuickJumpCommands is null) return false;
                actions.OpenQuickJumpCommands();
                return true;

            case AwShellShortcutCommand.ToggleSettings:
                if (actions.ToggleSettings is null) return false;
                actions.ToggleSettings();
                return true;

            case AwShellShortcutCommand.ToggleLeftSidebar:
                if (actions.ToggleLeftSidebar is null) return false;
                actions.ToggleLeftSidebar();
                return true;

            case AwShellShortcutCommand.ToggleRightPanel:
                if (actions.ToggleRightPanel is null) return false;
                actions.ToggleRightPanel();
                return true;

            case AwShellShortcutCommand.NewTab:
                if (actions.NewTab is null) return false;
                actions.NewTab();
                return true;

            case AwShellShortcutCommand.CloseActiveTab:
                if (actions.CloseActiveTab is null) return false;
                actions.CloseActiveTab();
                return true;

            case AwShellShortcutCommand.SplitWorkspaceRight:
                if (actions.SplitWorkspaceRight is null) return false;
                actions.SplitWorkspaceRight();
                return true;

            case AwShellShortcutCommand.Escape:
                return actions.DismissTopmostOverlay?.Invoke() ?? false;

            default:
                return false;
        }
    }
}
