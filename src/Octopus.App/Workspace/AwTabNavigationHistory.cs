namespace Octopus.App.Workspace;

/// <summary>One visited tab location in the desktop workbench navigation stack.</summary>
public readonly record struct AwTabHistoryEntry(string ProjectId, string PaneId);

/// <summary>
/// Bounded browser-style Back/Forward tab activation history for the desktop workbench (#524).
/// Skips closed tabs automatically when navigating and suppresses self-recording during replay.
/// </summary>
public sealed class AwTabNavigationHistory
{
    public const int MaxEntries = 64;

    private readonly List<AwTabHistoryEntry> _entries = [];
    private int _index = -1;
    private bool _isNavigating;

    public int Count => _entries.Count;

    public bool CanGoBack => _index > 0;

    public bool CanGoForward => _index >= 0 && _index + 1 < _entries.Count;

    public void Record(string projectId, string paneId)
    {
        if (_isNavigating || string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(paneId))
        {
            return;
        }

        var next = new AwTabHistoryEntry(projectId, paneId);
        if (_index >= 0 && _index < _entries.Count && _entries[_index] == next)
        {
            return;
        }

        if (_index + 1 < _entries.Count)
        {
            _entries.RemoveRange(_index + 1, _entries.Count - (_index + 1));
        }

        _entries.Add(next);
        if (_entries.Count > MaxEntries)
        {
            var overflow = _entries.Count - MaxEntries;
            _entries.RemoveRange(0, overflow);
        }

        _index = _entries.Count - 1;
    }

    public bool TryNavigateBack(Func<AwTabHistoryEntry, bool> tryActivate) =>
        TryNavigate(step: -1, tryActivate);

    public bool TryNavigateForward(Func<AwTabHistoryEntry, bool> tryActivate) =>
        TryNavigate(step: 1, tryActivate);

    private bool TryNavigate(int step, Func<AwTabHistoryEntry, bool> tryActivate)
    {
        ArgumentNullException.ThrowIfNull(tryActivate);
        if (_entries.Count == 0 || _index < 0)
        {
            return false;
        }

        var candidate = _index + step;
        while (candidate >= 0 && candidate < _entries.Count)
        {
            var target = _entries[candidate];
            _isNavigating = true;
            try
            {
                if (tryActivate(target))
                {
                    _index = candidate;
                    return true;
                }
            }
            finally
            {
                _isNavigating = false;
            }

            // Skip closed/stale entries and continue searching in the requested direction.
            candidate += step;
        }

        return false;
    }
}
