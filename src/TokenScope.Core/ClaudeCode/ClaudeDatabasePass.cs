using Microsoft.Data.Sqlite;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Storage;

namespace TokenScope.Core.ClaudeCode;

// A version is only meaningful on the same connection. Each consumer owns
// one non-pooled handle. Never keep a transaction open between passes.
internal sealed class ClaudeDatabasePass<T>(
    string path, bool writable, string operation, RuntimeOperationMetrics? metrics,
    bool overviewLedger = false) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private SqliteConnection? _connection;
    private long? _version;
    private ClaudeLedgerStamp? _stamp;
    private T? _value;

    internal async Task<(T Value, bool Hit)> RunAsync(Func<T, bool> reusable,
        Func<SqliteConnection, SqliteTransaction, Task<T>> execute, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (_connection is null)
            {
                _connection = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = path, Pooling = false,
                    Mode = writable ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadOnly
                }.ToString());
                await _connection.OpenAsync(token);
                await SqliteSession.ConfigureAsync(_connection, token);
                if (writable)
                {
                    using var pragma = _connection.CreateCommand();
                    pragma.CommandText = "PRAGMA busy_timeout = 5000; PRAGMA synchronous = NORMAL; PRAGMA mmap_size=2147483648;";
                    await pragma.ExecuteNonQueryAsync(token);
                    await ClaudeCodeStore.EnableWriteGuardsAsync(_connection, token);
                }
                else
                {
                    // The read-only pass scans the same local ledger; map it too.
                    using var pragma = _connection.CreateCommand();
                    pragma.CommandText = "PRAGMA mmap_size=2147483648;";
                    await pragma.ExecuteNonQueryAsync(token);
                }
            }

            var db = _connection;
            using (var read = db.BeginTransaction(deferred: true))
            {
                using var pin = db.CreateCommand();
                pin.Transaction = read;
                pin.CommandText = "SELECT 1 FROM sqlite_schema LIMIT 1;";
                await pin.ExecuteScalarAsync(token);
                long dv = await VersionAsync(read);
                var same = _version == dv;
                var stamp = _stamp;
                if (!same && overviewLedger && !writable)
                {
                    stamp = await ClaudeLedgerStamp.ReadAsync(db, read, token);
                    same = stamp.HasValue && stamp == _stamp;
                }
                if (same && reusable(_value!))
                {
                    await read.CommitAsync(token);
                    _version = dv;
                    metrics?.Measure(operation + ".hit").Dispose();
                    return (_value!, true);
                }
                if (!writable)
                {
                    var result = await RefreshAsync(read, dv);
                    _stamp = stamp;
                    return result;
                }
                await read.CommitAsync(token);
            }

            // A peer may commit between the probe and BEGIN IMMEDIATE.
            // Capture under the writer lock; never sample after releasing it.
            using var write = db.BeginTransaction(deferred: false);
            return await RefreshAsync(write, await VersionAsync(write));

            async Task<long> VersionAsync(SqliteTransaction tx)
            {
                using var command = db.CreateCommand();
                command.Transaction = tx;
                command.CommandText = "PRAGMA main.data_version;";
                return (long)(await command.ExecuteScalarAsync(token))!;
            }

            async Task<(T, bool)> RefreshAsync(SqliteTransaction tx, long dv)
            {
                using var measurement = metrics?.Measure(operation + ".miss");
                var value = await execute(db, tx);
                await tx.CommitAsync(token);
                _value = value;
                _version = dv;
                return (value, false);
            }
        }
        catch
        {
            Reset();
            throw;
        }
        finally { _gate.Release(); }
    }

    private void Reset()
    {
        _version = null;
        _stamp = null;
        _value = default;
        _connection?.Dispose();
        _connection = null;
    }

    public void Dispose()
    {
        Reset();
        _gate.Dispose();
    }
}

// The continuous collector owns the handles for its run. One-shot scans
// and tools do not acquire a long-lived connection or a disposal obligation.
internal sealed class ClaudeScanPasses(string path, RuntimeOperationMetrics? metrics) : IDisposable
{
    internal readonly ClaudeDatabasePass<(string Signature, ClaudeAttributionRefreshResult Result, bool Changed)>
        Attribution = new(path, true, "claude.attribution", metrics);
    internal readonly ClaudeDatabasePass<string[]> Assign = new(path, true, "claude.assign", metrics);
    internal readonly ClaudeDatabasePass<(IReadOnlyList<ClaudeRootStoreStats> Stats, IReadOnlyList<ClaudeInstanceMapping> Mappings)>
        Roots = new(path, false, "claude.roots", metrics);
    internal readonly ClaudeDatabasePass<int> Desktop = new(path, true, "claude.desktop", metrics);
    internal RuntimeOperationMetrics? Metrics => metrics;

    public void Dispose()
    {
        Attribution.Dispose();
        Assign.Dispose();
        Roots.Dispose();
        Desktop.Dispose();
    }
}
