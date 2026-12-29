using System.Globalization;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Hosting;
using TokenScope.Core.Storage;

namespace TokenScope.Core.ClaudeCode;

public sealed record ClaudeFileState(
    string Path,
    long Offset,
    long Size,
    DateTimeOffset LastWriteAt)
{
    /// <summary>The projects root the file was last read under.</summary>
    public string? RootPath { get; init; }

    /// <summary>Number of <c>session-owner</c> records read so far in this file.</summary>
    public int OwnerRecords { get; init; }
}

public sealed record ClaudeMessageRow(
    string MessageKey,
    string SessionId,
    DateTimeOffset ObservedAt,
    string Model,
    long InputTokens,
    long OutputTokens,
    long CacheWrite5mTokens,
    long CacheWrite1hTokens,
    long CacheReadTokens,
    bool IsSidechain,
    string? ProjectDir,
    string? Cwd,
    decimal? CostUsd)
{
    /// <summary>
    /// Truncated SHA-256 of the account this response is attributed to, or
    /// null when no evidence (or conflicting evidence) names one.
    /// </summary>
    internal string? AccountHash { get; init; }

    /// <summary>The kind of evidence behind <see cref="AccountHash"/>; null while not yet evaluated.</summary>
    internal string? AttributionEvidence { get; init; }

    public long CacheWriteTokens => CacheWrite5mTokens + CacheWrite1hTokens;

    public long TotalTokens =>
        InputTokens + OutputTokens + CacheWrite5mTokens + CacheWrite1hTokens + CacheReadTokens;
}

public sealed record ClaudeSessionRow(
    string SessionId,
    string? Title,
    string? AgentName,
    string? ProjectDir,
    string? Cwd,
    string? GitBranch,
    string? Entrypoint,
    string? Version,
    DateTimeOffset? FirstAt,
    DateTimeOffset? LastAt,
    decimal? ReportedCostUsd);

public sealed record ClaudeSessionAggregate(
    string SessionId,
    long Messages,
    long SubagentMessages,
    long InputTokens,
    long OutputTokens,
    long CacheWriteTokens,
    long CacheReadTokens,
    decimal CostUsd,
    IReadOnlyList<string> Models,
    DateTimeOffset FirstAt,
    DateTimeOffset LastAt,
    string? ProjectDir,
    string? Cwd)
{
    /// <summary>Attributed account hashes of the session's responses, "unassigned" for the rest.</summary>
    public IReadOnlyList<string> AccountHashes { get; init; } = [];

    /// <summary>Evidence kinds behind the session's attribution ("pending" before evaluation).</summary>
    public IReadOnlyList<string> AttributionEvidence { get; init; } = [];
    internal bool HasOtherProvider { get; init; }
}

public sealed record ClaudeLimitEventRow(
    string EventKey,
    string SessionId,
    DateTimeOffset ObservedAt,
    string Kind,
    DateTimeOffset? ResetsAt,
    string? Message)
{
    /// <summary>The limit type exactly as Claude Code recorded it (for example seven_day_overage_included).</summary>
    public string? LimitType { get; init; }
}

public sealed record ClaudeTotalsRow(
    long Messages,
    long Sessions,
    long InputTokens,
    long OutputTokens,
    long CacheWriteTokens,
    long CacheReadTokens,
    decimal CostUsd,
    DateTimeOffset? FirstAt,
    DateTimeOffset? LastAt);

/// <summary>
/// Claude Code usage lives in its own SQLite file next to the Codex ledger.
/// Every row is keyed by the identity Claude Code itself writes (API message
/// id, prompt uuid, transcript path), so replaying a transcript after a gap,
/// a restart or a truncation converges to the same totals.
/// </summary>
public sealed partial class ClaudeCodeStore
{
    private const int SchemaVersion = 1;
    private const string PromptRulesVersion = "2";
    private readonly string _connectionString;

    private ISnapshotRevisionTracker? _revisions;
    internal void AttachRevisionTracker(ISnapshotRevisionTracker? tracker) => _revisions = tracker;

    public ClaudeCodeStore(string databasePath) : this(databasePath, null) { }

    internal ClaudeCodeStore(string databasePath, ISnapshotRevisionTracker? tracker)
    {
        _revisions = tracker;
        DatabasePath = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            Pooling = true
        }.ToString();
    }

    public string DatabasePath { get; }

    public void ClearIdleConnectionPool()
    {
        using var poolMarker = new SqliteConnection(_connectionString);
        SqliteConnection.ClearPool(poolMarker);
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA journal_mode = WAL;";
            await pragma.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            CREATE TABLE IF NOT EXISTS cc_meta (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS cc_files (
                path TEXT PRIMARY KEY,
                session_id TEXT,
                project_dir TEXT,
                is_subagent INTEGER NOT NULL DEFAULT 0,
                size INTEGER NOT NULL,
                last_write_at TEXT NOT NULL,
                offset INTEGER NOT NULL,
                updated_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS cc_messages (
                message_key TEXT PRIMARY KEY,
                session_id TEXT NOT NULL,
                request_id TEXT,
                observed_at TEXT NOT NULL,
                model TEXT NOT NULL,
                input_tokens INTEGER NOT NULL,
                output_tokens INTEGER NOT NULL,
                cache_write_5m_tokens INTEGER NOT NULL,
                cache_write_1h_tokens INTEGER NOT NULL,
                cache_read_tokens INTEGER NOT NULL,
                web_search_requests INTEGER NOT NULL DEFAULT 0,
                is_sidechain INTEGER NOT NULL DEFAULT 0,
                agent_id TEXT,
                project_dir TEXT,
                cwd TEXT,
                git_branch TEXT,
                entrypoint TEXT,
                speed TEXT,
                service_tier TEXT,
                source_path TEXT NOT NULL,
                cost_usd REAL
            );
            CREATE TABLE IF NOT EXISTS cc_write_evidence_v1(
              message_key TEXT NOT NULL REFERENCES cc_messages(message_key),
              split_kind TEXT NOT NULL CHECK(split_kind IN ('split','total_only','conflict')),
              write_5m_tokens INTEGER NOT NULL CHECK(write_5m_tokens>=0),
              write_1h_tokens INTEGER NOT NULL CHECK(write_1h_tokens>=0),
              write_unsplit_tokens INTEGER NOT NULL CHECK(write_unsplit_tokens>=0),
              PRIMARY KEY(message_key,split_kind,write_5m_tokens,write_1h_tokens,write_unsplit_tokens),
              CHECK((split_kind='split' AND write_unsplit_tokens=0) OR
                    (split_kind<>'split' AND write_5m_tokens=0 AND write_1h_tokens=0))
            );
            CREATE TRIGGER IF NOT EXISTS cc_write_evidence_v1_bu BEFORE UPDATE ON cc_write_evidence_v1
            BEGIN SELECT RAISE(ABORT,'cc_write_evidence_v1_bu append-only'); END;
            CREATE TRIGGER IF NOT EXISTS cc_write_evidence_v1_bd BEFORE DELETE ON cc_write_evidence_v1
            BEGIN SELECT RAISE(ABORT,'cc_write_evidence_v1_bd append-only'); END;
            CREATE TABLE IF NOT EXISTS cc_invalid_usage_v1 (
                message_key TEXT NOT NULL, observed_at TEXT NOT NULL,
                PRIMARY KEY(message_key, observed_at)
            );
            CREATE INDEX IF NOT EXISTS ix_cc_messages_time
                ON cc_messages(observed_at);
            CREATE INDEX IF NOT EXISTS ix_cc_messages_session
                ON cc_messages(session_id, observed_at);
            CREATE TABLE IF NOT EXISTS cc_desktop_message_accounts (
                message_key TEXT PRIMARY KEY,
                account_key TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS cc_desktop_account_evidence (
                message_key TEXT PRIMARY KEY,
                account_key TEXT NOT NULL,
                source TEXT NOT NULL,
                starts_at TEXT NOT NULL,
                ends_at TEXT NOT NULL
            );
            CREATE TRIGGER IF NOT EXISTS cc_desktop_account_requires_evidence
                BEFORE INSERT ON cc_desktop_message_accounts
                WHEN NOT EXISTS (
                    SELECT 1 FROM cc_desktop_account_evidence
                    WHERE message_key = NEW.message_key AND account_key = NEW.account_key
                )
                BEGIN SELECT RAISE(IGNORE); END;
            CREATE TABLE IF NOT EXISTS cc_prompts (
                prompt_key TEXT PRIMARY KEY,
                session_id TEXT NOT NULL,
                observed_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_cc_prompts_time
                ON cc_prompts(observed_at);
            CREATE TABLE IF NOT EXISTS cc_sessions (
                session_id TEXT PRIMARY KEY,
                title TEXT,
                agent_name TEXT,
                project_dir TEXT,
                cwd TEXT,
                git_branch TEXT,
                entrypoint TEXT,
                version TEXT,
                first_at TEXT,
                last_at TEXT,
                reported_cost_usd REAL,
                reported_model_usage TEXT,
                updated_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS cc_cost_state_snapshots (
                id INTEGER PRIMARY KEY,
                session_id TEXT NOT NULL,
                observed_at TEXT NOT NULL,
                total_cost_usd REAL NOT NULL,
                recorded_at TEXT NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS ux_cc_cost_state
                ON cc_cost_state_snapshots(session_id, observed_at, total_cost_usd);
            CREATE INDEX IF NOT EXISTS ix_cc_cost_state_time
                ON cc_cost_state_snapshots(observed_at, recorded_at, session_id);
            CREATE INDEX IF NOT EXISTS ix_cc_cost_state_session
                ON cc_cost_state_snapshots(session_id, id, total_cost_usd, observed_at, recorded_at);
            CREATE TABLE IF NOT EXISTS cc_limit_events (
                event_key TEXT PRIMARY KEY,
                session_id TEXT NOT NULL,
                observed_at TEXT NOT NULL,
                kind TEXT NOT NULL,
                resets_at TEXT,
                message TEXT
            );
            CREATE TABLE IF NOT EXISTS cc_limit_event_supplements (
                event_key TEXT NOT NULL REFERENCES cc_limit_events(event_key),
                field TEXT NOT NULL,
                value TEXT NOT NULL,
                PRIMARY KEY (event_key, field)
            );
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);

        await ClaudeLedgerStamp.EnsureColumnAsync(connection, cancellationToken);
        var priced = await GetMetaAsync(connection, "pricing_source", cancellationToken);
        if (!string.Equals(priced, ClaudeModelPricing.SourceId, StringComparison.Ordinal))
        {
            await RepriceAsync(connection, priced, cancellationToken);
        }

        // The rules for what counts as a prompt changed (compaction summaries
        // and interrupt markers are not prompts): forget the stored prompts
        // and read every transcript once more. Usage rows merge by message
        // id, so the replay adds nothing twice.
        if (!string.Equals(
                await GetMetaAsync(connection, "prompt_rules", cancellationToken),
                PromptRulesVersion,
                StringComparison.Ordinal))
        {
            await using var transaction =
                (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            await using var reset = connection.CreateCommand();
            reset.Transaction = transaction;
            reset.CommandText =
                """
                DELETE FROM cc_prompts;
                UPDATE cc_files SET offset = 0;
                INSERT INTO cc_meta (key, value) VALUES ('prompt_rules', $rules)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value;
                """;
            AddParameter(reset, "$rules", PromptRulesVersion);
            await reset.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        await EnsureProvenanceSchemaAsync(connection, cancellationToken);
        await InitializeSideCallsAsync(connection, cancellationToken);
        await ClaudeLedgerStamp.EnsureAsync(connection, cancellationToken);
        await ClaudeLedgerCorrections.EnsureAsync(connection, cancellationToken);
        await ClaudePageGuards.EnsureAsync(connection, cancellationToken);
        await FinishResponsesKeptWithoutOutputAsync(connection, cancellationToken);

        await SetMetaAsync(
            connection,
            "schema_version",
            SchemaVersion.ToString(CultureInfo.InvariantCulture),
            cancellationToken);
    }

    // Once: responses stored while they were still running take the finished copy that was read after it, by the rule of
    // ApplyAsync. Every copy is kept as an observation, so this also works for transcripts that are gone. The copy counts
    // from the moment it was read, and says so: what is summed from the copies (the last day, the forecast) follows.
    private static async Task FinishResponsesKeptWithoutOutputAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        const string key = "finished_copies";
        if (await GetMetaAsync(connection, key, cancellationToken) is not null) return;
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var finished = new Dictionary<string, (string Model, string? Speed, long[] Counts)>(StringComparer.Ordinal);
        var taken = new List<(string Message, long Row)>();
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = """
                SELECT m.message_key, m.model, m.speed, o.input_tokens, o.output_tokens, o.cache_write_5m_tokens,
                       o.cache_write_1h_tokens, o.cache_read_tokens, o.web_search_requests, o.rowid
                FROM cc_messages AS m JOIN cc_message_observations AS o ON o.message_key = m.message_key
                WHERE m.output_tokens = 0 AND o.output_tokens > 0
                  AND (o.source_path = m.source_path OR EXISTS (
                      SELECT 1 FROM cc_message_sources AS here JOIN cc_message_sources AS there
                        ON there.message_key = here.message_key AND there.root_path = here.root_path
                      WHERE here.message_key = m.message_key AND here.source_path = m.source_path
                        AND there.source_path = o.source_path))
                ORDER BY m.message_key, o.rowid;
                """;
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                long[] counts = [.. Enumerable.Range(3, 6).Select(reader.GetInt64)];
                var message = reader.GetString(0);
                if (finished.TryGetValue(message, out var kept) && (counts.SequenceEqual(kept.Counts)
                    || counts.Where((count, n) => count < kept.Counts[n]).Any())) continue;
                finished[message] = (reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), counts);
                taken.Add((message, reader.GetInt64(9)));
            }
        }

        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE cc_messages SET input_tokens = $0, output_tokens = $1, cache_write_5m_tokens = $2,
                cache_write_1h_tokens = $3, cache_read_tokens = $4, web_search_requests = $5, cost_usd = $cost
            WHERE message_key = $key;
            """;
        foreach (var name in new[] { "$0", "$1", "$2", "$3", "$4", "$5", "$cost", "$key" })
            update.Parameters.Add(new SqliteParameter(name, DBNull.Value));
        foreach (var (message, (model, speed, n)) in finished)
        {
            for (var i = 0; i < n.Length; i++) Set(update, "$" + i.ToString(CultureInfo.InvariantCulture), n[i]);
            var cost = ClaudeModelPricing.Estimate(model, n[0], n[1], n[2], n[3], n[4], speed);
            Set(update, "$cost", cost is null ? null : (double)cost.Value);
            Set(update, "$key", message);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var accept = connection.CreateCommand();
        accept.Transaction = transaction;
        // An unfinished copy that was read after the finished one had taken the place of another unfinished one.
        accept.CommandText = """
            UPDATE cc_message_observations SET accepted = 1 WHERE rowid = $row AND accepted IS NOT 1;
            UPDATE cc_message_observations SET accepted = 0
            WHERE message_key = $key AND rowid > $row AND output_tokens = 0 AND accepted = 1;
            """;
        accept.Parameters.Add(new SqliteParameter("$row", DBNull.Value));
        accept.Parameters.Add(new SqliteParameter("$key", DBNull.Value));
        foreach (var (message, row) in taken)
        {
            Set(accept, "$row", row);
            Set(accept, "$key", message);
            await accept.ExecuteNonQueryAsync(cancellationToken);
        }

        await SetMetaAsync(connection, key, finished.Count.ToString(CultureInfo.InvariantCulture), cancellationToken, transaction);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<string, ClaudeFileState>> GetFileStatesAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT path, offset, size, last_write_at, root_path, owner_seq FROM cc_files;";
        var result = new Dictionary<string, ClaudeFileState>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result[reader.GetString(0)] = new ClaudeFileState(
                reader.GetString(0),
                reader.GetInt64(1),
                reader.GetInt64(2),
                ParseTime(reader.GetString(3)))
            {
                RootPath = reader.IsDBNull(4) ? null : reader.GetString(4),
                OwnerRecords = reader.IsDBNull(5) ? 0 : reader.GetInt32(5)
            };
        }

        return result;
    }

    /// <summary>
    /// Applies one read of a transcript atomically: the facts and the new
    /// byte offset commit together, so a crash never skips or repeats data.
    /// </summary>
    public Task ApplyAsync(
        string path,
        string fileSessionId,
        string projectDir,
        bool isSubagent,
        IReadOnlyList<ClaudeTranscriptRecord> records,
        long nextOffset,
        long size,
        DateTimeOffset lastWriteAt,
        CancellationToken cancellationToken = default) =>
        ApplyAsync(
            path,
            fileSessionId,
            projectDir,
            isSubagent,
            records,
            nextOffset,
            size,
            lastWriteAt,
            new ClaudeReadContext(null, null, StartsFromBeginning: false),
            cancellationToken);

    /// <summary>
    /// As above, for a file found under a known projects root. Besides the
    /// usage rows it records where each response was seen
    /// (<c>cc_message_sources</c>: every copy, every root, with the
    /// <c>session-owner</c> in effect at that point of the file) and the
    /// owner segments of the file. A response first stored from another root
    /// is never rewritten by a copy: the copy is kept as a source only.
    /// </summary>
    internal async Task ApplyAsync(
        string path,
        string fileSessionId,
        string projectDir,
        bool isSubagent,
        IReadOnlyList<ClaudeTranscriptRecord> records,
        long nextOffset,
        long size,
        DateTimeOffset lastWriteAt,
        ClaudeReadContext context,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var now = Format(DateTimeOffset.UtcNow);
        var owner = context.StartsFromBeginning
            ? FileOwnerState.Empty
            : await ReadOwnerStateAsync(connection, transaction, path, cancellationToken);
        if (ReferenceEquals(owner, FileOwnerState.Empty))
        {
            // The checkpoint and the first messages commit together. Start
            // the row before the first message so its revision is local to
            // this file. A replay must not reset the existing cursor.
            using var seed = connection.CreateCommand();
            seed.Transaction = transaction;
            seed.CommandText = """
                INSERT INTO cc_files(path, session_id, project_dir, is_subagent, size, last_write_at, offset, updated_at)
                VALUES ($path, $session, $project, $subagent, $size, $write, $offset, $now)
                ON CONFLICT(path) DO NOTHING;
                """;
            AddParameter(seed, "$path", path);
            AddParameter(seed, "$session", fileSessionId);
            AddParameter(seed, "$project", projectDir);
            AddParameter(seed, "$subagent", isSubagent ? 1 : 0);
            AddParameter(seed, "$size", size);
            AddParameter(seed, "$write", Format(lastWriteAt));
            AddParameter(seed, "$offset", nextOffset);
            AddParameter(seed, "$now", now);
            await seed.ExecuteNonQueryAsync(cancellationToken);
        }
        var rootPrefix = context.RootPath is null
            ? string.Empty
            : Path.TrimEndingDirectorySeparator(context.RootPath) + Path.DirectorySeparatorChar;

        await using var message = connection.CreateCommand();
        message.Transaction = transaction;
        // A streamed response is written several times; later copies repeat
        // or complete its usage. The stored row only ever moves to a usage
        // tuple that was actually read and that covers the stored one in
        // every counter, together with that tuple's own cost. Copies that
        // disagree (neither covers the other) leave the row as it is; every
        // distinct tuple stays in cc_message_observations. Only a file under
        // the root the row was first stored from may complete it.
        // A copy without output was written while the response was still
        // running. Some gateways estimate its whole prompt as new input there
        // and move most of it to the cache in the last copy, which then does
        // not cover the first: a copy with output takes its place anyway.
        message.CommandText =
            """
            INSERT INTO cc_messages (
                message_key, session_id, request_id, observed_at, model,
                input_tokens, output_tokens, cache_write_5m_tokens,
                cache_write_1h_tokens, cache_read_tokens, web_search_requests,
                is_sidechain, agent_id, project_dir, cwd, git_branch,
                entrypoint, speed, service_tier, source_path, cost_usd
            ) VALUES (
                $key, $session, $request, $at, $model,
                $input, $output, $cache5m, $cache1h, $cacheRead, $web,
                $sidechain, $agent, $project, $cwd, $branch,
                $entrypoint, $speed, $tier, $source, $cost
            )
            ON CONFLICT(message_key) DO UPDATE SET
                input_tokens = excluded.input_tokens,
                output_tokens = excluded.output_tokens,
                cache_write_5m_tokens = excluded.cache_write_5m_tokens,
                cache_write_1h_tokens = excluded.cache_write_1h_tokens,
                cache_read_tokens = excluded.cache_read_tokens,
                web_search_requests = excluded.web_search_requests,
                cost_usd = excluded.cost_usd
            WHERE ($rootPrefix = ''
                   OR lower(substr(cc_messages.source_path, 1, length($rootPrefix))) = lower($rootPrefix))
              AND (cc_messages.output_tokens = 0 AND excluded.output_tokens > 0
               OR excluded.input_tokens >= cc_messages.input_tokens
              AND excluded.output_tokens >= cc_messages.output_tokens
              AND excluded.cache_write_5m_tokens >= cc_messages.cache_write_5m_tokens
              AND excluded.cache_write_1h_tokens >= cc_messages.cache_write_1h_tokens
              AND excluded.cache_read_tokens >= cc_messages.cache_read_tokens
              AND excluded.web_search_requests >= cc_messages.web_search_requests
              AND (excluded.input_tokens > cc_messages.input_tokens
                OR excluded.output_tokens > cc_messages.output_tokens
                OR excluded.cache_write_5m_tokens > cc_messages.cache_write_5m_tokens
                OR excluded.cache_write_1h_tokens > cc_messages.cache_write_1h_tokens
                OR excluded.cache_read_tokens > cc_messages.cache_read_tokens
                OR excluded.web_search_requests > cc_messages.web_search_requests));
            """;
        foreach (var name in new[]
                 {
                     "$key", "$session", "$request", "$at", "$model", "$input", "$output",
                     "$cache5m", "$cache1h", "$cacheRead", "$web", "$sidechain", "$agent",
                     "$project", "$cwd", "$branch", "$entrypoint", "$speed", "$tier",
                     "$source", "$cost", "$rootPrefix"
                 })
        {
            message.Parameters.Add(new SqliteParameter(name, DBNull.Value));
        }

        Set(message, "$rootPrefix", rootPrefix);

        var changed = false;
        await using var evidence = connection.CreateCommand();
        evidence.Transaction = transaction;
        evidence.CommandText = """
            INSERT OR IGNORE INTO cc_write_evidence_v1
                (message_key,split_kind,write_5m_tokens,write_1h_tokens,write_unsplit_tokens)
            SELECT message_key,$kind,$five,$hour,$unsplit FROM cc_messages
            WHERE message_key=$key AND input_tokens=$input AND output_tokens=$output
              AND cache_read_tokens=$read AND web_search_requests=$web
              AND cache_write_5m_tokens=$five+$unsplit AND cache_write_1h_tokens=$hour;
            """;
        foreach (var name in new[] { "$key", "$kind", "$five", "$hour", "$unsplit", "$input", "$output", "$read", "$web" })
            evidence.Parameters.Add(new SqliteParameter(name, DBNull.Value));

        // Streamed blocks often repeat the source even when their usage
        // changes. Keep observations independent of the provenance update.
        await using var source = connection.CreateCommand();
        source.Transaction = transaction;
        source.CommandText =
            """
            INSERT INTO cc_message_sources (
                message_key, source_path, root_path, session_id, is_subagent, parent_path,
                observed_at, owner_account, owner_organization,
                owner_seq, owner_conflict, owner_rejected, origin, first_seen_at
            ) VALUES (
                $key, $source, $root, $session, $subagent, $parent,
                $at, $owner, $organization, $seq, 0, $rejected, 'scan', $now
            )
            ON CONFLICT(message_key, source_path) DO UPDATE SET
                root_path = COALESCE(cc_message_sources.root_path, excluded.root_path),
                parent_path = COALESCE(cc_message_sources.parent_path, excluded.parent_path),
                is_subagent = MAX(cc_message_sources.is_subagent, excluded.is_subagent),
                owner_conflict = CASE
                    WHEN cc_message_sources.owner_account IS NOT NULL
                     AND excluded.owner_account IS NOT NULL
                     AND cc_message_sources.owner_account <> excluded.owner_account THEN 1
                    ELSE cc_message_sources.owner_conflict END,
                owner_seq = CASE WHEN cc_message_sources.owner_account IS NULL
                    THEN excluded.owner_seq ELSE cc_message_sources.owner_seq END,
                owner_account = COALESCE(cc_message_sources.owner_account, excluded.owner_account),
                owner_organization = COALESCE(cc_message_sources.owner_organization, excluded.owner_organization),
                owner_rejected = CASE
                    WHEN COALESCE(cc_message_sources.owner_account, excluded.owner_account) IS NOT NULL THEN 0
                    ELSE MAX(cc_message_sources.owner_rejected, excluded.owner_rejected) END
            WHERE (root_path IS NULL AND excluded.root_path IS NOT NULL)
               OR (parent_path IS NULL AND excluded.parent_path IS NOT NULL)
               OR excluded.is_subagent > is_subagent
               OR (owner_conflict <> 1 AND owner_account <> excluded.owner_account)
               OR (owner_account IS NULL AND (excluded.owner_account IS NOT NULL OR owner_seq <> excluded.owner_seq))
               OR (owner_organization IS NULL AND excluded.owner_organization IS NOT NULL)
               OR owner_rejected <> CASE
                    WHEN COALESCE(owner_account, excluded.owner_account) IS NOT NULL THEN 0
                    ELSE MAX(owner_rejected, excluded.owner_rejected) END;
            INSERT OR IGNORE INTO cc_message_observations (
                message_key, source_path, input_tokens, output_tokens, cache_write_5m_tokens,
                cache_write_1h_tokens, cache_read_tokens, web_search_requests, model, origin, first_seen_at, accepted)
            VALUES ($key, $source, $input, $output, $cache5m, $cache1h, $cacheRead, $web, $model, 'scan', $now, $accepted);
            """;
        foreach (var name in new[]
                 {
                     "$key", "$source", "$root", "$session", "$subagent", "$parent", "$at",
                     "$input", "$output", "$cache5m", "$cache1h", "$cacheRead", "$web", "$model",
                     "$owner", "$organization", "$seq", "$rejected", "$now", "$accepted"
                 })
        {
            source.Parameters.Add(new SqliteParameter(name, DBNull.Value));
        }

        Set(source, "$source", path);
        Set(source, "$root", context.RootPath);
        Set(source, "$subagent", isSubagent ? 1 : 0);
        Set(source, "$parent", context.ParentPath);
        Set(source, "$now", now);

        await using var recordLink = connection.CreateCommand();
        recordLink.Transaction = transaction;
        recordLink.CommandText =
            """
            INSERT OR IGNORE INTO cc_record_uuids (uuid, message_key, session_id, source_path, first_seen_at)
            VALUES ($uuid, $key, $session, $source, $now);
            """;
        foreach (var name in new[] { "$uuid", "$key", "$session", "$source", "$now" })
        {
            recordLink.Parameters.Add(new SqliteParameter(name, DBNull.Value));
        }

        Set(recordLink, "$source", path);
        Set(recordLink, "$now", now);

        await using var prompt = connection.CreateCommand();
        prompt.Transaction = transaction;
        prompt.CommandText =
            """
            INSERT INTO cc_prompts (prompt_key, session_id, observed_at)
            VALUES ($key, $session, $at)
            ON CONFLICT(prompt_key) DO NOTHING;
            """;
        prompt.Parameters.Add(new SqliteParameter("$key", DBNull.Value));
        prompt.Parameters.Add(new SqliteParameter("$session", DBNull.Value));
        prompt.Parameters.Add(new SqliteParameter("$at", DBNull.Value));

        var sessions = new Dictionary<string, SessionUpdate>(StringComparer.OrdinalIgnoreCase);
        SessionUpdate SessionFor(string sessionId)
        {
            if (!sessions.TryGetValue(sessionId, out var update))
            {
                update = new SessionUpdate();
                sessions[sessionId] = update;
            }

            return update;
        }

        var touched = new HashSet<string>(StringComparer.Ordinal);
        var segmentsChanged = false;
        var costTotals = context.CostTotals;
        DateTimeOffset? previousAt = null;
        foreach (var record in records)
        {
            previousAt = record.Timestamp ?? previousAt;
            if (record.Kind == ClaudeTranscriptKind.InvalidUsage && record.Timestamp is { } invalidAt)
            {
                await using var invalid = connection.CreateCommand();
                invalid.Transaction = transaction;
                invalid.CommandText = "INSERT OR IGNORE INTO cc_invalid_usage_v1 VALUES ($key, $at);";
                AddParameter(invalid, "$key", record.MessageKey ?? record.SessionId);
                AddParameter(invalid, "$at", Format(invalidAt));
                changed |= await invalid.ExecuteNonQueryAsync(cancellationToken) != 0;
                continue;
            }
            if (record.Kind == ClaudeTranscriptKind.SessionOwner)
            {
                owner = owner with
                {
                    Seq = owner.Seq + 1,
                    Account = record.OwnerAccount,
                    Organization = record.OwnerOrganization,
                    SessionId = record.SessionId,
                    StartPending = true,
                    FloorAt = owner.MaxObservedAt
                };
                await UpsertOwnerSegmentAsync(
                    connection,
                    transaction,
                    path,
                    owner.Seq,
                    context.RootPath,
                    record.SessionId,
                    record,
                    now,
                    cancellationToken);
                segmentsChanged = true;
                continue;
            }

            // A foreign response can precede the first native row of a
            // resumed run. It must neither start nor advance that run.
            var replayed = owner.IsReplay(record.SessionId);
            if (!replayed && record.Timestamp is { } recordAt)
            {
                var at = Format(recordAt);
                if (owner.StartPending)
                {
                    // An owner record has no time of its own: its segment
                    // starts at the first timed record after it.
                    await SetOwnerSegmentStartAsync(
                        connection,
                        transaction,
                        path,
                        owner.Seq,
                        at,
                        cancellationToken);
                    owner = owner with { StartPending = false };
                    segmentsChanged = true;
                }

                if (owner.MaxObservedAt is null || string.CompareOrdinal(at, owner.MaxObservedAt) > 0)
                {
                    owner = owner with { MaxObservedAt = at };
                }
            }

            var session = SessionFor(record.SessionId);
            session.Observe(record.Timestamp);
            session.Cwd = record.Cwd ?? session.Cwd;
            session.GitBranch = record.GitBranch ?? session.GitBranch;
            session.Entrypoint = record.Entrypoint ?? session.Entrypoint;
            session.Version = record.Version ?? session.Version;
            switch (record.Kind)
            {
                case ClaudeTranscriptKind.Usage:
                    var cost = ClaudeModelPricing.Estimate(
                        record.Model,
                        record.InputTokens,
                        record.OutputTokens,
                        record.CacheWrite5mTokens,
                        record.CacheWrite1hTokens,
                        record.CacheReadTokens,
                        record.Speed);
                    Set(message, "$key", record.MessageKey);
                    Set(message, "$session", record.SessionId);
                    Set(message, "$request", record.RequestId);
                    Set(message, "$at", Format(record.Timestamp!.Value));
                    Set(message, "$model", record.Model);
                    Set(message, "$input", record.InputTokens);
                    Set(message, "$output", record.OutputTokens);
                    Set(message, "$cache5m", record.CacheWrite5mTokens);
                    Set(message, "$cache1h", record.CacheWrite1hTokens);
                    Set(message, "$cacheRead", record.CacheReadTokens);
                    Set(message, "$web", record.WebSearchRequests);
                    Set(message, "$sidechain", record.IsSidechain || isSubagent ? 1 : 0);
                    Set(message, "$agent", record.AgentId);
                    Set(message, "$project", projectDir);
                    Set(message, "$cwd", record.Cwd);
                    Set(message, "$branch", record.GitBranch);
                    Set(message, "$entrypoint", record.Entrypoint);
                    Set(message, "$speed", record.Speed);
                    Set(message, "$tier", record.ServiceTier);
                    Set(message, "$source", path);
                    Set(message, "$cost", cost is null ? null : (double)cost.Value);
                    var accepted = await message.ExecuteNonQueryAsync(cancellationToken) != 0;
                    changed |= accepted;
                    var kind = record.WriteSplitKind ?? (record.CacheWrite1hTokens > 0 ? "split" : "total_only");
                    Set(evidence, "$key", record.MessageKey);
                    Set(evidence, "$kind", kind);
                    Set(evidence, "$input", record.InputTokens);
                    Set(evidence, "$output", record.OutputTokens);
                    Set(evidence, "$read", record.CacheReadTokens);
                    Set(evidence, "$web", record.WebSearchRequests);
                    Set(evidence, "$five", kind == "split" ? record.CacheWrite5mTokens : 0);
                    Set(evidence, "$hour", record.CacheWrite1hTokens);
                    Set(evidence, "$unsplit", kind == "split" ? 0 : record.CacheWrite5mTokens);
                    changed |= await evidence.ExecuteNonQueryAsync(cancellationToken) != 0;
                    Set(source, "$accepted", accepted ? 1 : 0);

                    // The owner in effect is the latest session-owner record
                    // above this line. A line older than what the file had
                    // already reached before that record is a copy replayed
                    // into the file, not a response of that run.
                    var ownerAccount = owner.Seq > 0 ? owner.Account : null;
                    var rejected = replayed || (ownerAccount is not null
                                   && owner.FloorAt is { } floor
                                   && record.Timestamp.Value < ParseTime(floor) - OwnerReplayTolerance);
                    Set(source, "$key", record.MessageKey);
                    Set(source, "$session", record.SessionId);
                    Set(source, "$at", Format(record.Timestamp.Value));
                    Set(source, "$input", record.InputTokens);
                    Set(source, "$output", record.OutputTokens);
                    Set(source, "$cache5m", record.CacheWrite5mTokens);
                    Set(source, "$cache1h", record.CacheWrite1hTokens);
                    Set(source, "$cacheRead", record.CacheReadTokens);
                    Set(source, "$web", record.WebSearchRequests);
                    Set(source, "$model", record.Model);
                    Set(source, "$owner", rejected ? null : ownerAccount);
                    Set(source, "$organization", rejected || ownerAccount is null ? null : owner.Organization);
                    Set(source, "$seq", rejected || ownerAccount is null ? 0 : owner.Seq);
                    Set(source, "$rejected", rejected ? 1 : 0);
                    await source.ExecuteNonQueryAsync(cancellationToken);
                    touched.Add(record.MessageKey!);
                    if (record.RecordUuid is { Length: > 0 and <= 64 } recordUuid)
                    {
                        // Append-only link from a transcript line to its
                        // message id: the first line seen keeps it.
                        Set(recordLink, "$uuid", recordUuid);
                        Set(recordLink, "$key", record.MessageKey);
                        Set(recordLink, "$session", record.SessionId);
                        await recordLink.ExecuteNonQueryAsync(cancellationToken);
                    }
                    foreach (var (tool, name) in record.SideTools)
                    {
                        await using var asked = connection.CreateCommand();
                        asked.Transaction = transaction;
                        asked.CommandText = """
                            INSERT OR IGNORE INTO cc_side_tool_uses(tool_use_id, message_key, observed_at, name, recorded_at)
                            VALUES ($id, $key, $at, $name, $now);
                            """;
                        AddParameter(asked, "$id", tool);
                        AddParameter(asked, "$key", record.MessageKey);
                        AddParameter(asked, "$at", Format(record.Timestamp.Value));
                        AddParameter(asked, "$name", name);
                        AddParameter(asked, "$now", now);
                        await asked.ExecuteNonQueryAsync(cancellationToken);
                    }
                    break;
                case ClaudeTranscriptKind.Prompt when record.MessageKey is not null
                                                      && record.Timestamp is not null:
                    Set(prompt, "$key", record.MessageKey);
                    Set(prompt, "$session", record.SessionId);
                    Set(prompt, "$at", Format(record.Timestamp.Value));
                    await prompt.ExecuteNonQueryAsync(cancellationToken);
                    break;
                case ClaudeTranscriptKind.Title:
                    session.Title = record.Text;
                    break;
                case ClaudeTranscriptKind.AgentName:
                    session.AgentName = record.Text;
                    break;
                case ClaudeTranscriptKind.CostState:
                    session.ReportedCostUsd = record.ReportedCostUsd ?? session.ReportedCostUsd;
                    session.ReportedModelUsage =
                        record.ReportedModelUsageJson ?? session.ReportedModelUsage;
                    var observed = (record.Timestamp ?? record.CostStateFallbackAt ?? previousAt) is { } costAt
                        ? Format(costAt) : owner.MaxObservedAt;
                    if (record.ReportedCostUsd is { } total && observed is not null)
                    {
                        // Follow file order even across chunks and ignored duplicates. During
                        // replay the database tail may already belong to a later counter run.
                        costTotals ??= new(StringComparer.Ordinal);
                        var amount = (double)total;
                        if (costTotals.TryGetValue(record.SessionId, out var prior) && prior == amount) break;
                        costTotals[record.SessionId] = amount;
                        await using var snapshot = connection.CreateCommand();
                        snapshot.Transaction = transaction;
                        snapshot.CommandText = """
                            INSERT OR IGNORE INTO cc_cost_state_snapshots
                                (session_id, observed_at, total_cost_usd, recorded_at)
                            SELECT $session, $at, $total, $now
                            WHERE $total IS NOT (
                                SELECT total_cost_usd FROM cc_cost_state_snapshots
                                WHERE session_id = $session ORDER BY id DESC LIMIT 1);
                            """;
                        AddParameter(snapshot, "$session", record.SessionId);
                        AddParameter(snapshot, "$at", observed);
                        AddParameter(snapshot, "$total", amount);
                        AddParameter(snapshot, "$now", now);
                        changed |= await snapshot.ExecuteNonQueryAsync(cancellationToken) != 0;
                    }
                    break;
                case ClaudeTranscriptKind.LimitHit when record.Timestamp is not null:
                    await using (var limit = connection.CreateCommand())
                    {
                        limit.Transaction = transaction;
                        limit.CommandText =
                            """
                            INSERT INTO cc_limit_events (
                                event_key, session_id, observed_at, kind, resets_at, message, limit_type)
                            VALUES ($key, $session, $at, $kind, $resets, $message, $type)
                            ON CONFLICT(event_key) DO NOTHING;

                            -- Replays can discover missing fields but never
                            -- rewrite the original refusal.
                            INSERT OR IGNORE INTO cc_limit_event_supplements (event_key, field, value)
                            SELECT event_key, 'resets_at', $resets FROM cc_limit_events
                            WHERE event_key = $key AND resets_at IS NULL AND $resets IS NOT NULL
                            UNION ALL
                            SELECT event_key, 'limit_type', $type FROM cc_limit_events
                            WHERE event_key = $key AND limit_type IS NULL AND $type IS NOT NULL;
                            """;
                        AddParameter(
                            limit,
                            "$key",
                            record.MessageKey
                            ?? $"{record.SessionId}:{Format(record.Timestamp.Value)}");
                        AddParameter(limit, "$session", record.SessionId);
                        AddParameter(limit, "$at", Format(record.Timestamp.Value));
                        AddParameter(limit, "$kind", record.LimitKind ?? "unknown");
                        AddParameter(
                            limit,
                            "$resets",
                            record.LimitResetsAt is { } resets ? Format(resets) : null);
                        AddParameter(limit, "$message", record.Text);
                        AddParameter(limit, "$type", record.LimitType);
                        await limit.ExecuteNonQueryAsync(cancellationToken);
                    }

                    break;
            }
        }

        if (!sessions.ContainsKey(fileSessionId) && !isSubagent)
        {
            SessionFor(fileSessionId);
        }

        // updated_at records a changed row. Replaying the same snapshot must
        // not touch either checkpoint page merely to advance the scan clock.
        foreach (var (sessionId, update) in sessions)
        {
            await using var upsert = connection.CreateCommand();
            upsert.Transaction = transaction;
            upsert.CommandText =
                """
                INSERT INTO cc_sessions (
                    session_id, title, agent_name, project_dir, cwd, git_branch,
                    entrypoint, version, first_at, last_at, reported_cost_usd,
                    reported_model_usage, updated_at
                ) VALUES (
                    $session, $title, $agent, $project, $cwd, $branch,
                    $entrypoint, $version, $first, $last, $cost, $usage, $now
                )
                ON CONFLICT(session_id) DO UPDATE SET
                    title = COALESCE(excluded.title, cc_sessions.title),
                    agent_name = COALESCE(excluded.agent_name, cc_sessions.agent_name),
                    project_dir = COALESCE(cc_sessions.project_dir, excluded.project_dir),
                    cwd = COALESCE(excluded.cwd, cc_sessions.cwd),
                    git_branch = COALESCE(excluded.git_branch, cc_sessions.git_branch),
                    entrypoint = COALESCE(excluded.entrypoint, cc_sessions.entrypoint),
                    version = COALESCE(excluded.version, cc_sessions.version),
                    first_at = CASE
                        WHEN cc_sessions.first_at IS NULL THEN excluded.first_at
                        WHEN excluded.first_at IS NULL THEN cc_sessions.first_at
                        ELSE MIN(cc_sessions.first_at, excluded.first_at) END,
                    last_at = CASE
                        WHEN cc_sessions.last_at IS NULL THEN excluded.last_at
                        WHEN excluded.last_at IS NULL THEN cc_sessions.last_at
                        ELSE MAX(cc_sessions.last_at, excluded.last_at) END,
                    reported_cost_usd = COALESCE(excluded.reported_cost_usd, cc_sessions.reported_cost_usd),
                    reported_model_usage = COALESCE(excluded.reported_model_usage, cc_sessions.reported_model_usage),
                    updated_at = excluded.updated_at
                WHERE (title, agent_name, project_dir, cwd, git_branch, entrypoint, version,
                       reported_cost_usd, reported_model_usage) IS NOT (
                    COALESCE(excluded.title, title), COALESCE(excluded.agent_name, agent_name),
                    COALESCE(project_dir, excluded.project_dir), COALESCE(excluded.cwd, cwd),
                    COALESCE(excluded.git_branch, git_branch), COALESCE(excluded.entrypoint, entrypoint),
                    COALESCE(excluded.version, version), COALESCE(excluded.reported_cost_usd, reported_cost_usd),
                    COALESCE(excluded.reported_model_usage, reported_model_usage))
                   OR (excluded.first_at IS NOT NULL AND (first_at IS NULL OR excluded.first_at < first_at))
                   OR (excluded.last_at IS NOT NULL AND (last_at IS NULL OR excluded.last_at > last_at));
                """;
            AddParameter(upsert, "$session", sessionId);
            AddParameter(upsert, "$title", update.Title);
            AddParameter(upsert, "$agent", update.AgentName);
            AddParameter(upsert, "$project", projectDir);
            AddParameter(upsert, "$cwd", update.Cwd);
            AddParameter(upsert, "$branch", update.GitBranch);
            AddParameter(upsert, "$entrypoint", update.Entrypoint);
            AddParameter(upsert, "$version", update.Version);
            AddParameter(upsert, "$first", update.First is { } first ? Format(first) : null);
            AddParameter(upsert, "$last", update.Last is { } last ? Format(last) : null);
            AddParameter(
                upsert,
                "$cost",
                update.ReportedCostUsd is { } reported ? (double)reported : null);
            AddParameter(upsert, "$usage", update.ReportedModelUsage);
            AddParameter(upsert, "$now", now);
            await upsert.ExecuteNonQueryAsync(cancellationToken);
        }

        await MarkAttributionDirtyAsync(connection, transaction, touched, cancellationToken);
        if (segmentsChanged && !isSubagent)
        {
            // Sub-agents of this session take the owner of the run they ran
            // in; a new or newly timed segment can settle them.
            await MarkSubagentsOfDirtyAsync(connection, transaction, path, cancellationToken);
        }

        await using (var file = connection.CreateCommand())
        {
            file.Transaction = transaction;
            file.CommandText =
                """
                INSERT INTO cc_files (
                    path, session_id, project_dir, is_subagent, size,
                    last_write_at, offset, updated_at, root_path, owner_account,
                    owner_organization, owner_seq, owner_pending, max_observed_at, owner_floor_at)
                VALUES ($path, $session, $project, $subagent, $size, $write, $offset, $now, $root,
                    $owner, $organization, $seq, $pending, $max, $floor)
                ON CONFLICT(path) DO UPDATE SET
                    size = excluded.size,
                    last_write_at = excluded.last_write_at,
                    offset = excluded.offset,
                    updated_at = excluded.updated_at,
                    root_path = COALESCE(excluded.root_path, cc_files.root_path),
                    owner_account = excluded.owner_account,
                    owner_organization = excluded.owner_organization,
                    owner_seq = excluded.owner_seq,
                    owner_pending = excluded.owner_pending,
                    max_observed_at = excluded.max_observed_at,
                    owner_floor_at = excluded.owner_floor_at
                WHERE (size, last_write_at, offset, root_path, owner_account, owner_organization,
                       owner_seq, owner_pending, max_observed_at, owner_floor_at) IS NOT (
                    excluded.size, excluded.last_write_at, excluded.offset, COALESCE(excluded.root_path, root_path),
                    excluded.owner_account, excluded.owner_organization, excluded.owner_seq,
                    excluded.owner_pending, excluded.max_observed_at, excluded.owner_floor_at);
                """;
            AddParameter(file, "$path", path);
            AddParameter(file, "$session", fileSessionId);
            AddParameter(file, "$project", projectDir);
            AddParameter(file, "$subagent", isSubagent ? 1 : 0);
            AddParameter(file, "$size", size);
            AddParameter(file, "$write", Format(lastWriteAt));
            AddParameter(file, "$offset", nextOffset);
            AddParameter(file, "$now", now);
            AddParameter(file, "$root", context.RootPath);
            AddParameter(file, "$owner", owner.Account);
            AddParameter(file, "$organization", owner.Organization);
            AddParameter(file, "$seq", owner.Seq);
            AddParameter(file, "$pending", owner.StartPending ? 1 : 0);
            AddParameter(file, "$max", owner.MaxObservedAt);
            AddParameter(file, "$floor", owner.FloorAt);
            await file.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        if (changed) _revisions?.Advance(SnapshotSource.Claude);
    }

    public async Task<IReadOnlyList<ClaudeMessageRow>> GetMessagesAsync(
        DateTimeOffset since,
        DateTimeOffset until,
        CancellationToken cancellationToken = default,
        string? accountKey = null)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            SELECT messages.message_key, session_id, observed_at, model, input_tokens,
                   output_tokens, cache_write_5m_tokens, cache_write_1h_tokens,
                   cache_read_tokens, is_sidechain, project_dir, cwd, cost_usd,
                   attribution.account, attribution.evidence
            FROM cc_messages AS messages
            LEFT JOIN cc_message_attribution AS attribution USING(message_key)
            WHERE observed_at >= $since AND observed_at < $until
              AND ($account IS NULL OR COALESCE(attribution.account, 'unassigned') = $account)
              AND {TokenScope.Core.Analytics.DeepSeekUsage.ClaudeOnly("messages.model")}
            ORDER BY observed_at;
            """;
        AddParameter(command, "$since", Format(since));
        AddParameter(command, "$until", Format(until));
        AddParameter(command, "$account", AccountFilter(accountKey));
        var result = new List<ClaudeMessageRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(
                new ClaudeMessageRow(
                    reader.GetString(0),
                    reader.GetString(1),
                    ParseTime(reader.GetString(2)),
                    reader.GetString(3),
                    reader.GetInt64(4),
                    reader.GetInt64(5),
                    reader.GetInt64(6),
                    reader.GetInt64(7),
                    reader.GetInt64(8),
                    reader.GetInt64(9) != 0,
                    reader.IsDBNull(10) ? null : reader.GetString(10),
                    reader.IsDBNull(11) ? null : reader.GetString(11),
                    reader.IsDBNull(12) ? null : (decimal)reader.GetDouble(12))
                {
                    AccountHash = reader.IsDBNull(13) ? null : reader.GetString(13),
                    AttributionEvidence = reader.IsDBNull(14) ? null : reader.GetString(14)
                });
        }

        return result;
    }

    internal async Task<int> SaveDesktopAccountOwnersAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await SaveDesktopOwnersCoreAsync(connection, null, cancellationToken);
    }

    internal static async Task<int> SaveDesktopOwnersPassAsync(ClaudeScanPasses passes, CancellationToken token)
    {
        var (added, hit) = await passes.Desktop.RunAsync(_ => true,
            (db, tx) => SaveDesktopOwnersCoreAsync(db, tx, token), token);
        return hit ? 0 : added;
    }

    private static async Task<int> SaveDesktopOwnersCoreAsync(SqliteConnection connection,
        SqliteTransaction? transaction, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // A copied or resumed session does not carry a permanent account
        // grant. Only consume a receipt bounded to the stored response.
        // This runs after every round and mostly finds nothing: it goes through the receipts and passes over the
        // assigned ones (CROSS JOIN keeps that order), not through every message there is (54 ms against 8 ms).
        command.CommandText = """
            INSERT OR IGNORE INTO cc_desktop_message_accounts (message_key, account_key)
            SELECT evidence.message_key, evidence.account_key
            FROM cc_desktop_account_evidence AS evidence
            CROSS JOIN cc_messages AS messages USING(message_key)
            WHERE NOT EXISTS (SELECT 1 FROM cc_desktop_message_accounts AS assigned
                              WHERE assigned.message_key = evidence.message_key)
              AND messages.entrypoint = 'claude-desktop'
              AND messages.observed_at >= evidence.starts_at
              AND messages.observed_at < evidence.ends_at;
            """;
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<ClaudeTotalsRow> GetTotalsAsync(
        DateTimeOffset? since = null,
        DateTimeOffset? until = null,
        CancellationToken cancellationToken = default,
        string? accountKey = null, bool includeAllModels = false)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            SELECT COUNT(*), COUNT(DISTINCT session_id),
                   COALESCE(SUM(input_tokens), 0), COALESCE(SUM(output_tokens), 0),
                   COALESCE(SUM(cache_write_5m_tokens + cache_write_1h_tokens), 0),
                   COALESCE(SUM(cache_read_tokens), 0), COALESCE(SUM(cost_usd), 0),
                   MIN(observed_at), MAX(observed_at)
            FROM cc_messages
            LEFT JOIN cc_message_attribution AS attribution USING(message_key)
            WHERE ($since IS NULL OR observed_at >= $since)
              AND ($until IS NULL OR observed_at < $until)
              AND ($account IS NULL OR COALESCE(attribution.account, 'unassigned') = $account)
              AND ({(includeAllModels ? "1" : TokenScope.Core.Analytics.DeepSeekUsage.ClaudeOnly("cc_messages.model"))});
            """;
        AddParameter(command, "$since", since is { } from ? Format(from) : null);
        AddParameter(command, "$until", until is { } to ? Format(to) : null);
        AddParameter(command, "$account", AccountFilter(accountKey));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new ClaudeTotalsRow(
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.GetInt64(2),
            reader.GetInt64(3),
            reader.GetInt64(4),
            reader.GetInt64(5),
            (decimal)reader.GetDouble(6),
            reader.IsDBNull(7) ? null : ParseTime(reader.GetString(7)),
            reader.IsDBNull(8) ? null : ParseTime(reader.GetString(8)));
    }

    public async Task<IReadOnlyDictionary<string, ClaudeSessionRow>> GetSessionsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT session_id, title, agent_name, project_dir, cwd, git_branch,
                   entrypoint, version, first_at, last_at, reported_cost_usd
            FROM cc_sessions;
            """;
        var result = new Dictionary<string, ClaudeSessionRow>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result[reader.GetString(0)] = new ClaudeSessionRow(
                reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : ParseTime(reader.GetString(8)),
                reader.IsDBNull(9) ? null : ParseTime(reader.GetString(9)),
                reader.IsDBNull(10) ? null : (decimal)reader.GetDouble(10));
        }

        return result;
    }

    public async Task<IReadOnlyList<ClaudeSessionAggregate>> GetSessionAggregatesAsync(
        CancellationToken cancellationToken = default,
        string? accountKey = null)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            SELECT session_id, COUNT(*),
                   SUM(CASE WHEN is_sidechain <> 0 THEN 1 ELSE 0 END),
                   SUM(input_tokens), SUM(output_tokens),
                   SUM(cache_write_5m_tokens + cache_write_1h_tokens),
                   SUM(cache_read_tokens), COALESCE(SUM(cost_usd), 0),
                   GROUP_CONCAT(DISTINCT model), MIN(observed_at), MAX(observed_at),
                   MAX(project_dir), MAX(cwd),
                   GROUP_CONCAT(DISTINCT COALESCE(attribution.account, 'unassigned')),
                   GROUP_CONCAT(DISTINCT COALESCE(attribution.evidence, 'pending')),
                   $account IS NULL AND COUNT(*) <> (SELECT COUNT(*) FROM cc_messages other
                      WHERE other.session_id=cc_messages.session_id)
            FROM cc_messages
            LEFT JOIN cc_message_attribution AS attribution USING(message_key)
            WHERE ($account IS NULL OR COALESCE(attribution.account, 'unassigned') = $account)
              AND {TokenScope.Core.Analytics.DeepSeekUsage.ClaudeOnly("cc_messages.model")}
            GROUP BY session_id;
            """;
        AddParameter(command, "$account", AccountFilter(accountKey));
        var result = new List<ClaudeSessionAggregate>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(
                new ClaudeSessionAggregate(
                    reader.GetString(0),
                    reader.GetInt64(1),
                    reader.GetInt64(2),
                    reader.GetInt64(3),
                    reader.GetInt64(4),
                    reader.GetInt64(5),
                    reader.GetInt64(6),
                    (decimal)reader.GetDouble(7),
                    reader.IsDBNull(8)
                        ? Array.Empty<string>()
                        : reader.GetString(8).Split(',', StringSplitOptions.RemoveEmptyEntries),
                    ParseTime(reader.GetString(9)),
                    ParseTime(reader.GetString(10)),
                    reader.IsDBNull(11) ? null : reader.GetString(11),
                    reader.IsDBNull(12) ? null : reader.GetString(12))
                {
                    HasOtherProvider = reader.GetBoolean(15),
                    AccountHashes = reader.IsDBNull(13)
                        ? []
                        : reader.GetString(13).Split(',', StringSplitOptions.RemoveEmptyEntries),
                    AttributionEvidence = reader.IsDBNull(14)
                        ? []
                        : reader.GetString(14).Split(',', StringSplitOptions.RemoveEmptyEntries)
                });
        }

        return result;
    }

    public async Task<IReadOnlyDictionary<string, long>> GetPromptCountsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT session_id, COUNT(*) FROM cc_prompts GROUP BY session_id;";
        var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result[reader.GetString(0)] = reader.GetInt64(1);
        }

        return result;
    }

    /// <summary>Times of the prompts people typed, oldest first.</summary>
    public async Task<IReadOnlyList<DateTimeOffset>> GetPromptTimesAsync(
        DateTimeOffset since,
        DateTimeOffset until,
        CancellationToken cancellationToken = default,
        IReadOnlySet<string>? sessionIds = null)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT observed_at, session_id FROM cc_prompts
            WHERE observed_at >= $since AND observed_at < $until
            ORDER BY observed_at;
            """;
        AddParameter(command, "$since", Format(since));
        AddParameter(command, "$until", Format(until));
        var result = new List<DateTimeOffset>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (sessionIds is null || sessionIds.Contains(reader.GetString(1)))
                result.Add(ParseTime(reader.GetString(0)));
        }

        return result;
    }

    public async Task<IReadOnlyList<ClaudeLimitEventRow>> GetLimitEventsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await ReadLimitEventsAsync(connection, cancellationToken);
    }

    internal static async Task<IReadOnlyList<ClaudeLimitEventRow>> ReadLimitEventsAsync(
        SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT e.event_key, e.session_id, e.observed_at, e.kind, COALESCE(e.resets_at, r.value),
                   e.message, COALESCE(e.limit_type, t.value)
            FROM cc_limit_events AS e
            LEFT JOIN cc_limit_event_supplements AS r ON r.event_key = e.event_key AND r.field = 'resets_at'
            LEFT JOIN cc_limit_event_supplements AS t ON t.event_key = e.event_key AND t.field = 'limit_type'
            ORDER BY e.observed_at;
            """;
        var result = new List<ClaudeLimitEventRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var observedAt = ParseTime(reader.GetString(2));
            var message = reader.IsDBNull(5) ? null : reader.GetString(5);
            result.Add(
                new ClaudeLimitEventRow(
                    reader.GetString(0),
                    reader.GetString(1),
                    observedAt,
                    // Rows stored before the weekly kinds were unified keep
                    // their stored kind; they are read as the weekly limit.
                    ClaudeCodeTranscriptParser.NormalizeLimitKind(reader.GetString(3)),
                    reader.IsDBNull(4)
                        ? ClaudeCodeTranscriptParser.ResetFromText(message, observedAt)
                        : ParseTime(reader.GetString(4)),
                    message)
                {
                    LimitType = reader.IsDBNull(6)
                        ? ClaudeCodeTranscriptParser.RawLimitTypeOfStoredKind(reader.GetString(3))
                        : reader.GetString(6)
                });
        }

        return result;
    }

    public async Task<int> GetTrackedFileCountAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM cc_files;";
        return Convert.ToInt32(
            await command.ExecuteScalarAsync(cancellationToken),
            CultureInfo.InvariantCulture);
    }

    public async Task<string?> GetSettingAsync(
        string key,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await GetMetaAsync(connection, "setting." + key, cancellationToken);
    }

    public async Task SetSettingAsync(
        string key,
        string? value,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        if (value is null)
        {
            await using var delete = connection.CreateCommand();
            delete.CommandText = "DELETE FROM cc_meta WHERE key = $key;";
            AddParameter(delete, "$key", "setting." + key);
            if (await delete.ExecuteNonQueryAsync(cancellationToken) != 0 && key == ClaudeCodeAnalyticsService.DesktopAccountLabelsKey)
                _revisions?.Advance(SnapshotSource.Claude, scopeChanged: true);
            return;
        }

        if (await SetMetaAsync(connection, "setting." + key, value, cancellationToken)
            && key == ClaudeCodeAnalyticsService.DesktopAccountLabelsKey)
            _revisions?.Advance(SnapshotSource.Claude, scopeChanged: true);
    }

    private static async Task RepriceAsync(
        SqliteConnection connection, string? priorSource, CancellationToken cancellationToken)
    {
        // Dec 21 only adds Opus 5.6. Limit this upgrade to previously unpriced
        // messages since release, using the existing time index. Older cards
        // can also have changed prices and still need a full reconciliation.
        // These cards lacked only the models released on 2026-12-21. Every other row keeps its cost.
        var newModelsOnly = priorSource is ClaudeModelPricing.PreviousSourceId or ClaudeModelPricing.Opus56SourceId;
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var rows = new List<(string Key, string Model, long Input, long Output, long C5, long C1, long Read, string? Speed)>();
        await using (var select = connection.CreateCommand())
        {
            select.CommandText =
                """
                SELECT message_key, model, input_tokens, output_tokens,
                       cache_write_5m_tokens, cache_write_1h_tokens,
                       cache_read_tokens, speed
                FROM cc_messages
                """;
            select.Transaction = transaction;
            if (newModelsOnly)
            {
                select.CommandText += " WHERE observed_at >= $from AND cost_usd IS NULL";
                select.Parameters.AddWithValue("$from", Format(ClaudeModelPricing.Opus56EffectiveAt));
            }
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var model = reader.GetString(1);
                if (newModelsOnly && !ClaudeModelPricing.IsNewSince(model, priorSource!)) continue;
                rows.Add((
                    reader.GetString(0),
                    model,
                    reader.GetInt64(2),
                    reader.GetInt64(3),
                    reader.GetInt64(4),
                    reader.GetInt64(5),
                    reader.GetInt64(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7)));
            }
        }

        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = "UPDATE cc_messages SET cost_usd = $cost WHERE message_key = $key AND cost_usd IS NOT $cost;";
        update.Parameters.Add(new SqliteParameter("$cost", DBNull.Value));
        update.Parameters.Add(new SqliteParameter("$key", DBNull.Value));
        foreach (var row in rows)
        {
            var cost = ClaudeModelPricing.Estimate(
                row.Model, row.Input, row.Output, row.C5, row.C1, row.Read, row.Speed);
            Set(update, "$cost", cost is null ? null : (double)cost.Value);
            Set(update, "$key", row.Key);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await SetMetaAsync(connection, "pricing_source", ClaudeModelPricing.SourceId, cancellationToken, transaction);
        await transaction.CommitAsync(cancellationToken);
    }

    internal static async Task EnableWriteGuardsAsync(SqliteConnection connection, CancellationToken token)
    {
        await using var guards = connection.CreateCommand();
        guards.CommandText = """
            PRAGMA foreign_keys = ON;
            PRAGMA recursive_triggers = ON;
            SELECT foreign_keys AND recursive_triggers FROM pragma_foreign_keys, pragma_recursive_triggers;
            """;
        if (await guards.ExecuteScalarAsync(token) is not 1L)
            throw new InvalidOperationException("Claude SQLite write guards unavailable.");
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await SqliteSession.ConfigureAsync(connection, cancellationToken);
        await using var pragma = connection.CreateCommand();
        // A ledger like the main one: every commit is flushed, and the log is
        // folded back every 32 MB instead of SQLite's 4 MB, because each time
        // writes the pages of the whole log once more.
        pragma.CommandText = "PRAGMA busy_timeout = 5000; PRAGMA synchronous = FULL; PRAGMA wal_autocheckpoint = 8192; PRAGMA mmap_size=2147483648;";
        await pragma.ExecuteNonQueryAsync(cancellationToken);
        await ClaudeCodeStore.EnableWriteGuardsAsync(connection, cancellationToken);
        return connection;
    }

    private static async Task<string?> GetMetaAsync(
        SqliteConnection connection,
        string key,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT value FROM cc_meta WHERE key = $key;";
        AddParameter(command, "$key", key);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static async Task<bool> SetMetaAsync(
        SqliteConnection connection,
        string key,
        string value,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO cc_meta (key, value) VALUES ($key, $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value WHERE cc_meta.value IS NOT excluded.value;
            """;
        AddParameter(command, "$key", key);
        AddParameter(command, "$value", value);
        return await command.ExecuteNonQueryAsync(cancellationToken) != 0;
    }

    private static void AddParameter(SqliteCommand command, string name, object? value)
    {
        command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    private static void Set(SqliteCommand command, string name, object? value)
    {
        command.Parameters[name].Value = value ?? DBNull.Value;
    }

    internal static string Format(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    internal static DateTimeOffset ParseTime(string value) =>
        DateTimeOffset.Parse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    private sealed class SessionUpdate
    {
        public string? Title { get; set; }
        public string? AgentName { get; set; }
        public string? Cwd { get; set; }
        public string? GitBranch { get; set; }
        public string? Entrypoint { get; set; }
        public string? Version { get; set; }
        public DateTimeOffset? First { get; private set; }
        public DateTimeOffset? Last { get; private set; }
        public decimal? ReportedCostUsd { get; set; }
        public string? ReportedModelUsage { get; set; }

        public void Observe(DateTimeOffset? timestamp)
        {
            if (timestamp is not { } value)
            {
                return;
            }

            First = First is null || value < First ? value : First;
            Last = Last is null || value > Last ? value : Last;
        }
    }
}
