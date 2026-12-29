using System.Diagnostics;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;
using TokenScope.Core.History;
using TokenScope.Core.IO;
using TokenScope.Core.Parsing;

namespace TokenScope.Core.Storage;

/// <summary>"Read up to here" rows that are newer than the ones in the database.</summary>
/// <remarks>
/// Several lanes read every growing rollout and each keeps its own position. What a read found (usage, quota,
/// tools, responses) is committed at once, as ever; only its position may wait, and one transaction then stores
/// the waiting positions of all lanes. A stored position can therefore be behind the stored evidence, never ahead
/// of it: after a power cut the same lines are read once more and their keys already exist.
/// The rows of one lane for one file belong together. They are stored together or not at all.
/// </remarks>
internal sealed class SourceProgressBuffer
{
    public const string Collector = "collector", History = "history", Quota = "quota-history",
        Observations = "observations", Responses = "responses";
    /// <summary>Name of a lane's own bookkeeping row; markers are named by their scope.</summary>
    public const string Position = "position";

    internal sealed record Waiting(string Lane, string Path, (string Name, object Stored, object Current)[] Rows);

    private readonly object _gate = new();
    private readonly Dictionary<(string Lane, string Path), Dictionary<string, (object Stored, object Current)>> _sources = [];
    private long _since;
    private long _version;
    private volatile bool _storing;

    /// <summary>The lane a marker belongs to, or null for a marker that is always stored at once.</summary>
    public static string? LaneOf(string scope) => scope switch
    {
        "collector" => Collector,
        "history" or "history-active-identity" => History,
        "quota-history" or "quota-history-active-identity" => Quota,
        _ => null
    };

    public int Count { get { lock (_gate) return _sources.Count; } }

    /// <summary>Changes when waiting rows reached the database: a row selected before that may be out of date.</summary>
    public long Version => Interlocked.Read(ref _version);

    /// <summary>Set while waiting rows are being committed: a reader may meet them on both sides.</summary>
    public bool Storing { get => _storing; set => _storing = value; }

    /// <summary>How long the oldest waiting row has been waiting.</summary>
    public TimeSpan Age { get { lock (_gate) return _since == 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(_since); } }

    /// <summary>
    /// What a reader has to see, given the row it found in the database. <paramref name="locked"/> says that the row
    /// was read under the write lock and is therefore current; only then can a difference mean that something else
    /// rewrote or removed it, and the database wins for every row of this lane and file.
    /// </summary>
    public T? Read<T>(string lane, string path, string name, T? stored, bool locked) where T : class
    {
        lock (_gate)
        {
            if (!_sources.TryGetValue((lane, path), out var rows) || !rows.TryGetValue(name, out var row)) return stored;
            if (stored is not null && stored.Equals(row.Stored)) return (T)row.Current;
            if (locked) Remove(lane, path);
            return stored;
        }
    }

    public void Hold(string lane, string path, (string Name, object Stored, object Current)[] rows)
    {
        lock (_gate)
        {
            if (_since == 0) _since = Stopwatch.GetTimestamp();
            if (!_sources.TryGetValue((lane, path), out var known))
                _sources.Add((lane, path), known = new(StringComparer.Ordinal));
            foreach (var (name, stored, current) in rows)
                known[name] = (known.TryGetValue(name, out var row) ? row.Stored : stored, current);
        }
    }

    /// <summary>The database now holds this lane's position itself. Without a lane: every lane's.</summary>
    public void Forget(string? lane, string path)
    {
        lock (_gate)
        {
            if (lane is not null) Remove(lane, path);
            else foreach (var key in _sources.Keys.Where(key => key.Path == path).ToArray()) Remove(key.Lane, key.Path);
        }
    }

    private void Remove(string lane, string path)
    {
        if (!_sources.Remove((lane, path))) return;
        if (_sources.Count == 0) _since = 0;
        Interlocked.Increment(ref _version);
    }

    public Waiting[] List(string? path = null)
    {
        lock (_gate)
            return _sources.Where(source => path is null || source.Key.Path == path)
                .Select(static source => new Waiting(source.Key.Lane, source.Key.Path,
                    source.Value.Select(static row => (row.Key, row.Value.Stored, row.Value.Current)).ToArray()))
                .ToArray();
    }

    /// <summary>A lane's waiting bookkeeping rows.</summary>
    public (T Stored, T Current)[] Rows<T>(string lane) where T : class
    {
        lock (_gate)
            return _sources.Where(source => source.Key.Lane == lane && source.Value.ContainsKey(Position))
                .Select(static source => source.Value[Position])
                .Select(static row => ((T)row.Stored, (T)row.Current)).ToArray();
    }
}

public sealed partial class TelemetryRepository
{
    // Only the running service holds positions back. It is the one that has a maintenance coordinator, and it stores
    // what still waits when it stops. A one-time tool or a bare repository stores each position at once.
    private static readonly TimeSpan ServiceSourceProgressDelay = TimeSpan.FromSeconds(30);

    private readonly SourceProgressBuffer _progress = new();
    // Held from a commit until its position is announced, so that a write of the waiting positions sees both or
    // neither. Whoever holds it is past its own wait for the database: it is always taken after the write lock.
    private readonly SemaphoreSlim _progressAnnouncement = new(1, 1);
    private Task _progressWriteTask = Task.CompletedTask;
    private long _sourceProgressDelayTicks;

    /// <summary>
    /// How long a source position may wait to be stored together with the other lanes' positions.
    /// Zero stores each one in the commit that reached it.
    /// </summary>
    internal TimeSpan SourceProgressDelay
    {
        get => TimeSpan.FromTicks(Volatile.Read(ref _sourceProgressDelayTicks));
        set => Volatile.Write(ref _sourceProgressDelayTicks, value.Ticks);
    }

    internal int WaitingSourcePositions => _progress.Count;

    private bool HoldsSourceProgress => SourceProgressDelay > TimeSpan.Zero;

    // Only an ordinary step forward may wait. A new, reset, invalidated or half-read position is stored at once.
    private bool MayWait(CollectorCheckpoint? from, CollectorCheckpoint to) =>
        HoldsSourceProgress && from is not null
        && from.ByteOffset <= to.ByteOffset
        && from.PendingReason is null or "incomplete_tail"
        && to.PendingReason is null or "incomplete_tail"
        && from.TokenOrdinalContract == to.TokenOrdinalContract
        && from.NextTokenOrdinal.HasValue == to.NextTokenOrdinal.HasValue;

    private bool MayWait(SourceContinuityMarker? from, SourceContinuityMarker to) =>
        HoldsSourceProgress && from is not null && from.ByteOffset <= to.ByteOffset;

    private bool MayWait(HistoryBackfillCheckpoint? from, HistoryBackfillCheckpoint to) =>
        HoldsSourceProgress && from is not null
        && from.ByteOffset <= to.ByteOffset
        && from.State is "complete" or "paused"
        && to.State is "complete" or "paused"
        && from.PendingReason is not ("oversized_line" or SharedJsonlReader.OversizedNonTokenLineReason)
        && to.PendingReason is not ("oversized_line" or SharedJsonlReader.OversizedNonTokenLineReason)
        && from.SkippedOversizedLines == to.SkippedOversizedLines
        && from.SessionId == to.SessionId
        && from.TokenOrdinalContract == to.TokenOrdinalContract
        && from.SequenceTrusted == to.SequenceTrusted;

    private bool MayWait(CodexRateLimitScanCheckpoint? from, CodexRateLimitScanCheckpoint to) =>
        HoldsSourceProgress && from is not null
        && from.DecodedOffset <= to.DecodedOffset
        && from.State == to.State && to.State != "failed" && to.LastError is null && from.LastError is null
        && from.FileId == to.FileId && from.Format == to.Format && from.RootKind == to.RootKind
        && from.ThreadId == to.ThreadId && from.PageId == to.PageId && from.Restarts == to.Restarts;

    private bool MayWait(CodexResponseLedgerSourceRow? from, CodexResponseLedgerSourceRow to) =>
        HoldsSourceProgress && from is not null
        && from.ByteOffset <= to.ByteOffset
        && from.SessionId == to.SessionId && from.SessionKind == to.SessionKind && from.Compressed == to.Compressed
        // Queries ask whether this source covers older samples; that answer is never late.
        && from.FirstRecordAt == to.FirstRecordAt && from.RecordsSeen > 0 == to.RecordsSeen > 0;

    /// <summary>
    /// Commit what a lane read and then announce or drop its waiting position. No rows: the transaction itself
    /// stored the position.
    /// </summary>
    private async Task CommitWithPositionAsync(Func<Task> commit, string? lane, string path,
        params (string Name, object Stored, object Current)[] waiting)
    {
        if (waiting.Length == 0 && !HoldsSourceProgress && _progress.Count == 0)
        {
            await commit();
            return;
        }
        await _progressAnnouncement.WaitAsync(CancellationToken.None);
        try
        {
            _progress.Storing = waiting.Length == 0;
            await commit();
            if (waiting.Length > 0) _progress.Hold(lane!, path, waiting);
            else _progress.Forget(lane, path);
        }
        finally
        {
            _progress.Storing = false;
            _progressAnnouncement.Release();
        }
        if (waiting.Length > 0) ScheduleSourceProgressWrite();
    }

    // A previous commit can release the SQLite write lock before Hold or Forget runs. Cross this barrier
    // after acquiring the write lock, even when the first Hold has yet to populate the buffer.
    private async Task WaitForProgressAnnouncementAsync(CancellationToken cancellationToken)
    {
        await _progressAnnouncement.WaitAsync(cancellationToken);
        _progressAnnouncement.Release();
    }

    /// <summary>
    /// After the announcement barrier and all buffered reads, bring this file's rows into the write transaction.
    /// From here until CommitWithPositionAsync, read only the transaction's own rows. They may still roll back.
    /// </summary>
    private async Task StoreWaitingPositionsAsync(SqliteConnection connection, SqliteTransaction transaction,
        string path, CancellationToken cancellationToken)
    {
        if (_progress.Count == 0) return;
        await StoreWaitingPositionsCoreAsync(connection, transaction, _progress.List(path), cancellationToken);
    }

    private async Task StoreWaitingPositionsCoreAsync(SqliteConnection connection, SqliteTransaction transaction,
        SourceProgressBuffer.Waiting[] sources, CancellationToken cancellationToken)
    {
        foreach (var source in sources)
        {
            // Something else changed a row of this lane and file: the database stays as it is and is read again.
            var untouched = true;
            foreach (var (_, stored, _) in source.Rows)
                untouched = untouched && stored.Equals(await ReadStoredPositionAsync(connection, transaction, stored, cancellationToken));
            if (!untouched) continue; // Forget this group with the others only after the commit succeeds.
            foreach (var (_, _, current) in source.Rows)
                await StorePositionAsync(connection, transaction, current, cancellationToken);
        }
    }

    private static async Task<object?> ReadStoredPositionAsync(SqliteConnection connection, SqliteTransaction transaction,
        object row, CancellationToken token) => row switch
    {
        CollectorCheckpoint item => await ReadStoredCheckpointAsync(connection, transaction, item.SourcePath, token),
        SourceContinuityMarker item => await ReadStoredContinuityMarkerAsync(connection, transaction, item.Scope, item.SourcePath, token),
        HistoryBackfillCheckpoint item => await ReadStoredHistoryCheckpointAsync(connection, transaction, item.SourcePath, token),
        CodexRateLimitScanCheckpoint item => await ReadStoredRateLimitScanFileAsync(connection, transaction, item.SourcePath, token),
        CodexResponseLedgerSourceRow item => await ReadStoredResponseLedgerSourceAsync(connection, transaction, item.SourcePath, token),
        _ => throw new InvalidOperationException("Unknown position row.")
    };

    private static Task StorePositionAsync(SqliteConnection connection, SqliteTransaction transaction,
        object row, CancellationToken token) => row switch
    {
        CollectorCheckpoint item => UpsertCheckpointCoreAsync(connection, transaction, item, token),
        SourceContinuityMarker item => UpsertSourceContinuityMarkerCoreAsync(connection, transaction, item, token),
        HistoryBackfillCheckpoint item => UpsertHistoryBackfillCheckpointCoreAsync(connection, transaction, item, token),
        CodexRateLimitScanCheckpoint item => UpsertCodexRateLimitScanFileCoreAsync(connection, transaction, item, token),
        CodexResponseLedgerSourceRow item => UpdateCodexResponseLedgerSourceAsync(connection, transaction, item, token),
        _ => throw new InvalidOperationException("Unknown position row.")
    };

    private async Task<CollectorCheckpoint?> ReadCheckpointAsync(SqliteConnection connection,
        SqliteTransaction transaction, string path, CancellationToken token) =>
        _progress.Read(SourceProgressBuffer.Collector, path, SourceProgressBuffer.Position,
            await ReadStoredCheckpointAsync(connection, transaction, path, token), locked: true);

    private async Task<SourceContinuityMarker?> ReadSourceContinuityMarkerAsync(SqliteConnection connection,
        SqliteTransaction transaction, string scope, string path, CancellationToken token) =>
        WithWaiting(await ReadStoredContinuityMarkerAsync(connection, transaction, scope, path, token), scope, path, locked: true);

    private async Task<HistoryBackfillCheckpoint?> ReadHistoryCheckpointAsync(SqliteConnection connection,
        SqliteTransaction transaction, string path, CancellationToken token) =>
        _progress.Read(SourceProgressBuffer.History, path, SourceProgressBuffer.Position,
            await ReadStoredHistoryCheckpointAsync(connection, transaction, path, token), locked: true);

    private SourceContinuityMarker? WithWaiting(SourceContinuityMarker? stored, string scope, string path, bool locked = false) =>
        SourceProgressBuffer.LaneOf(scope) is { } lane ? _progress.Read(lane, path, scope, stored, locked) : stored;

    private CollectorCheckpoint WithWaiting(CollectorCheckpoint stored) =>
        _progress.Read(SourceProgressBuffer.Collector, stored.SourcePath, SourceProgressBuffer.Position, stored, locked: false)!;

    private HistoryBackfillCheckpoint WithWaiting(HistoryBackfillCheckpoint stored) =>
        _progress.Read(SourceProgressBuffer.History, stored.SourcePath, SourceProgressBuffer.Position, stored, locked: false)!;

    /// <summary>
    /// Read rows that may have a newer position waiting. If waiting positions were stored between the query and the
    /// look at the buffer, the query's answer is out of date and is asked for again.
    /// </summary>
    private async Task<T> ReadPositionsAsync<T>(Func<Task<T>> query)
    {
        while (true)
        {
            var version = _progress.Version;
            var result = await query();
            if (_progress.Version == version) return result;
        }
    }

    /// <summary>Totals over the response lane's stored rows plus what its waiting rows add to them.</summary>
    private async Task<long[]> AddWaitingResponseRowsAsync(Func<Task<long[]>> query,
        params Func<CodexResponseLedgerSourceRow, long>[] columns)
    {
        while (true)
        {
            var version = _progress.Version;
            var totals = await query();
            var rows = _progress.Rows<CodexResponseLedgerSourceRow>(SourceProgressBuffer.Responses);
            if (!_progress.Storing && _progress.Version == version)
            {
                for (var i = 0; i < columns.Length; i++)
                    totals[i] += rows.Sum(row => columns[i](row.Current) - columns[i](row.Stored));
                return totals;
            }
            // The rows are being stored right now: the query may or may not have seen them.
            await _progressAnnouncement.WaitAsync();
            _progressAnnouncement.Release();
        }
    }

    // The positions reach the database even if every source goes quiet now.
    private void ScheduleSourceProgressWrite()
    {
        lock (_derivedReadModelRefreshSync)
        {
            if (_derivedReadModelRefreshStopped || !_progressWriteTask.IsCompleted || _progress.Count == 0) return;
            _progressWriteTask = Task.Run(() => WriteSourceProgressAsync(_derivedReadModelRefreshStop.Token));
        }
    }

    private async Task WriteSourceProgressAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                // Retire under the scheduling lock so a concurrent Hold always has a writer.
                lock (_derivedReadModelRefreshSync)
                {
                    if (_progress.Count == 0)
                    {
                        _progressWriteTask = Task.CompletedTask;
                        return;
                    }
                }
                var remaining = SourceProgressDelay - _progress.Age;
                if (remaining > TimeSpan.Zero)
                {
                    await Task.Delay(remaining, token);
                    continue;
                }
                try
                {
                    await FlushSourceProgressAsync(token);
                }
                catch (Exception exception) when (exception is SqliteException or IOException)
                {
                    // Busy or unavailable: the rows keep waiting and are tried again.
                    await Task.Delay(ServiceSourceProgressDelay, token);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// The readers have stopped: store what still waits. Should that fail, the next start only reads a few lines again.
    /// </summary>
    private async Task StopSourceProgressAsync(Task writer, CancellationToken cancellationToken)
    {
        try
        {
            await writer.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }
        catch (TimeoutException)
        {
            // The cancelled writer is still in SQLite. Leave the tail for replay instead of racing it.
            return;
        }
        try
        {
            await FlushSourceProgressAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is SqliteException or IOException)
        {
        }
    }

    /// <summary>Store every waiting position in one transaction.</summary>
    internal async Task FlushSourceProgressAsync(CancellationToken cancellationToken = default)
    {
        await WaitForProgressAnnouncementAsync(cancellationToken);
        if (_progress.Count == 0) return;
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await _progressAnnouncement.WaitAsync(cancellationToken);
        try
        {
            // Listed under both locks: each listed position belongs to a commit that is already in the database.
            var sources = _progress.List();
            if (sources.Length == 0) return;
            using var measured = CollectorMetrics?.Measure("collector.progress.commit");
            await StoreWaitingPositionsCoreAsync(connection, transaction, sources, cancellationToken);
            _progress.Storing = true;
            await transaction.CommitAsync(cancellationToken);
            foreach (var source in sources) _progress.Forget(source.Lane, source.Path);
        }
        finally
        {
            _progress.Storing = false;
            _progressAnnouncement.Release();
        }
    }
}
