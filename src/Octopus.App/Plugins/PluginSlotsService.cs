using System.Collections.Concurrent;
using Octopus.App.Common.Abstractions;
using Octopus.Core.Plugins;
using Octopus.Plugins.Runtime;

namespace Octopus.App.Plugins;

/// <summary>One plugin slot contribution paired with its owning host and registration state.</summary>
public sealed record PluginSlotEntry(
    PluginHost Host,
    SlotContribution Contribution,
    bool IsRegistered);

/// <summary>
/// Registry of unified workbench UI slots contributed by enabled plugins (<c>contributes.slots</c> +
/// <c>slots.register</c>). Maintains an O(1) lookup snapshot per slot name so mounted <see cref="PluginSlot"/>
/// controls stay hidden with zero allocations whenever no plugin targets that slot.
/// </summary>
public sealed class PluginSlotsService
{
    public const int MaxSlotsPerPlugin = 16;

    private readonly PluginManager _manager;
    private readonly ConcurrentDictionary<(string PluginId, string SlotContributionId), byte> _registered = new();
    private volatile IReadOnlyDictionary<string, IReadOnlyList<PluginSlotEntry>> _bySlot =
        new Dictionary<string, IReadOnlyList<PluginSlotEntry>>(StringComparer.Ordinal);

    public PluginSlotsService(PluginManager manager)
    {
        _manager = manager;
        _manager.HostChanged += (_, _) => Rebuild(slotFilter: null);
        Rebuild(slotFilter: null);
    }

    /// <summary>Raised on the UI thread when slot entries or registrations change (arg is slot name or null for all).</summary>
    public event EventHandler<string?>? Changed;

    /// <summary>Fast O(1) check used by <see cref="PluginSlot"/> before allocating any child controls.</summary>
    public bool HasAny(string slotName) =>
        !string.IsNullOrEmpty(slotName) && _bySlot.TryGetValue(slotName, out var list) && list.Count > 0;

    /// <summary>Returns ordered slot entries targeting <paramref name="slotName"/>.</summary>
    public IReadOnlyList<PluginSlotEntry> EntriesFor(string slotName) =>
        !string.IsNullOrEmpty(slotName) && _bySlot.TryGetValue(slotName, out var list) ? list : [];

    public void Register(PluginHost plugin, string contributionId)
    {
        var spec = plugin.Manifest.Contributes.Slots.FirstOrDefault(s => string.Equals(s.Id, contributionId, StringComparison.Ordinal));
        if (spec is null)
        {
            plugin.Write(PluginLogLevel.Warn, $"slots.register(\"{contributionId}\"): not declared in contributes.slots.");
            return;
        }
        var count = _registered.Keys.Count(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal));
        if (count >= MaxSlotsPerPlugin && !_registered.ContainsKey((plugin.Id, contributionId)))
        {
            plugin.Write(PluginLogLevel.Warn, $"slots.register(\"{contributionId}\"): limit of {MaxSlotsPerPlugin} slots exceeded.");
            return;
        }
        _registered[(plugin.Id, contributionId)] = 0;
        Rebuild(spec.Slot);
    }

    public void Unregister(PluginHost plugin, string contributionId)
    {
        if (!_registered.TryRemove((plugin.Id, contributionId), out _)) return;
        var spec = plugin.Manifest.Contributes.Slots.FirstOrDefault(s => string.Equals(s.Id, contributionId, StringComparison.Ordinal));
        Rebuild(spec?.Slot);
    }

    public void Refresh(PluginHost plugin, string? contributionId)
    {
        if (string.IsNullOrWhiteSpace(contributionId))
        {
            PostChanged(slotName: null);
            return;
        }
        var spec = plugin.Manifest.Contributes.Slots.FirstOrDefault(s => string.Equals(s.Id, contributionId, StringComparison.Ordinal));
        PostChanged(spec?.Slot);
    }

    public void RemoveAll(PluginHost plugin)
    {
        var removed = false;
        foreach (var key in _registered.Keys.Where(k => string.Equals(k.PluginId, plugin.Id, StringComparison.Ordinal)).ToList())
        {
            removed |= _registered.TryRemove(key, out _);
        }
        if (removed) Rebuild(slotFilter: null);
    }

    private void Rebuild(string? slotFilter)
    {
        var grouped = new Dictionary<string, List<PluginSlotEntry>>(StringComparer.Ordinal);
        foreach (var host in _manager.Hosts)
        {
            if (host.State is PluginHostState.Failed or PluginHostState.Stopped) continue;
            var addedForPlugin = 0;
            foreach (var slot in host.Manifest.Contributes.Slots)
            {
                if (addedForPlugin >= MaxSlotsPerPlugin) break;
                if (string.IsNullOrWhiteSpace(slot.Slot)) continue;
                addedForPlugin++;
                var isReg = _registered.ContainsKey((host.Id, slot.Id));
                if (!grouped.TryGetValue(slot.Slot, out var list))
                {
                    list = [];
                    grouped[slot.Slot] = list;
                }
                list.Add(new PluginSlotEntry(host, slot, isReg));
            }
        }

        var snapshot = new Dictionary<string, IReadOnlyList<PluginSlotEntry>>(grouped.Count, StringComparer.Ordinal);
        foreach (var (slotName, list) in grouped)
        {
            list.Sort((a, b) =>
            {
                var ord = a.Contribution.Order.CompareTo(b.Contribution.Order);
                if (ord != 0) return ord;
                var pid = string.CompareOrdinal(a.Host.Id, b.Host.Id);
                return pid != 0 ? pid : string.CompareOrdinal(a.Contribution.Id, b.Contribution.Id);
            });
            snapshot[slotName] = list;
        }

        _bySlot = snapshot;
        PostChanged(slotFilter);
    }

    private void PostChanged(string? slotName)
    {
        if (UiDispatcher.Current.CheckAccess())
        {
            Changed?.Invoke(this, slotName);
        }
        else
        {
            UiDispatcher.Current.Post(() => Changed?.Invoke(this, slotName));
        }
    }
}
