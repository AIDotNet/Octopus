using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.Dialogs;
using Octopus.App.Shell;
using Xunit;

namespace Octopus.App.Tests;

public sealed class ModalShortcutGuardTests
{
    [Fact]
    public async Task Escape_with_focus_outside_modal_dismisses_modal_and_keeps_settings_open()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var shell = new OctopusAwShell
        {
            ThemeService = session.ThemeService,
        };
        using var mounted = session.MountNode(shell, new Size(1280, 800));

        shell.OpenSettings();
        session.PumpFrames(2);
        Assert.True(shell.IsSettingsOpen);

        // Case 1: Focus is null (outside the modal card) when the modal opens.
        var firstCloseTask = shell.Dialogs.AskCloseWindowActionAsync(ct);
        session.PumpFrames(2);
        Assert.True(shell.Dialogs.IsOpen);
        Assert.Null(mounted.Root.FocusManager.FocusedElement);

        mounted.Window.TypeKey(PhysicalKey.Escape, KeyModifiers.None);
        session.PumpFrames(2);
        Assert.False(shell.Dialogs.IsOpen);
        Assert.True(shell.IsSettingsOpen);
        Assert.True(firstCloseTask.IsCompletedSuccessfully);

        // Case 2: Focus is on the background shell root (outside the modal card).
        var shellElement = mounted.FindByAttribute("data-slot", "octopus-shell");
        Assert.NotNull(shellElement);
        Assert.True(shellElement.Focus());

        var secondCloseTask = shell.Dialogs.AskCloseWindowActionAsync(ct);
        session.PumpFrames(2);
        Assert.True(shell.Dialogs.IsOpen);
        Assert.Same(shellElement, mounted.Root.FocusManager.FocusedElement);

        mounted.Window.TypeKey(PhysicalKey.Escape, KeyModifiers.None);
        session.PumpFrames(2);
        Assert.False(shell.Dialogs.IsOpen);
        Assert.True(shell.IsSettingsOpen);
        Assert.True(secondCloseTask.IsCompletedSuccessfully);

        var firstResult = await firstCloseTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var secondResult = await secondCloseTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(AwCloseWindowDecision.Cancel, firstResult.Decision);
        Assert.Equal(AwCloseWindowDecision.Cancel, secondResult.Decision);
    }

    [Fact]
    public async Task TryDismissTopmostOverlay_dismisses_modal_before_quick_jump_and_settings()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var shell = new OctopusAwShell
        {
            ThemeService = session.ThemeService,
        };
        using var mounted = session.MountNode(shell, new Size(1280, 800));

        shell.OpenSettings();
        shell.QuickJumpState.Open();
        var closeTask = shell.Dialogs.AskCloseWindowActionAsync(ct);
        session.PumpFrames(2);

        Assert.True(shell.Dialogs.IsOpen);
        Assert.True(shell.QuickJumpState.IsOpen);
        Assert.True(shell.IsSettingsOpen);

        // 1. Highest z-order: modal dialog coordinator
        Assert.True(shell.TryDismissTopmostOverlay());
        session.PumpFrames(2);
        Assert.False(shell.Dialogs.IsOpen);
        Assert.True(shell.QuickJumpState.IsOpen);
        Assert.True(shell.IsSettingsOpen);

        // 2. Next: QuickJump palette
        Assert.True(shell.TryDismissTopmostOverlay());
        session.PumpFrames(2);
        Assert.False(shell.QuickJumpState.IsOpen);
        Assert.True(shell.IsSettingsOpen);

        // 3. Next: Settings overlay
        Assert.True(shell.TryDismissTopmostOverlay());
        session.PumpFrames(2);
        Assert.False(shell.IsSettingsOpen);

        // 4. Nothing remaining
        Assert.False(shell.TryDismissTopmostOverlay());

        var result = await closeTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(AwCloseWindowDecision.Cancel, result.Decision);
    }

    [Fact]
    public async Task Global_shortcuts_do_not_leak_through_while_modal_is_open()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        session.Settings.Update(static s =>
        {
            s.ShortcutOverrides["quickJump"] = "Mod+K;Mod+P";
        });

        var shell = new OctopusAwShell
        {
            ThemeService = session.ThemeService,
            Settings = session.Settings,
        };
        using var mounted = session.MountNode(shell, new Size(1280, 800));

        var closeTask = shell.Dialogs.AskCloseWindowActionAsync(ct);
        session.PumpFrames(2);
        Assert.True(shell.Dialogs.IsOpen);
        Assert.False(shell.IsSettingsOpen);
        Assert.False(shell.QuickJumpState.IsOpen);

        // 1. Focus outside the modal (on the shell root): global shortcuts are blocked.
        var shellElement = mounted.FindByAttribute("data-slot", "octopus-shell");
        Assert.NotNull(shellElement);
        Assert.True(shellElement.Focus());

        mounted.Window.TypeKey(PhysicalKey.Comma, Shortcuts.PrimaryModifier);
        mounted.Window.TypeKey(PhysicalKey.KeyK, Shortcuts.PrimaryModifier);
        mounted.Window.TypeKey(PhysicalKey.KeyP, Shortcuts.PrimaryModifier);
        session.PumpFrames(2);
        Assert.False(shell.IsSettingsOpen);
        Assert.False(shell.QuickJumpState.IsOpen);
        Assert.True(shell.Dialogs.IsOpen);

        // 2. Focus inside the modal card: bubbling to HandleShellKeyDown must not leak global shortcuts.
        var modalCard = mounted.FindByAttribute("data-slot", "modal-dialog-card");
        Assert.NotNull(modalCard);
        Assert.True(modalCard.Focus());

        mounted.Window.TypeKey(PhysicalKey.Comma, Shortcuts.PrimaryModifier);
        mounted.Window.TypeKey(PhysicalKey.KeyK, Shortcuts.PrimaryModifier);
        mounted.Window.TypeKey(PhysicalKey.KeyP, Shortcuts.PrimaryModifier);
        session.PumpFrames(2);
        Assert.False(shell.IsSettingsOpen);
        Assert.False(shell.QuickJumpState.IsOpen);
        Assert.True(shell.Dialogs.IsOpen);

        // 3. Direct HandleShortcut calls on the shell are also blocked while a modal is open.
        Assert.False(shell.HandleShortcut(PhysicalKey.Comma, ",", KeyModifiers.Meta, useMacConventions: true));
        Assert.False(shell.HandleShortcut(PhysicalKey.Comma, ",", KeyModifiers.Control, useMacConventions: false));
        Assert.False(shell.HandleShortcut(PhysicalKey.KeyK, "k", KeyModifiers.Meta, useMacConventions: true));
        Assert.False(shell.HandleShortcut(PhysicalKey.KeyK, "k", KeyModifiers.Control, useMacConventions: false));
        Assert.False(shell.IsSettingsOpen);
        Assert.False(shell.QuickJumpState.IsOpen);
        Assert.True(shell.Dialogs.IsOpen);

        // 4. Dismissing the modal with Escape restores normal global shortcut handling.
        mounted.Window.TypeKey(PhysicalKey.Escape, KeyModifiers.None);
        session.PumpFrames(2);
        Assert.False(shell.Dialogs.IsOpen);
        Assert.True(closeTask.IsCompletedSuccessfully);

        mounted.Window.TypeKey(PhysicalKey.Comma, Shortcuts.PrimaryModifier);
        session.PumpFrames(2);
        Assert.True(shell.IsSettingsOpen);

        mounted.Window.TypeKey(PhysicalKey.KeyK, Shortcuts.PrimaryModifier);
        session.PumpFrames(2);
        Assert.True(shell.QuickJumpState.IsOpen);

        var result = await closeTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(AwCloseWindowDecision.Cancel, result.Decision);
    }
}
