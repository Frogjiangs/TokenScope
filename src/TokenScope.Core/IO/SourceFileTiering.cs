using System.Collections.Concurrent;

namespace TokenScope.Core.IO;

/// <summary>A file a full round listed: its stored spelling, when it was last written, whether work on it is unfinished.</summary>
public readonly record struct SourceFileSeen(string Path, DateTime LastWriteUtc, bool Unfinished, string? Tag = null);

/// <summary>What the next round must do, and the names taken for it.</summary>
/// <param name="Full">Look at every file.</param>
/// <param name="Named">
/// Names signalled since the previous round. Listed files come back in the spelling the last full
/// round stored; a name that round did not list comes back as given.
/// </param>
public sealed record SourceFileRound(bool Full, IReadOnlyList<string> Named);

/// <summary>
/// The one rule every polling reader of append-only source files follows, whatever the provider:
/// look at every file only now and then, and in between only at the files likely to have changed.
/// <para>
/// A full round is due the first time, once the interval has passed since the last one ended,
/// after <see cref="RequireFull"/> or <see cref="Fail"/>, after a full round that was begun but
/// never completed, and, when the reader asks for it, as soon as a file the last full round did not
/// list is named. Between full rounds the hot set is: files
/// written within the hot window as of the last full round, files that round left unfinished, files
/// read since the full round before it (<see cref="MarkRead"/>), and files named since. A reader adds
/// its own reasons through <see cref="RequireFull"/>.
/// </para>
/// <para>
/// Counting from the end keeps a whole interval of hot rounds between full rounds however long a
/// full round takes: a slow or busy machine must not spend more of its time on full rounds.
/// </para>
/// <para>
/// Names and <see cref="RequireFull"/> may come from any thread. Everything else belongs to the
/// single thread that runs the rounds.
/// </para>
/// </summary>
public sealed class SourceFileTiering
{
    private readonly TimeSpan _fullInterval;
    private readonly TimeSpan _hotWindow;
    private readonly bool _unlistedNameForcesFull;
    private readonly ConcurrentDictionary<string, byte> _named = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, SourceFileSeen> _listed = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string?> _hot = new(StringComparer.OrdinalIgnoreCase);
    private int _requireFull;
    private bool _hasFullRound;
    private long _lastFullStarted;
    private long _lastFullCompleted;
    // A full round handed out by Begin that CompleteFull has not closed: the next round is full again,
    // whether or not the reader reported the failure.
    private bool _fullOpen;
    private readonly HashSet<string> _readSince = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="unlistedNameForcesFull">
    /// True when a reader must never act on a name before a full round has stored its spelling.
    /// </param>
    public SourceFileTiering(TimeSpan fullInterval, TimeSpan hotWindow, bool unlistedNameForcesFull = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(fullInterval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(hotWindow, TimeSpan.Zero);
        _fullInterval = fullInterval;
        _hotWindow = hotWindow;
        _unlistedNameForcesFull = unlistedNameForcesFull;
    }

    /// <summary>A watcher or another reader saw this file change.</summary>
    public void Name(string path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            _named[path] = 0;
        }
    }

    /// <summary>The listing can no longer be trusted, or work is left that only a full round finds.</summary>
    public void RequireFull() => Interlocked.Exchange(ref _requireFull, 1);

    /// <summary>The round did not finish; the next one is a full round.</summary>
    public void Fail() => RequireFull();

    /// <summary>
    /// A round, hot or full, read new content from this file. It stays in the hot set through the
    /// next full round whatever its last write time says: a writer that keeps its handle open may
    /// not move that time. Called by the thread that runs the rounds.
    /// </summary>
    public void MarkRead(string path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            _readSince.Add(path);
        }
    }

    /// <summary>Whether the last full round listed this file, and under which spelling and tag.</summary>
    public bool TryGetListed(string path, out SourceFileSeen listed) => _listed.TryGetValue(path, out listed);

    /// <summary>The hot set left by the last full round: stored spelling, and the tag given then.</summary>
    public IReadOnlyDictionary<string, string?> HotFiles => _hot;

    /// <summary>How many files the last full round listed.</summary>
    public int ListedCount => _listed.Count;

    /// <summary>Every file the last full round listed: stored spelling, write time, unfinished flag and tag.</summary>
    public IReadOnlyDictionary<string, SourceFileSeen> ListedFiles => _listed;

    /// <summary>Decides the next round and takes the names signalled so far.</summary>
    /// <param name="monotonicMilliseconds">A monotonic reading; a backward step makes the full round due.</param>
    public SourceFileRound Begin(long monotonicMilliseconds)
    {
        // A reading earlier than the recorded end means the two clocks disagreed: count from now.
        _lastFullCompleted = Math.Min(_lastFullCompleted, monotonicMilliseconds);
        var named = new List<string>();
        var unlisted = false;
        foreach (var path in _named.Keys)
        {
            if (!_named.TryRemove(path, out _))
            {
                continue;
            }

            if (_listed.TryGetValue(path, out var listed))
            {
                named.Add(listed.Path);
            }
            else
            {
                named.Add(path);
                unlisted = true;
            }
        }

        var required = Interlocked.Exchange(ref _requireFull, 0) != 0;
        var due = monotonicMilliseconds - _lastFullCompleted >= (long)_fullInterval.TotalMilliseconds;
        var full = !_hasFullRound
                   || required
                   || _fullOpen
                   || monotonicMilliseconds < _lastFullStarted
                   || due
                   || unlisted && _unlistedNameForcesFull;
        _fullOpen = full;
        return new SourceFileRound(full, named);
    }

    /// <summary>Stores what a full round saw; the hot set for the rounds until the next one follows from it.</summary>
    /// <param name="startedMilliseconds">The reading given to <see cref="Begin"/> for this round.</param>
    /// <param name="completedMilliseconds">
    /// The same clock's reading now; the interval to the next full round counts from it. Left out,
    /// the round counts as instantaneous.
    /// </param>
    public void CompleteFull(long startedMilliseconds, DateTime nowUtc, IEnumerable<SourceFileSeen> files,
        long? completedMilliseconds = null)
    {
        ArgumentNullException.ThrowIfNull(files);
        var listed = new Dictionary<string, SourceFileSeen>(StringComparer.OrdinalIgnoreCase);
        var hot = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            listed[file.Path] = file;
            if (file.Unfinished || nowUtc - file.LastWriteUtc < _hotWindow || _readSince.Contains(file.Path))
            {
                hot[file.Path] = file.Tag;
            }
        }

        _readSince.Clear();

        _listed = listed;
        _hot = hot;
        _lastFullStarted = startedMilliseconds;
        _lastFullCompleted = Math.Max(startedMilliseconds, completedMilliseconds ?? startedMilliseconds);
        _fullOpen = false;
        _hasFullRound = true;
    }
}
