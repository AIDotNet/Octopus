using Octopus.App.AgentGui;
using Octopus.App.Collab;
using Octopus.App.Common.Abstractions;
using Octopus.App.Dialogs;
using Octopus.App.Fleet;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>The question before work reaches a production machine, and the skill that makes looks.</summary>
public sealed class FleetDispatchGateTests
{
    private static readonly DeviceDispatchRequest Deploy = new("prod", "Server", "item-1", "Lead", "claude", null, "Deploy", IsFollowUp: false);

    [Fact]
    public async Task Work_waits_for_the_answer_and_is_counted_until_then()
    {
        var ct = TestContext.Current.CancellationToken;
        var dialogs = new AwDialogCoordinator();
        var gate = new AwDeviceDispatchGate(dialogs, InlineUiDispatcher.Instance);

        var first = gate.ConfirmAsync(Deploy, ct);
        await WaitForDialogAsync(dialogs, ct);
        Assert.Equal(1, gate.Waiting);
        Assert.False(first.IsCompleted);
        dialogs.Complete(true);
        Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(5), ct));

        var second = gate.ConfirmAsync(Deploy, ct);
        await WaitForDialogAsync(dialogs, ct);
        dialogs.Cancel();
        Assert.False(await second.WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal(0, gate.Waiting);
    }

    [Fact]
    public async Task Question_waits_for_another_dialog_and_does_not_replace_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var dialogs = new AwDialogCoordinator();
        var gate = new AwDeviceDispatchGate(dialogs, InlineUiDispatcher.Instance);
        var other = dialogs.ConfirmAsync("Delete?", "", "Delete", ct: ct);

        var asked = gate.ConfirmAsync(Deploy, ct);
        await Task.Delay(50, ct);
        Assert.False(other.IsCompleted);
        dialogs.Complete(true);
        Assert.True(await other.WaitAsync(TimeSpan.FromSeconds(5), ct));

        await WaitForDialogAsync(dialogs, ct);
        dialogs.Complete(true);
        Assert.True(await asked.WaitAsync(TimeSpan.FromSeconds(5), ct));
    }

    [Fact]
    public async Task Text_confirmed_in_the_workbench_passes_once_and_only_for_that_machine()
    {
        var ct = TestContext.Current.CancellationToken;
        var dialogs = new AwDialogCoordinator();
        var gate = new AwDeviceDispatchGate(dialogs, InlineUiDispatcher.Instance);
        using (gate.Approve("prod", "Deploy"))
        {
            Assert.True(await gate.ConfirmAsync(Deploy, ct));
            foreach (var other in new[] { Deploy, Deploy with { Text = "Drop the database" }, Deploy with { DeviceId = "prod-2" } })
            {
                var asked = gate.ConfirmAsync(other, ct);
                await WaitForDialogAsync(dialogs, ct);
                dialogs.Cancel();
                Assert.False(await asked.WaitAsync(TimeSpan.FromSeconds(5), ct));
            }
        }

        using (gate.Approve("prod", "Deploy"))
        {
        }

        var late = gate.ConfirmAsync(Deploy, ct);
        await WaitForDialogAsync(dialogs, ct);
        dialogs.Cancel();
        Assert.False(await late.WaitAsync(TimeSpan.FromSeconds(5), ct));
    }

    [Fact]
    public void Skill_reaches_the_agent_as_a_reminder_with_the_path_and_the_user_sees_only_their_text()
    {
        var composer = new AwComposerState();
        composer.AddSkill(AwBuiltinSkills.FleetAssets);
        composer.AddSkill(AwBuiltinSkills.FleetAssets);
        composer.AddSkill("not-a-skill");
        Assert.Equal([AwBuiltinSkills.FleetAssets], composer.Skills);

        var prompt = AwBuiltinSkills.Attach("Make a red robot", composer.Skills);
        var file = Path.Combine(AwBuiltinSkills.DirectoryOf(AwBuiltinSkills.FleetAssets)!, "SKILL.md");
        Assert.True(Path.IsPathFullyQualified(file) && File.Exists(file));
        Assert.StartsWith("Make a red robot\n\n<system-reminder>", prompt, StringComparison.Ordinal);
        Assert.Contains(file, prompt, StringComparison.Ordinal);
        Assert.Equal("Make a red robot", AwBuiltinSkills.Strip(prompt));
        Assert.Equal([AwBuiltinSkills.FleetAssets], AwBuiltinSkills.Read(prompt));

        composer.RemoveSkill(AwBuiltinSkills.FleetAssets);
        Assert.Equal("Make a red robot", AwBuiltinSkills.Attach("Make a red robot", composer.Skills));
        composer.CanUseSkills = false;
        composer.AddSkill(AwBuiltinSkills.FleetAssets);
        Assert.Empty(composer.Skills);
    }

    private static async Task WaitForDialogAsync(AwDialogCoordinator dialogs, CancellationToken cancellationToken)
    {
        for (var i = 0; i < 500 && !dialogs.IsOpen; i++) await Task.Delay(10, cancellationToken);
        Assert.True(dialogs.IsOpen);
    }
}
