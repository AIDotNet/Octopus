using Octopus.Mobile.Common.Ui;

namespace Octopus.Mobile.Shell;

/// <summary>Repeats a page's refresh while that page is on top and the app is in front.</summary>
public sealed class PageRefresh
{
    private readonly UiTimer _timer;
    private bool _isOpen;
    private bool _isCovered;

    public PageRefresh(TimeSpan interval, Action refresh) => _timer = new UiTimer(interval, () =>
    {
        if (!MobileHost.IsBackgrounded) refresh();
    });

    public bool IsRunning => _timer.IsEnabled;

    /// <summary>Whether what the page shows is seen right now.</summary>
    public bool IsShown => _isOpen && !_isCovered && !MobileHost.IsBackgrounded;

    public void Open()
    {
        if (_isOpen) return;
        _isOpen = true;
        MobileHost.Backgrounded += OnAppMoved;
        MobileHost.Foregrounded += OnAppMoved;
        Update();
    }

    public void Close()
    {
        if (!_isOpen) return;
        _isOpen = false;
        MobileHost.Backgrounded -= OnAppMoved;
        MobileHost.Foregrounded -= OnAppMoved;
        Update();
    }

    public void Cover()
    {
        _isCovered = true;
        Update();
    }

    public void Reveal()
    {
        _isCovered = false;
        Update();
    }

    private void OnAppMoved() => UiDispatcher.Post(Update);

    private void Update()
    {
        if (IsShown) _timer.Start();
        else _timer.Stop();
    }
}
