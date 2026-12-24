namespace Octopus.Mobile.Common.Ui;

/// <summary>
/// Brings the code after an <c>await</c> in a view model back to the UI thread. AwAUI installs no synchronization
/// context, so without this one every command would go on in the thread pool and change collections while a page is
/// being built from them.
/// </summary>
public sealed class UiSynchronizationContext : SynchronizationContext
{
    /// <summary>Installs the context on the calling thread, which must be the UI thread.</summary>
    public static void Install()
    {
        if (Current is not UiSynchronizationContext) SetSynchronizationContext(new UiSynchronizationContext());
    }

    public override void Post(SendOrPostCallback d, object? state) => UiDispatcher.Post(() =>
    {
        // The dispatcher may run on a thread the context was not installed on yet (a head that starts its own UI loop).
        Install();
        d(state);
    });

    public override void Send(SendOrPostCallback d, object? state)
    {
        if (UiDispatcher.CheckAccess()) d(state);
        else UiDispatcher.InvokeAsync(() => d(state)).GetAwaiter().GetResult();
    }

    public override SynchronizationContext CreateCopy() => this;
}
