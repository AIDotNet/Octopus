using System.Text;
using AwA.Arc.Terminal;
using Xunit;

namespace Octopus.Terminal.AwAUI.Tests;

public sealed class TerminalReplyTests
{
    private sealed class Replies : ITerminalEffects
    {
        public List<string> Sent { get; } = [];
        public void WriteToPty(ReadOnlySpan<byte> reply) => Sent.Add(Encoding.UTF8.GetString(reply));
        public void RenderHold(bool hold) { }
        public void TitleChanged(string title) { }
        public void Bell() { }
        public ClipboardWriteResult ClipboardWrite(ClipboardTarget target, string mimeType, ReadOnlySpan<byte> data) => ClipboardWriteResult.Denied;
        public ClipboardReadDecision ClipboardRead(in PendingClipboardRead request) => ClipboardReadDecision.Denied;
        public void SemanticPrompt(in SemanticPromptEvent e) { }
        public void UnknownOsc(ReadOnlySpan<byte> payload, bool truncated) { }
        public void FullReset() { }
    }

    /// <summary>An answer nobody asked for ends up on the shell's command line: ConPTY sends DA1 when it starts and reads one reply.</summary>
    [Theory]
    [InlineData("\x1b[c", "\x1b[?62;4;22;52c")]
    [InlineData("\x1b[0c", "\x1b[?62;4;22;52c")]
    [InlineData("\x1b[?u", "\x1b[?0u")]
    [InlineData("\x1b[>5u\x1b[?u", "\x1b[?5u")]
    [InlineData("\x1b[?2031$p", "\x1b[?2031;2$y")]
    [InlineData("\x1b[?2031h\x1b[?2031$p", "\x1b[?2031;1$y")]
    [InlineData("\x1b[>c", "\x1b[>1;10;0c")]
    [InlineData("\x1b[5n", "\x1b[0n")]
    [InlineData("\x1b[6n", "\x1b[1;1R")]
    [InlineData("\x1b[?6n", "\x1b[?1;1R")]
    [InlineData("\x1b[?2004$p", "\x1b[?2004;2$y")]
    public void Query_IsAnsweredExactlyOnce(string query, string reply)
    {
        var effects = new Replies();
        using var core = TerminalCore.Create(
            new TerminalCoreOptions(new TerminalSize(80, 24)) { Replies = new("Octopus", AdvertiseOsc52: true, ColorScheme.Dark) },
            effects);

        core.Write(Encoding.UTF8.GetBytes(query));

        Assert.Equal([reply], effects.Sent);
    }
}
