using System.Collections.ObjectModel;
using System.Text;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;
using TokenScope.Core.Parsing;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    private static readonly CodexRateLimitObservationTableStats MissingObservationTable =
        new(false, 0, Array.Empty<CodexRateLimitObservationCount>(), 0,
            new ReadOnlyDictionary<string, long>(new Dictionary<string, long>()), 0, 0, 0);

    private CodexObservationStatusProjection? _codexObservationStatusProjection;

    public async Task<CodexRateLimitObservationTableStats> GetCodexRateLimitObservationStatsAsync(
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_databasePath))
        {
            return MissingObservationTable;
        }

        var poolClearGeneration = Volatile.Read(ref _databasePoolClearGeneration);
        var fileStamp = TryReadDatabaseFileStamp();
        await using var connection = new SqliteConnection(_readOnlyConnectionString);
        await connection.OpenAsync(cancellationToken);
        await SqliteSession.ConfigureReadOnlyAsync(connection, cancellationToken);
        await using var snapshot = connection.BeginTransaction(deferred: true);
        await using var command = connection.CreateCommand();
        command.Transaction = snapshot;
        command.CommandText = """
            SELECT 1 FROM sqlite_schema WHERE name = 'codex_rate_limit_observation_scopes_v2';
            """;
        if (await command.ExecuteScalarAsync(cancellationToken) is null)
        {
            return MissingObservationTable;
        }

        command.CommandText = "PRAGMA main.data_version;";
        var dataVersion = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));

        long rows, links, files, complete, failed;
        bool packed;
        command.CommandText = """
            SELECT (SELECT COUNT(*) FROM codex_rate_limit_observations),
                   (SELECT COUNT(*) FROM codex_rate_limit_account_links),
                   (SELECT COUNT(*) FROM codex_rate_limit_scan_files),
                   (SELECT COUNT(*) FROM codex_rate_limit_scan_files WHERE state = 'complete'),
                   (SELECT COUNT(*) FROM codex_rate_limit_scan_files WHERE state = 'failed'),
                   EXISTS (SELECT 1 FROM pragma_table_xinfo('codex_rate_limit_observations') WHERE name = '_observed_ms');
            """;
        await using (var counts = await command.ExecuteReaderAsync(cancellationToken))
        {
            await counts.ReadAsync(cancellationToken);
            rows = counts.GetInt64(0);
            links = counts.GetInt64(1);
            files = counts.GetInt64(2);
            complete = counts.GetInt64(3);
            failed = counts.GetInt64(4);
            packed = counts.GetBoolean(5);
        }

        // Both input ledgers are append-only on the same physical database. Verify
        // handle continuity, data_version, and file stamp so same-path replacement
        // with matching counts never serves stale projections.
        var currentHandle = connection.Handle;
        var projection = Volatile.Read(ref _codexObservationStatusProjection);
        var canReuse = projection is not null
            && projection.Rows == rows
            && projection.Links == links
            && projection.PoolClearGeneration == poolClearGeneration
            && currentHandle is { IsClosed: false, IsInvalid: false }
            && projection.PublisherHandle is not null
            && projection.PublisherHandle.TryGetTarget(out var publisherHandle)
            && !publisherHandle.IsClosed
            && !publisherHandle.IsInvalid
            && (!ReferenceEquals(publisherHandle, currentHandle) || projection.DataVersion == dataVersion)
            && projection.FileStamp is { } prevStamp
            && fileStamp is { } curStamp
            && prevStamp == curStamp;
        if (!canReuse || projection is null)
        {
            projection = await ReadCodexObservationStatusProjectionAsync(
                command, rows, links, packed,
                CaptureHandle(connection), dataVersion, fileStamp, poolClearGeneration,
                cancellationToken);
            Volatile.Write(ref _codexObservationStatusProjection, projection);
        }

        return new(true, rows, projection.Groups, links, projection.States, files, complete, failed);
    }

    private static async Task<CodexObservationStatusProjection> ReadCodexObservationStatusProjectionAsync(
        SqliteCommand command, long rows, long links, bool packed,
        WeakReference<SQLitePCL.sqlite3>? publisherHandle, long dataVersion, DatabaseFileStamp? fileStamp,
        long poolClearGeneration, CancellationToken cancellationToken)
    {
        var scopeIndex = await ReadCodexObservationScopeIndexAsync(command, cancellationToken);

        var groups = new Dictionary<(string Source, string? LimitId), StatusGroup>();
        var states = new SortedDictionary<string, long>(StringComparer.Ordinal);
        command.CommandText =
            $"""
            SELECT source, limit_id, equivalence_key, source_event_key,
                   thread_id || '|' || COALESCE(page_id, ''), event_ordinal,
                   origin_thread_id, primary_resets_at_unix, credits_balance_text IS NOT NULL,
                   {(packed ? "_observed_ms" : "observed_at")}
            FROM codex_rate_limit_observations;
            """;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var key = (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
                if (!groups.TryGetValue(key, out var group))
                {
                    group = new StatusGroup();
                    groups.Add(key, group);
                }

                var eventKey = scopeIndex.ReadDirectKey(reader, 3);
                var resolved = scopeIndex.Resolve(eventKey,
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetInt64(5));
                var state = resolved.Conflict ? "conflict" : resolved.Hash is null ? "unscoped" : "scoped";
                states[state] = states.GetValueOrDefault(state) + 1;
                var equivalence = reader.GetString(2);
                var analysisKey = state == "scoped"
                    ? string.Concat(equivalence, "|", resolved.Hash)
                    : string.Concat(equivalence, "|unscoped:",
                        reader.IsDBNull(6) ? eventKey ?? reader.GetString(3) : reader.GetString(6));
                group.Add(reader, packed, analysisKey);
            }
        }

        var counts = groups.Select(pair => pair.Value.Finish(pair.Key.Source, pair.Key.LimitId, packed))
            .OrderBy(g => g.Source, SqliteTextOrder).ThenBy(g => g.LimitId, SqliteTextOrder).ToArray();
        return new(rows, links, Array.AsReadOnly(counts), new ReadOnlyDictionary<string, long>(states),
            publisherHandle, dataVersion, fileStamp, poolClearGeneration);
    }

    // The SQL endpoint previously ordered by nullable TEXT with BINARY collation.
    private static readonly IComparer<string?> SqliteTextOrder = Comparer<string?>.Create((left, right) =>
        left is null ? (right is null ? 0 : -1) :
        right is null ? 1 : Encoding.UTF8.GetBytes(left).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(right)));

    private sealed record CodexObservationStatusProjection(
        long Rows, long Links, IReadOnlyList<CodexRateLimitObservationCount> Groups,
        IReadOnlyDictionary<string, long> States,
        WeakReference<SQLitePCL.sqlite3>? PublisherHandle, long DataVersion, DatabaseFileStamp? FileStamp,
        long PoolClearGeneration);

    private sealed class StatusGroup
    {
        private long _rows;
        private long _withBalance;
        private readonly HashSet<string> _analysisGroups = new(StringComparer.Ordinal);
        private readonly HashSet<long> _resets = new();
        private long _firstMs = long.MaxValue;
        private long _lastMs = long.MinValue;
        private string? _firstText;
        private string? _lastText;

        public void Add(SqliteDataReader row, bool packed, string analysisKey)
        {
            _rows++;
            if (row.GetBoolean(8))
            {
                _withBalance++;
            }
            _analysisGroups.Add(analysisKey);
            if (!row.IsDBNull(7))
            {
                _resets.Add(row.GetInt64(7));
            }
            if (packed)
            {
                var ms = row.GetInt64(9);
                _firstMs = Math.Min(_firstMs, ms);
                _lastMs = Math.Max(_lastMs, ms);
            }
            else
            {
                var text = row.GetString(9);
                if (_firstText is null || string.CompareOrdinal(text, _firstText) < 0) _firstText = text;
                if (_lastText is null || string.CompareOrdinal(text, _lastText) > 0) _lastText = text;
            }
        }

        public CodexRateLimitObservationCount Finish(string source, string? limitId, bool packed) =>
            new(source, limitId, _rows, _withBalance, _analysisGroups.Count, _resets.Count,
                packed ? DateTimeOffset.FromUnixTimeMilliseconds(_firstMs)
                    : CodexRateLimitObservationExtractor.ParseUtcMilliseconds(_firstText!),
                packed ? DateTimeOffset.FromUnixTimeMilliseconds(_lastMs)
                    : CodexRateLimitObservationExtractor.ParseUtcMilliseconds(_lastText!));
    }
}
