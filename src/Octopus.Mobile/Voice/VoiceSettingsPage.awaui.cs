
namespace Octopus.Mobile.Voice;

/// <summary>The settings of voice input.</summary>
public partial class VoiceSettingsPage
{
    /// <summary>Left by the system's back as well as by the button: keep what was typed.</summary>
    protected override void Close() => Vm.Flush();
}
