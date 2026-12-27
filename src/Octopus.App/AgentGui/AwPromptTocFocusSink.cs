using AwAUI.UI;

namespace Octopus.App.AgentGui;

/// <summary>
/// Invisible focus sink for the prompt TOC. Closing the panel unmounts the filter input that held
/// focus, and AwAUI markup elements (div) cannot expose a Ref, so the tab root cannot be refocused
/// from markup. This always-mounted zero-size div takes the focus back instead; keydown on it
/// bubbles to the tab root's @onkeydown handler, keeping its shortcuts and Esc alive after close.
/// </summary>
public sealed partial class AwPromptTocFocusSink : Component
{
    public Ref<Element> ElementRef { get; set; } = new();

    protected override Node Build() =>
        new Div
        {
            Ref = ElementRef,
            TabIndex = -1,
            Class = "aw-prompt-toc-focus-sink",
        };
}
