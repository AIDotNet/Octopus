using AwAUI.UI;
using Octopus.App.AwAUI.Shell;

namespace Octopus.App.AwAUI.Windows;

/// <summary>
/// Tracks live detached session windows created from <see cref="DetachedSessionWindowHost"/>,
/// manages focus and re-docking on window close, and degrades gracefully when no desktop
/// <see cref="DesktopApplicationLifetime"/> is active (e.g. headless node unit tests).
/// </summary>
public sealed class DetachedSessionWindowManager : IDisposable
{
    private readonly Dictionary<string, DetachedEntry> _entries = new(StringComparer.Ordinal);
    private bool _disposed;

    public int ActiveCount => _entries.Count;

    public IReadOnlyCollection<string> DetachedKeys => _entries.Keys;

    public event EventHandler? Changed;

    public bool IsDetached(string key) => !string.IsNullOrEmpty(key) && _entries.ContainsKey(key);

    public DetachedSessionWindowModel? FindModel(string key) =>
        !string.IsNullOrEmpty(key) && _entries.TryGetValue(key, out var entry) ? entry.Model : null;

    public Window? FindWindow(string key) =>
        !string.IsNullOrEmpty(key) && _entries.TryGetValue(key, out var entry) ? entry.Window : null;

    /// <summary>
    /// Detaches a session from its dock into a frameless standalone window via <see cref="DetachedSessionWindowHost"/>.
    /// Closing the detached window automatically re-docks the live content back into the main workspace.
    /// </summary>
    public bool Detach(
        DetachedSessionWindowModel model,
        Func<Node, Node?> detachFromDock,
        Action<Node?> reattachToDock,
        Window? owner = null,
        Node? rightDrawerContent = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(detachFromDock);
        ArgumentNullException.ThrowIfNull(reattachToDock);

        if (_entries.ContainsKey(model.Key))
        {
            Focus(model.Key);
            return true;
        }

        var placeholder = new DetachedSessionPlaceholderView
        {
            SessionTitle = model.Title,
            OnFocusWindow = () => Focus(model.Key),
            OnReattach = () => Reattach(model.Key),
        };

        var liveContent = detachFromDock(placeholder);
        if (liveContent is null)
        {
            return false;
        }

        var window = DetachedSessionWindowHost.CreateDetachedWindow(model, liveContent, rightDrawerContent, owner);
        var chrome = window.Content is DetachedSessionWindowHost host ? host.Chrome : null;

        void OnClosed(Window _) => CompleteReattach(model.Key, closeWindow: false);
        void OnModelCloseRequested(object? sender, EventArgs e)
        {
            // When running without a DesktopApplicationLifetime (headless MountNode tests), the window is not shown,
            // so Chrome.Close()/Window.Close() does not raise Closed; complete re-dock explicitly.
            if (!window.IsShown)
            {
                CompleteReattach(model.Key, closeWindow: false);
            }
        }

        var entry = new DetachedEntry(model, window, chrome, liveContent, reattachToDock, OnClosed, OnModelCloseRequested);
        _entries[model.Key] = entry;
        window.Closed += OnClosed;
        model.CloseRequested += OnModelCloseRequested;

        if (CanShowStandaloneWindows())
        {
            window.Show();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public bool Focus(string key)
    {
        if (_disposed || !_entries.TryGetValue(key, out var entry))
        {
            return false;
        }

        if (entry.Window.IsShown && !entry.Window.IsClosed)
        {
            if (entry.Chrome is not null)
            {
                entry.Chrome.RestoreForeground();
            }
            else
            {
                WindowsMinimizeRestoreGuard.EnsureRestoredAndForeground(entry.Window);
            }
        }

        return true;
    }

    public bool Reattach(string key) => CompleteReattach(key, closeWindow: true);

    public void CloseAll()
    {
        foreach (var key in _entries.Keys.ToList())
        {
            CompleteReattach(key, closeWindow: true);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CloseAll();
    }

    private static bool CanShowStandaloneWindows() =>
        Application.Current?.Lifetime is DesktopApplicationLifetime;

    private bool CompleteReattach(string key, bool closeWindow)
    {
        if (!_entries.Remove(key, out var entry))
        {
            return false;
        }

        entry.Window.Closed -= entry.ClosedHandler;
        entry.Model.CloseRequested -= entry.ModelCloseHandler;
        entry.Chrome?.Dispose();

        // Hand live content back to the main dock before closing the secondary window.
        entry.Window.Content = null;
        entry.ReattachToDock(entry.SessionContent);

        if (closeWindow && entry.Window.IsShown && !entry.Window.IsClosed)
        {
            entry.Window.Close();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private sealed record DetachedEntry(
        DetachedSessionWindowModel Model,
        Window Window,
        AwWindowChromeController? Chrome,
        Node SessionContent,
        Action<Node?> ReattachToDock,
        Action<Window> ClosedHandler,
        EventHandler ModelCloseHandler);
}
