using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Octopus.App.AgentGui;

internal sealed class ComposerIdleCaret
{
    private static readonly TimeSpan DefaultIdleDelay = TimeSpan.FromSeconds(30);

    private readonly TextBox _input;
    private readonly TimeSpan _idleDelay;
    private readonly List<Visual> _visibilityAncestors = new();
    private TextPresenter? _presenter;
    private IDisposable? _idleCallback;
    private IDisposable? _steadyCaretOverride;
    private TextPresenter? _pendingCaretRestart;
    private bool _hostVisible = true;
    private int _generation;

    public ComposerIdleCaret(TextBox input) : this(input, DefaultIdleDelay)
    {
    }

    internal ComposerIdleCaret(TextBox input, TimeSpan idleDelay)
    {
        _input = input;
        _idleDelay = idleDelay;
        Start();
    }

    public void SetHostVisible(bool visible)
    {
        if (_hostVisible == visible) return;
        _hostVisible = visible;
        if (visible)
        {
            RestoreAndRearm();
            return;
        }
        ClearIdleWorkForHidden();
    }

    private void Start()
    {
        _input.AddHandler(InputElement.KeyDownEvent, (_, _) => OnActivity(), RoutingStrategies.Tunnel, handledEventsToo: true);
        _input.AddHandler(InputElement.PointerPressedEvent, (_, _) => OnActivity(), RoutingStrategies.Tunnel, handledEventsToo: true);
        _input.GotFocus += (_, _) => OnActivity();
        _input.LostFocus += (_, _) => ClearIdleWorkAndDiscardRestart();
        _input.AttachedToVisualTree += (_, _) => OnAttached();
        _input.DetachedFromVisualTree += (_, _) => OnDetached();
        _input.TemplateApplied += OnTemplateApplied;
        _input.PropertyChanged += OnInputPropertyChanged;
        AttachPresenter(FindPresenter());
        SubscribeVisibilityAncestors();
        Rearm();
    }

    private void OnInputPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TextBox.TextProperty)
        {
            OnActivity();
            return;
        }
        if (e.Property == Visual.IsVisibleProperty)
        {
            OnVisibilityChanged();
            return;
        }
        if (e.Property == TextBox.IsReadOnlyProperty
            || e.Property == InputElement.IsEnabledProperty
            || e.Property == InputElement.IsEffectivelyEnabledProperty)
        {
            RestoreAndRearm();
        }
    }

    private void OnVisibilityAncestorPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Visual.IsVisibleProperty)
        {
            OnVisibilityChanged();
        }
    }

    private void OnPresenterPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TextPresenter.PreeditTextProperty)
        {
            OnActivity();
        }
    }

    private void OnTemplateApplied(object? sender, TemplateAppliedEventArgs e)
    {
        ClearIdleWorkAndDiscardRestart();
        DetachPresenter();
        AttachPresenter(e.NameScope.Find<TextPresenter>("PART_TextPresenter"));
        if (_presenter is not null && CanShowCaret(_presenter))
        {
            _presenter.ShowCaret();
        }
        Rearm();
    }

    private void OnAttached()
    {
        AttachPresenter(FindPresenter());
        SubscribeVisibilityAncestors();
        RestoreAndRearm();
    }

    private void OnDetached()
    {
        ClearIdleWorkAndDiscardRestart();
        DetachPresenter();
        UnsubscribeVisibilityAncestors();
    }

    private void OnVisibilityChanged()
    {
        if (_input.IsEffectivelyVisible)
        {
            RestoreAndRearm();
            return;
        }
        ClearIdleWorkForHidden();
    }

    private void OnActivity()
    {
        var wakingFromIdle = _steadyCaretOverride is not null;
        EndSteadyCaret();
        if (wakingFromIdle)
        {
            TryRestartPendingCaret();
        }
        Rearm();
    }

    private void RestoreAndRearm()
    {
        EndSteadyCaret();
        TryRestartPendingCaret();
        Rearm();
    }

    private void ClearIdleWorkForHidden()
    {
        CancelIdleTimer();
        EndSteadyCaret();
    }

    private void ClearIdleWorkAndDiscardRestart()
    {
        CancelIdleTimer();
        EndSteadyCaret();
        _pendingCaretRestart = null;
    }

    private void EndSteadyCaret()
    {
        if (_steadyCaretOverride is null) return;
        var presenter = _presenter;
        DisposeSteadyCaretOverride();
        if (presenter is not null)
        {
            _pendingCaretRestart = presenter;
        }
    }

    private void DisposeSteadyCaretOverride()
    {
        _steadyCaretOverride?.Dispose();
        _steadyCaretOverride = null;
    }

    private void TryRestartPendingCaret()
    {
        if (_pendingCaretRestart is not { } presenter) return;
        if (!ReferenceEquals(presenter, _presenter))
        {
            _pendingCaretRestart = null;
            return;
        }
        if (!CanShowCaret(presenter)) return;
        _pendingCaretRestart = null;
        presenter.ShowCaret();
    }

    private void Rearm()
    {
        CancelIdleTimer();
        if (!IsEligible()) return;
        var generation = _generation;
        _idleCallback = DispatcherTimer.RunOnce(() => EnterIdle(generation), _idleDelay, DispatcherPriority.Background);
    }

    private void CancelIdleTimer()
    {
        _generation++;
        _idleCallback?.Dispose();
        _idleCallback = null;
    }

    private void EnterIdle(int generation)
    {
        if (generation != _generation) return;
        _idleCallback = null;
        if (!IsEligible() || _presenter is not { } presenter) return;
        DisposeSteadyCaretOverride();
        _pendingCaretRestart = null;
        _steadyCaretOverride = presenter.SetValue(TextPresenter.CaretBlinkIntervalProperty, TimeSpan.Zero, BindingPriority.Animation);
        presenter.ShowCaret();
    }

    private bool IsEligible()
    {
        return _hostVisible
            && _input.IsFocused
            && _input.IsEffectivelyVisible
            && _input.IsAttachedToVisualTree()
            && _input.IsEffectivelyEnabled
            && !_input.IsReadOnly
            && string.IsNullOrEmpty(_input.Text)
            && _presenter is not null
            && string.IsNullOrEmpty(_presenter.PreeditText)
            && _presenter.CaretBlinkInterval > TimeSpan.Zero;
    }

    private bool CanShowCaret(TextPresenter presenter) =>
        _hostVisible
        && _input.IsFocused
        && _input.IsEffectivelyVisible
        && _input.IsAttachedToVisualTree()
        && presenter.IsEffectivelyVisible
        && presenter.IsAttachedToVisualTree();

    private TextPresenter? FindPresenter() =>
        _input.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault(p => p.Name == "PART_TextPresenter");

    private void SubscribeVisibilityAncestors()
    {
        UnsubscribeVisibilityAncestors();
        if (!_input.IsAttachedToVisualTree()) return;
        foreach (var ancestor in _input.GetVisualAncestors())
        {
            ancestor.PropertyChanged += OnVisibilityAncestorPropertyChanged;
            _visibilityAncestors.Add(ancestor);
        }
    }

    private void UnsubscribeVisibilityAncestors()
    {
        foreach (var ancestor in _visibilityAncestors)
        {
            ancestor.PropertyChanged -= OnVisibilityAncestorPropertyChanged;
        }
        _visibilityAncestors.Clear();
    }

    private void AttachPresenter(TextPresenter? presenter)
    {
        if (ReferenceEquals(_presenter, presenter)) return;
        DetachPresenter();
        _presenter = presenter;
        _presenter?.PropertyChanged += OnPresenterPropertyChanged;
    }

    private void DetachPresenter()
    {
        if (ReferenceEquals(_pendingCaretRestart, _presenter))
        {
            _pendingCaretRestart = null;
        }
        _presenter?.PropertyChanged -= OnPresenterPropertyChanged;
        _presenter = null;
    }
}
