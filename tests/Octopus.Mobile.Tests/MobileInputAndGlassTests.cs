using AwA.Arc.Special;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Mobile.Common.Ui;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class MobileInputAndGlassTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Glass_uses_host_backdrop_preference(bool reduced)
    {
        var previous = MobileHost.PreferReducedGlassEffects;
        try
        {
            MobileHost.PreferReducedGlassEffects = reduced;
            using var phone = new Phone(useMainTabsRoot: true);
            Assert.Equal(reduced, Assert.Single(phone.Screen.Components<GlassTabBar>()).NoBackdrop);
            using var screen = new Screen(new MGlass());
            Assert.Equal(reduced, Assert.Single(screen.Components<GlassCard>()).NoBackdrop);
        }
        finally
        {
            MobileHost.PreferReducedGlassEffects = previous;
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void Retapping_focused_field_reopens_keyboard_only_when_editable(bool multiline, bool readOnly)
    {
        using var screen = new Screen(multiline ? new MTextArea { ReadOnly = readOnly } : new MTextField { ReadOnly = readOnly });
        var keyboard = new Keyboard();
        screen.Host.Root.Input.TextInputMethod = keyboard;
        var input = Assert.Single(screen.Elements().OfType<InputElement>());
        Assert.True(input.Focus());
        keyboard.Hide();
        screen.Tap(input);
        Assert.Equal(!readOnly, keyboard.Visible);
    }

    private sealed class Keyboard : TextInputMethod
    {
        public bool Visible { get; private set; }
        protected override void OnClientChanged(ITextInputClient? oldClient, ITextInputClient? newClient) { }
        public override void Show() => Visible = true;
        public override void Hide() => Visible = false;
    }
}
