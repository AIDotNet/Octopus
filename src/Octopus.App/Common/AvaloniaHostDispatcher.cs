using Octopus.App.Common.Abstractions;
using Octopus.Runtime;

namespace Octopus.App.Common;

/// <summary>Wires <see cref="HostDispatcher"/> to the active <see cref="IUiDispatcher"/> when running inside <c>Octopus.App</c>.</summary>
internal sealed class AvaloniaHostDispatcher : IHostDispatcherBackend
{
    public static readonly AvaloniaHostDispatcher Instance = new(AvaloniaUiDispatcher.Instance);

    private readonly IUiDispatcher _dispatcher;

    public AvaloniaHostDispatcher(IUiDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        _dispatcher = dispatcher;
    }

    public bool CheckAccess() => _dispatcher.CheckAccess();

    public void Post(Action action) => _dispatcher.Post(action);

    public Task InvokeAsync(Action action, CancellationToken cancellationToken = default) =>
        _dispatcher.InvokeAsync(action, cancellationToken);

    public Task<T> InvokeAsync<T>(Func<T> func) => _dispatcher.InvokeAsync(func);

    public Task InvokeAsync(Func<Task> func) => _dispatcher.InvokeAsync(func);

    public Task<T> InvokeAsync<T>(Func<Task<T>> func) => _dispatcher.InvokeAsync(func);
}
