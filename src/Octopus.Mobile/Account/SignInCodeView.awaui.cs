using Octopus.Mobile.Common.Ui;

namespace Octopus.Mobile.Account;

/// <summary>The second step of every sign-in: the code, "Copy", "Open browser" and the wait.</summary>
public partial class SignInCodeView
{
    private async Task CopyCodeAsync()
    {
        var flow = Vm;
        if (flow.UserCode is { Length: > 0 } code && await this.CopyTextAsync(code)) flow.MarkCodeCopied();
    }
}
