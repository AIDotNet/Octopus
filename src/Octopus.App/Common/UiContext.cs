using Avalonia.Threading;
using Octopus.App.Common.Abstractions;

namespace Octopus.App.Common;

/// <summary>
/// The one wrapper for getting work onto the UI thread. An instance runs work on the thread a view model was created
/// on (the UI thread in the app, inline when there is no synchronization context, as in a plain unit test), which is
/// what watcher callbacks from a background thread need. The static members route through <see cref="UiDispatcher.Current"/>.
/// </summary>
internal sealed class UiContext
{
    private readonly SynchronizationContext? _context = SynchronizationContext.Current;

    public void Post(Action action)
    {
        if (_context is null)
        {
            action();
            return;
        }
        _context.Post(static s => ((Action)s!)(), action);
    }

    /// <summary>Runs the action now when already on the UI thread, otherwise posts it.</summary>
    public static void Run(Action action) => UiDispatcher.Run(action);

    /// <summary>Posts the action to the UI thread (at the given UI-agnostic priority), even when already on it.</summary>
    public static void PostToUi(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal) =>
        UiDispatcher.Current.Post(action, priority);

    /// <summary>Legacy Avalonia overload; forwards to <see cref="UiDispatcher.Current"/> with the mapped priority.</summary>
    public static void PostToUi(Action action, DispatcherPriority priority) =>
        UiDispatcher.Current.Post(action, AvaloniaUiDispatcher.FromAvaloniaPriority(priority));
}
