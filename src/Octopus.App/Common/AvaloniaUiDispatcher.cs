using Avalonia;
using Avalonia.Threading;
using Octopus.App.Common.Abstractions;

namespace Octopus.App.Common;

/// <summary>Default Avalonia implementation of <see cref="IUiDispatcher"/>.</summary>
public sealed class AvaloniaUiDispatcher : IUiDispatcher
{
    public static readonly AvaloniaUiDispatcher Instance = new();

    private AvaloniaUiDispatcher() { }

    public bool CheckAccess() => Application.Current is null || Dispatcher.UIThread.CheckAccess();

    public void Post(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (Application.Current is null)
        {
            action();
            return;
        }
        Dispatcher.UIThread.Post(action, ToAvaloniaPriority(priority));
    }

    public Task InvokeAsync(Action action) => InvokeAsync(action, CancellationToken.None);

    public Task InvokeAsync(Action action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        cancellationToken.ThrowIfCancellationRequested();
        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return Dispatcher.UIThread.InvokeAsync(action, DispatcherPriority.Normal, cancellationToken).GetTask();
    }

    public Task<T> InvokeAsync<T>(Func<T> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            return Task.FromResult(func());
        }
        return Dispatcher.UIThread.InvokeAsync(func).GetTask();
    }

    public Task InvokeAsync(Func<Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            return action();
        }
        return Dispatcher.UIThread.InvokeAsync(action);
    }

    public Task<T> InvokeAsync<T>(Func<Task<T>> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            return action();
        }
        return Dispatcher.UIThread.InvokeAsync(action);
    }

    public IUiTimer CreateTimer(TimeSpan interval, Action onTick, UiDispatchPriority priority = UiDispatchPriority.Normal)
    {
        ArgumentNullException.ThrowIfNull(onTick);
        if (Application.Current is null)
        {
            return new ThreadPoolUiTimer(this, interval, onTick, priority);
        }
        return new AvaloniaUiTimer(interval, onTick, ToAvaloniaPriority(priority));
    }

    internal static DispatcherPriority ToAvaloniaPriority(UiDispatchPriority priority) => priority switch
    {
        UiDispatchPriority.Background => DispatcherPriority.Background,
        UiDispatchPriority.Normal => DispatcherPriority.Normal,
        UiDispatchPriority.Loaded => DispatcherPriority.Loaded,
        UiDispatchPriority.Input => DispatcherPriority.Input,
        UiDispatchPriority.Render => DispatcherPriority.Render,
        UiDispatchPriority.Send => DispatcherPriority.Send,
        _ => DispatcherPriority.Normal,
    };

    internal static UiDispatchPriority FromAvaloniaPriority(DispatcherPriority priority)
    {
        if (priority == default || priority == DispatcherPriority.Default || priority == DispatcherPriority.Normal)
        {
            return UiDispatchPriority.Normal;
        }
        if (priority == DispatcherPriority.Background) return UiDispatchPriority.Background;
        if (priority == DispatcherPriority.Loaded) return UiDispatchPriority.Loaded;
        if (priority == DispatcherPriority.Input) return UiDispatchPriority.Input;
        if (priority == DispatcherPriority.Render) return UiDispatchPriority.Render;
        if (priority == DispatcherPriority.Send) return UiDispatchPriority.Send;
        return UiDispatchPriority.Normal;
    }

    private sealed class AvaloniaUiTimer : IUiTimer
    {
        private readonly DispatcherTimer _timer;
        private readonly Action _onTick;
        private bool _disposed;

        public AvaloniaUiTimer(TimeSpan interval, Action onTick, DispatcherPriority priority)
        {
            _onTick = onTick;
            _timer = new DispatcherTimer(priority)
            {
                Interval = interval > TimeSpan.Zero ? interval : TimeSpan.FromMilliseconds(1),
            };
            _timer.Tick += OnTimerTick;
        }

        public TimeSpan Interval
        {
            get => _timer.Interval;
            set => _timer.Interval = value > TimeSpan.Zero ? value : TimeSpan.FromMilliseconds(1);
        }

        public bool IsEnabled => !_disposed && _timer.IsEnabled;

        public void Start()
        {
            if (_disposed) return;
            _timer.Start();
        }

        public void Stop()
        {
            if (_disposed) return;
            _timer.Stop();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _timer.Stop();
            _timer.Tick -= OnTimerTick;
        }

        private void OnTimerTick(object? sender, EventArgs e)
        {
            if (!_disposed)
            {
                _onTick();
            }
        }
    }
}
