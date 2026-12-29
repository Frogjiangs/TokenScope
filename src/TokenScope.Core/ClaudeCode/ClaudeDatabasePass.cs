using Microsoft.Data.Sqlite;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Storage;

namespace TokenScope.Core.ClaudeCode;

// One non-pooled SQLite connection serialized by its gate. Sharing one read
// handle and one write handle across serial ClaudeScanPasses cuts resident
// SQLite page caches in half while preserving strict connection-epoch,
// data_version, and local-write sequencing so each pass tracks its own
// independent version and ledger stamp.
internal sealed class SharedClaudeConnection(string path, bool writable) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private SqliteConnection? _connection;
    private long _connectionEpoch;
    private long _localWriteSeq;
    private int _openCount;

    internal bool Writable => writable;

    internal SemaphoreSlim Gate => _gate;

    internal bool IsOpen => Volatile.Read(ref _connection) is not null;

    internal int OpenCount => Volatile.Read(ref _openCount);

    internal long ConnectionEpoch => Volatile.Read(ref _connectionEpoch);

    internal long LocalWriteSeq => Volatile.Read(ref _localWriteSeq);

    internal async Task<SqliteConnection> GetOrOpenAsync(CancellationToken token)
    {
        if (_connection is not null)
        {
            return _connection;
        }

        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false,
            Mode = writable ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadOnly
        }.ToString());
        try
        {
            await connection.OpenAsync(token);
            await SqliteSession.ConfigureAsync(connection, token);
            if (writable)
            {
                using var pragma = connection.CreateCommand();
                pragma.CommandText = "PRAGMA busy_timeout = 5000; PRAGMA synchronous = FULL; PRAGMA wal_autocheckpoint = 8192; PRAGMA mmap_size = 2147483648;";
                await pragma.ExecuteNonQueryAsync(token);
                await ClaudeCodeStore.EnableWriteGuardsAsync(connection, token);
            }
            else
            {
                // The read-only pass scans the same local ledger; map it too.
                using var pragma = connection.CreateCommand();
                pragma.CommandText = "PRAGMA mmap_size = 2147483648;";
                await pragma.ExecuteNonQueryAsync(token);
            }

            _connection = connection;
            Interlocked.Increment(ref _connectionEpoch);
            Interlocked.Increment(ref _openCount);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    internal void AdvanceLocalWriteSeq() => Interlocked.Increment(ref _localWriteSeq);

    internal void ResetConnection()
    {
        _connection?.Dispose();
        _connection = null;
        Interlocked.Increment(ref _connectionEpoch);
    }

    public void Dispose()
    {
        ResetConnection();
        _gate.Dispose();
    }
}

// A version is only meaningful on the same connection. Consumers either own
// one non-pooled handle or share a serialized SharedClaudeConnection while
// keeping completely independent per-pass version/stamp/value caches. Never
// keep a transaction open between passes.
internal sealed class ClaudeDatabasePass<T> : IDisposable
{
    private readonly record struct PassVersion(long ConnectionEpoch, long DataVersion, long LocalWriteSeq);

    private readonly SharedClaudeConnection _connection;
    private readonly bool _ownsConnection;
    private readonly string _operation;
    private readonly RuntimeOperationMetrics? _metrics;
    private readonly bool _overviewLedger;
    private PassVersion? _version;
    private ClaudeLedgerStamp? _stamp;
    private T? _value;

    internal ClaudeDatabasePass(
        string path, bool writable, string operation, RuntimeOperationMetrics? metrics,
        bool overviewLedger = false)
        : this(new SharedClaudeConnection(path, writable), ownsConnection: true, operation, metrics, overviewLedger)
    {
    }

    internal ClaudeDatabasePass(
        SharedClaudeConnection connection, bool ownsConnection, string operation,
        RuntimeOperationMetrics? metrics, bool overviewLedger = false)
    {
        _connection = connection;
        _ownsConnection = ownsConnection;
        _operation = operation;
        _metrics = metrics;
        _overviewLedger = overviewLedger;
    }

    internal async Task<(T Value, bool Hit)> RunAsync(Func<T, bool> reusable,
        Func<SqliteConnection, SqliteTransaction, Task<T>> execute, CancellationToken token)
    {
        await _connection.Gate.WaitAsync(token);
        try
        {
            var db = await _connection.GetOrOpenAsync(token);
            var epoch = _connection.ConnectionEpoch;

            using (var read = db.BeginTransaction(deferred: true))
            {
                using var pin = db.CreateCommand();
                pin.Transaction = read;
                pin.CommandText = "SELECT 1 FROM sqlite_schema LIMIT 1;";
                await pin.ExecuteScalarAsync(token);
                long dv = await VersionAsync(db, read, token);
                var current = new PassVersion(epoch, dv, _connection.LocalWriteSeq);
                var same = _version == current;
                var stamp = _stamp;
                if (!same && _overviewLedger && !_connection.Writable)
                {
                    stamp = await ClaudeLedgerStamp.ReadAsync(db, read, token);
                    same = stamp.HasValue && stamp == _stamp;
                }

                if (same && reusable(_value!))
                {
                    await read.CommitAsync(token);
                    _version = current;
                    _metrics?.Measure(_operation + ".hit").Dispose();
                    return (_value!, true);
                }

                if (!_connection.Writable)
                {
                    var result = await RefreshReadAsync(db, read, current, execute, token);
                    _stamp = stamp;
                    return result;
                }

                await read.CommitAsync(token);
            }

            // A peer may commit between the probe and BEGIN IMMEDIATE.
            // Capture under the writer lock; never sample after releasing it.
            using var write = db.BeginTransaction(deferred: false);
            var writeDv = await VersionAsync(db, write, token);
            var (changesBefore, schemaBefore) = await ReadWriteCountersAsync(db, write, token);
            using var measurement = _metrics?.Measure(_operation + ".miss");
            var value = await execute(db, write);
            var (changesAfter, schemaAfter) = await ReadWriteCountersAsync(db, write, token);
            await write.CommitAsync(token);
            if (changesAfter != changesBefore || schemaAfter != schemaBefore)
            {
                // SQLite does not bump data_version on the connection that
                // committed a write. Advance the shared local write sequence so
                // sibling passes sharing this handle observe the mutation while
                // this pass records the post-commit sequence as its own version.
                _connection.AdvanceLocalWriteSeq();
            }

            _value = value;
            _version = new PassVersion(epoch, writeDv, _connection.LocalWriteSeq);
            return (value, false);
        }
        catch
        {
            ResetPassState();
            _connection.ResetConnection();
            throw;
        }
        finally { _connection.Gate.Release(); }
    }

    private async Task<(T, bool)> RefreshReadAsync(
        SqliteConnection db,
        SqliteTransaction tx,
        PassVersion version,
        Func<SqliteConnection, SqliteTransaction, Task<T>> execute,
        CancellationToken token)
    {
        using var measurement = _metrics?.Measure(_operation + ".miss");
        var value = await execute(db, tx);
        await tx.CommitAsync(token);
        _value = value;
        _version = version;
        return (value, false);
    }

    private static async Task<long> VersionAsync(SqliteConnection db, SqliteTransaction tx, CancellationToken token)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "PRAGMA main.data_version;";
        return (long)(await command.ExecuteScalarAsync(token))!;
    }

    private static async Task<(long TotalChanges, long SchemaVersion)> ReadWriteCountersAsync(
        SqliteConnection db,
        SqliteTransaction tx,
        CancellationToken token)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT total_changes(), (SELECT schema_version FROM pragma_schema_version);";
        using var reader = await command.ExecuteReaderAsync(token);
        await reader.ReadAsync(token);
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    private void ResetPassState()
    {
        _version = null;
        _stamp = null;
        _value = default;
    }

    public void Dispose()
    {
        ResetPassState();
        if (_ownsConnection)
        {
            _connection.Dispose();
        }
    }
}

// The continuous collector owns the handles for its run. One-shot scans
// and tools do not acquire a long-lived connection or a disposal obligation.
// All four passes run serially in the collector loop, so they consolidate
// onto 1 shared read-only connection (Roots) + 1 shared read-write connection
// (Attribution, Assign, Desktop) instead of 4 separate non-pooled handles.
internal sealed class ClaudeScanPasses : IDisposable
{
    private readonly SharedClaudeConnection _readConnection;
    private readonly SharedClaudeConnection _writeConnection;
    private readonly RuntimeOperationMetrics? _metrics;

    internal readonly ClaudeDatabasePass<(string Signature, ClaudeAttributionRefreshResult Result, bool Changed)>
        Attribution;
    internal readonly ClaudeDatabasePass<string[]> Assign;
    internal readonly ClaudeDatabasePass<(IReadOnlyList<ClaudeRootStoreStats> Stats, IReadOnlyList<ClaudeInstanceMapping> Mappings)>
        Roots;
    internal readonly ClaudeDatabasePass<int> Desktop;
    internal ClaudeCodeStore.SharedMessages? Shared;

    internal ClaudeScanPasses(string path, RuntimeOperationMetrics? metrics)
    {
        _metrics = metrics;
        _readConnection = new(path, writable: false);
        _writeConnection = new(path, writable: true);
        Attribution = new(_writeConnection, ownsConnection: false, "claude.attribution", metrics);
        Assign = new(_writeConnection, ownsConnection: false, "claude.assign", metrics);
        Roots = new(_readConnection, ownsConnection: false, "claude.roots", metrics);
        Desktop = new(_writeConnection, ownsConnection: false, "claude.desktop", metrics);
    }

    internal RuntimeOperationMetrics? Metrics => _metrics;

    internal int OpenConnectionCount => (_readConnection.IsOpen ? 1 : 0) + (_writeConnection.IsOpen ? 1 : 0);

    public void Dispose()
    {
        Attribution.Dispose();
        Assign.Dispose();
        Roots.Dispose();
        Desktop.Dispose();
        _readConnection.Dispose();
        _writeConnection.Dispose();
    }
}
