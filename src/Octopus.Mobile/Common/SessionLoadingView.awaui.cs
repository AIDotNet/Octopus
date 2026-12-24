using System.Windows.Input;
using Octopus.Mobile.Common.Ui;
using Octopus.Mobile.Localization;

namespace Octopus.Mobile.Common;

/// <summary>What is being loaded.</summary>
public enum SessionLoadingMode
{
    Conversation,
    Terminal,
}

/// <summary>
/// Shown while a session is opened. Opening usually takes a moment; only when it takes longer than that does it offer
/// to try again.
/// </summary>
public partial class SessionLoadingView
{
    private static readonly TimeSpan SlowThreshold = TimeSpan.FromSeconds(4);
    private IDisposable? _slow;
    private bool _isSlow;

    public SessionLoadingMode Mode { get; set; }
    public string? StatusText { get; set; }
    public string? LocationText { get; set; }
    public ICommand? RetryCommand { get; set; }
    public string? Name { get; set; }

    private string Status => !string.IsNullOrWhiteSpace(StatusText)
        ? StatusText
        : MobileLangResources.Get(Mode == SessionLoadingMode.Conversation
            ? MobileLangResourceKind.SessionLoadingConversationHint
            : MobileLangResourceKind.SessionLoadingTerminalHint);

    protected override void OnMount()
    {
        base.OnMount();
        StartWaiting();
    }

    protected override void OnUnmount()
    {
        _slow?.Dispose();
        _slow = null;
        base.OnUnmount();
    }

    private void StartWaiting()
    {
        _isSlow = false;
        _slow?.Dispose();
        _slow = UiTimer.RunOnce(() =>
        {
            _isSlow = true;
            if (IsMounted) Invalidate();
        }, SlowThreshold);
    }

    private void Retry()
    {
        if (RetryCommand?.CanExecute(null) == true) RetryCommand.Execute(null);
        StartWaiting();
        Invalidate();
    }
}
