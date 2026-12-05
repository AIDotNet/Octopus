namespace Octopus.App.Windows;

/// <summary>Stable key builders for sessions, Bot chats, and Bot Group rooms hosted in standalone windows.</summary>
public static class DetachedWindowKeys
{
    public static string ForItem(string itemId) => itemId;

    public static string ForBotGroup(string groupId, string? threadId) =>
        string.IsNullOrWhiteSpace(threadId) ? $"bot-group:{groupId}" : $"bot-group:{groupId}:{threadId}";
}

/// <summary>
/// Manages standalone session windows (<c>DetachedSessionWindow</c>) for project sessions, Bot chats/files,
/// and Bot Group rooms, including Floating Mini Capsule collapse/expand and clean handoff with the main dock.
/// </summary>
public interface IDetachedWindowService
{
    /// <summary>Raised whenever a detached window opens or closes for a target key.</summary>
    event EventHandler<string>? Changed;

    /// <summary>True when <paramref name="key"/> is currently hosted in an open detached window.</summary>
    bool IsDetached(string key);

    /// <summary>Opens a project item (Agent GUI, Terminal, File, Plugin) in its own standalone window, or focuses it if already open.</summary>
    bool OpenProjectItem(string itemId);

    /// <summary>Opens a local Bot chat or home file in its own standalone window, or focuses it if already open.</summary>
    bool OpenBotItem(string botId, string itemId);

    /// <summary>Opens a local Bot Group main room or thread in its own standalone window, or focuses it if already open.</summary>
    bool OpenBotGroup(string groupId, string? threadId = null);

    /// <summary>Activates (and expands if in mini capsule mode) an existing detached window for <paramref name="key"/>.</summary>
    bool FocusIfOpen(string key);

    /// <summary>Closes the detached window for <paramref name="key"/> if open, returning its live content to the main window unless shutting down.</summary>
    void CloseDetached(string key, bool reattachToMain = true);

    /// <summary>Closes every detached window cleanly when the application is shutting down.</summary>
    void CloseAllForShutdown();
}
