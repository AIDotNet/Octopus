using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows.Input;
using AwAUI.UI;
using Component = AwAUI.UI.Component;
using Octopus.Mobile.Localization;

namespace Octopus.Mobile.Common.Ui;

/// <summary>
/// A component that shows a view model. Everything it reads goes through <see cref="Watch{T}"/> (rows, nested view
/// models) or <see cref="Run"/> (commands); a change in any of them rebuilds the component once in the next frame.
/// Rows that change often (a streamed message) are components of their own, so only they rebuild.
/// </summary>
public abstract class ModelView<TModel> : Component where TModel : class
{
    private readonly HashSet<object> _subscribed = new(ReferenceEqualityComparer.Instance);
    private HashSet<object> _seen = new(ReferenceEqualityComparer.Instance);
    private HashSet<object> _seenBefore = new(ReferenceEqualityComparer.Instance);
    private HashSet<string>? _opened;
    private TModel? _model;
    private int _invalidatePending;
    private bool _deferredRefresh;

    /// <summary>The view model shown.</summary>
    public TModel Vm
    {
        get => _model ?? throw new InvalidOperationException($"{GetType().Name} has no view model.");
        set => _model = value;
    }

    protected bool HasModel => _model is not null;

    /// <summary>The short notices of this view; its markup shows them with <see cref="MToast"/>.</summary>
    protected internal ToastQueue Toasts => field ??= new ToastQueue();

    protected override void OnMount()
    {
        base.OnMount();
        MobileLanguage.Changed += Refresh;
        MobilePreferences.Current.Changed += Refresh;
    }

    protected override void OnUnmount()
    {
        _deferredRefresh = false;
        MobileLanguage.Changed -= Refresh;
        MobilePreferences.Current.Changed -= Refresh;
        foreach (var item in _subscribed) Unsubscribe(item);
        _subscribed.Clear();
        _seen.Clear();
        _seenBefore.Clear();
        base.OnUnmount();
    }

    /// <summary>Called first in every build: lets go of what the builds before did not read any more.</summary>
    protected TModel BeginWatch()
    {
        foreach (var item in _seenBefore)
        {
            if (_seen.Contains(item) || !_subscribed.Remove(item)) continue;
            Unsubscribe(item);
        }
        (_seen, _seenBefore) = (_seenBefore, _seen);
        _seen.Clear();
        return Watch(Vm);
    }

    /// <summary>Rebuilds this component when <paramref name="source"/> changes; returns it for use in the markup.</summary>
    protected T Watch<T>(T source)
    {
        if (source is null or string || source.GetType().IsValueType) return source;
        if (!_seen.Add(source) || !_subscribed.Add(source)) return source;
        if (source is INotifyPropertyChanged properties) properties.PropertyChanged += OnPropertyChanged;
        if (source is INotifyCollectionChanged items) items.CollectionChanged += OnCollectionChanged;
        if (source is ICommand command) command.CanExecuteChanged += OnCanExecuteChanged;
        return source;
    }

    /// <summary>
    /// Given to <c>UseEffect</c> as its only dependency: the effect then runs after every build. Without any dependency
    /// it would run after the first one only.
    /// </summary>
    protected static object EveryBuild => new();

    /// <summary>A text of the app in its language.</summary>
    protected static string L(MobileLangResourceKind text) => MobileLangResources.Get(text);

    /// <summary>One inline style declaration, or nothing for a value that is not set.</summary>
    protected static string Css(string property, UiBrush? value) => value is null ? "" : $"{property}: {value.Css};";

    protected static string Css(string property, double value, string unit = "px") =>
        double.IsNaN(value) ? "" : FormattableString.Invariant($"{property}: {value:0.###}{unit};");

    protected static string Css(string property, string? value) => string.IsNullOrEmpty(value) ? "" : $"{property}: {value};";

    /// <summary>A click handler that runs a command, if it may run then.</summary>
    protected static Action<PointerEvent> Run(ICommand? command, object? parameter = null) => _ => Execute(command, parameter);

    protected static void Execute(ICommand? command, object? parameter = null)
    {
        if (command?.CanExecute(parameter) == true) command.Execute(parameter);
    }

    /// <summary>Whether a control for <paramref name="command"/> shows as disabled.</summary>
    protected bool Off(ICommand? command, object? parameter = null) => command is null || !Watch(command).CanExecute(parameter);

    /// <summary>
    /// True once <paramref name="open"/> was true: an overlay is only built when it first opens, and stays after that so
    /// that it can animate out.
    /// </summary>
    protected bool Once(bool open, string name)
    {
        if (open) (_opened ??= new(StringComparer.Ordinal)).Add(name);
        return _opened?.Contains(name) == true;
    }

    /// <summary>When true, <see cref="Refresh"/> coalesces into a single rebuild once the view is visible again.</summary>
    protected virtual bool ShouldDeferRefresh => false;

    /// <summary>Asks for a rebuild from any thread; many changes in a row cost one.</summary>
    protected void Refresh()
    {
        if (ShouldDeferRefresh)
        {
            _deferredRefresh = true;
            return;
        }
        if (UiDispatcher.CheckAccess())
        {
            if (IsMounted) Invalidate();
            return;
        }
        if (Interlocked.Exchange(ref _invalidatePending, 1) != 0) return;
        UiDispatcher.Post(() =>
        {
            Interlocked.Exchange(ref _invalidatePending, 0);
            if (ShouldDeferRefresh)
            {
                _deferredRefresh = true;
                return;
            }
            if (IsMounted) Invalidate();
        });
    }

    protected void FlushDeferredRefresh()
    {
        if (!_deferredRefresh || ShouldDeferRefresh) return;
        _deferredRefresh = false;
        Refresh();
    }

    /// <summary>For what a page does besides drawing when its view model changes (scrolling, focus).</summary>
    protected virtual void OnModelChanged(object? sender, string? propertyName)
    {
    }

    protected override bool PropsEqual(Component other) =>
        other is ModelView<TModel> view && ReferenceEquals(view._model, _model);

    protected override void AdoptProps(Component other) => _model = ((ModelView<TModel>)other)._model;

    private void OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        OnModelChanged(sender, e.PropertyName);
        Refresh();
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => Refresh();

    private void OnCanExecuteChanged(object? sender, EventArgs e) => Refresh();

    private void Unsubscribe(object item)
    {
        if (item is INotifyPropertyChanged properties) properties.PropertyChanged -= OnPropertyChanged;
        if (item is INotifyCollectionChanged items) items.CollectionChanged -= OnCollectionChanged;
        if (item is ICommand command) command.CanExecuteChanged -= OnCanExecuteChanged;
    }
}
