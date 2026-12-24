namespace Octopus.Remote.Desktop.Odp;

/// <summary>
/// Holds a quality level steady while the wanted level flickers. Changing the H.264 quality restarts the encoder, so a
/// round-trip time that hovers around a threshold must not cause a restart on every acknowledgement.
/// </summary>
public sealed class OdpStableLevel(TimeProvider timeProvider)
{
    /// <summary>Going down reacts sooner, because the link may already be congested.</summary>
    public static readonly TimeSpan LowerAfter = TimeSpan.FromSeconds(2);

    public static readonly TimeSpan RaiseAfter = TimeSpan.FromSeconds(6);

    private int? _current;
    private int _direction;
    private long _since;

    /// <summary>Takes the level wanted now and returns the one to use.</summary>
    public int Update(int wanted)
    {
        if (_current is not { } current)
        {
            _current = wanted;
            return wanted;
        }

        var direction = Math.Sign(wanted - current);
        if (direction != _direction)
        {
            _direction = direction;
            _since = timeProvider.GetTimestamp();
        }

        if (direction == 0 || timeProvider.GetElapsedTime(_since) < (direction < 0 ? LowerAfter : RaiseAfter)) return current;

        _direction = 0;
        _current = wanted;
        return wanted;
    }
}
