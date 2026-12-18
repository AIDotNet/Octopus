using Octopus.App.Common.Abstractions;

namespace Octopus.App.Collab.Sessions;

/// <summary>Runs work that touches projects or tabs on the UI thread (inline when already there or without an app).</summary>
internal static class CollabUi
{
    public static Task InvokeAsync(Action action) => UiDispatcher.Current.InvokeAsync(action);
}
