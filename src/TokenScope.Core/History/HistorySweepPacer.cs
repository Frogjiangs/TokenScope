namespace TokenScope.Core.History;

/// <summary>
/// Spaces out scheduled history sweeps that found nothing to do: up to 30 s
/// apart while sources are active, up to 5 min while they are quiet. Active-lane
/// progress neither resets nor shortens this back-off; only a sweep that did
/// work, or a discovery signal, makes the next sweep due at once.
/// </summary>
public sealed class HistorySweepPacer
{
    private readonly object _sync = new();
    private TimeSpan _lastIdleSweep;
    private int _idleSweeps;

    /// <param name="now">A monotonic reading. A backward step counts as due.</param>
    public bool IsDue(TimeSpan now, bool sourcesActive) => Remaining(now, sourcesActive) <= TimeSpan.Zero;

    public TimeSpan Remaining(TimeSpan now, bool sourcesActive)
    {
        lock (_sync)
        {
            if (_idleSweeps == 0 || now < _lastIdleSweep) return TimeSpan.Zero;
            var interval = TimeSpan.FromSeconds(Math.Min(sourcesActive ? 30 : 300, 5 << _idleSweeps));
            var remaining = interval - (now - _lastIdleSweep);
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }

    public void Record(TimeSpan now, bool madeProgress)
    {
        lock (_sync)
        {
            if (madeProgress)
            {
                _idleSweeps = 0;
                return;
            }

            _idleSweeps = Math.Min(6, _idleSweeps + 1);
            _lastIdleSweep = now;
        }
    }

    public void Reset()
    {
        lock (_sync) _idleSweeps = 0;
    }
}
