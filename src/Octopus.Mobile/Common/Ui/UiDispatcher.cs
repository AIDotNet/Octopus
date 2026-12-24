using AwAUI.Threading;
using AwAUI.UI;
using Octopus.Mobile.Platform;

namespace Octopus.Mobile.Common.Ui;

/// <summary>
/// The phone's UI thread as the view models and <c>RemoteWorkspace</c> see it. The platform heads attach their
/// dispatcher through <see cref="MobilePlatformBridge"/>; the desktop preview and headless tests fall back to the one
/// AwAUI registers for the process.
/// <para>
/// <see cref="Post"/> is asynchronous whenever a dispatcher is attached, even on the UI thread. Callers must not read
/// state set by the posted action right after the call: that worked in tests without a dispatcher and silently lost
/// stream updates on real devices.
/// </para>
/// </summary>
public static class UiDispatcher
{
    private static volatile IDispatcher? s_override;

    /// <summary>Forces a dispatcher (tests that need a real asynchronous UI queue); null restores the default lookup.</summary>
    internal static IDispatcher? Override
    {
        get => s_override;
        set => s_override = value;
    }

    private static IDispatcher? Current =>
        s_override ?? MobileHost.PlatformBridge?.Platform?.Dispatcher ?? Reactive.DefaultDispatcher;

    /// <summary>False in plain unit tests, where everything runs inline on the calling thread.</summary>
    public static bool IsAttached => Current is not null;

    public static bool CheckAccess() => Current?.CheckAccess() ?? true;

    public static void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (Current is { } dispatcher) dispatcher.Post(action);
        else action();
    }

    /// <summary>Runs <paramref name="action"/> now when already on the UI thread, otherwise posts it.</summary>
    public static void Run(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (CheckAccess()) action();
        else Post(action);
    }

    public static Task InvokeAsync(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return InvokeAsync(() =>
        {
            action();
            return true;
        });
    }

    public static Task<T> InvokeAsync<T>(Func<T> function)
    {
        ArgumentNullException.ThrowIfNull(function);
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Run(() =>
        {
            try { completion.SetResult(function()); }
            catch (OperationCanceledException e) { completion.SetCanceled(e.CancellationToken); }
            // The caller awaits the task and gets the exception there; it must not also escape into the UI loop.
            catch (Exception e) { completion.SetException(e); }
        });
        return completion.Task;
    }

    public static async Task InvokeAsync(Func<Task> function)
    {
        ArgumentNullException.ThrowIfNull(function);
        await await InvokeAsync<Task>(function).ConfigureAwait(false);
    }
}
