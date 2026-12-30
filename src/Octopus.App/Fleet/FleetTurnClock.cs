namespace Octopus.App.Fleet;

/// <summary>
/// Notes when agents start to work. Work that was already going on when it was first seen, at the start of the app or when a
/// machine connects, has no start here: showing no time is better than a wrong one. Used on the UI thread only.
/// </summary>
internal sealed class FleetTurnClock(TimeProvider clock)
{
    // The first reports of a machine arrive this soon after it connects, and tell of work that began earlier.
    private static readonly TimeSpan CatchUpTime = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan NewItemTime = TimeSpan.FromSeconds(30);

    private readonly Dictionary<string, DateTimeOffset?> _since = new(StringComparer.Ordinal);
    private readonly HashSet<string> _rested = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _connected = new(StringComparer.Ordinal);

    public void SeeDevice(string key, bool isOnline)
    {
        if (!isOnline) _ = _connected.Remove(key);
        else _ = _connected.TryAdd(key, clock.GetUtcNow());
    }

    /// <summary>When the present turn began, or null when nobody was there to see it.</summary>
    public DateTimeOffset? Since(string itemId, string deviceKey, bool isActive, DateTimeOffset createdAt)
    {
        if (!isActive)
        {
            _ = _since.Remove(itemId);
            _ = _rested.Add(itemId);
            return null;
        }

        if (_since.TryGetValue(itemId, out var since))
        {
            return since;
        }

        var now = clock.GetUtcNow();
        var isNew = now - createdAt < NewItemTime;
        var isCaughtUp = _connected.TryGetValue(deviceKey, out var connected) && now - connected > CatchUpTime;
        return _since[itemId] = isNew ? createdAt : isCaughtUp && _rested.Contains(itemId) ? now : null;
    }
}
