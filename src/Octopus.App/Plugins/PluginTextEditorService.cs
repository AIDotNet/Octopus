using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Octopus.App.Files.Code;
using Octopus.App.Plugins.Rendering;
using Octopus.App.Preview;
using Octopus.App.Services;
using Octopus.Git;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Runtime.Modules;
using TKCode.Arc;
using TKCode.Arc.Editor;

namespace Octopus.App.Plugins;

/// <summary>Snapshot of an open built-in code editor's metadata (never carries full text).</summary>
public sealed record PluginTextEditorMetadata(
    string Id,
    string? ProjectId,
    string Path,
    string LanguageId,
    int Version,
    int LineCount,
    bool IsDirty,
    bool IsReadOnly,
    bool IsRemote,
    IReadOnlyList<TextSelection> Selections,
    string? RemoteHostId = null,
    string? RemotePath = null);

/// <summary>A single range replacement applied through <see cref="PluginTextEditorService.ApplyEditsAsync"/>.</summary>
public readonly record struct PluginTextEdit(TextRange Range, string Text);

/// <summary>Supported semantic navigation queries exposed to plugins via <c>octopus.lsp.*</c>.</summary>
public enum PluginLspQueryKind
{
    Definition,
    TypeDefinition,
    Declaration,
    Implementation,
    References,
}

/// <summary>One target location returned by <c>octopus.lsp.*</c> navigation queries.</summary>
public sealed record PluginLspLocation(
    string Path,
    int Line,
    int Column,
    int? Length = null,
    string? Preview = null);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(PluginLspLocation))]
[JsonSerializable(typeof(IReadOnlyList<PluginLspLocation>))]
[JsonSerializable(typeof(LspTextDocumentPositionParamsDto))]
[JsonSerializable(typeof(LspReferenceParamsDto))]
internal sealed partial class PluginsLspJsonContext : JsonSerializerContext;

internal sealed record LspPositionDto(int Line, int Character);

internal sealed record LspTextDocumentIdentifierDto(string Uri);

internal sealed record LspTextDocumentPositionParamsDto(
    LspTextDocumentIdentifierDto TextDocument,
    LspPositionDto Position);

internal sealed record LspReferenceContextDto(bool IncludeDeclaration);

internal sealed record LspReferenceParamsDto(
    LspTextDocumentIdentifierDto TextDocument,
    LspPositionDto Position,
    LspReferenceContextDto Context);

/// <summary>
/// UI-thread abstraction implemented by <see cref="CodeViewerView"/> (and test doubles) so
/// <see cref="PluginTextEditorService"/> can inspect buffers, apply edits, push compiled decoration snapshots,
/// and mount declarative ViewZones without tight visual coupling.
/// </summary>
public interface IPluginTextEditorHost
{
    string EditorId { get; }
    PluginTextEditorMetadata GetMetadataSnapshot();
    PluginTextEditorBufferSnapshot? TryReadCachedBuffer();
    Task<PluginTextEditorBufferSnapshot?> ReadBufferAsync();
    Task RevealLineAsync(int line, int? column, bool center);
    Task SetSelectionsAsync(IReadOnlyList<TextSelection> selections);
    Task<(bool Applied, int Version, string? Reason)> ApplyEditsAsync(
        IReadOnlyList<PluginTextEdit> edits,
        int? expectedVersion,
        bool pushUndoStop);
    void ApplyPluginDecorations(PluginEditorRenderSnapshot snapshot);
    void SetPluginViewZone(string zoneKey, int afterLine, double heightInLines, Control control);
    void RemovePluginViewZone(string zoneKey);
    void ClearPluginViewZones();
    Task<bool> SaveAsync() => Task.FromResult(false);
    Task<IReadOnlyList<PluginLspLocation>> FindLspLocationsAsync(
        PluginLspQueryKind kind,
        int? line,
        int? column,
        bool includeDeclaration,
        CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<PluginLspLocation>>([]);
    Task<bool> RunActionAsync(string actionId, CancellationToken cancellationToken) => Task.FromResult(false);
}

/// <summary>
/// Host coordinator for <c>octopus.textEditor</c>: tracks open code editors, dispatches coalesced lifecycle/edit/gutter
/// events, compiles and bounds plugin decoration snapshots for zero-allocation viewport-culled rendering, hosts
/// declarative ViewZones, and bridges live buffers to <see cref="GitModule"/> for zero-round-trip diffing.
/// </summary>
public sealed class PluginTextEditorService : IPluginTextEditorBufferProvider
{
    public const int MaxDecorationTypesPerPlugin = 32;
    public const int MaxEntriesPerTypePerEditor = 2000;
    public const int MaxViewZonesPerPluginPerEditor = 8;
    public const int MaxGetLinesCount = 2000;
    public const int MaxDataJsonBytes = 4096;
    public const int MaxWillSaveHooksPerPlugin = 4;
    public const int WillSaveCircuitBreakerLimit = 3;
    public static readonly TimeSpan WillSaveTimeout = TimeSpan.FromMilliseconds(500);

    private readonly Lazy<PluginManager>? _manager;
    private readonly Lazy<PluginWorkbench>? _workbench;
    private readonly PluginContextService? _contextService;

    private readonly ConcurrentDictionary<string, IPluginTextEditorHost> _editors = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PluginTextEditorMetadata> _metadata = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Event, PluginHost Plugin), byte> _listeners = new();
    private readonly ConcurrentDictionary<(string PluginId, string HookId), WillSaveHook> _willSaveHooks = new();

    private readonly Lock _decorationLock = new();
    private readonly Dictionary<(string PluginId, string TypeId), CompiledDecorationType> _types = [];
    private readonly Dictionary<string, Dictionary<(string PluginId, string TypeId), CompiledDecorationEntry[]>> _entriesByEditor =
        new(StringComparer.Ordinal);
    private readonly Dictionary<(string PluginId, string EditorId, string ZoneId), ActiveViewZone> _viewZones = [];
    private readonly ConcurrentDictionary<string, byte> _pendingSnapshotPushes = new(StringComparer.Ordinal);

    private volatile string? _activeEditorId;
    private volatile string? _activeSnapshotJson;

    public PluginTextEditorService(
        Lazy<PluginManager>? manager = null,
        Lazy<PluginWorkbench>? workbench = null,
        PluginContextService? contextService = null)
    {
        _manager = manager;
        _workbench = workbench;
        _contextService = contextService;
    }

    public string ActiveSnapshotJson => GetActiveSnapshotJson();
    public string? ActiveEditorId => _activeEditorId;

    // ---------------------------------------------------------------- IPluginTextEditorBufferProvider

    public PluginTextEditorBufferSnapshot? TryReadBuffer(string editorId)
    {
        if (!_editors.TryGetValue(editorId, out var host)) return null;
        return host.TryReadCachedBuffer();
    }

    // ---------------------------------------------------------------- Editor lifecycle hooks (called by CodeViewerView)

    public void RegisterEditor(IPluginTextEditorHost host, bool isActive = false)
    {
        var meta = host.GetMetadataSnapshot();
        _editors[host.EditorId] = host;
        _metadata[host.EditorId] = meta;

        if (isActive || _activeEditorId is null)
        {
            SetActiveInternal(host.EditorId, meta);
        }

        // Fire lazy activation events off the UI thread so opening a file is never delayed by plugin startup.
        if (_manager?.Value is { } manager)
        {
            var lang = meta.LanguageId;
            _ = Task.Run(async () =>
            {
                await manager.FireAsync("onEditor").ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(lang))
                {
                    await manager.FireAsync($"onLanguage:{lang}").ConfigureAwait(false);
                }
            });
        }

        if (HasEligibleListener("textEditor.opened", requireRead: false))
        {
            EmitToEligible("textEditor.opened", BuildMetadataJson(meta), requireRead: false, coalesced: false);
        }

        // Apply any decorations already submitted for this editorId, or reserved gutter columns declared by active plugins.
        var needsSnapshot = false;
        lock (_decorationLock)
        {
            needsSnapshot = (_entriesByEditor.TryGetValue(host.EditorId, out var map) && map.Count > 0)
                || _types.Values.Any(t => t.Gutter?.ReserveColumn == true);
        }
        if (needsSnapshot)
        {
            PushSnapshotToEditor(host.EditorId);
        }
    }

    public void UnregisterEditor(string editorId)
    {
        _editors.TryRemove(editorId, out var removedHost);
        _metadata.TryRemove(editorId, out var meta);
        _pendingSnapshotPushes.TryRemove(editorId, out _);

        List<ActiveViewZone> removedZones;
        lock (_decorationLock)
        {
            _entriesByEditor.Remove(editorId);
            removedZones = [];
            foreach (var key in _viewZones.Keys.Where(k => string.Equals(k.EditorId, editorId, StringComparison.Ordinal)).ToList())
            {
                if (_viewZones.Remove(key, out var zone)) removedZones.Add(zone);
            }
        }

        if (removedZones.Count > 0 || removedHost is not null)
        {
            Dispatcher.UIThread.Post(() =>
            {
                foreach (var zone in removedZones) DetachViewZoneSurface(zone);
                removedHost?.ClearPluginViewZones();
            });
        }

        if (string.Equals(_activeEditorId, editorId, StringComparison.Ordinal))
        {
            var next = _metadata.Values.FirstOrDefault();
            SetActiveInternal(next?.Id, next);
        }

        if (meta is not null && HasEligibleListener("textEditor.closed", requireRead: false))
        {
            EmitToEligible(
                "textEditor.closed",
                new JsonObject { ["editorId"] = editorId, ["path"] = meta.Path },
                requireRead: false,
                coalesced: false);
        }
    }

    public void NotifyEditorActivated(string? editorId)
    {
        if (editorId is null)
        {
            if (_activeEditorId is not null) SetActiveInternal(null, null);
            return;
        }
        if (!_editors.TryGetValue(editorId, out var host)) return;
        var meta = host.GetMetadataSnapshot();
        _metadata[editorId] = meta;
        if (string.Equals(_activeEditorId, editorId, StringComparison.Ordinal)) return;
        SetActiveInternal(editorId, meta);
    }

    public void NotifyEditorContentChanged(string editorId, PluginTextEditorMetadata updatedMeta)
    {
        if (!_editors.ContainsKey(editorId)) return;
        _metadata[editorId] = updatedMeta;
        if (string.Equals(_activeEditorId, editorId, StringComparison.Ordinal))
        {
            _activeSnapshotJson = null;
        }
        if (!HasEligibleListener("textEditor.contentChanged", requireRead: false)) return;

        var payload = new JsonObject
        {
            ["editorId"] = editorId,
            ["path"] = updatedMeta.Path,
            ["version"] = updatedMeta.Version,
            ["lineCount"] = updatedMeta.LineCount,
            ["isDirty"] = updatedMeta.IsDirty,
        };
        EmitToEligible("textEditor.contentChanged", payload, requireRead: false, coalesced: true, coalesceScope: editorId);
    }

    public void NotifyEditorSaved(string editorId, PluginTextEditorMetadata updatedMeta)
    {
        if (!_editors.ContainsKey(editorId)) return;
        _metadata[editorId] = updatedMeta;
        if (string.Equals(_activeEditorId, editorId, StringComparison.Ordinal))
        {
            _activeSnapshotJson = null;
        }
        if (!HasEligibleListener("textEditor.saved", requireRead: false)) return;

        var payload = new JsonObject
        {
            ["editorId"] = editorId,
            ["path"] = updatedMeta.Path,
            ["version"] = updatedMeta.Version,
        };
        EmitToEligible("textEditor.saved", payload, requireRead: false, coalesced: false);
    }

    public void NotifyEditorSelectionChanged(string editorId, PluginTextEditorMetadata updatedMeta)
    {
        if (!_editors.ContainsKey(editorId)) return;
        _metadata[editorId] = updatedMeta;
        if (string.Equals(_activeEditorId, editorId, StringComparison.Ordinal))
        {
            _activeSnapshotJson = null;
        }
        if (!HasEligibleListener("textEditor.selectionChanged", requireRead: true)) return;

        var payload = new JsonObject
        {
            ["editorId"] = editorId,
            ["path"] = updatedMeta.Path,
            ["selections"] = BuildSelectionsJson(updatedMeta.Selections),
        };
        EmitToEligible("textEditor.selectionChanged", payload, requireRead: true, coalesced: true, coalesceScope: editorId);
    }

    public void NotifyGutterClicked(string editorId, CompiledDecorationEntry entry, int line, bool isRightButton)
    {
        if (!_metadata.TryGetValue(editorId, out var meta)) return;

        JsonNode? parsedData = null;
        if (!string.IsNullOrEmpty(entry.DataJson))
        {
            try { parsedData = JsonNode.Parse(entry.DataJson); } catch (Exception) { }
        }

        var payload = new JsonObject
        {
            ["editorId"] = editorId,
            ["path"] = meta.Path,
            ["typeId"] = entry.Type.TypeId,
            ["entryId"] = entry.EntryId,
            ["line"] = line,
            ["button"] = isRightButton ? "right" : "left",
            ["data"] = parsedData,
        };

        foreach (var (evt, plugin) in _listeners.Keys)
        {
            if (evt != "textEditor.gutterClicked") continue;
            if (!string.Equals(plugin.Id, entry.Type.PluginId, StringComparison.Ordinal)) continue;
            if (!HasMetadataPermission(plugin)) continue;
            plugin.Emit("textEditor.gutterClicked", payload.DeepClone());
        }
    }

    public void NotifyEmptyGutterClicked(string editorId, bool isBeforeColumn, int line, bool isRightButton)
    {
        if (!_metadata.TryGetValue(editorId, out var meta)) return;

        var targetPos = isBeforeColumn ? PluginGutterPosition.BeforeLineNumbers : PluginGutterPosition.AfterLineNumbers;
        List<(string PluginId, string TypeId)> targets = [];
        lock (_decorationLock)
        {
            foreach (var type in _types.Values)
            {
                if (type.Gutter is { ReserveColumn: true, Clickable: true } g && g.Position == targetPos)
                {
                    targets.Add((type.PluginId, type.TypeId));
                }
            }
        }
        if (targets.Count == 0) return;

        foreach (var (pluginId, typeId) in targets)
        {
            foreach (var (evt, plugin) in _listeners.Keys)
            {
                if (evt != "textEditor.gutterClicked") continue;
                if (!string.Equals(plugin.Id, pluginId, StringComparison.Ordinal)) continue;
                if (!HasMetadataPermission(plugin)) continue;
                var payload = new JsonObject
                {
                    ["editorId"] = editorId,
                    ["path"] = meta.Path,
                    ["typeId"] = typeId,
                    ["entryId"] = null,
                    ["line"] = line,
                    ["button"] = isRightButton ? "right" : "left",
                    ["data"] = null,
                };
                plugin.Emit("textEditor.gutterClicked", payload);
            }
        }
    }

    // ---------------------------------------------------------------- Plugin API subscriptions & queries

    public void Subscribed(PluginHost plugin, PluginSubscription subscription)
    {
        if (!IsTextEditorEvent(subscription.Event)) return;
        if (subscription.Event == "textEditor.selectionChanged")
        {
            if (!plugin.Grants.Has("textEditor.read"))
            {
                plugin.Write(PluginLogLevel.Warn, $"{subscription.Event}: requires \"textEditor.read\" permission.");
                return;
            }
        }
        else if (!HasMetadataPermission(plugin))
        {
            plugin.Write(PluginLogLevel.Warn, $"{subscription.Event}: requires \"textEditor.decorate\" or \"textEditor.read\" permission.");
            return;
        }
        _listeners[(subscription.Event, plugin)] = 0;
    }

    public void Unsubscribed(PluginHost plugin, PluginSubscription subscription)
    {
        if (IsTextEditorEvent(subscription.Event))
        {
            _listeners.TryRemove((subscription.Event, plugin), out _);
        }
    }

    public string ReadActiveSync(PluginHost plugin) =>
        HasMetadataPermission(plugin) ? GetActiveSnapshotJson() : "null";

    public JsonArray ListEditors(PluginHost plugin)
    {
        RequireMetadataPermission(plugin);
        var result = new JsonArray();
        foreach (var meta in _metadata.Values)
        {
            result.Add((JsonNode)BuildMetadataJson(meta));
        }
        return result;
    }

    public async Task<JsonObject> GetTextAsync(PluginHost plugin, string editorId)
    {
        plugin.Grants.Require("textEditor.read");
        if (!_editors.TryGetValue(editorId, out var host))
        {
            throw new PluginApiException("NotFound", $"Editor \"{editorId}\" is not open.");
        }
        var snapshot = await host.ReadBufferAsync().ConfigureAwait(false)
            ?? throw new PluginApiException("NotFound", $"Editor \"{editorId}\" is no longer available.");
        return new JsonObject
        {
            ["version"] = snapshot.Version,
            ["text"] = snapshot.Text,
        };
    }

    public async Task<JsonObject> GetLinesAsync(PluginHost plugin, string editorId, int startLine, int endLine)
    {
        plugin.Grants.Require("textEditor.read");
        if (startLine < 1 || endLine < startLine)
        {
            throw PluginApiException.Invalid("startLine must be >= 1 and endLine >= startLine.");
        }
        if (!_editors.TryGetValue(editorId, out var host))
        {
            throw new PluginApiException("NotFound", $"Editor \"{editorId}\" is not open.");
        }
        var snapshot = await host.ReadBufferAsync().ConfigureAwait(false)
            ?? throw new PluginApiException("NotFound", $"Editor \"{editorId}\" is no longer available.");

        var allLines = snapshot.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var from = Math.Clamp(startLine, 1, Math.Max(1, allLines.Length));
        var to = Math.Clamp(Math.Min(endLine, from + MaxGetLinesCount - 1), from, Math.Max(1, allLines.Length));
        var array = new JsonArray();
        for (var i = from - 1; i < to && i < allLines.Length; i++)
        {
            array.Add((JsonNode?)JsonValue.Create(allLines[i]));
        }
        return new JsonObject
        {
            ["version"] = snapshot.Version,
            ["lines"] = array,
        };
    }

    public async Task RevealLineAsync(PluginHost plugin, string editorId, int line, int? column, bool center)
    {
        RequireMetadataPermission(plugin);
        if (line < 1) throw PluginApiException.Invalid("line must be >= 1.");
        if (!_editors.TryGetValue(editorId, out var host))
        {
            throw new PluginApiException("NotFound", $"Editor \"{editorId}\" is not open.");
        }
        await host.RevealLineAsync(line, column, center).ConfigureAwait(false);
    }

    internal async Task<bool> RevealLineInternalAsync(string? editorId, int line, int? column, bool center)
    {
        var targetId = string.IsNullOrWhiteSpace(editorId) ? _activeEditorId : editorId;
        if (string.IsNullOrWhiteSpace(targetId) || !_editors.TryGetValue(targetId, out var host)) return false;
        await host.RevealLineAsync(Math.Max(1, line), column, center).ConfigureAwait(false);
        return true;
    }

    internal async Task<bool> SaveEditorAsync(string? editorId)
    {
        var targetId = string.IsNullOrWhiteSpace(editorId) ? _activeEditorId : editorId;
        if (string.IsNullOrWhiteSpace(targetId) || !_editors.TryGetValue(targetId, out var host)) return false;
        return await Dispatcher.UIThread.InvokeAsync(() => host.SaveAsync()).ConfigureAwait(false);
    }

    internal async Task<int> SaveAllEditorsAsync()
    {
        var hosts = _editors.Values.ToArray();
        var saved = 0;
        foreach (var host in hosts)
        {
            if (host.GetMetadataSnapshot().IsDirty && await Dispatcher.UIThread.InvokeAsync(() => host.SaveAsync()).ConfigureAwait(false))
            {
                saved++;
            }
        }
        return saved;
    }

    // ---------------------------------------------------------------- onWillSave interceptor (500 ms circuit breaker)

    public void RegisterWillSave(PluginHost plugin, string hookId, string handlerKey)
    {
        if (!plugin.Grants.Has("textEditor.write"))
        {
            plugin.Write(PluginLogLevel.Warn, "textEditor.onWillSave requires \"textEditor.write\" permission.");
            return;
        }
        var count = _willSaveHooks.Keys.Count(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal));
        if (count >= MaxWillSaveHooksPerPlugin && !_willSaveHooks.ContainsKey((plugin.Id, hookId)))
        {
            plugin.Write(PluginLogLevel.Warn, $"textEditor.onWillSave limit ({MaxWillSaveHooksPerPlugin}) exceeded.");
            return;
        }
        _willSaveHooks[(plugin.Id, hookId)] = new WillSaveHook(plugin, hookId, handlerKey);
    }

    public void UnregisterWillSave(PluginHost plugin, string hookId) =>
        _willSaveHooks.TryRemove((plugin.Id, hookId), out _);

    /// <summary>
    /// Runs all eligible <c>textEditor.onWillSave</c> interceptors before flushing to disk.
    /// Zero overhead when no hooks exist; enforces a 500 ms hard timeout per plugin and trips a session
    /// circuit-breaker after 3 consecutive timeouts so saving is never blocked by a slow plugin.
    /// </summary>
    public async Task RunWillSaveAsync(string editorId, string reason = "manual", CancellationToken ct = default)
    {
        if (_willSaveHooks.IsEmpty) return;
        if (!_editors.TryGetValue(editorId, out var host)) return;
        var meta = host.GetMetadataSnapshot();
        if (meta.IsReadOnly) return;

        foreach (var hook in _willSaveHooks.Values)
        {
            if (ct.IsCancellationRequested) break;
            if (hook.Plugin.State != PluginHostState.Running || !hook.Plugin.Grants.Has("textEditor.write")) continue;
            if (hook.ConsecutiveTimeouts >= WillSaveCircuitBreakerLimit) continue;

            var latestMeta = host.GetMetadataSnapshot();
            var payload = new JsonObject
            {
                ["editorId"] = latestMeta.Id,
                ["path"] = latestMeta.Path,
                ["languageId"] = latestMeta.LanguageId,
                ["version"] = latestMeta.Version,
                ["reason"] = reason,
            };

            try
            {
                var json = await hook.Plugin.InvokeAsync(hook.HandlerKey, new JsonArray(payload), WillSaveTimeout, ct).ConfigureAwait(false);
                hook.ResetTimeouts();
                if (string.IsNullOrWhiteSpace(json) || json == "null") continue;
                if (JsonNode.Parse(json) is JsonArray arr && arr.Count > 0)
                {
                    var edits = ParseEdits(arr);
                    if (edits.Count > 0)
                    {
                        await host.ApplyEditsAsync(edits, expectedVersion: null, pushUndoStop: true).ConfigureAwait(false);
                    }
                }
            }
            catch (TimeoutException)
            {
                var strikes = hook.RecordTimeout();
                hook.Plugin.Write(PluginLogLevel.Warn, strikes >= WillSaveCircuitBreakerLimit
                    ? $"textEditor.onWillSave timed out ({WillSaveTimeout.TotalMilliseconds:F0} ms) {strikes} times; muted for this session."
                    : $"textEditor.onWillSave timed out after {WillSaveTimeout.TotalMilliseconds:F0} ms; skipped.");
            }
            catch (Exception e) when (e is PluginInvokeException or OperationCanceledException or JsonException)
            {
                hook.Plugin.Write(PluginLogLevel.Warn, $"textEditor.onWillSave: {e.Message}");
            }
        }
    }

    public async Task SetSelectionsAsync(PluginHost plugin, string editorId, JsonArray? rawSelections)
    {
        plugin.Grants.Require("textEditor.read");
        if (!_editors.TryGetValue(editorId, out var host))
        {
            throw new PluginApiException("NotFound", $"Editor \"{editorId}\" is not open.");
        }
        var parsed = ParseSelections(rawSelections);
        if (parsed.Count == 0) throw PluginApiException.Invalid("At least one valid selection is required.");
        await host.SetSelectionsAsync(parsed).ConfigureAwait(false);
    }

    public async Task<JsonObject> ApplyEditsAsync(PluginHost plugin, string editorId, JsonArray? rawEdits, int? expectedVersion, bool pushUndoStop)
    {
        plugin.Grants.Require("textEditor.write");
        if (!_editors.TryGetValue(editorId, out var host))
        {
            throw new PluginApiException("NotFound", $"Editor \"{editorId}\" is not open.");
        }
        var edits = ParseEdits(rawEdits);
        if (edits.Count == 0)
        {
            var meta = host.GetMetadataSnapshot();
            return new JsonObject { ["applied"] = false, ["version"] = meta.Version, ["reason"] = "emptyEdits" };
        }
        var (applied, version, reason) = await host.ApplyEditsAsync(edits, expectedVersion, pushUndoStop).ConfigureAwait(false);
        var reply = new JsonObject
        {
            ["applied"] = applied,
            ["version"] = version,
        };
        if (reason is not null) reply["reason"] = reason;
        return reply;
    }

    public async Task<JsonNode> FindLspLocationsAsync(
        PluginHost plugin,
        PluginLspQueryKind kind,
        string? editorId,
        int? line,
        int? column,
        bool includeDeclaration,
        CancellationToken cancellationToken)
    {
        plugin.Grants.Require("lsp");
        var resolvedId = string.IsNullOrWhiteSpace(editorId) ? _activeEditorId : editorId.Trim();
        if (string.IsNullOrWhiteSpace(resolvedId) || !_editors.TryGetValue(resolvedId, out var host))
        {
            throw new PluginApiException("NotFound", string.IsNullOrWhiteSpace(resolvedId)
                ? "No active code editor is open."
                : $"Editor \"{resolvedId}\" is not open.");
        }
        if (line is < 1)
        {
            throw PluginApiException.Invalid("\"line\" must be >= 1.");
        }
        if (column is < 1)
        {
            throw PluginApiException.Invalid("\"column\" must be >= 1.");
        }
        var locations = await host.FindLspLocationsAsync(kind, line, column, includeDeclaration, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.SerializeToNode(locations, PluginsLspJsonContext.Default.IReadOnlyListPluginLspLocation) ?? new JsonArray();
    }

    public async Task<bool> RunActionAsync(
        PluginHost plugin,
        string? editorId,
        string actionId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(actionId))
        {
            throw PluginApiException.Invalid("\"actionId\" is required.");
        }
        var normalized = actionId.Trim();
        if (ReadEditorActions.Contains(normalized))
        {
            if (!plugin.Grants.Has("textEditor.read") && !plugin.Grants.Has("lsp"))
            {
                plugin.Grants.Require(LspEditorActions.Contains(normalized) ? "lsp" : "textEditor.read");
            }
        }
        else if (WriteEditorActions.Contains(normalized))
        {
            plugin.Grants.Require("textEditor.write");
        }
        else
        {
            throw PluginApiException.Invalid($"Editor action \"{normalized}\" is not supported.");
        }

        var resolvedId = string.IsNullOrWhiteSpace(editorId) ? _activeEditorId : editorId.Trim();
        if (string.IsNullOrWhiteSpace(resolvedId) || !_editors.TryGetValue(resolvedId, out var host))
        {
            throw new PluginApiException("NotFound", string.IsNullOrWhiteSpace(resolvedId)
                ? "No active code editor is open."
                : $"Editor \"{resolvedId}\" is not open.");
        }
        return await host.RunActionAsync(normalized, cancellationToken).ConfigureAwait(false);
    }

    private static readonly HashSet<string> LspEditorActions = new(StringComparer.Ordinal)
    {
        CodeEditorInterop.ActionRevealDefinition,
        CodeEditorInterop.ActionRevealDeclaration,
        CodeEditorInterop.ActionGoToImplementation,
        CodeEditorInterop.ActionGoToTypeDefinition,
        CodeEditorInterop.ActionGoToReferences,
        CodeEditorInterop.ActionPeekDefinition,
        CodeEditorInterop.ActionPeekImplementation,
    };

    private static readonly HashSet<string> ReadEditorActions = new(StringComparer.Ordinal)
    {
        CodeEditorInterop.ActionRevealDefinition,
        CodeEditorInterop.ActionRevealDeclaration,
        CodeEditorInterop.ActionGoToImplementation,
        CodeEditorInterop.ActionGoToTypeDefinition,
        CodeEditorInterop.ActionGoToReferences,
        CodeEditorInterop.ActionPeekDefinition,
        CodeEditorInterop.ActionPeekImplementation,
        CodeEditorInterop.ActionStartFind,
        CodeEditorInterop.ActionStartFindReplace,
        CodeEditorInterop.ActionAddSelectionToNextFindMatch,
        CodeEditorInterop.ActionSelectAllOccurrences,
    };

    private static readonly HashSet<string> WriteEditorActions = new(StringComparer.Ordinal)
    {
        CodeEditorInterop.ActionRename,
        CodeEditorInterop.ActionQuickFix,
        CodeEditorInterop.ActionFormatDocument,
        CodeEditorInterop.ActionFormatSelection,
        CodeEditorInterop.ActionOrganizeImports,
    };

    public string? TryReadLinePreview(string path, int line1)
    {
        if (string.IsNullOrWhiteSpace(path) || line1 < 1) return null;
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        foreach (var (id, meta) in _metadata)
        {
            var candidatePath = meta.IsRemote ? meta.RemotePath : meta.Path;
            if (!string.Equals(candidatePath, path, comparison)) continue;
            if (_editors.TryGetValue(id, out var host) && host.TryReadCachedBuffer() is { } buf)
            {
                return ExtractTrimmedLine(buf.Text, line1);
            }
        }
        return null;
    }

    private static string? ExtractTrimmedLine(string text, int line1)
    {
        if (string.IsNullOrEmpty(text) || line1 < 1) return null;
        var currentLine = 1;
        var start = 0;
        for (var i = 0; i < text.Length && currentLine < line1; i++)
        {
            if (text[i] == '\n')
            {
                currentLine++;
                start = i + 1;
            }
        }
        if (currentLine != line1 || start > text.Length) return null;
        var end = start;
        while (end < text.Length && text[end] is not ('\r' or '\n'))
        {
            end++;
        }
        var lineText = text[start..end].Trim();
        return lineText.Length > 240 ? lineText[..240] : lineText;
    }

    internal async Task<bool> TryApplyDirectEditsForPathAsync(string fullPath, IReadOnlyList<PluginTextEdit> edits)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || edits.Count == 0) return false;
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        foreach (var (id, meta) in _metadata)
        {
            if (meta.IsRemote || string.IsNullOrWhiteSpace(meta.Path)) continue;
            string candidate;
            try
            {
                candidate = Path.GetFullPath(meta.Path);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }
            if (!string.Equals(candidate, fullPath, comparison)) continue;
            if (!_editors.TryGetValue(id, out var host)) return false;
            var (applied, _, _) = await host.ApplyEditsAsync(edits, expectedVersion: null, pushUndoStop: true).ConfigureAwait(false);
            return applied;
        }
        return false;
    }

    // ---------------------------------------------------------------- Decorations

    public void CreateDecorationType(PluginHost plugin, string typeId, JsonObject? options)
    {
        if (!plugin.Grants.Has("textEditor.decorate"))
        {
            plugin.Write(PluginLogLevel.Warn, "textEditor.createDecorationType requires \"textEditor.decorate\" permission.");
            return;
        }
        if (string.IsNullOrWhiteSpace(typeId)) return;

        var compiled = CompileDecorationType(plugin.Id, typeId, options);
        var reservedChanged = false;
        lock (_decorationLock)
        {
            var key = (plugin.Id, typeId);
            if (!_types.ContainsKey(key) && _types.Keys.Count(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)) >= MaxDecorationTypesPerPlugin)
            {
                plugin.Write(PluginLogLevel.Warn, $"Decoration type limit ({MaxDecorationTypesPerPlugin}) reached for plugin \"{plugin.Id}\".");
                return;
            }
            var hadReserved = _types.TryGetValue(key, out var prev) && prev.Gutter?.ReserveColumn == true;
            _types[key] = compiled;
            reservedChanged = hadReserved || compiled.Gutter?.ReserveColumn == true;
        }
        if (reservedChanged)
        {
            foreach (var editorId in _editors.Keys) PushSnapshotToEditor(editorId);
        }
    }

    public void DisposeDecorationType(PluginHost plugin, string typeId)
    {
        List<string> affectedEditors;
        var hadReserved = false;
        lock (_decorationLock)
        {
            var typeKey = (plugin.Id, typeId);
            if (_types.Remove(typeKey, out var removedType))
            {
                hadReserved = removedType.Gutter?.ReserveColumn == true;
            }
            affectedEditors = [];
            List<string>? emptyEditors = null;
            foreach (var (editorId, editorMap) in _entriesByEditor)
            {
                if (editorMap.Remove(typeKey))
                {
                    affectedEditors.Add(editorId);
                    if (editorMap.Count == 0)
                    {
                        emptyEditors ??= [];
                        emptyEditors.Add(editorId);
                    }
                }
            }
            if (emptyEditors is not null)
            {
                foreach (var emptyId in emptyEditors) _entriesByEditor.Remove(emptyId);
            }
        }
        if (hadReserved)
        {
            foreach (var editorId in _editors.Keys) PushSnapshotToEditor(editorId);
        }
        else
        {
            foreach (var editorId in affectedEditors) PushSnapshotToEditor(editorId);
        }
    }

    public void SetDecorations(PluginHost plugin, string editorId, string typeId, JsonArray? rawEntries)
    {
        if (!plugin.Grants.Has("textEditor.decorate"))
        {
            plugin.Write(PluginLogLevel.Warn, "textEditor.setDecorations requires \"textEditor.decorate\" permission.");
            return;
        }
        if (string.IsNullOrWhiteSpace(editorId) || string.IsNullOrWhiteSpace(typeId)) return;

        CompiledDecorationType? type;
        lock (_decorationLock)
        {
            _types.TryGetValue((plugin.Id, typeId), out type);
        }
        if (type is null) return;

        var compiled = CompileEntries(type, rawEntries);
        lock (_decorationLock)
        {
            var typeKey = (plugin.Id, typeId);
            if (compiled.Length == 0)
            {
                if (_entriesByEditor.TryGetValue(editorId, out var editorMap))
                {
                    editorMap.Remove(typeKey);
                    if (editorMap.Count == 0) _entriesByEditor.Remove(editorId);
                }
            }
            else
            {
                if (!_entriesByEditor.TryGetValue(editorId, out var editorMap))
                {
                    editorMap = [];
                    _entriesByEditor[editorId] = editorMap;
                }
                editorMap[typeKey] = compiled;
            }
        }
        PushSnapshotToEditor(editorId);
    }

    public void ClearDecorations(PluginHost plugin, string? editorId)
    {
        List<string> affected;
        lock (_decorationLock)
        {
            affected = [];
            if (editorId is not null)
            {
                if (_entriesByEditor.TryGetValue(editorId, out var editorMap))
                {
                    var removedAny = false;
                    foreach (var key in editorMap.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
                    {
                        editorMap.Remove(key);
                        removedAny = true;
                    }
                    if (editorMap.Count == 0) _entriesByEditor.Remove(editorId);
                    if (removedAny) affected.Add(editorId);
                }
            }
            else
            {
                List<string>? emptyEditors = null;
                foreach (var (id, editorMap) in _entriesByEditor)
                {
                    var removedAny = false;
                    foreach (var key in editorMap.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
                    {
                        editorMap.Remove(key);
                        removedAny = true;
                    }
                    if (removedAny) affected.Add(id);
                    if (editorMap.Count == 0)
                    {
                        emptyEditors ??= [];
                        emptyEditors.Add(id);
                    }
                }
                if (emptyEditors is not null)
                {
                    foreach (var emptyId in emptyEditors) _entriesByEditor.Remove(emptyId);
                }
            }
        }
        foreach (var id in affected) PushSnapshotToEditor(id);
    }

    // ---------------------------------------------------------------- ViewZones

    public void SetViewZone(PluginHost plugin, string editorId, string zoneId, string instanceId, int afterLine, double? heightInLines, JsonNode? tree)
    {
        if (!plugin.Grants.Has("textEditor.decorate"))
        {
            plugin.Write(PluginLogLevel.Warn, "textEditor.setViewZone requires \"textEditor.decorate\" permission.");
            return;
        }
        if (!_editors.TryGetValue(editorId, out var host)) return;
        var workbench = _workbench?.Value;
        if (workbench is null) return;

        ActiveViewZone? previous;
        var key = (plugin.Id, editorId, zoneId);
        lock (_decorationLock)
        {
            if (!_viewZones.ContainsKey(key)
                && _viewZones.Keys.Count(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal) && string.Equals(k.EditorId, editorId, StringComparison.Ordinal)) >= MaxViewZonesPerPluginPerEditor)
            {
                plugin.Write(PluginLogLevel.Warn, $"ViewZone limit ({MaxViewZonesPerPluginPerEditor}) reached for editor \"{editorId}\".");
                return;
            }
            _viewZones.TryGetValue(key, out previous);
        }

        var zoneKey = $"{plugin.Id}\0{zoneId}";
        var height = Math.Clamp(heightInLines ?? 5.0, 1.0, 24.0);
        var clonedTree = tree?.DeepClone();

        Dispatcher.UIThread.Post(() =>
        {
            if (previous is not null) DetachViewZoneSurface(previous);
            if (!_editors.TryGetValue(editorId, out var currentHost)) return;

            var renderer = new UiRenderer(
                workbench.SinkFor(plugin, instanceId),
                plugin.Package.Directory,
                () => plugin.Grants.Has("net") ? plugin.Grants.Details("net") : []);
            var surface = new ViewZoneSurface(workbench, plugin.Id, instanceId, renderer);
            workbench.Attach(plugin.Id, instanceId, surface);
            surface.Update(clonedTree);

            var active = new ActiveViewZone(plugin.Id, editorId, zoneId, zoneKey, surface);
            lock (_decorationLock)
            {
                _viewZones[key] = active;
            }
            currentHost.SetPluginViewZone(zoneKey, Math.Max(0, afterLine), height, surface.Container);
        });
    }

    public void RemoveViewZone(PluginHost plugin, string editorId, string zoneId)
    {
        ActiveViewZone? removed;
        lock (_decorationLock)
        {
            _viewZones.Remove((plugin.Id, editorId, zoneId), out removed);
        }
        if (removed is null) return;

        Dispatcher.UIThread.Post(() =>
        {
            DetachViewZoneSurface(removed);
            if (_editors.TryGetValue(editorId, out var host))
            {
                host.RemovePluginViewZone(removed.ZoneKey);
            }
        });
    }

    // ---------------------------------------------------------------- Cleanup

    public void RemoveAll(PluginHost plugin)
    {
        foreach (var key in _listeners.Keys.Where(k => ReferenceEquals(k.Plugin, plugin)).ToList())
        {
            _listeners.TryRemove(key, out _);
        }
        foreach (var key in _willSaveHooks.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
        {
            _willSaveHooks.TryRemove(key, out _);
        }

        List<string> affectedEditors;
        List<ActiveViewZone> removedZones;
        var hadReserved = false;
        lock (_decorationLock)
        {
            foreach (var key in _types.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
            {
                if (_types.Remove(key, out var removedType) && removedType.Gutter?.ReserveColumn == true)
                {
                    hadReserved = true;
                }
            }
            affectedEditors = [];
            List<string>? emptyEditors = null;
            foreach (var (editorId, editorMap) in _entriesByEditor)
            {
                var removedAny = false;
                foreach (var key in editorMap.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
                {
                    editorMap.Remove(key);
                    removedAny = true;
                }
                if (removedAny) affectedEditors.Add(editorId);
                if (editorMap.Count == 0)
                {
                    emptyEditors ??= [];
                    emptyEditors.Add(editorId);
                }
            }
            if (emptyEditors is not null)
            {
                foreach (var emptyId in emptyEditors) _entriesByEditor.Remove(emptyId);
            }
            removedZones = [];
            foreach (var key in _viewZones.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
            {
                if (_viewZones.Remove(key, out var zone)) removedZones.Add(zone);
            }
        }

        if (hadReserved)
        {
            foreach (var editorId in _editors.Keys) PushSnapshotToEditor(editorId);
        }
        else
        {
            foreach (var editorId in affectedEditors) PushSnapshotToEditor(editorId);
        }

        if (removedZones.Count > 0)
        {
            Dispatcher.UIThread.Post(() =>
            {
                foreach (var zone in removedZones)
                {
                    DetachViewZoneSurface(zone);
                    if (_editors.TryGetValue(zone.EditorId, out var host))
                    {
                        host.RemovePluginViewZone(zone.ZoneKey);
                    }
                }
            });
        }
    }

    // ---------------------------------------------------------------- Internals

    internal PluginEditorRenderSnapshot BuildRenderSnapshot(string editorId)
    {
        List<CompiledDecorationEntry> before = [];
        List<CompiledDecorationEntry> after = [];
        List<CompiledDecorationEntry> lineBg = [];
        List<CompiledDecorationEntry> ranges = [];
        List<CompiledDecorationEntry> inlines = [];
        List<CompiledDecorationEntry> overview = [];

        var hasReservedBefore = false;
        var hasReservedAfter = false;
        var hasReservedClickableBefore = false;
        var hasReservedClickableAfter = false;

        lock (_decorationLock)
        {
            foreach (var type in _types.Values)
            {
                if (type.Gutter is { ReserveColumn: true } g)
                {
                    if (g.Position == PluginGutterPosition.BeforeLineNumbers)
                    {
                        hasReservedBefore = true;
                        if (g.Clickable) hasReservedClickableBefore = true;
                    }
                    else
                    {
                        hasReservedAfter = true;
                        if (g.Clickable) hasReservedClickableAfter = true;
                    }
                }
            }

            if (_entriesByEditor.TryGetValue(editorId, out var editorEntries) && editorEntries.Count > 0)
            {
                foreach (var list in editorEntries.Values)
                {
                    if (list.Length == 0) continue;
                    var type = list[0].Type;
                    if (type.Gutter is { } g)
                    {
                        (g.Position == PluginGutterPosition.BeforeLineNumbers ? before : after).AddRange(list);
                    }
                    if (type.LineBackgroundBrush is not null)
                    {
                        lineBg.AddRange(list);
                    }
                    if (type.RangeBackgroundBrush is not null || type.RangeBorderPen is not null || type.UnderlineKind != PluginUnderlineKind.None)
                    {
                        ranges.AddRange(list);
                    }
                    if (type.InlineText is not null)
                    {
                        inlines.AddRange(list);
                    }
                    if (type.OverviewRulerBrush is not null)
                    {
                        overview.AddRange(list);
                    }
                }
            }
        }

        if (before.Count == 0 && after.Count == 0 && lineBg.Count == 0 && ranges.Count == 0 && inlines.Count == 0 && overview.Count == 0
            && !hasReservedBefore && !hasReservedAfter)
        {
            return PluginEditorRenderSnapshot.Empty;
        }

        static int CompareEntries(CompiledDecorationEntry a, CompiledDecorationEntry b)
        {
            var cmp = a.StartLine.CompareTo(b.StartLine);
            if (cmp != 0) return cmp;
            var ordA = a.Type.Gutter?.Order ?? 0;
            var ordB = b.Type.Gutter?.Order ?? 0;
            cmp = ordA.CompareTo(ordB);
            return cmp != 0 ? cmp : a.EndLine.CompareTo(b.EndLine);
        }

        before.Sort(CompareEntries);
        after.Sort(CompareEntries);
        lineBg.Sort(CompareEntries);
        ranges.Sort(CompareEntries);
        inlines.Sort(CompareEntries);
        overview.Sort(CompareEntries);

        return new PluginEditorRenderSnapshot(
            [.. before],
            [.. after],
            [.. lineBg],
            [.. ranges],
            [.. inlines],
            [.. overview],
            hasReservedBefore,
            hasReservedAfter,
            hasReservedClickableBefore,
            hasReservedClickableAfter);
    }

    private void PushSnapshotToEditor(string editorId)
    {
        if (!_editors.ContainsKey(editorId)) return;
        // Coalesce burst decoration updates (e.g. git-gutter's 4 back-to-back setDecorations calls) into one frame build+paint.
        if (!_pendingSnapshotPushes.TryAdd(editorId, 0)) return;
        Dispatcher.UIThread.Post(() =>
        {
            _pendingSnapshotPushes.TryRemove(editorId, out _);
            if (_editors.TryGetValue(editorId, out var host))
            {
                var snapshot = BuildRenderSnapshot(editorId);
                host.ApplyPluginDecorations(snapshot);
            }
        }, DispatcherPriority.Render);
    }

    private string GetActiveSnapshotJson()
    {
        if (_activeSnapshotJson is { } cached) return cached;
        var activeId = _activeEditorId;
        if (activeId is null || !_metadata.TryGetValue(activeId, out var meta))
        {
            _activeSnapshotJson = "null";
            return "null";
        }
        var json = BuildMetadataJson(meta).ToJsonString();
        if (string.Equals(_activeEditorId, activeId, StringComparison.Ordinal))
        {
            _activeSnapshotJson = json;
        }
        return json;
    }

    private bool HasEligibleListener(string evt, bool requireRead)
    {
        if (_listeners.IsEmpty) return false;
        foreach (var (listenerEvent, plugin) in _listeners.Keys)
        {
            if (listenerEvent != evt) continue;
            if (requireRead ? !plugin.Grants.Has("textEditor.read") : !HasMetadataPermission(plugin)) continue;
            return true;
        }
        return false;
    }

    private void SetActiveInternal(string? editorId, PluginTextEditorMetadata? meta)
    {
        _activeEditorId = editorId;
        _activeSnapshotJson = null;
        _contextService?.SetHost("editor.active", JsonValue.Create(meta is not null));
        _contextService?.SetHost("editor.languageId", meta is not null ? JsonValue.Create(meta.LanguageId) : null);
        _contextService?.SetHost("editor.isDirty", JsonValue.Create(meta?.IsDirty ?? false));
        if (HasEligibleListener("textEditor.activeChanged", requireRead: false))
        {
            EmitToEligible("textEditor.activeChanged", meta is null ? null : BuildMetadataJson(meta), requireRead: false, coalesced: true);
        }
    }

    private void EmitToEligible(string evt, JsonNode? payload, bool requireRead, bool coalesced, string? coalesceScope = null)
    {
        if (_listeners.IsEmpty) return;
        foreach (var (listenerEvent, plugin) in _listeners.Keys)
        {
            if (listenerEvent != evt) continue;
            if (requireRead ? !plugin.Grants.Has("textEditor.read") : !HasMetadataPermission(plugin)) continue;
            if (coalesced)
            {
                plugin.EmitCoalesced(evt, payload?.DeepClone(), coalesceScope: coalesceScope);
            }
            else
            {
                plugin.Emit(evt, payload?.DeepClone());
            }
        }
    }

    private static void DetachViewZoneSurface(ActiveViewZone zone)
    {
        zone.Surface.Dispose();
    }

    private static bool IsTextEditorEvent(string evt) => evt is
        "textEditor.opened" or "textEditor.closed" or "textEditor.activeChanged" or
        "textEditor.contentChanged" or "textEditor.saved" or "textEditor.selectionChanged" or
        "textEditor.gutterClicked";

    private static bool HasMetadataPermission(PluginHost plugin) =>
        plugin.Grants.Has("textEditor.decorate") || plugin.Grants.Has("textEditor.read");

    private static void RequireMetadataPermission(PluginHost plugin)
    {
        if (!HasMetadataPermission(plugin))
        {
            plugin.Grants.Require("textEditor.decorate");
        }
    }

    private static JsonObject BuildMetadataJson(PluginTextEditorMetadata meta) => new()
    {
        ["id"] = meta.Id,
        ["projectId"] = meta.ProjectId,
        ["path"] = meta.Path,
        ["languageId"] = meta.LanguageId,
        ["version"] = meta.Version,
        ["lineCount"] = meta.LineCount,
        ["isDirty"] = meta.IsDirty,
        ["isReadOnly"] = meta.IsReadOnly,
        ["isRemote"] = meta.IsRemote,
        ["hasRemoteGit"] = meta.IsRemote && !string.IsNullOrWhiteSpace(meta.RemoteHostId),
        ["selections"] = BuildSelectionsJson(meta.Selections),
        ["visibleRange"] = null,
    };

    private static JsonArray BuildSelectionsJson(IReadOnlyList<TextSelection> selections)
    {
        var array = new JsonArray();
        foreach (var sel in selections)
        {
            var startLine = Math.Min(sel.SelectionStartLineNumber, sel.PositionLineNumber);
            var endLine = Math.Max(sel.SelectionStartLineNumber, sel.PositionLineNumber);
            var reversed = sel.PositionLineNumber < sel.SelectionStartLineNumber
                || (sel.PositionLineNumber == sel.SelectionStartLineNumber && sel.PositionColumn < sel.SelectionStartColumn);
            var startCol = reversed ? sel.PositionColumn : sel.SelectionStartColumn;
            var endCol = reversed ? sel.SelectionStartColumn : sel.PositionColumn;
            array.Add((JsonNode)new JsonObject
            {
                ["startLine"] = startLine,
                ["startColumn"] = startCol,
                ["endLine"] = endLine,
                ["endColumn"] = endCol,
                ["reversed"] = reversed,
            });
        }
        return array;
    }

    private static List<TextSelection> ParseSelections(JsonArray? array)
    {
        var list = new List<TextSelection>();
        if (array is null) return list;
        foreach (var node in array)
        {
            if (node is not JsonObject o) continue;
            var sl = ReadInt(o, "startLine");
            var sc = ReadInt(o, "startColumn") ?? 1;
            var el = ReadInt(o, "endLine") ?? sl;
            var ec = ReadInt(o, "endColumn") ?? sc;
            if (sl is not >= 1 || el is not >= 1) continue;
            var reversed = o["reversed"] is JsonValue rv && rv.TryGetValue<bool>(out var rev) && rev;
            list.Add(reversed
                ? new TextSelection(el.Value, Math.Max(1, ec), sl.Value, Math.Max(1, sc))
                : new TextSelection(sl.Value, Math.Max(1, sc), el.Value, Math.Max(1, ec)));
        }
        return list;
    }

    private static List<PluginTextEdit> ParseEdits(JsonArray? array)
    {
        var list = new List<PluginTextEdit>();
        if (array is null) return list;
        foreach (var node in array)
        {
            if (node is not JsonObject o || o["range"] is not JsonObject r) continue;
            var sl = ReadInt(r, "startLine");
            var sc = ReadInt(r, "startColumn") ?? 1;
            var el = ReadInt(r, "endLine") ?? sl;
            var ec = ReadInt(r, "endColumn") ?? sc;
            if (sl is not >= 1 || el is not >= 1) continue;
            var text = o["text"] is JsonValue tv && tv.TryGetValue<string>(out var s) ? s : "";
            list.Add(new PluginTextEdit(new TextRange(sl.Value, Math.Max(1, sc), el.Value, Math.Max(1, ec)), text));
        }
        return list;
    }

    private static CompiledDecorationType CompileDecorationType(string pluginId, string typeId, JsonObject? options)
    {
        CompiledGutterStyle? gutter = null;
        if (options?["gutter"] is JsonObject g)
        {
            var posStr = ReadString(g, "position");
            var position = string.Equals(posStr, "beforeLineNumbers", StringComparison.OrdinalIgnoreCase)
                ? PluginGutterPosition.BeforeLineNumbers
                : PluginGutterPosition.AfterLineNumbers;
            var order = ReadDouble(g, "order") ?? 0;
            var shape = ReadString(g, "shape")?.ToLowerInvariant() switch
            {
                "pill" => PluginGutterShape.Pill,
                "triangle" => PluginGutterShape.Triangle,
                "dot" => PluginGutterShape.Dot,
                "ring" => PluginGutterShape.Ring,
                "icon" => PluginGutterShape.Icon,
                "text" => PluginGutterShape.Text,
                "arrow" => PluginGutterShape.Arrow,
                _ => PluginGutterShape.Bar,
            };
            var placement = ReadString(g, "placement")?.ToLowerInvariant() switch
            {
                "afterline" => PluginGutterPlacement.AfterLine,
                "beforeline" => PluginGutterPlacement.BeforeLine,
                _ => PluginGutterPlacement.Line,
            };
            var brush = ResolveBrush(ReadString(g, "color"), fallbackColor: Color.FromRgb(0x3B, 0x82, 0xF6));
            var defaultWidth = shape switch
            {
                PluginGutterShape.Bar => 3.0,
                PluginGutterShape.Pill => 3.0,
                PluginGutterShape.Triangle => 6.0,
                PluginGutterShape.Dot or PluginGutterShape.Ring => 8.0,
                PluginGutterShape.Arrow => 10.0,
                _ => 12.0,
            };
            var width = Math.Clamp(ReadDouble(g, "width") ?? defaultWidth, 1.5, 16.0);
            var radius = Math.Clamp(ReadDouble(g, "radius") ?? (shape is PluginGutterShape.Bar or PluginGutterShape.Pill ? 1.5 : 0), 0, 8.0);
            var clickable = g["clickable"] is JsonValue cv && cv.TryGetValue<bool>(out var c) && c;
            var reserveColumn = g["reserveColumn"] is JsonValue rv && rv.TryGetValue<bool>(out var r) && r;
            IPen? strokePen = shape switch
            {
                PluginGutterShape.Ring => new ImmutablePen(brush.ToImmutable(), 1.5),
                PluginGutterShape.Arrow => new ImmutablePen(new ImmutableSolidColorBrush(Color.FromArgb(0xA0, 0x00, 0x00, 0x00)), 0.7),
                _ => null,
            };
            gutter = new CompiledGutterStyle(position, order, shape, placement, brush, strokePen, width, radius, ReadString(g, "icon"), clickable, reserveColumn);
        }

        var lineBg = TryResolveOptionalBrush(ReadString(options, "lineBackground"), defaultAlpha: 0x26);
        var rangeBg = TryResolveOptionalBrush(ReadString(options, "background"), defaultAlpha: 0x33);
        IPen? borderPen = null;
        if (TryResolveOptionalBrush(ReadString(options, "border")) is { } borderBrush)
        {
            var thickness = Math.Clamp(ReadDouble(options, "borderThickness") ?? 1.0, 0.5, 4.0);
            borderPen = new ImmutablePen(borderBrush.ToImmutable(), thickness);
        }

        var underlineKind = PluginUnderlineKind.None;
        IPen? underlinePen = null;
        if (options?["underline"] is JsonObject u)
        {
            underlineKind = ReadString(u, "kind")?.ToLowerInvariant() switch
            {
                "squiggly" => PluginUnderlineKind.Squiggly,
                "dotted" => PluginUnderlineKind.Dotted,
                "dashed" => PluginUnderlineKind.Dashed,
                _ => PluginUnderlineKind.Solid,
            };
            var uBrush = ResolveBrush(ReadString(u, "color"), Color.FromRgb(0xEF, 0x44, 0x44));
            var dashStyle = underlineKind switch
            {
                PluginUnderlineKind.Dotted => DashStyle.Dot as ImmutableDashStyle ?? new ImmutableDashStyle([1, 2], 0),
                PluginUnderlineKind.Dashed => DashStyle.Dash as ImmutableDashStyle ?? new ImmutableDashStyle([4, 2], 0),
                _ => null,
            };
            underlinePen = new ImmutablePen(uBrush.ToImmutable(), 1.25, dashStyle);
        }

        IBrush? overviewBrush = null;
        var overviewLane = "right";
        if (options?["overviewRuler"] is JsonObject ov)
        {
            overviewBrush = TryResolveOptionalBrush(ReadString(ov, "color"));
            overviewLane = ReadString(ov, "lane")?.ToLowerInvariant() ?? "right";
        }

        CompiledInlineTextStyle? inlineText = null;
        if (options?["inlineText"] is JsonObject it)
        {
            var isBefore = string.Equals(ReadString(it, "position"), "before", StringComparison.OrdinalIgnoreCase);
            var fg = ResolveBrush(ReadString(it, "color"), Color.FromArgb(0xB0, 0x94, 0xA3, 0xB8));
            var bg = TryResolveOptionalBrush(ReadString(it, "background"), defaultAlpha: 0x28);
            var fontStyleStr = ReadString(it, "fontStyle")?.ToLowerInvariant();
            var fontStyle = fontStyleStr == "italic" ? FontStyle.Italic : FontStyle.Normal;
            var fontWeight = fontStyleStr == "bold" ? FontWeight.SemiBold : FontWeight.Normal;
            var opacity = Math.Clamp(ReadDouble(it, "opacity") ?? 0.78, 0.1, 1.0);
            var marginEm = Math.Clamp(ReadDouble(it, "marginLeftEm") ?? 1.0, 0, 8.0);
            var cornerRadius = Math.Clamp(ReadDouble(it, "cornerRadius") ?? 3.0, 0, 8.0);
            inlineText = new CompiledInlineTextStyle(isBefore, fg, bg, fontStyle, fontWeight, opacity, marginEm, cornerRadius);
        }

        return new CompiledDecorationType(pluginId, typeId, gutter, lineBg, rangeBg, borderPen, underlineKind, underlinePen, overviewBrush, overviewLane, inlineText);
    }

    private static CompiledDecorationEntry[] CompileEntries(CompiledDecorationType type, JsonArray? rawEntries)
    {
        if (rawEntries is null || rawEntries.Count == 0) return [];
        var cap = Math.Min(rawEntries.Count, MaxEntriesPerTypePerEditor);
        var list = new List<CompiledDecorationEntry>(cap);
        for (var i = 0; i < cap; i++)
        {
            if (rawEntries[i] is not JsonObject o) continue;
            var startLine = ReadInt(o, "startLine");
            if (startLine is not >= 1) continue;
            var endLine = Math.Max(startLine.Value, ReadInt(o, "endLine") ?? startLine.Value);
            var startCol = ReadInt(o, "startColumn");
            var endCol = ReadInt(o, "endColumn");
            var entryId = ReadString(o, "id");
            var hoverText = Truncate(ReadString(o, "hoverText"), 512);
            var gutterText = Truncate(ReadString(o, "gutterText"), 12);
            var inlineText = Truncate(ReadString(o, "inlineText"), 120);
            string? dataJson = null;
            if (o["data"] is { } dataNode)
            {
                var serialized = dataNode.ToJsonString();
                if (serialized.Length <= MaxDataJsonBytes) dataJson = serialized;
            }
            list.Add(new CompiledDecorationEntry(type, entryId, startLine.Value, endLine, startCol, endCol, hoverText, gutterText, inlineText, dataJson));
        }
        return [.. list];
    }

    internal static IBrush ResolveBrush(string? spec, Color fallbackColor) =>
        TryResolveOptionalBrush(spec) ?? new ImmutableSolidColorBrush(fallbackColor);

    internal static IBrush? TryResolveOptionalBrush(string? spec, byte? defaultAlpha = null)
    {
        if (string.IsNullOrWhiteSpace(spec)) return null;
        var s = spec.Trim();
        var isDark = ArcTheme.Manager.IsDark;
        Color? resolved = s.ToLowerInvariant() switch
        {
            "success" => isDark ? Color.FromRgb(0x22, 0xC5, 0x5E) : Color.FromRgb(0x16, 0xA3, 0x4A),
            "info" => isDark ? Color.FromRgb(0x3B, 0x82, 0xF6) : Color.FromRgb(0x25, 0x63, 0xEB),
            "warning" => isDark ? Color.FromRgb(0xF5, 0x9E, 0x0B) : Color.FromRgb(0xD9, 0x77, 0x06),
            "danger" or "error" => isDark ? Color.FromRgb(0xEF, 0x44, 0x44) : Color.FromRgb(0xDC, 0x26, 0x26),
            "accent" => isDark ? Color.FromRgb(0x38, 0xBD, 0xF8) : Color.FromRgb(0x02, 0x84, 0xC7),
            "muted" => isDark ? Color.FromRgb(0x94, 0xA3, 0xB8) : Color.FromRgb(0x64, 0x74, 0x8B),
            _ => TryParseCssHexColor(s, out var hexColor) ? hexColor : null,
        };
        if (resolved is not { } color) return null;
        // Apply soft default alpha only when the caller passed a 6-digit opaque hex/semantic token for background fills.
        if (defaultAlpha is { } alpha && color.A == 0xFF && !(s.StartsWith('#') && s.Length == 9))
        {
            color = Color.FromArgb(alpha, color.R, color.G, color.B);
        }
        return new ImmutableSolidColorBrush(color);
    }

    internal static bool TryParseCssHexColor(string text, out Color color)
    {
        color = default;
        if (!text.StartsWith('#')) return false;
        var hex = text.AsSpan(1);
        if (hex.Length == 3)
        {
            if (TryHexNibble(hex[0], out var r) && TryHexNibble(hex[1], out var g) && TryHexNibble(hex[2], out var b))
            {
                color = Color.FromRgb((byte)((r << 4) | r), (byte)((g << 4) | g), (byte)((b << 4) | b));
                return true;
            }
            return false;
        }
        if (hex.Length == 6)
        {
            if (byte.TryParse(hex[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r)
                && byte.TryParse(hex[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g)
                && byte.TryParse(hex[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
            {
                color = Color.FromRgb(r, g, b);
                return true;
            }
            return false;
        }
        if (hex.Length == 8)
        {
            // CSS #RRGGBBAA order.
            if (byte.TryParse(hex[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r)
                && byte.TryParse(hex[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g)
                && byte.TryParse(hex[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b)
                && byte.TryParse(hex[6..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var a))
            {
                color = Color.FromArgb(a, r, g, b);
                return true;
            }
        }
        return false;
    }

    private static bool TryHexNibble(char c, out int value)
    {
        if (c is >= '0' and <= '9') { value = c - '0'; return true; }
        if (c is >= 'a' and <= 'f') { value = c - 'a' + 10; return true; }
        if (c is >= 'A' and <= 'F') { value = c - 'A' + 10; return true; }
        value = 0;
        return false;
    }

    private static string? ReadString(JsonObject? obj, string key) =>
        obj?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static int? ReadInt(JsonObject? obj, string key)
    {
        if (obj?[key] is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l)) return (int)l;
        if (v.TryGetValue<double>(out var d) && double.IsFinite(d)) return (int)d;
        return null;
    }

    private static double? ReadDouble(JsonObject? obj, string key)
    {
        if (obj?[key] is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d) && double.IsFinite(d)) return d;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l)) return l;
        return null;
    }

    private static string? Truncate(string? text, int maxLen) =>
        text is null || text.Length <= maxLen ? text : text[..maxLen];

    private sealed record ActiveViewZone(string PluginId, string EditorId, string ZoneId, string ZoneKey, ViewZoneSurface Surface);

    private sealed class ViewZoneSurface(PluginWorkbench workbench, string pluginId, string instanceId, UiRenderer renderer) : IPluginSurface, IDisposable
    {
        private Control? _rendered;
        private int _disposed;

        public Border Container { get; } = new()
        {
            Padding = new Thickness(10, 6),
            Margin = new Thickness(0, 2, 12, 2),
            CornerRadius = new CornerRadius(6),
        };

        public void Update(JsonNode? tree)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _rendered = tree is null ? null : renderer.Render(tree, _rendered);
            Container.Child = _rendered;
        }

        public void Error(string message)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            UiRenderer.DisposeTree(_rendered);
            _rendered = null;
            Container.Child = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap };
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            workbench.Detach(pluginId, instanceId, this);
            UiRenderer.DisposeTree(_rendered);
            _rendered = null;
            Container.Child = null;
        }
    }

    private sealed class WillSaveHook(PluginHost plugin, string hookId, string handlerKey)
    {
        private int _consecutiveTimeouts;

        public PluginHost Plugin { get; } = plugin;
        public string HookId { get; } = hookId;
        public string HandlerKey { get; } = handlerKey;
        public int ConsecutiveTimeouts => Volatile.Read(ref _consecutiveTimeouts);

        public int RecordTimeout() => Interlocked.Increment(ref _consecutiveTimeouts);
        public void ResetTimeouts() => Volatile.Write(ref _consecutiveTimeouts, 0);
    }
}

/// <summary>
/// Built-in <c>octopus.*</c> command catalog and executor exposed to plugins via <c>commands.execute</c> and
/// <c>commands.list</c> (Engine &gt;= 2.5.0 / expanded in 2.7.0).
/// </summary>
public sealed class PluginAppCommandExecutor(
    IGitService git,
    GitModule gitModule,
    IPluginProjectContext projects,
    PluginTextEditorService editors,
    IServiceProvider? services = null) : IAppCommandExecutor
{
    public const string CommandStageGitHunk = "octopus.git.stageHunk";
    public const string CommandGitRefresh = "octopus.git.refresh";
    public const string CommandEditorRevealLine = "octopus.editor.revealLine";
    public const string CommandEditorSave = "octopus.editor.save";
    public const string CommandEditorSaveAll = "octopus.editor.saveAll";
    public const string CommandWorkspaceOpenFile = "octopus.workspace.openFile";
    public const string CommandWorkspaceOpenView = "octopus.workspace.openView";
    public const string CommandWorkspaceOpenTerminal = "octopus.workspace.openTerminal";
    public const string CommandWorkspaceCloseActive = "octopus.workspace.closeActive";
    public const string CommandPreviewOpen = "octopus.preview.open";
    public const string CommandPanelOpen = "octopus.panel.open";

    private static readonly IReadOnlyList<AppCommandInfo> Catalog =
    [
        new(CommandStageGitHunk, "Stage Git Hunk", "Git"),
        new(CommandGitRefresh, "Refresh Git Status", "Git"),
        new(CommandEditorRevealLine, "Reveal Line in Editor", "Editor"),
        new(CommandEditorSave, "Save Active Editor", "Editor"),
        new(CommandEditorSaveAll, "Save All Editors", "Editor"),
        new(CommandWorkspaceOpenFile, "Open File", "Workspace"),
        new(CommandWorkspaceOpenView, "Open Plugin View", "Workspace"),
        new(CommandWorkspaceOpenTerminal, "Open Terminal", "Workspace"),
        new(CommandWorkspaceCloseActive, "Close Active Tab", "Workspace"),
        new(CommandPreviewOpen, "Open Web Preview", "Preview"),
        new(CommandPanelOpen, "Open Right Panel", "Workbench"),
    ];

    private static readonly HashSet<string> SupportedIds = new(Catalog.Select(c => c.Id), StringComparer.Ordinal);

    public IReadOnlyList<AppCommandInfo> BuiltinCommands => Catalog;

    public bool CanExecute(string commandId) => SupportedIds.Contains(commandId);

    public async Task<JsonNode?> ExecuteAsync(string commandId, JsonArray args, CancellationToken cancellationToken)
    {
        var payload = args.Count > 0 ? args[0] as JsonObject : null;
        return commandId switch
        {
            CommandStageGitHunk => await ExecuteStageGitHunkAsync(args, cancellationToken).ConfigureAwait(false),
            CommandGitRefresh => await ExecuteGitRefreshAsync(cancellationToken).ConfigureAwait(false),
            CommandEditorRevealLine => await ExecuteEditorRevealLineAsync(payload).ConfigureAwait(false),
            CommandEditorSave => JsonValue.Create(await editors.SaveEditorAsync(ReadString(payload, "editorId")).ConfigureAwait(false)),
            CommandEditorSaveAll => JsonValue.Create(await editors.SaveAllEditorsAsync().ConfigureAwait(false)),
            CommandWorkspaceOpenFile => await ExecuteOpenFileAsync(payload).ConfigureAwait(false),
            CommandWorkspaceOpenView => await ExecuteOpenViewAsync(payload).ConfigureAwait(false),
            CommandWorkspaceOpenTerminal => await ExecuteOpenTerminalAsync(payload).ConfigureAwait(false),
            CommandWorkspaceCloseActive => await ExecuteCloseActiveAsync().ConfigureAwait(false),
            CommandPreviewOpen => await ExecutePreviewOpenAsync(payload).ConfigureAwait(false),
            CommandPanelOpen => ExecutePanelOpen(payload),
            _ => throw new PluginApiException("NotFound", $"Built-in command \"{commandId}\" is not registered."),
        };
    }

    private async Task<JsonNode?> ExecuteGitRefreshAsync(CancellationToken ct)
    {
        var path = projects.Current?.Path;
        if (string.IsNullOrWhiteSpace(path)) return JsonValue.Create(false);
        var root = await git.FindRepositoryRootAsync(path, ct).ConfigureAwait(false);
        if (root is null) return JsonValue.Create(false);
        gitModule.NotifyChanged(root, projects.Current?.Id, null, "manual", []);
        return JsonValue.Create(true);
    }

    private async Task<JsonNode?> ExecuteEditorRevealLineAsync(JsonObject? payload)
    {
        var line = ReadJsonInt(payload, "line") ?? 1;
        var column = ReadJsonInt(payload, "column");
        var center = payload?["center"] is not JsonValue cv || !cv.TryGetValue<bool>(out var c) || c;
        return JsonValue.Create(await editors.RevealLineInternalAsync(ReadString(payload, "editorId"), line, column, center).ConfigureAwait(false));
    }

    private Task<JsonNode?> ExecuteOpenFileAsync(JsonObject? payload)
    {
        var rawPath = ReadString(payload, "path");
        if (string.IsNullOrWhiteSpace(rawPath)) throw PluginApiException.Invalid("\"path\" is required.");
        var fullPath = Path.IsPathRooted(rawPath)
            ? Path.GetFullPath(rawPath)
            : Path.GetFullPath(Path.Combine(projects.Current?.Path ?? "", rawPath));
        var line = ReadJsonInt(payload, "line");
        var column = ReadJsonInt(payload, "column");
        var opener = services?.GetService<IItemOpener>() ?? throw PluginApiException.Unsupported(CommandWorkspaceOpenFile);
        return Dispatcher.UIThread.InvokeAsync<JsonNode?>(() =>
        {
            var item = opener.OpenFile(fullPath, line, column);
            return item is null ? null : JsonValue.Create(item.Id);
        }).GetTask();
    }

    private Task<JsonNode?> ExecuteOpenViewAsync(JsonObject? payload)
    {
        var viewId = ReadString(payload, "viewId");
        if (string.IsNullOrWhiteSpace(viewId)) throw PluginApiException.Invalid("\"viewId\" is required.");
        var workbench = services?.GetService<PluginWorkbench>() ?? throw PluginApiException.Unsupported(CommandWorkspaceOpenView);
        return Dispatcher.UIThread.InvokeAsync<JsonNode?>(() =>
        {
            if (workbench.FindView(viewId) is not var (host, view))
            {
                throw new PluginApiException("NotFound", $"View \"{viewId}\" was not found.");
            }
            var item = workbench.OpenView(host, view, payload?["state"], ReadString(payload, "title"));
            return item is null ? null : JsonValue.Create(item.Id);
        }).GetTask();
    }

    private Task<JsonNode?> ExecuteOpenTerminalAsync(JsonObject? payload)
    {
        var cwd = ReadString(payload, "cwd");
        var title = ReadString(payload, "title");
        var opener = services?.GetService<IItemOpener>() ?? throw PluginApiException.Unsupported(CommandWorkspaceOpenTerminal);
        var projectSvc = services?.GetService<IProjectService>();
        return Dispatcher.UIThread.InvokeAsync<JsonNode?>(() =>
        {
            var item = opener.OpenTerminal(workingDirectory: cwd);
            if (item is not null && !string.IsNullOrWhiteSpace(title))
            {
                projectSvc?.SetItemTitle(item.Id, title.Trim());
            }
            return item is null ? null : JsonValue.Create(item.Id);
        }).GetTask();
    }

    private Task<JsonNode?> ExecuteCloseActiveAsync()
    {
        var projectSvc = services?.GetService<IProjectService>() ?? throw PluginApiException.Unsupported(CommandWorkspaceCloseActive);
        return Dispatcher.UIThread.InvokeAsync<JsonNode?>(() =>
        {
            var activeId = projectSvc.Current?.ActiveItemId;
            if (string.IsNullOrEmpty(activeId)) return JsonValue.Create(false);
            projectSvc.RemoveItem(activeId);
            return JsonValue.Create(true);
        }).GetTask();
    }

    private Task<JsonNode?> ExecutePreviewOpenAsync(JsonObject? payload)
    {
        var url = ReadString(payload, "url");
        if (string.IsNullOrWhiteSpace(url) || !PreviewUrlPolicy.IsAllowed(url))
        {
            throw PluginApiException.Invalid("A valid allowed preview URL is required.");
        }
        var opener = services?.GetService<IItemOpener>() ?? throw PluginApiException.Unsupported(CommandPreviewOpen);
        return Dispatcher.UIThread.InvokeAsync<JsonNode?>(() =>
        {
            var item = opener.OpenWebPreview(url);
            return item is null ? null : JsonValue.Create(item.Id);
        }).GetTask();
    }

    private JsonNode? ExecutePanelOpen(JsonObject? payload)
    {
        var panelId = ReadString(payload, "panelId");
        if (string.IsNullOrWhiteSpace(panelId)) throw PluginApiException.Invalid("\"panelId\" is required.");
        var panels = services?.GetService<PluginPanels>() ?? throw PluginApiException.Unsupported(CommandPanelOpen);
        return JsonValue.Create(panels.RequestOpen(panelId));
    }

    private static string? ReadString(JsonObject? obj, string key) =>
        obj?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private async Task<JsonNode?> ExecuteStageGitHunkAsync(JsonArray args, CancellationToken ct)
    {
        var payload = args.Count > 0 ? args[0] as JsonObject : null;
        var rawPath = payload?["path"] is JsonValue pv && pv.TryGetValue<string>(out var p) ? p.Trim() : null;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            throw PluginApiException.Invalid("\"path\" is required.");
        }
        var startLine = ReadJsonInt(payload, "startLine") ?? -1;
        var endLine = ReadJsonInt(payload, "endLine") ?? startLine;
        var editorId = payload?["editorId"] is JsonValue idv && idv.TryGetValue<string>(out var eid) ? eid : null;
        if (startLine < 0 || endLine < startLine)
        {
            throw PluginApiException.Invalid("Valid startLine/endLine is required.");
        }

        // Reject staging against stale disk text if the referenced editor has unsaved edits.
        var openBuffer = !string.IsNullOrWhiteSpace(editorId) ? editors.TryReadBuffer(editorId) : null;
        if (openBuffer is { IsDirty: true })
        {
            return new JsonObject { ["staged"] = false, ["reason"] = "unsavedChanges" };
        }

        if (openBuffer is { IsRemote: true, RemoteHostId: { Length: > 0 } hostId, RemotePath: { Length: > 0 } remotePath }
            && services is not null
            && services.GetService<IRemoteGitServiceResolver>()?.Resolve(hostId) is { } remoteGit)
        {
            var normPath = remotePath.Replace('\\', '/');
            var slash = normPath.LastIndexOf('/');
            var remoteDir = slash > 0 ? normPath[..slash] : slash == 0 ? "/" : null;
            if (string.IsNullOrWhiteSpace(remoteDir))
            {
                return new JsonObject { ["staged"] = false, ["reason"] = "notFound" };
            }
            var remoteRepoRoot = await remoteGit.FindRepositoryRootAsync(remoteDir, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(remoteRepoRoot))
            {
                return new JsonObject { ["staged"] = false, ["reason"] = "notGitRepository" };
            }
            var normRoot = remoteRepoRoot.Replace('\\', '/').TrimEnd('/');
            var comparison = normRoot.Length > 1 && normRoot[1] == ':' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!normPath.StartsWith(normRoot + "/", comparison) || normPath.Length <= normRoot.Length + 1)
            {
                throw PluginApiException.Invalid("Path is outside the git repository.");
            }
            var remoteRel = normPath[(normRoot.Length + 1)..];
            var remoteIndexObj = await remoteGit.ReadObjectTextAsync(remoteRepoRoot, "INDEX", remoteRel, cancellationToken: ct).ConfigureAwait(false);
            if (remoteIndexObj.Status == GitObjectReadStatus.NotFound)
            {
                var stageRemoteNew = await remoteGit.StageAsync(remoteRepoRoot, [remoteRel], ct).ConfigureAwait(false);
                if (!stageRemoteNew.Succeeded) return new JsonObject { ["staged"] = false, ["reason"] = stageRemoteNew.Error ?? "stageFailed" };
                gitModule.NotifyChanged(remoteRepoRoot, projects.Current?.Id, null, "index", [remoteRel]);
                return new JsonObject { ["staged"] = true };
            }
            if (remoteIndexObj.Status != GitObjectReadStatus.Found)
            {
                return new JsonObject { ["staged"] = false, ["reason"] = remoteIndexObj.Status.ToString() };
            }
            var remotePatch = GitLineDiff.BuildSingleHunkPatch(remoteRel, remoteIndexObj.Text ?? "", openBuffer.Text, startLine, endLine);
            if (remotePatch is null)
            {
                return new JsonObject { ["staged"] = false, ["reason"] = "hunkNotFound" };
            }
            var remoteApply = await remoteGit.StagePatchAsync(remoteRepoRoot, remotePatch, ct).ConfigureAwait(false);
            if (!remoteApply.Succeeded)
            {
                return new JsonObject { ["staged"] = false, ["reason"] = remoteApply.Error ?? "applyFailed" };
            }
            gitModule.NotifyChanged(remoteRepoRoot, projects.Current?.Id, null, "index", [remoteRel]);
            return new JsonObject { ["staged"] = true };
        }

        var fullPath = ResolveRealPath(Path.IsPathRooted(rawPath)
            ? Path.GetFullPath(rawPath)
            : Path.GetFullPath(Path.Combine(projects.Current?.Path ?? "", rawPath)));
        var dir = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(dir) || !File.Exists(fullPath))
        {
            return new JsonObject { ["staged"] = false, ["reason"] = "notFound" };
        }
        if (!IsWithinAnyLocalProject(fullPath))
        {
            throw PluginApiException.Invalid("Path is outside any open local project.");
        }

        var repoRoot = await git.FindRepositoryRootAsync(dir, ct).ConfigureAwait(false);
        if (repoRoot is null)
        {
            return new JsonObject { ["staged"] = false, ["reason"] = "notGitRepository" };
        }

        var fullRoot = ResolveRealPath(repoRoot);
        var relPath = Path.GetRelativePath(fullRoot, fullPath).Replace('\\', '/');
        if (relPath.StartsWith("..", StringComparison.Ordinal))
        {
            throw PluginApiException.Invalid("Path is outside the git repository.");
        }

        var indexObj = await git.ReadObjectTextAsync(fullRoot, "INDEX", relPath, cancellationToken: ct).ConfigureAwait(false);
        if (indexObj.Status == GitObjectReadStatus.NotFound)
        {
            // Untracked file: stage the file cleanly.
            var stageNew = await git.StageAsync(fullRoot, [relPath], ct).ConfigureAwait(false);
            if (!stageNew.Succeeded) return new JsonObject { ["staged"] = false, ["reason"] = stageNew.Error ?? "stageFailed" };
            gitModule.NotifyChanged(fullRoot, projects.Current?.Id, null, "index", [relPath]);
            return new JsonObject { ["staged"] = true };
        }
        if (indexObj.Status != GitObjectReadStatus.Found)
        {
            return new JsonObject { ["staged"] = false, ["reason"] = indexObj.Status.ToString() };
        }

        var currentText = await File.ReadAllTextAsync(fullPath, ct).ConfigureAwait(false);
        var patch = GitLineDiff.BuildSingleHunkPatch(relPath, indexObj.Text ?? "", currentText, startLine, endLine);
        if (patch is null)
        {
            return new JsonObject { ["staged"] = false, ["reason"] = "hunkNotFound" };
        }

        var applyResult = await git.StagePatchAsync(fullRoot, patch, ct).ConfigureAwait(false);
        if (!applyResult.Succeeded)
        {
            return new JsonObject { ["staged"] = false, ["reason"] = applyResult.Error ?? "applyFailed" };
        }

        gitModule.NotifyChanged(fullRoot, projects.Current?.Id, null, "index", [relPath]);
        return new JsonObject { ["staged"] = true };
    }

    private bool IsWithinAnyLocalProject(string canonicalFilePath)
    {
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        bool CheckRoot(string? rootPath)
        {
            if (string.IsNullOrWhiteSpace(rootPath)) return false;
            var root = Path.TrimEndingDirectorySeparator(ResolveRealPath(rootPath));
            return canonicalFilePath.StartsWith(root + Path.DirectorySeparatorChar, comparison);
        }

        if (projects.Current is { } current && string.Equals(current.LocationKind, "local", StringComparison.OrdinalIgnoreCase))
        {
            if (CheckRoot(current.Path)) return true;
            if (current.WorkspacePaths is not null && current.WorkspacePaths.Any(CheckRoot)) return true;
        }
        foreach (var proj in projects.All)
        {
            if (!string.Equals(proj.LocationKind, "local", StringComparison.OrdinalIgnoreCase)) continue;
            if (CheckRoot(proj.Path)) return true;
            if (proj.WorkspacePaths is not null && proj.WorkspacePaths.Any(CheckRoot)) return true;
        }
        return false;
    }

    private static int? ReadJsonInt(JsonObject? obj, string key)
    {
        if (obj?[key] is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l)) return (int)l;
        if (v.TryGetValue<double>(out var d) && double.IsFinite(d)) return (int)d;
        return null;
    }

    private static string ResolveRealPath(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root)) return full;
        var current = root;
        foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (info.Exists && info.LinkTarget is not null && info.ResolveLinkTarget(returnFinalTarget: true) is { } target)
            {
                current = Path.GetFullPath(target.FullName);
            }
        }
        return current;
    }
}
