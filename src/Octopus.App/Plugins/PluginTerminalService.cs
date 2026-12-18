using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.App.Common.Abstractions;
using Octopus.App.Services;
using Octopus.Core.Projects;
using Octopus.Plugins.Runtime;
using Octopus.Terminal.Avalonia;
using TKCode.Terminal.Core;

namespace Octopus.App.Plugins;

/// <summary>
/// Live host implementation of <c>octopus.terminals.*</c> (Engine &gt;= 2.6.0).
/// Enforces <c>terminal.read</c>, <c>terminal.write</c>, and <c>terminal.create</c> permissions and keeps
/// PTY overhead at zero when no plugin subscribes to <c>terminals.data</c>: live output taps are only
/// attached while active <c>terminals.data</c> subscribers exist, coalescing output into 100 ms chunks
/// capped at 16 KB per chunk.
/// </summary>
public sealed class PluginTerminalService : IDisposable
{
    public const int MaxScreenTextChars = 512 * 1024;
    public const int MaxScreenTextLines = 5_000;
    public const int MaxSendTextChars = 64 * 1024;
    public const int MaxDataChunkBytes = 16 * 1024;
    public const int MaxLinkProvidersPerPlugin = 8;
    private static readonly TimeSpan DataFlushInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan LinkProviderTimeout = TimeSpan.FromMilliseconds(250);

    private readonly TerminalSessionRegistry _sessions;
    private readonly IProjectService _projects;
    private readonly IItemOpener _opener;
    private readonly PluginManager _manager;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, TrackedSession> _tracked = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Event, PluginHost Plugin, string SubKey), string?> _eventSubs = new();
    private readonly ConcurrentDictionary<(string PluginId, string ProviderId), (PluginHost Plugin, string Key)> _linkProviders = new();
    private bool _registryWired;
    private bool _disposed;

    public PluginTerminalService(
        TerminalSessionRegistry sessions,
        IProjectService projects,
        IItemOpener opener,
        PluginManager manager)
    {
        _sessions = sessions;
        _projects = projects;
        _opener = opener;
        _manager = manager;
    }

    // ---------------------------------------------------------------- request handlers

    public JsonArray List(PluginHost plugin)
    {
        plugin.Grants.Require("terminal.read");
        var activeItemId = _projects.Current?.ActiveItemId;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new JsonArray();

        foreach (var project in _projects.Projects)
        {
            foreach (var item in project.Items)
            {
                if (item.Kind != ProjectItemKind.Terminal) continue;
                seen.Add(item.Id);
                var session = _sessions.Find(item.Id);
                list.Add((JsonNode)BuildTerminalInfo(item.Id, project.Id, session?.Title ?? item.Title, session?.Spec.WorkingDirectory ?? project.Path, string.Equals(item.Id, activeItemId, StringComparison.Ordinal), session?.IsRunning ?? false));
            }
        }

        // Include any standalone/headless live terminal sessions present in the registry.
        foreach (var key in _sessions.Keys)
        {
            if (!seen.Add(key)) continue;
            if (_sessions.Find(key) is not { } session) continue;
            list.Add((JsonNode)BuildTerminalInfo(key, "", session.Title ?? key, session.Spec.WorkingDirectory, string.Equals(key, activeItemId, StringComparison.Ordinal), session.IsRunning));
        }

        return list;
    }

    public string GetScreenText(PluginHost plugin, string itemId, int? maxLines)
    {
        plugin.Grants.Require("terminal.read");
        var session = _sessions.Find(itemId)
            ?? throw new PluginApiException("NotFound", $"No running terminal session \"{itemId}\".");
        var text = session.ReadText();
        if (maxLines is { } requested)
        {
            var limit = Math.Clamp(requested, 1, MaxScreenTextLines);
            text = TakeLastLines(text, limit);
        }
        if (text.Length > MaxScreenTextChars)
        {
            text = text[^MaxScreenTextChars..];
        }
        return text;
    }

    public bool SendText(PluginHost plugin, string itemId, string text, bool enter)
    {
        plugin.Grants.Require("terminal.write");
        if (text.Length > MaxSendTextChars)
        {
            throw new PluginApiException("TooLarge", $"Terminal input exceeds the {MaxSendTextChars} character limit.");
        }
        var session = _sessions.Find(itemId)
            ?? throw new PluginApiException("NotFound", $"No running terminal session \"{itemId}\".");
        var payload = enter ? text + "\r" : text;
        return session.TrySend(payload);
    }

    public async Task<JsonObject> CreateAsync(PluginHost plugin, JsonObject? options)
    {
        plugin.Grants.Require("terminal.create");
        var title = options?["title"] is JsonValue tv && tv.TryGetValue<string>(out var t) ? t : null;
        var cwd = options?["cwd"] is JsonValue cv && cv.TryGetValue<string>(out var c) ? c : null;
        var command = options?["command"] is JsonValue cmdv && cmdv.TryGetValue<string>(out var cmd) ? cmd : null;

        var item = await UiDispatcher.Current.InvokeAsync(() =>
        {
            var opened = _opener.OpenTerminal(workingDirectory: cwd)
                ?? throw new PluginApiException("Unavailable", "No active project is open to create a terminal in.");
            if (!string.IsNullOrWhiteSpace(title))
            {
                _projects.SetItemTitle(opened.Id, title.Trim());
            }
            return opened;
        }).ConfigureAwait(false);

        if (!string.IsNullOrEmpty(command) && _sessions.Find(item.Id) is { } live)
        {
            live.TrySend(command + "\r");
        }

        var project = _projects.FindProjectOf(item.Id);
        var session = _sessions.Find(item.Id);
        return BuildTerminalInfo(
            item.Id,
            project?.Id ?? "",
            title ?? session?.Title ?? item.Title,
            cwd ?? session?.Spec.WorkingDirectory ?? project?.Path,
            isActive: true,
            isRunning: session?.IsRunning ?? false);
    }

    // ---------------------------------------------------------------- link providers

    public void RegisterLinkProvider(PluginHost plugin, string providerId, string handlerKey)
    {
        if (!plugin.Grants.Has("terminal.read"))
        {
            plugin.Write(PluginLogLevel.Warn, $"terminals.registerLinkProvider(\"{providerId}\"): requires \"terminal.read\" permission.");
            return;
        }
        var count = _linkProviders.Keys.Count(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal));
        if (count >= MaxLinkProvidersPerPlugin && !_linkProviders.ContainsKey((plugin.Id, providerId)))
        {
            plugin.Write(PluginLogLevel.Warn, $"terminals.registerLinkProvider(\"{providerId}\"): limit of {MaxLinkProvidersPerPlugin} providers exceeded.");
            return;
        }
        _linkProviders[(plugin.Id, providerId)] = (plugin, handlerKey);
    }

    public void UnregisterLinkProvider(PluginHost plugin, string providerId) =>
        _linkProviders.TryRemove((plugin.Id, providerId), out _);

    public async Task<IReadOnlyList<JsonObject>> QueryLinksAsync(string itemId, string line, string? cwd, CancellationToken ct = default)
    {
        if (_linkProviders.IsEmpty || string.IsNullOrEmpty(line)) return [];
        List<JsonObject> results = [];
        var ctx = new JsonObject
        {
            ["itemId"] = itemId,
            ["cwd"] = cwd,
        };
        foreach (var (_, (plugin, key)) in _linkProviders)
        {
            if (ct.IsCancellationRequested) break;
            if (plugin.State != PluginHostState.Running || !plugin.Grants.Has("terminal.read")) continue;
            var json = await PluginWorkbench.InvokeQuietlyAsync(
                plugin,
                key,
                new JsonArray(JsonValue.Create(line), ctx.DeepClone()),
                LinkProviderTimeout).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json) || json == "null") continue;
            try
            {
                if (JsonNode.Parse(json) is JsonArray arr)
                {
                    foreach (var entry in arr)
                    {
                        if (entry is JsonObject obj) results.Add(obj);
                    }
                }
            }
            catch (JsonException)
            {
            }
        }
        return results;
    }

    // ---------------------------------------------------------------- event subscriptions & lazy tapping

    public void Subscribed(PluginHost plugin, PluginSubscription subscription)
    {
        if (!plugin.Grants.Has("terminal.read"))
        {
            plugin.Write(PluginLogLevel.Warn, $"{subscription.Event}: requires \"terminal.read\" permission.");
            return;
        }
        var itemFilter = subscription.Args?["itemId"] is JsonValue v && v.TryGetValue<string>(out var id) && !string.IsNullOrWhiteSpace(id)
            ? id
            : null;
        _eventSubs[(subscription.Event, plugin, subscription.Key)] = itemFilter;
        EnsureRegistryWired();
        if (subscription.Event == "terminals.data")
        {
            SyncDataTaps();
        }
    }

    public void Unsubscribed(PluginHost plugin, PluginSubscription subscription)
    {
        _eventSubs.TryRemove((subscription.Event, plugin, subscription.Key), out _);
        if (subscription.Event == "terminals.data")
        {
            SyncDataTaps();
        }
    }

    public void RemoveAll(PluginHost plugin)
    {
        var hadData = false;
        foreach (var key in _eventSubs.Keys.Where(k => ReferenceEquals(k.Plugin, plugin)).ToList())
        {
            if (_eventSubs.TryRemove(key, out _) && key.Event == "terminals.data") hadData = true;
        }
        foreach (var key in _linkProviders.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
        {
            _linkProviders.TryRemove(key, out _);
        }
        if (hadData) SyncDataTaps();
    }

    /// <summary>Broadcasts a terminal cwd change to subscribed plugins.</summary>
    public void NotifyCwdChanged(string itemId, string cwd)
    {
        if (_eventSubs.IsEmpty) return;
        EmitToSubscribers("terminals.cwd", itemId, new JsonObject { ["id"] = itemId, ["cwd"] = cwd });
    }

    /// <summary>Broadcasts a terminal command event to subscribed plugins.</summary>
    public void NotifyCommandRun(string itemId, string command, int? exitCode = null)
    {
        if (_eventSubs.IsEmpty) return;
        var payload = new JsonObject { ["id"] = itemId, ["command"] = command };
        if (exitCode is { } code) payload["exitCode"] = code;
        EmitToSubscribers("terminals.command", itemId, payload);
    }

    private void EnsureRegistryWired()
    {
        lock (_gate)
        {
            if (_registryWired || _disposed) return;
            _registryWired = true;
            _sessions.Changed += OnRegistryChanged;
            foreach (var key in _sessions.Keys)
            {
                if (_sessions.Find(key) is { } session)
                {
                    TrackSessionLocked(key, session, emitOpen: false);
                }
            }
        }
    }

    private void OnRegistryChanged(string itemId)
    {
        if (_disposed) return;
        var current = _sessions.Find(itemId);
        TrackedSession? removed = null;
        var opened = false;
        lock (_gate)
        {
            if (_disposed) return;
            if (current is not null)
            {
                if (_tracked.TryGetValue(itemId, out var existing) && ReferenceEquals(existing.Session, current))
                {
                    return;
                }
                if (existing is not null)
                {
                    _tracked.Remove(itemId);
                    removed = existing;
                }
                TrackSessionLocked(itemId, current, emitOpen: true);
                opened = true;
            }
            else if (_tracked.Remove(itemId, out removed))
            {
            }
        }

        if (removed is not null)
        {
            removed.Dispose();
            var project = _projects.FindProjectOf(itemId);
            EmitToSubscribers("terminals.closed", itemId, new JsonObject
            {
                ["id"] = itemId,
                ["projectId"] = project?.Id ?? "",
            });
        }
        if (opened)
        {
            _ = _manager.FireAsync("onTerminal");
        }
    }

    private void TrackSessionLocked(string itemId, TerminalSession session, bool emitOpen)
    {
        var tracked = new TrackedSession(this, itemId, session);
        _tracked[itemId] = tracked;
        if (HasDataSubscribersFor(itemId))
        {
            tracked.AttachDataTap();
        }
        if (emitOpen)
        {
            var project = _projects.FindProjectOf(itemId);
            var payload = BuildTerminalInfo(itemId, project?.Id ?? "", session.Title ?? itemId, session.Spec.WorkingDirectory ?? project?.Path, isActive: false, isRunning: session.IsRunning);
            EmitToSubscribers("terminals.opened", itemId, payload);
        }
    }

    private bool HasDataSubscribersFor(string itemId)
    {
        foreach (var ((evt, plugin, _), filter) in _eventSubs)
        {
            if (evt == "terminals.data" && plugin.State == PluginHostState.Running && plugin.Grants.Has("terminal.read")
                && (filter is null || string.Equals(filter, itemId, StringComparison.Ordinal)))
            {
                return true;
            }
        }
        return false;
    }

    private void SyncDataTaps()
    {
        lock (_gate)
        {
            if (_disposed) return;
            foreach (var (itemId, tracked) in _tracked)
            {
                if (HasDataSubscribersFor(itemId)) tracked.AttachDataTap();
                else tracked.DetachDataTap();
            }
        }
    }

    private void EmitToSubscribers(string eventName, string itemId, JsonObject payload)
    {
        var notified = new HashSet<PluginHost>();
        foreach (var ((evt, plugin, _), filter) in _eventSubs)
        {
            if (evt != eventName || plugin.State != PluginHostState.Running || !plugin.Grants.Has("terminal.read")) continue;
            if (filter is not null && !string.Equals(filter, itemId, StringComparison.Ordinal)) continue;
            if (!notified.Add(plugin)) continue;

            if (eventName == "terminals.data")
            {
                plugin.Emit(eventName, payload.DeepClone(), args =>
                {
                    var wanted = args?["itemId"]?.GetValue<string>();
                    return string.IsNullOrEmpty(wanted) || string.Equals(wanted, itemId, StringComparison.Ordinal);
                });
            }
            else
            {
                plugin.Emit(eventName, payload.DeepClone());
            }
        }
    }

    private static JsonObject BuildTerminalInfo(string id, string projectId, string title, string? cwd, bool isActive, bool isRunning) =>
        new()
        {
            ["id"] = id,
            ["projectId"] = projectId,
            ["title"] = title,
            ["cwd"] = cwd,
            ["isActive"] = isActive,
            ["isRunning"] = isRunning,
        };

    private static string TakeLastLines(string text, int maxLines)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var count = 0;
        for (var i = text.Length - 1; i >= 0; i--)
        {
            if (text[i] == '\n')
            {
                count++;
                if (count > maxLines)
                {
                    return text[(i + 1)..];
                }
            }
        }
        return text;
    }

    public void Dispose()
    {
        List<TrackedSession> toDispose;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (_registryWired)
            {
                _sessions.Changed -= OnRegistryChanged;
                _registryWired = false;
            }
            toDispose = [.. _tracked.Values];
            _tracked.Clear();
        }
        foreach (var tracked in toDispose) tracked.Dispose();
    }

    // ---------------------------------------------------------------- per-session tracker & 100ms coalescing tap

    private sealed class TrackedSession : IDisposable
    {
        private readonly PluginTerminalService _owner;
        private readonly string _itemId;
        private CoalescingTap? _tap;
        private IDisposable? _tapReg;

        public TrackedSession(PluginTerminalService owner, string itemId, TerminalSession session)
        {
            _owner = owner;
            _itemId = itemId;
            Session = session;
            Session.TitleChanged += OnTitleChanged;
            Session.Bell += OnBell;
        }

        public TerminalSession Session { get; }

        public void AttachDataTap()
        {
            if (_tap is not null) return;
            try
            {
                var tap = new CoalescingTap(_owner, _itemId);
                _tapReg = Session.TapLiveOutput(tap);
                _tap = tap;
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void DetachDataTap()
        {
            _tapReg?.Dispose();
            _tapReg = null;
            _tap?.Dispose();
            _tap = null;
        }

        private void OnTitleChanged(string title) =>
            _owner.EmitToSubscribers("terminals.title", _itemId, new JsonObject { ["id"] = _itemId, ["title"] = title });

        private void OnBell() =>
            _owner.EmitToSubscribers("terminals.bell", _itemId, new JsonObject { ["id"] = _itemId });

        public void Dispose()
        {
            Session.TitleChanged -= OnTitleChanged;
            Session.Bell -= OnBell;
            DetachDataTap();
        }
    }

    private sealed class CoalescingTap(PluginTerminalService owner, string itemId) : ITerminalTap, IDisposable
    {
        private readonly Lock _bufGate = new();
        private readonly byte[] _buffer = new byte[MaxDataChunkBytes];
        private int _length;
        private bool _truncated;
        private Timer? _timer;
        private bool _timerArmed;
        private bool _disposed;

        public void OnOutput(ulong position, ReadOnlySpan<byte> bytes)
        {
            if (bytes.IsEmpty) return;
            lock (_bufGate)
            {
                if (_disposed) return;
                var space = _buffer.Length - _length;
                if (space > 0)
                {
                    var take = Math.Min(space, bytes.Length);
                    bytes[..take].CopyTo(_buffer.AsSpan(_length, take));
                    _length += take;
                    if (take < bytes.Length) _truncated = true;
                }
                else
                {
                    _truncated = true;
                }
                if (!_timerArmed)
                {
                    _timerArmed = true;
                    _timer ??= new Timer(OnFlushTimer, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                    _timer.Change(DataFlushInterval, Timeout.InfiniteTimeSpan);
                }
            }
        }

        public void OnResize(ulong position, TerminalSize size) { }

        public void OnReset(ulong position) { }

        private void OnFlushTimer(object? state)
        {
            string? text = null;
            var truncated = false;
            lock (_bufGate)
            {
                _timerArmed = false;
                if (_disposed || _length == 0) return;
                text = Encoding.UTF8.GetString(_buffer, 0, _length);
                truncated = _truncated;
                _length = 0;
                _truncated = false;
            }
            if (text is null) return;
            var payload = new JsonObject
            {
                ["itemId"] = itemId,
                ["data"] = text,
                ["truncated"] = truncated,
            };
            owner.EmitToSubscribers("terminals.data", itemId, payload);
        }

        public void Dispose()
        {
            lock (_bufGate)
            {
                if (_disposed) return;
                _disposed = true;
                _timer?.Dispose();
                _timer = null;
            }
        }
    }
}
