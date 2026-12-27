using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Storage;

namespace TokenScope.Core.T3Code;

/// <summary>
/// Follows T3's own event log instead of reading every recorded turn again.
/// <para>
/// T3 appends each change to orchestration_events and writes the projection rows in the same
/// transaction as the position it reached in that log. A turn already held here can therefore only
/// have changed when the log names it after that position. The one exception is a deleted thread,
/// which T3 empties later, in batches and without another event, so its rows are looked up by themselves.
/// </para>
/// <para>
/// Anything the log cannot prove is read in full: another schema, migration or projection version, a
/// position that went back, an event at our position that is no longer the same one, a pruned range, an
/// event without its subject, or one that was taken out or written over when its conversation was emptied.
/// A full read every half hour also checks the followed turns field by field.
/// </para>
/// </summary>
public sealed partial class T3CodeAnalyticsService
{
    private const long ProjectionVersion = 2;
    private const long MaximumFollowedEvents = 10_000;
    private const long FullCheckMilliseconds = 30 * 60 * 1000;
    private const long PurgeCheckMilliseconds = 15 * 1000;

    private readonly SemaphoreSlim _sourceGate = new(1, 1);
    private readonly Dictionary<string, TurnBook> _books = new(StringComparer.OrdinalIgnoreCase);
    // Sources whose last full read left nothing to follow, so that every change means another one.
    private readonly HashSet<string> _readInFull = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _followDisabled;
    private int _followedReads;

    /// <summary>Set by the host, so both kinds of read show up in its running totals.</summary>
    internal Monitoring.RuntimeOperationMetrics? Metrics { get; set; }

    /// <summary>Database reads answered from the event log, without reading the turns again.</summary>
    internal int FollowedReads => Volatile.Read(ref _followedReads);

    /// <summary>A full read disagreed with the followed turns, so this process only reads in full.</summary>
    internal bool FollowDisabled => _followDisabled;

    /// <summary>True once every readable source can be followed, so a refresh costs only what changed.</summary>
    internal bool FollowsEverySource
    {
        get { lock (_snapshotGate) return !_followDisabled && _books.Count > 0 && _readInFull.Count == 0; }
    }

    // What the ledger said about itself when the turns were read.
    private readonly record struct LogPosition(long Schema, long Migration, long Sequence,
        long AnchorSequence, string AnchorId, long PrunedThrough);

    private sealed record HeldTurn(string Id, long RowId, string? Thread, string? ProviderThread,
        string? Attempt, string? Run, Turn Turn);

    private sealed class TurnBook
    {
        public required LogPosition Position { get; init; }
        public required SmallFileState VersionFile { get; init; }
        public required SmallFileState SettingsFile { get; init; }
        public required Dictionary<string, HeldTurn> Turns { get; init; }
        public required HashSet<string> DeletedThreads { get; init; }
        public required T3CodeInstance[] ConfiguredInstances { get; init; }
        public required SourceRead Result { get; init; }
        public required long FullReadAt { get; init; }
        public required long PurgeCheckedAt { get; init; }
        /// <summary>Whether the log has been followed since the last full read.</summary>
        public bool Followed { get; init; }
        /// <summary>Turns of deleted threads were not looked up this time, so this state is not fully read yet.</summary>
        public bool PurgeUnchecked { get; init; }
    }

    private const string TurnColumns = """
        SELECT turn.provider_turn_id, turn.status, turn.started_at, turn.completed_at,
            CASE WHEN json_valid(turn.payload_json)
                THEN json_extract(turn.payload_json, '$.model') END,
            CASE WHEN json_valid(turn.payload_json)
                THEN json_extract(turn.payload_json, '$.turnTokenUsage') END,
            CASE WHEN json_valid(turn.payload_json)
                THEN json_extract(turn.payload_json, '$.nativeTurnRef.nativeId') END,
            thread.driver, thread.provider_instance_id,
            CASE WHEN json_valid(thread.payload_json)
                THEN json_extract(thread.payload_json, '$.nativeThreadRef.nativeId') END,
            CASE WHEN json_valid(run.payload_json)
                THEN json_extract(run.payload_json, '$.modelSelection.model') END
        """;
    private const string TurnTables = """
        FROM orchestration_v2_projection_provider_turns AS turn
        LEFT JOIN orchestration_v2_projection_provider_threads AS thread
            ON thread.provider_thread_id = turn.provider_thread_id
        LEFT JOIN orchestration_v2_projection_run_attempts AS attempt
            -- SupplierOf needs a request only on a possible routed turn
            -- without an observed model. Detail still needs every request.
            ON attempt.attempt_id = CASE
                WHEN $includeRequested THEN turn.run_attempt_id
                WHEN thread.driver NOT IN ('claudeAgent', 'opencode') THEN NULL
                WHEN NOT json_valid(turn.payload_json) THEN turn.run_attempt_id
                WHEN json_type(turn.payload_json, '$.model') = 'text' THEN NULL
                WHEN ts_usage_has_model(json_extract(turn.payload_json, '$.turnTokenUsage')) THEN NULL
                ELSE turn.run_attempt_id END
        LEFT JOIN orchestration_v2_projection_runs AS run
            ON run.run_id = attempt.run_id
        """;
    // The keys that let the log find a held turn again. Only selected when the log itself is usable.
    private const string TurnKeys = ", turn.rowid, turn.thread_id, turn.provider_thread_id, turn.run_attempt_id, attempt.run_id\n";
    private const int KeyColumn = 11;

    // Project only usage metadata. Message bodies, title/nativeMetadata,
    // credentials and transcript payloads are never read by this view.
    private async Task<List<HeldTurn>?> ReadTurnsAsync(SqliteConnection db, SqliteTransaction tx, SourceRead into,
        bool keyed, string? where, string? values, CancellationToken token)
    {
        await using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = TurnColumns + (keyed ? TurnKeys : "\n") + TurnTables + (where is null ? ";" : "\n" + where + ";");
        command.Parameters.AddWithValue("$includeRequested", into.IncludesRequestedModels ? 1 : 0);
        if (values is not null) command.Parameters.AddWithValue("$values", values);
        var held = keyed ? new List<HeldTurn>() : null;
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            var turn = ReadTurn(reader, into);
            if (held is null) into.Turns.Add(turn);
            else held.Add(new HeldTurn(reader.GetString(0), reader.GetInt64(KeyColumn), ReadString(reader, KeyColumn + 1),
                ReadString(reader, KeyColumn + 2), ReadString(reader, KeyColumn + 3), ReadString(reader, KeyColumn + 4), turn));
        }
        return held;
    }

    private Turn ReadTurn(SqliteDataReader reader, SourceRead result)
    {
        var provider = ReadString(reader, 7) ?? "unknown";
        var instanceId = ReadString(reader, 8);
        var nativeTurn = ReadString(reader, 6);
        var nativeThread = ReadString(reader, 9);
        // The Codex ledger groups responses without a turn under "".
        // Never pair that group or deduplicate separate unkeyed T3 turns.
        if (provider == "codex")
        {
            if (string.IsNullOrWhiteSpace(nativeTurn)) nativeTurn = null;
            if (string.IsNullOrWhiteSpace(nativeThread)) nativeThread = null;
        }
        var identity = nativeTurn is not null && nativeThread is not null
            ? $"native\u001f{provider}\u001f{nativeThread}\u001f{nativeTurn}"
            : $"t3\u001f{provider}\u001f{reader.GetString(0)}";
        var usage = ParseUsage(ReadString(reader, 5));
        var observedModels = usage.Models
            .Concat(ReadString(reader, 4) is { } observed ? [observed] : Array.Empty<string>())
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return new Turn(identity, provider, instanceId,
            Time(ReadString(reader, 3)) ?? Time(ReadString(reader, 2)),
            observedModels,
            ReadString(reader, 10) is { } requested ? [requested] : [], usage)
        {
            StartedAt = Time(ReadString(reader, 2)),
            NativeSessionId = nativeThread,
            NativeTurnId = nativeTurn,
            ModelEvidenceSources = (ReadString(reader, 4) is not null
                    ? new[] { "t3_provider_turn_model" } : Array.Empty<string>())
                .Concat(usage.Models.Count > 0 ? ["t3_turn_usage_models"] : Array.Empty<string>())
                .ToArray(),
            NativeRoots = instanceId is not null
                && result.NativeRoots.TryGetValue(instanceId, out var nativeRoots)
                    ? nativeRoots
                    : instanceId != provider ? []
                    : _fixture is null ? NativeRoots(provider, default) : FixtureNativeRoots(provider, default)
        };
    }

    private static async Task<SqliteConnection> OpenSourceAsync(string databasePath, CancellationToken token)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 2
        }.ToString());
        try
        {
            await connection.OpenAsync(token);
            await SqliteSession.ConfigureAsync(connection, token);
            connection.CreateFunction<string?, bool>("ts_usage_has_model", UsageHasModel, isDeterministic: true);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    // Null when this database does not carry the log, or not in the one version whose meaning is known.
    private static async Task<LogPosition?> ReadLogPositionAsync(SqliteConnection db, SqliteTransaction tx, CancellationToken token)
    {
        try
        {
            await using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = """
                SELECT COUNT(*) FROM sqlite_schema WHERE type = 'table' AND name IN ('orchestration_events',
                    'orchestration_v2_projection_metadata', 'orchestration_v2_projection_threads', 'effect_sql_migrations');
                """;
            if (await command.ExecuteScalarAsync(token) is not 4L) return null;
            // The newest event at or before the position anchors it: a restored or replaced database has another one there.
            command.CommandText = """
                SELECT (SELECT schema_version FROM pragma_schema_version),
                       (SELECT MAX(migration_id) FROM effect_sql_migrations),
                       position.last_sequence, event.sequence, event.event_id,
                       COALESCE((SELECT last_sequence FROM orchestration_v2_projection_metadata
                                 WHERE projection_name = 'event-log-pruned-through'), 0)
                FROM orchestration_v2_projection_metadata AS position
                JOIN orchestration_events AS event ON event.sequence =
                    (SELECT MAX(sequence) FROM orchestration_events WHERE sequence <= position.last_sequence)
                WHERE position.projection_name = 'thread-projections' AND position.schema_version = $version;
                """;
            command.Parameters.AddWithValue("$version", ProjectionVersion);
            await using var reader = await command.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return null;
            for (var column = 0; column < 6; column++)
                if (reader.IsDBNull(column)) return null;
            return new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2),
                reader.GetInt64(3), reader.GetString(4), reader.GetInt64(5));
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 1)
        {
            // Same names, other columns: a version this reader does not know. The turns may still be readable.
            return null;
        }
    }

    private static async Task<HashSet<string>> ReadDeletedThreadsAsync(SqliteConnection db, SqliteTransaction tx, CancellationToken token)
    {
        await using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT thread_id FROM orchestration_v2_projection_threads WHERE deleted_at IS NOT NULL;";
        var result = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            if (!reader.IsDBNull(0)) result.Add(reader.GetString(0));
        return result;
    }

    // Deleted threads whose turns are no longer the ones held here. A row counts only while everything it
    // points to is still there: T3 drops at most fifty rows per table at a time, so a long conversation
    // first loses the rows that name its provider and model. A row number says nothing by itself: the
    // next turn gets the one of the newest when that is gone.
    private static async Task<HashSet<string>> ReadPurgedThreadsAsync(SqliteConnection db, SqliteTransaction tx,
        TurnBook book, HashSet<string> deletedThreads, CancellationToken token)
    {
        var differing = book.Turns.Values.Where(turn => turn.Thread is { } thread && deletedThreads.Contains(thread))
            .Select(turn => (turn.Thread!, turn.Id, turn.RowId)).ToHashSet();
        await using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            SELECT turn.thread_id, turn.provider_turn_id, turn.rowid,
                EXISTS (SELECT 1 FROM orchestration_v2_projection_provider_threads AS thread
                    WHERE thread.provider_thread_id = turn.provider_thread_id)
                AND (turn.run_attempt_id IS NULL OR EXISTS (SELECT 1 FROM orchestration_v2_projection_run_attempts AS attempt
                    JOIN orchestration_v2_projection_runs AS run ON run.run_id = attempt.run_id
                    WHERE attempt.attempt_id = turn.run_attempt_id))
            FROM json_each($values) AS wanted
            CROSS JOIN orchestration_v2_projection_provider_turns AS turn ON turn.thread_id = wanted.value;
            """;
        command.Parameters.AddWithValue("$values", JsonSerializer.Serialize(deletedThreads));
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            var row = (reader.GetString(0), reader.GetString(1), reader.GetInt64(2));
            if (!differing.Remove(row) || reader.GetInt64(3) == 0) differing.Add(row);
        }
        return differing.Select(row => row.Item1).ToHashSet(StringComparer.Ordinal);
    }

    // Reads only what the log names since the book was written. Null means the log could not prove it.
    // The given book is never modified: a failure half way leaves the previous turns intact.
    private async Task<TurnBook?> FollowAsync(SqliteConnection db, SqliteTransaction tx, TurnBook book,
        LogPosition now, bool checkPurge, CancellationToken token)
    {
        var from = book.Position;
        if (now.Schema != from.Schema || now.Migration != from.Migration || now.Sequence < from.Sequence
            || now.Sequence - from.Sequence > MaximumFollowedEvents || now.PrunedThrough > from.Sequence) return null;
        if (now.AnchorSequence != from.AnchorSequence || now.AnchorId != from.AnchorId)
        {
            await using var anchor = db.CreateCommand();
            anchor.Transaction = tx;
            anchor.CommandText = "SELECT event_id FROM orchestration_events WHERE sequence = $sequence;";
            anchor.Parameters.AddWithValue("$sequence", from.AnchorSequence);
            if (await anchor.ExecuteScalarAsync(token) as string != from.AnchorId) return null;
        }

        var turns = new HashSet<string>(StringComparer.Ordinal);
        var providerThreads = new HashSet<string>(StringComparer.Ordinal);
        var attempts = new HashSet<string>(StringComparer.Ordinal);
        var runs = new HashSet<string>(StringComparer.Ordinal);
        var wholeThreads = new HashSet<string>(StringComparer.Ordinal);
        var newlyDeleted = new HashSet<string>(StringComparer.Ordinal);
        if (now.Sequence > from.Sequence)
        {
            await using var events = db.CreateCommand();
            events.Transaction = tx;
            // Bodies are only opened for the four kinds that name a row behind a turn.
            events.CommandText = """
                SELECT event_type, stream_id,
                    CASE WHEN (event_type LIKE 'provider-turn.%' OR event_type LIKE 'provider-thread.%'
                            OR event_type LIKE 'run-attempt.%' OR event_type LIKE 'run.%') AND json_valid(payload_json)
                        THEN json_extract(payload_json, '$.id') END,
                    CASE WHEN event_type LIKE 'run.%' AND json_valid(payload_json)
                        THEN json_extract(payload_json, '$.runId') END
                FROM orchestration_events WHERE sequence > $after AND sequence <= $through;
                """;
            events.Parameters.AddWithValue("$after", from.Sequence);
            events.Parameters.AddWithValue("$through", now.Sequence);
            await using var reader = await events.ExecuteReaderAsync(token);
            var there = 0L;
            while (await reader.ReadAsync(token))
            {
                there++;
                var type = ReadString(reader, 0) ?? "";
                var id = ReadString(reader, 2);
                switch (type.Split('.', 2)[0])
                {
                    case "provider-turn":
                        if (id is null) return null;
                        turns.Add(id);
                        break;
                    case "provider-thread":
                        if (id is null) return null;
                        providerThreads.Add(id);
                        break;
                    case "run-attempt":
                        if (id is null) return null;
                        attempts.Add(id);
                        break;
                    case "run":
                        var run = ReadString(reader, 3);
                        if (id is null && run is null) return null;
                        if (id is not null) runs.Add(id);
                        if (run is not null) runs.Add(run);
                        break;
                    case "thread":
                        // The last event of an emptied conversation is written over with another deletion.
                        if (type == "thread.deleted" && ReadString(reader, 1) is { } deleted
                            && (book.DeletedThreads.Contains(deleted) || !newlyDeleted.Add(deleted))) return null;
                        break;
                    case "project" or "turn-item" or "node" or "message" or "plan" or "subagent" or "runtime-request"
                        or "provider-session" or "checkpoint" or "checkpoint-scope" or "context-handoff" or "context-transfer":
                        break;
                    default:
                        // A kind this reader has never seen: take the whole conversation again.
                        if (ReadString(reader, 1) is not { } stream) return null;
                        wholeThreads.Add(stream);
                        break;
                }
            }
            // The other events of an emptied conversation are gone. One may have named a turn that had just moved there.
            if (there != now.Sequence - from.Sequence) return null;
        }

        if (providerThreads.Count > 0)
        {
            // These events are frequent, but what a turn takes from them hardly ever changes.
            await using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = """
                SELECT provider_thread_id, driver, provider_instance_id,
                    CASE WHEN json_valid(payload_json) THEN json_extract(payload_json, '$.nativeThreadRef.nativeId') END
                FROM orchestration_v2_projection_provider_threads
                WHERE provider_thread_id IN (SELECT value FROM json_each($values));
                """;
            command.Parameters.AddWithValue("$values", JsonSerializer.Serialize(providerThreads));
            var current = new Dictionary<string, (string Provider, string? Instance, string? Native)>(StringComparer.Ordinal);
            await using (var reader = await command.ExecuteReaderAsync(token))
                while (await reader.ReadAsync(token))
                {
                    var provider = ReadString(reader, 1) ?? "unknown";
                    var native = ReadString(reader, 3);
                    if (provider == "codex" && string.IsNullOrWhiteSpace(native)) native = null;
                    current[reader.GetString(0)] = (provider, ReadString(reader, 2), native);
                }
            foreach (var held in book.Turns.Values)
                if (held.ProviderThread is { } thread && providerThreads.Contains(thread)
                    && (!current.TryGetValue(thread, out var row)
                        || row != (held.Turn.Provider, held.Turn.InstanceId, held.Turn.NativeSessionId)))
                    turns.Add(held.Id);
        }
        var clock = MonotonicMilliseconds();
        var deletedThreads = book.DeletedThreads;
        if (newlyDeleted.Count > 0)
        {
            deletedThreads = [.. deletedThreads, .. newlyDeleted];
            wholeThreads.UnionWith(newlyDeleted);
        }
        var purgeDue = checkPurge || clock - book.PurgeCheckedAt is < 0 or >= PurgeCheckMilliseconds;
        if (purgeDue && deletedThreads.Count > 0)
            wholeThreads.UnionWith(await ReadPurgedThreadsAsync(db, tx, book, deletedThreads, token));

        var whole = new List<string>();
        if (attempts.Count > 0 || runs.Count > 0 || wholeThreads.Count > 0)
            foreach (var held in book.Turns.Values)
            {
                if (held.Attempt is { } attempt && attempts.Contains(attempt) || held.Run is { } run && runs.Contains(run))
                    turns.Add(held.Id);
                if (held.Thread is { } thread && wholeThreads.Contains(thread)) whole.Add(held.Id);
            }

        var fresh = new List<HeldTurn>();
        if (turns.Count > 0)
            fresh.AddRange((await ReadTurnsAsync(db, tx, book.Result, true,
                "WHERE turn.provider_turn_id IN (SELECT value FROM json_each($values))", JsonSerializer.Serialize(turns), token))!);
        if (wholeThreads.Count > 0)
            fresh.AddRange((await ReadTurnsAsync(db, tx, book.Result, true,
                "WHERE turn.thread_id IN (SELECT value FROM json_each($values))", JsonSerializer.Serialize(wholeThreads), token))!);

        // Everything is read. From here on nothing can fail half way.
        var found = fresh.Select(turn => turn.Id).ToHashSet(StringComparer.Ordinal);
        var dropped = turns.Concat(whole).Where(id => !found.Contains(id) && book.Turns.ContainsKey(id)).ToArray();
        // A running turn is named every second or so while nothing this view shows has moved yet.
        fresh.RemoveAll(turn => book.Turns.TryGetValue(turn.Id, out var before)
            && before with { Turn = turn.Turn } == turn && SameTurn(before.Turn, turn.Turn));
        var kept = book.Turns;
        if (dropped.Length > 0 || fresh.Count > 0)
        {
            kept = new Dictionary<string, HeldTurn>(book.Turns, StringComparer.Ordinal);
            foreach (var id in dropped) kept.Remove(id);
            foreach (var turn in fresh) kept[turn.Id] = turn;
        }
        return new TurnBook
        {
            Position = now, VersionFile = book.VersionFile, SettingsFile = book.SettingsFile, Turns = kept,
            DeletedThreads = deletedThreads, ConfiguredInstances = book.ConfiguredInstances,
            Result = !ReferenceEquals(kept, book.Turns) ? Compose(book.Result, book.ConfiguredInstances, kept) : book.Result,
            FullReadAt = book.FullReadAt, PurgeCheckedAt = purgeDue ? clock : book.PurgeCheckedAt,
            Followed = book.Followed || now.Sequence > from.Sequence || dropped.Length > 0,
            PurgeUnchecked = !purgeDue && deletedThreads.Count > 0
                && kept.Values.Any(turn => turn.Thread is { } thread && deletedThreads.Contains(thread))
        };
    }

    // The same rows in the same order as a full read, which walks the table by row number.
    private static SourceRead Compose(SourceRead basis, T3CodeInstance[] configured, Dictionary<string, HeldTurn> turns)
    {
        var result = new SourceRead(basis.Location)
        {
            IncludesRequestedModels = basis.IncludesRequestedModels, Version = basis.Version, Error = basis.Error
        };
        foreach (var (instance, roots) in basis.NativeRoots) result.NativeRoots[instance] = roots;
        result.Instances.AddRange(configured);
        result.Turns.AddRange(turns.Values.OrderBy(turn => turn.RowId).Select(turn => turn.Turn));
        Complete(result);
        return result;
    }

    private static void Complete(SourceRead result)
    {
        var known = result.Instances.Select(instance => instance.InstanceId).ToHashSet(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var turn in result.Turns)
        {
            if (turn.InstanceId is not { } instanceId || !used.Add(instanceId) || !known.Add(instanceId)) continue;
            result.Instances.Add(new T3CodeInstance(instanceId, turn.Provider, null));
        }
        result.Instances.RemoveAll(instance => instance.Enabled == false && !used.Contains(instance.InstanceId));
        result.Readable = true;
        result.State = result.Turns.Count > 0 ? "ready" : "empty";
    }

    private static bool SameTurn(Turn a, Turn b) =>
        a.ObservedModels.SequenceEqual(b.ObservedModels) && a.RequestedModels.SequenceEqual(b.RequestedModels)
        && a.NativeRoots.SequenceEqual(b.NativeRoots) && a.ModelEvidenceSources.SequenceEqual(b.ModelEvidenceSources)
        && a.Usage.Models.SequenceEqual(b.Usage.Models) && a.Usage with { Models = b.Usage.Models } == b.Usage
        && a with
        {
            ObservedModels = b.ObservedModels, RequestedModels = b.RequestedModels, NativeRoots = b.NativeRoots,
            ModelEvidenceSources = b.ModelEvidenceSources, Usage = b.Usage
        } == b;

    private static bool SameSource(SourceRead a, SourceRead b) =>
        a.Version == b.Version && a.State == b.State && a.Instances.SequenceEqual(b.Instances)
        && a.Turns.Count == b.Turns.Count && a.Turns.Zip(b.Turns).All(pair => SameTurn(pair.First, pair.Second));

    // Answers from the log alone, or null when a full read is needed or due.
    private async Task<SourceRead?> TryFollowSourceAsync(SourceLocation location, string databasePath,
        SqliteFileSignature? signature, SmallFileState? versionFile, SmallFileState? settingsFile,
        bool includeRequested, CancellationToken token)
    {
        if (UsableBook(location.Root, versionFile, settingsFile, includeRequested) is not { } book || CheckDue(book)) return null;
        using var measurement = Metrics?.Measure("t3.turns.followed");
        try
        {
            _ = File.GetAttributes(databasePath);
            await using var connection = await OpenSourceAsync(databasePath, token);
            await using var transaction = connection.BeginTransaction(deferred: true);
            if (await ReadLogPositionAsync(connection, transaction, token) is not { } now
                || await FollowAsync(connection, transaction, book, now, false, token) is not { } next) return null;
            await transaction.CommitAsync(token);
            Interlocked.Increment(ref _databaseReads);
            Interlocked.Increment(ref _followedReads);
            lock (_snapshotGate) _books[location.Root] = next;
            RememberSnapshot(location.Root, next.PurgeUnchecked ? null : signature, versionFile, settingsFile, next.Result);
            return next.Result;
        }
        catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException)
        {
            // The full read reports what is wrong, as it always has.
            return null;
        }
    }

    private TurnBook? UsableBook(string root, SmallFileState? versionFile, SmallFileState? settingsFile, bool includeRequested)
    {
        if (_followDisabled) return null;
        lock (_snapshotGate)
            return _books.TryGetValue(root, out var book) && versionFile == book.VersionFile && settingsFile == book.SettingsFile
                && (book.Result.IncludesRequestedModels || !includeRequested) ? book : null;
    }

    private bool CheckDue(TurnBook book) =>
        book.Followed && MonotonicMilliseconds() - book.FullReadAt is < 0 or >= FullCheckMilliseconds;
}
