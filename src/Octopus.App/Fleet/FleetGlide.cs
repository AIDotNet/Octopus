using System.Numerics;
using AwAUI.UI;

namespace Octopus.App.Fleet;

/// <summary>Machines on their way to a new place. They are already laid out there; this is how far they still seem to be away.</summary>
internal sealed class FleetGlide
{
    private const double Seconds = .24;

    private readonly FleetTween _tween = new();
    private IReadOnlyDictionary<string, Vector2> _offsets = new Dictionary<string, Vector2>();
    private float _rest;

    /// <summary>Raised for every step, and once more on arrival.</summary>
    public event Action? Moved;

    public bool IsRunning => _tween.IsRunning;

    /// <summary>Changes with every step.</summary>
    public int Version { get; private set; }

    public bool Has(string key) => IsRunning && _offsets.ContainsKey(key);

    public IEnumerable<string> Keys => _offsets.Keys;

    public Vector2 Of(string key) => _offsets.TryGetValue(key, out var offset) ? offset * _rest : default;

    public void Start(UIRoot? root, IReadOnlyDictionary<string, Vector2> offsets)
    {
        _offsets = offsets;
        _tween.Start(root, Seconds, way => Step(1 - (float)way), Arrive);
    }

    public void Stop()
    {
        if (!IsRunning) return;
        _tween.Stop();
        Step(0);
        Arrive();
    }

    private void Step(float rest)
    {
        _rest = rest;
        Version++;
        Moved?.Invoke();
    }

    private void Arrive()
    {
        _offsets = new Dictionary<string, Vector2>();
        Moved?.Invoke();
    }
}
