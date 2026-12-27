namespace TokenScope.Core.Hosting;

[System.Flags]
internal enum SnapshotSource
{
    None = 0,
    Codex = 1,
    Claude = 2,
    T3 = 4,
    Ag = 8,
    Backfill = 16
}

internal readonly record struct InputRevisions(long Codex, long Claude, long T3, long Ag, long Backfill)
{
    public static InputRevisions Zero => new(0, 0, 0, 0, 0);

    public bool IsComponentWiseGreaterOrEqual(InputRevisions other) =>
        Codex >= other.Codex
        && Claude >= other.Claude
        && T3 >= other.T3
        && Ag >= other.Ag
        && Backfill >= other.Backfill;

    public bool HasAnyAheadOf(InputRevisions other) =>
        Codex > other.Codex
        || Claude > other.Claude
        || T3 > other.T3
        || Ag > other.Ag
        || Backfill > other.Backfill;
}

internal readonly record struct SnapshotFence(string BootId, long ScopeEpoch, InputRevisions InputRevisions);

internal interface ISnapshotRevisionTracker
{
    SnapshotFence Capture();
    /// <param name="accountsOf">Whose accounts changed, when no source that advances says it. Unnamed, it may be anybody's.</param>
    void Advance(SnapshotSource changed, bool scopeChanged = false, SnapshotSource accountsOf = SnapshotSource.None);
    /// <summary>Whose accounts have changed after this scope began.</summary>
    SnapshotSource ScopeChangedSince(long scopeEpoch);
    bool TryPublish(string requestKey, SnapshotFence captured, System.Action<long, bool> publish);
}

internal sealed class SnapshotRevisionTracker : ISnapshotRevisionTracker
{
    private readonly object _gate = new();
    private readonly string _bootId;
    private long _scopeEpoch;
    // The last scope that began with another account of this source.
    private readonly Dictionary<SnapshotSource, long> _scopes = [];
    private long _snapshotSeq;
    private long _codex;
    private long _claude;
    private long _t3;
    private long _ag;
    private long _backfill;

    private readonly Dictionary<string, (long ScopeEpoch, InputRevisions LastPublished)> _watermarks =
        new(StringComparer.Ordinal);

    public SnapshotRevisionTracker(string? bootId = null)
    {
        _bootId = string.IsNullOrWhiteSpace(bootId) ? Guid.NewGuid().ToString("N") : bootId.Trim();
    }

    public string BootId => _bootId;

    public SnapshotFence Capture()
    {
        lock (_gate)
        {
            return new SnapshotFence(
                _bootId,
                _scopeEpoch,
                new InputRevisions(_codex, _claude, _t3, _ag, _backfill));
        }
    }

    public void Advance(SnapshotSource changed, bool scopeChanged = false, SnapshotSource accountsOf = SnapshotSource.None)
    {
        lock (_gate)
        {
            if (scopeChanged)
            {
                _scopeEpoch++;
                var whose = accountsOf != SnapshotSource.None ? accountsOf : changed;
                foreach (var source in Enum.GetValues<SnapshotSource>())
                    if (whose == SnapshotSource.None || (whose & source) != 0) _scopes[source] = _scopeEpoch;
                _watermarks.Clear();
            }

            if ((changed & SnapshotSource.Codex) != 0) _codex++;
            if ((changed & SnapshotSource.Claude) != 0) _claude++;
            if ((changed & SnapshotSource.T3) != 0) _t3++;
            if ((changed & SnapshotSource.Ag) != 0) _ag++;
            if ((changed & SnapshotSource.Backfill) != 0) _backfill++;
        }
    }

    public SnapshotSource ScopeChangedSince(long scopeEpoch)
    {
        lock (_gate)
        {
            return _scopes.Where(scope => scope.Value > scopeEpoch).Aggregate(SnapshotSource.None, (all, scope) => all | scope.Key);
        }
    }

    public bool TryPublish(string requestKey, SnapshotFence captured, System.Action<long, bool> publish)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestKey);
        ArgumentNullException.ThrowIfNull(publish);

        lock (_gate)
        {
            if (!string.Equals(captured.BootId, _bootId, StringComparison.Ordinal))
                return false;

            // Reject both stale (< current) and future (> current) epochs within the same boot.
            if (captured.ScopeEpoch != _scopeEpoch)
                return false;

            if (_watermarks.TryGetValue(requestKey, out var watermark)
                && watermark.ScopeEpoch == _scopeEpoch
                && !captured.InputRevisions.IsComponentWiseGreaterOrEqual(watermark.LastPublished))
            {
                return false;
            }

            var current = new InputRevisions(_codex, _claude, _t3, _ag, _backfill);
            var refreshPending = current.HasAnyAheadOf(captured.InputRevisions);
            var nextSeq = ++_snapshotSeq;

            _watermarks[requestKey] = (_scopeEpoch, captured.InputRevisions);
            publish(nextSeq, refreshPending);
            return true;
        }
    }
}

public sealed partial class LocalDashboardHost
{
    internal readonly ISnapshotRevisionTracker _snapshotRevisions = new SnapshotRevisionTracker();
}

