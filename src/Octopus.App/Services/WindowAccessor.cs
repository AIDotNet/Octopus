using Avalonia.Controls;

namespace Octopus.App.Services;

public sealed class WindowAccessor : IWindowAccessor
{
    private TopLevel? _window;

    public TopLevel? Window
    {
        get => _window;
        set
        {
            if (ReferenceEquals(_window, value)) return;
            _window = value;
            WindowChanged?.Invoke(this, value);
        }
    }

    public event EventHandler<TopLevel?>? WindowChanged;
}
