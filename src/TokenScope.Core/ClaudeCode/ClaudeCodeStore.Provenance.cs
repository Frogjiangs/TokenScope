using System.Globalization;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;

namespace TokenScope.Core.ClaudeCode;

/// <summary>Where a transcript chunk comes from, for provenance and owner tracking.</summary>
internal sealed record ClaudeReadContext(string? RootPath, string? ParentPath, bool StartsFromBeginning,
    Dictionary<string, double>? CostTotals = null);

/// <summary>
/// Which attribution rules are switched on. Evidence written into the
/// transcript (<c>session-owner</c>) and Claude Desktop run evidence always
/// apply; the T3 instance-directory rule is a setting.
/// </summary>
public sealed record ClaudeAttributionOptions(bool InstanceDirectory)
{
    public const string RulesVersion = "3";

    public string Signature => ForVersion(RulesVersion);
    internal string ForVersion(string version) => $"rules={version};instance-dir={(InstanceDirectory ? 1 : 0)}";
}

public sealed record ClaudeAttributionRefreshResult(int Processed, long Remaining, bool ModeChanged);

/// <summary>Identity a T3 instance's config directory reports (hashes only).</summary>
public sealed record ClaudeInstanceRootObservation(
    string RootPath,
    string ConfigDirectory,
    IReadOnlyList<string> InstanceIds,
    ClaudeConfigIdentity Identity);

public sealed record ClaudeRootStoreStats(
    string RootPath,
    long FilesTracked,
    long Messages,
    long SharedMessages,
    long OwnerRecords,
    long OwnerAccounts);

public sealed record ClaudeInstanceMapping(
    string RootPath,
    string? MappedAccount,
    DateTimeOffset? MappedSince,
    string State,
    string? IdentityAccount,
    string? IdentityOrganizationType,
    int IdentityPrincipals,
    string? IdentityIssue);

public sealed record ClaudeAttributionSourceRow(
    string SourcePath,
    string? RootPath,
    bool IsSubagent,
    string? OwnerAccount,
    int OwnerSeq,
    bool OwnerRejected,
    bool OwnerConflict,
    string Origin);

public sealed record ClaudeAttributionRecordRow(
    string MessageKey,
    DateTimeOffset ObservedAt,
    string Model,
    long TotalTokens,
    decimal? CostUsd,
    string? Account,
    string Evidence,
    string? EvidenceSet,
    IReadOnlyList<ClaudeAttributionSourceRow> Sources);

public sealed record ClaudeAttributionBreakdownRow(
    string? RootPath,
    string Evidence,
    string Account,
    long Messages,
    long TotalTokens,
    decimal CostUsd);

public sealed partial class ClaudeCodeStore
{
    /// <summary>Version of the provenance tables and the one-time re-read that fills them.</summary>
    // 2: also records the uuid of every assistant line (cc_record_uuids).
    private const string ProvenanceRulesVersion = "2";

    /// <summary>
    /// How far a line may predate what its file had already reached before
    /// the owner record above it and still count as that run's own response
    /// (clock jitter between processes). Older lines are copies.
    /// </summary>
    private static readonly TimeSpan OwnerReplayTolerance = TimeSpan.FromMinutes(5);

    public const string EvidenceSessionOwner = "session-owner";
    public const string EvidenceSessionOwnerParent = "session-owner-parent";
    public const string EvidenceDesktop = "desktop";
    public const string EvidenceInstanceDirectory = "instance-dir";
    public const string EvidenceConflict = "conflict";
    public const string EvidenceNone = "none";
    public const string EvidencePending = "pending";

    private sealed record FileOwnerState(
        string? Account,
        string? Organization,
        string? SessionId,
        int Seq,
        bool StartPending,
        string? MaxObservedAt,
        string? FloorAt)
    {
        public static FileOwnerState Empty { get; } = new(null, null, null, 0, false, null, null);

        public bool IsReplay(string sessionId) =>
            !string.IsNullOrEmpty(SessionId) && !string.IsNullOrEmpty(sessionId)
            && !string.Equals(SessionId, sessionId, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task EnsureProvenanceSchemaAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using (var create = connection.CreateCommand())
        {
            create.CommandText =
                """
                CREATE TABLE IF NOT EXISTS cc_message_sources (
                    message_key TEXT NOT NULL,
                    source_path TEXT NOT NULL,
                    root_path TEXT,
                    session_id TEXT,
                    is_subagent INTEGER NOT NULL DEFAULT 0,
                    parent_path TEXT,
                    observed_at TEXT NOT NULL,
                    owner_account TEXT,
                    owner_organization TEXT,
                    owner_seq INTEGER NOT NULL DEFAULT 0,
                    owner_conflict INTEGER NOT NULL DEFAULT 0,
                    owner_rejected INTEGER NOT NULL DEFAULT 0,
                    origin TEXT NOT NULL,
                    first_seen_at TEXT NOT NULL,
                    PRIMARY KEY (message_key, source_path)
                );
                CREATE INDEX IF NOT EXISTS ix_cc_message_sources_parent
                    ON cc_message_sources(parent_path);
                CREATE INDEX IF NOT EXISTS ix_cc_message_sources_root
                    ON cc_message_sources(root_path, message_key);
                CREATE TABLE IF NOT EXISTS cc_message_observations (
                    message_key TEXT NOT NULL,
                    source_path TEXT NOT NULL,
                    input_tokens INTEGER NOT NULL,
                    output_tokens INTEGER NOT NULL,
                    cache_write_5m_tokens INTEGER NOT NULL,
                    cache_write_1h_tokens INTEGER NOT NULL,
                    cache_read_tokens INTEGER NOT NULL,
                    web_search_requests INTEGER NOT NULL,
                    model TEXT,
                    origin TEXT NOT NULL,
                    first_seen_at TEXT NOT NULL,
                    accepted INTEGER,
                    PRIMARY KEY (message_key, source_path, input_tokens, output_tokens,
                        cache_write_5m_tokens, cache_write_1h_tokens, cache_read_tokens, web_search_requests)
                );
                CREATE TABLE IF NOT EXISTS cc_attribution_decisions (
                    decision_id INTEGER PRIMARY KEY AUTOINCREMENT,
                    message_key TEXT NOT NULL,
                    account TEXT,
                    evidence TEXT NOT NULL,
                    evidence_set TEXT,
                    inputs TEXT,
                    rules TEXT NOT NULL,
                    decided_at TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_cc_attribution_decisions_message
                    ON cc_attribution_decisions(message_key, decision_id);
                CREATE TRIGGER IF NOT EXISTS cc_attribution_decisions_append_only_update
                    BEFORE UPDATE ON cc_attribution_decisions
                    BEGIN SELECT RAISE(ABORT, 'cc_attribution_decisions is append-only'); END;
                CREATE TRIGGER IF NOT EXISTS cc_attribution_decisions_append_only_delete
                    BEFORE DELETE ON cc_attribution_decisions
                    BEGIN SELECT RAISE(ABORT, 'cc_attribution_decisions is append-only'); END;
                CREATE TABLE IF NOT EXISTS cc_owner_segments (
                    path TEXT NOT NULL,
                    seq INTEGER NOT NULL,
                    root_path TEXT,
                    session_id TEXT,
                    owner_account TEXT NOT NULL,
                    owner_organization TEXT,
                    via TEXT,
                    starts_at TEXT,
                    recorded_at TEXT NOT NULL,
                    PRIMARY KEY (path, seq)
                );
                CREATE INDEX IF NOT EXISTS ix_cc_owner_segments_root
                    ON cc_owner_segments(root_path);
                CREATE INDEX IF NOT EXISTS ix_cc_owner_segments_root_owner_start
                    ON cc_owner_segments(root_path, owner_account, starts_at);
                CREATE INDEX IF NOT EXISTS ix_cc_owner_segments_session
                    ON cc_owner_segments(session_id);
                -- A resumed session may contain the original assistant rows.
                -- Its session-owner is evidence for new work, not those copies.
                -- Keep both source rows and exclude only a proved mismatch.
                CREATE VIEW IF NOT EXISTS cc_cross_session_copies AS
                    SELECT s.message_key, s.source_path
                    FROM cc_message_sources AS s
                    JOIN cc_owner_segments AS o ON o.path = s.source_path AND o.seq = s.owner_seq
                    WHERE s.owner_account IS NOT NULL AND s.owner_conflict = 0
                      AND NULLIF(s.session_id, '') <> NULLIF(o.session_id, '') COLLATE NOCASE;
                -- Older files may have lost the owner sequence on a rejected
                -- copy, or collapsed two foreign owners into one conflict.
                -- A genuine same-session conflict must remain unresolved.
                CREATE VIEW IF NOT EXISTS cc_replayed_sources AS
                    SELECT message_key, source_path FROM cc_cross_session_copies
                    UNION ALL
                    SELECT s.message_key, s.source_path FROM cc_message_sources AS s
                    WHERE (s.owner_rejected <> 0 AND s.owner_account IS NULL)
                       OR (s.owner_conflict <> 0 AND NULLIF(s.session_id, '') IS NOT NULL
                           AND EXISTS (SELECT 1 FROM cc_owner_segments AS o WHERE o.path = s.source_path)
                           AND NOT EXISTS (SELECT 1 FROM cc_owner_segments AS o WHERE o.path = s.source_path
                               AND (NULLIF(o.session_id, '') IS NULL OR o.session_id = s.session_id COLLATE NOCASE)));
                CREATE TABLE IF NOT EXISTS cc_instance_roots (
                    root_path TEXT PRIMARY KEY,
                    config_dir TEXT,
                    instance_ids TEXT,
                    identity_account TEXT,
                    identity_organization TEXT,
                    identity_org_type TEXT,
                    identity_principals INTEGER NOT NULL DEFAULT 0,
                    first_start_at TEXT,
                    identity_issue TEXT,
                    identity_observed_at TEXT,
                    mapped_account TEXT,
                    mapped_since TEXT,
                    mapping_state TEXT,
                    mapping_checked_at TEXT,
                    first_seen_at TEXT NOT NULL,
                    last_seen_at TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS cc_message_attribution (
                    message_key TEXT PRIMARY KEY,
                    account TEXT,
                    evidence TEXT NOT NULL,
                    evidence_set TEXT,
                    decision_id INTEGER,
                    rules TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_cc_message_attribution_account
                    ON cc_message_attribution(account);
                CREATE TABLE IF NOT EXISTS cc_record_uuids (
                    uuid TEXT PRIMARY KEY,
                    message_key TEXT NOT NULL,
                    session_id TEXT,
                    source_path TEXT NOT NULL,
                    first_seen_at TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_cc_record_uuids_message
                    ON cc_record_uuids(message_key);
                CREATE TABLE IF NOT EXISTS cc_attribution_dirty (
                    message_key TEXT PRIMARY KEY
                );
                """;
            await create.ExecuteNonQueryAsync(cancellationToken);
        }

        // Null is pre-upgrade evidence. Never infer which old copy won a
        // streaming merge from the fact that we saw the file again today.
        await using (var meter = connection.CreateCommand())
        {
            meter.CommandText = "SELECT 1 FROM pragma_table_info('cc_message_observations') WHERE name='accepted';";
            if (await meter.ExecuteScalarAsync(cancellationToken) is null)
            {
                meter.CommandText = "ALTER TABLE cc_message_observations ADD COLUMN accepted INTEGER;";
                await meter.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var info = connection.CreateCommand())
        {
            info.CommandText = "PRAGMA table_info(cc_files);";
            await using var reader = await info.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                columns.Add(reader.GetString(1));
            }
        }

        foreach (var (name, definition) in new[]
                 {
                     ("root_path", "TEXT"),
                     ("owner_account", "TEXT"),
                     ("owner_organization", "TEXT"),
                     ("owner_seq", "INTEGER NOT NULL DEFAULT 0"),
                     ("owner_pending", "INTEGER NOT NULL DEFAULT 0"),
                     ("max_observed_at", "TEXT"),
                     ("owner_floor_at", "TEXT")
                 })
        {
            if (columns.Contains(name))
            {
                continue;
            }

            await using var alter = connection.CreateCommand();
            alter.CommandText = $"ALTER TABLE cc_files ADD COLUMN {name} {definition};";
            await alter.ExecuteNonQueryAsync(cancellationToken);
        }

        var limitColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var info = connection.CreateCommand())
        {
            info.CommandText = "PRAGMA table_info(cc_limit_events);";
            await using var reader = await info.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                limitColumns.Add(reader.GetString(1));
            }
        }

        if (!limitColumns.Contains("limit_type"))
        {
            // A new, empty column: stored limit events keep every value.
            await using var alter = connection.CreateCommand();
            alter.CommandText = "ALTER TABLE cc_limit_events ADD COLUMN limit_type TEXT;";
            await alter.ExecuteNonQueryAsync(cancellationToken);
        }

        if (string.Equals(
                await GetMetaAsync(connection, "provenance_rules", cancellationToken),
                ProvenanceRulesVersion,
                StringComparison.Ordinal))
        {
            return;
        }

        // First run with provenance: register the stored source of every
        // existing response, then read every transcript once more from its
        // first byte so each copy, root and session-owner segment is seen.
        // Usage rows only merge by MAX and the cost only follows a grown
        // counter, so the replay rewrites nothing already counted.
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using (var migrate = connection.CreateCommand())
        {
            migrate.Transaction = transaction;
            migrate.CommandText =
                """
                INSERT OR IGNORE INTO cc_message_sources (
                    message_key, source_path, root_path, session_id, is_subagent, parent_path,
                    observed_at, origin, first_seen_at)
                SELECT messages.message_key, messages.source_path, NULL, messages.session_id,
                       COALESCE(files.is_subagent, 0), NULL, messages.observed_at,
                       'stored-before-provenance', $now
                FROM cc_messages AS messages
                LEFT JOIN cc_files AS files ON files.path = messages.source_path;
                INSERT OR IGNORE INTO cc_message_observations (
                    message_key, source_path, input_tokens, output_tokens, cache_write_5m_tokens,
                    cache_write_1h_tokens, cache_read_tokens, web_search_requests, model, origin, first_seen_at)
                SELECT message_key, source_path, input_tokens, output_tokens, cache_write_5m_tokens,
                       cache_write_1h_tokens, cache_read_tokens, web_search_requests, model,
                       'stored-before-provenance', $now
                FROM cc_messages;
                UPDATE cc_files SET
                    offset = 0, owner_account = NULL, owner_organization = NULL, owner_seq = 0,
                    owner_pending = 0, max_observed_at = NULL, owner_floor_at = NULL;
                INSERT OR IGNORE INTO cc_attribution_dirty (message_key)
                SELECT message_key FROM cc_messages;
                INSERT INTO cc_meta (key, value) VALUES ('provenance_rules', $rules)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value;
                """;
            AddParameter(migrate, "$now", Format(DateTimeOffset.UtcNow));
            AddParameter(migrate, "$rules", ProvenanceRulesVersion);
            await migrate.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<FileOwnerState> ReadOwnerStateAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string path,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            SELECT f.owner_account, f.owner_organization, f.owner_seq, f.owner_pending, f.max_observed_at,
                   f.owner_floor_at, o.session_id
            FROM cc_files f LEFT JOIN cc_owner_segments o ON o.path=f.path AND o.seq=f.owner_seq
            WHERE f.path = $path;
            """;
        AddParameter(command, "$path", path);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return FileOwnerState.Empty;
        }

        return new FileOwnerState(
            reader.IsDBNull(0) ? null : reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(2) ? 0 : reader.GetInt32(2),
            !reader.IsDBNull(3) && reader.GetInt64(3) != 0,
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5));
    }

    private static async Task UpsertOwnerSegmentAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string path,
        int seq,
        string? rootPath,
        string sessionId,
        ClaudeTranscriptRecord record,
        string now,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO cc_owner_segments (
                path, seq, root_path, session_id, owner_account, owner_organization, via, starts_at, recorded_at)
            VALUES ($path, $seq, $root, $session, $owner, $organization, $via, NULL, $now)
            ON CONFLICT(path, seq) DO UPDATE SET
                root_path = COALESCE(excluded.root_path, cc_owner_segments.root_path),
                session_id = excluded.session_id,
                starts_at = CASE WHEN cc_owner_segments.owner_account = excluded.owner_account
                    THEN cc_owner_segments.starts_at ELSE NULL END,
                owner_account = excluded.owner_account,
                owner_organization = excluded.owner_organization,
                via = excluded.via
            WHERE (excluded.root_path IS NOT NULL AND root_path IS NOT excluded.root_path)
               OR session_id IS NOT excluded.session_id OR owner_account IS NOT excluded.owner_account
               OR owner_organization IS NOT excluded.owner_organization OR via IS NOT excluded.via;
            """;
        AddParameter(command, "$path", path);
        AddParameter(command, "$seq", seq);
        AddParameter(command, "$root", rootPath);
        AddParameter(command, "$session", sessionId);
        AddParameter(command, "$owner", record.OwnerAccount);
        AddParameter(command, "$organization", record.OwnerOrganization);
        AddParameter(command, "$via", record.OwnerVia);
        AddParameter(command, "$now", now);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task SetOwnerSegmentStartAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string path,
        int seq,
        string at,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "UPDATE cc_owner_segments SET starts_at = $at WHERE path = $path AND seq = $seq AND starts_at IS NULL;";
        AddParameter(command, "$at", at);
        AddParameter(command, "$path", path);
        AddParameter(command, "$seq", seq);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task MarkAttributionDirtyAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyCollection<string> messageKeys,
        CancellationToken cancellationToken)
    {
        if (messageKeys.Count == 0)
        {
            return;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT OR IGNORE INTO cc_attribution_dirty (message_key) VALUES ($key);";
        var key = command.Parameters.Add(new SqliteParameter("$key", DBNull.Value));
        foreach (var messageKey in messageKeys)
        {
            key.Value = messageKey;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task MarkSubagentsOfDirtyAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string parentPath,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT OR IGNORE INTO cc_attribution_dirty (message_key)
            SELECT message_key FROM cc_message_sources WHERE parent_path = $parent;
            """;
        AddParameter(command, "$parent", parentPath);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Account scopes reach the store as the API key (a 64-digit Desktop key
    /// or a 16-digit transcript key) or "unassigned"; stored attribution keeps
    /// the truncated form, so a long key is cut to it.
    /// </summary>
    internal static string? AccountFilter(string? accountKey)
    {
        if (accountKey is null)
        {
            return null;
        }

        var key = accountKey.Trim().ToLowerInvariant();
        return key.Length > ClaudeCodeTranscriptParser.OwnerHashLength && key.All(char.IsAsciiHexDigit)
            ? key[..ClaudeCodeTranscriptParser.OwnerHashLength]
            : key;
    }

    /// <summary>
    /// Rows stored before provenance existed carry no root; a row whose file
    /// lies under a root followed now (including files since removed) gets
    /// that root. Nothing else about the row changes.
    /// </summary>
    internal async Task AssignRootsByPathAsync(IReadOnlyList<string> projectRoots, CancellationToken cancellationToken)
    {
        if (projectRoots.Count == 0)
        {
            return;
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await AssignRootsCoreAsync(connection, transaction, projectRoots, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    internal static async Task AssignRootsPassAsync(ClaudeScanPasses passes,
        IReadOnlyList<string> projectRoots, CancellationToken token)
    {
        if (projectRoots.Count == 0) return;
        var roots = projectRoots.Select(Path.TrimEndingDirectorySeparator).ToArray();
        await passes.Assign.RunAsync(previous => previous.SequenceEqual(roots, StringComparer.Ordinal),
            async (connection, transaction) =>
            {
                using var probe = connection.CreateCommand();
                probe.Transaction = transaction;
                probe.CommandText = """
                    SELECT EXISTS(SELECT 1 FROM cc_message_sources WHERE root_path IS NULL)
                        OR EXISTS(SELECT 1 FROM cc_files WHERE root_path IS NULL);
                    """;
                if (await probe.ExecuteScalarAsync(token) is 1L)
                    await AssignRootsCoreAsync(connection, transaction, projectRoots, token);
                else passes.Metrics?.Measure("claude.assign.empty").Dispose();
                return roots;
            }, token);
    }

    private static async Task AssignRootsCoreAsync(SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlyList<string> projectRoots, CancellationToken cancellationToken)
    {
        foreach (var root in projectRoots)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                """
                UPDATE cc_message_sources SET root_path = $root
                WHERE root_path IS NULL
                  AND lower(substr(source_path, 1, length($root) + 1)) = lower($root || $separator);
                UPDATE cc_files SET root_path = $root
                WHERE root_path IS NULL
                  AND lower(substr(path, 1, length($root) + 1)) = lower($root || $separator);
                """;
            AddParameter(command, "$root", Path.TrimEndingDirectorySeparator(root));
            AddParameter(command, "$separator", Path.DirectorySeparatorChar.ToString());
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Records the T3 instance directories found this cycle and what their
    /// .claude.json says (hashes and plan type only). Rows are never removed:
    /// a directory that was an instance's stays one for its history.
    /// </summary>
    internal async Task SyncInstanceRootsAsync(
        IReadOnlyList<ClaudeInstanceRootObservation> observations,
        CancellationToken cancellationToken)
    {
        if (observations.Count == 0)
        {
            return;
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var now = Format(DateTimeOffset.UtcNow);
        foreach (var observation in observations)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                """
                INSERT INTO cc_instance_roots (
                    root_path, config_dir, instance_ids, identity_account, identity_organization,
                    identity_org_type, identity_principals, first_start_at, identity_issue,
                    identity_observed_at, first_seen_at, last_seen_at)
                VALUES ($root, $config, $instances, $account, $organization, $type, $principals,
                    $firstStart, $issue, $now, $now, $now)
                ON CONFLICT(root_path) DO UPDATE SET
                    config_dir = excluded.config_dir,
                    instance_ids = excluded.instance_ids,
                    identity_account = excluded.identity_account,
                    identity_organization = excluded.identity_organization,
                    identity_org_type = excluded.identity_org_type,
                    identity_principals = MAX(cc_instance_roots.identity_principals, excluded.identity_principals),
                    first_start_at = COALESCE(excluded.first_start_at, cc_instance_roots.first_start_at),
                    identity_issue = excluded.identity_issue,
                    identity_observed_at = excluded.identity_observed_at,
                    last_seen_at = excluded.last_seen_at
                WHERE config_dir IS NOT excluded.config_dir OR instance_ids IS NOT excluded.instance_ids
                   OR identity_account IS NOT excluded.identity_account
                   OR identity_organization IS NOT excluded.identity_organization
                   OR identity_org_type IS NOT excluded.identity_org_type
                   OR identity_principals < excluded.identity_principals
                   OR first_start_at IS NOT COALESCE(excluded.first_start_at, first_start_at)
                   OR identity_issue IS NOT excluded.identity_issue;
                """;
            var identity = observation.Identity;
            AddParameter(command, "$root", observation.RootPath);
            AddParameter(command, "$config", observation.ConfigDirectory);
            AddParameter(command, "$instances", string.Join(',', observation.InstanceIds));
            AddParameter(command, "$account", identity.Account);
            AddParameter(command, "$organization", identity.Organization);
            AddParameter(command, "$type", identity.OrganizationType);
            AddParameter(command, "$principals", identity.Principals);
            AddParameter(command, "$firstStart", identity.FirstStartAt is { } start ? Format(start) : null);
            AddParameter(command, "$issue", identity.Issue);
            AddParameter(command, "$now", now);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Evaluates the account of every response whose evidence changed, in
    /// batches. Evidence kinds: the transcript's own session-owner record;
    /// for a sub-agent file, the owner of the parent session's run that was
    /// going on then; Claude Desktop run evidence; and, when enabled, the T3
    /// instance directory the response was only ever seen in. One account
    /// across all evidence is attributed; two accounts are a conflict and no
    /// evidence leaves it unattributed. The result depends only on stored
    /// evidence, never on the order files were read in.
    /// </summary>
    internal async Task<ClaudeAttributionRefreshResult> RefreshAttributionAsync(
        ClaudeAttributionOptions options,
        int maximumMessages,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var (result, changed) = await RefreshAttributionCoreAsync(
            connection, transaction, options, maximumMessages, null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (changed) _revisions?.Advance(Hosting.SnapshotSource.Claude);
        return result;
    }

    internal async Task<ClaudeAttributionRefreshResult> RefreshAttributionPassAsync(
        ClaudeScanPasses passes, ClaudeAttributionOptions options, int maximumMessages, CancellationToken token)
    {
        var signature = options.Signature;
        var (value, hit) = await passes.Attribution.RunAsync(
            prior => prior.Signature == signature && prior.Result.Remaining == 0,
            async (connection, transaction) =>
            {
                var (result, changed) = await RefreshAttributionCoreAsync(
                    connection, transaction, options, maximumMessages, passes, token);
                return (signature, result, changed);
            }, token);
        if (hit) return new(0, 0, false);
        if (value.Changed) _revisions?.Advance(Hosting.SnapshotSource.Claude);
        return value.Result;
    }

    private static async Task<(ClaudeAttributionRefreshResult, bool)> RefreshAttributionCoreAsync(
        SqliteConnection connection, SqliteTransaction transaction, ClaudeAttributionOptions options,
        int maximumMessages, ClaudeScanPasses? passes, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        await using var watermark = connection.CreateCommand();
        watermark.Transaction = transaction;
        watermark.CommandText = "SELECT COALESCE(MAX(decision_id),0) FROM cc_attribution_decisions;";
        var prior = await watermark.ExecuteScalarAsync(cancellationToken);
        var modeChanged = false;
        var previous = await GetMetaAsync(connection, "attribution_mode", cancellationToken, transaction);
        if (!string.Equals(previous, options.Signature, StringComparison.Ordinal))
        {
            // Rules v2 and v3 only narrow the owner of a replay. Revisit those keys
            // even without a rescan; keep unrelated decisions' recording times.
            var upgradeOnly = previous == options.ForVersion("1") || previous == options.ForVersion("2");
            await ExecuteAsync(
                connection,
                transaction,
                upgradeOnly
                    ? "INSERT OR IGNORE INTO cc_attribution_dirty (message_key) SELECT message_key FROM cc_replayed_sources;"
                    : "INSERT OR IGNORE INTO cc_attribution_dirty (message_key) SELECT message_key FROM cc_messages;",
                cancellationToken);
            await SetMetaAsync(connection, "attribution_mode", options.Signature, cancellationToken, transaction);
            modeChanged = true;
        }

        // Desktop receipts arrive from the account worker as well; pick up
        // rows added since the last pass (the table only ever grows).
        var seenText = await GetMetaAsync(connection, "attribution_desktop_rowid", cancellationToken, transaction);
        var seen = long.TryParse(seenText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;
        long maximumRowId;
        await using (var max = connection.CreateCommand())
        {
            max.Transaction = transaction;
            max.CommandText = "SELECT COALESCE(MAX(rowid), 0) FROM cc_desktop_message_accounts;";
            maximumRowId = Convert.ToInt64(await max.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        }

        if (maximumRowId != seen)
        {
            await using var mark = connection.CreateCommand();
            mark.Transaction = transaction;
            mark.CommandText =
                """
                INSERT OR IGNORE INTO cc_attribution_dirty (message_key)
                SELECT message_key FROM cc_desktop_message_accounts WHERE rowid > $seen;
                """;
            AddParameter(mark, "$seen", maximumRowId < seen ? 0 : seen);
            await mark.ExecuteNonQueryAsync(cancellationToken);
            await SetMetaAsync(
                connection,
                "attribution_desktop_rowid",
                maximumRowId.ToString(CultureInfo.InvariantCulture),
                cancellationToken,
                transaction);
        }

        await RefreshInstanceMappingsAsync(connection, transaction, now, cancellationToken);

        // Even an empty INSERT ... SELECT initializes the AUTOINCREMENT row
        // on first use. Preserve that effect and always clean orphan keys.
        const string cleanup = """
            DELETE FROM cc_attribution_dirty
            WHERE message_key NOT IN (SELECT message_key FROM cc_messages);
            """;
        bool canSkip = false;
        if (passes is not null)
        {
            using var probe = connection.CreateCommand();
            probe.Transaction = transaction;
            probe.CommandText = "SELECT 1 FROM sqlite_sequence WHERE name='cc_attribution_decisions';";
            canSkip = await probe.ExecuteScalarAsync(cancellationToken) is not null;
            probe.CommandText = "SELECT 1 FROM cc_attribution_dirty LIMIT 1;";
            if (canSkip && await probe.ExecuteScalarAsync(cancellationToken) is null)
            {
                await ExecuteAsync(connection, transaction, cleanup, cancellationToken);
                passes.Metrics?.Measure("claude.attribution.empty").Dispose();
                return (new(0, 0, modeChanged), false);
            }
        }

        await ExecuteAsync(
            connection,
            transaction,
            """
            CREATE TEMP TABLE IF NOT EXISTS attribution_batch (message_key TEXT PRIMARY KEY);
            CREATE TEMP TABLE IF NOT EXISTS attribution_candidate (
                message_key TEXT NOT NULL, account TEXT, evidence TEXT NOT NULL, input TEXT);
            CREATE TEMP TABLE IF NOT EXISTS attribution_decision (
                message_key TEXT PRIMARY KEY, account TEXT, evidence TEXT NOT NULL,
                evidence_set TEXT, inputs TEXT);
            DELETE FROM temp.attribution_batch;
            DELETE FROM temp.attribution_candidate;
            DELETE FROM temp.attribution_decision;
            """,
            cancellationToken);
        int processed;
        await using (var batch = connection.CreateCommand())
        {
            batch.Transaction = transaction;
            batch.CommandText =
                """
                INSERT INTO temp.attribution_batch (message_key)
                SELECT dirty.message_key FROM cc_attribution_dirty AS dirty
                JOIN cc_messages USING(message_key)
                LIMIT $limit;
                """;
            AddParameter(batch, "$limit", Math.Max(1, maximumMessages));
            processed = await batch.ExecuteNonQueryAsync(cancellationToken);
        }

        if (canSkip && processed == 0)
        {
            passes?.Metrics?.Measure("claude.attribution.orphans").Dispose();
        }
        else
        {
            await using var candidates = connection.CreateCommand();
            candidates.Transaction = transaction;
            // Match the original candidate insertion order, not the order
            // of the lookups. GROUP_CONCAT(DISTINCT) consumes those inputs.
            candidates.CommandText =
                """
                INSERT INTO temp.attribution_candidate (message_key, account, evidence, input)
                SELECT sources.message_key, sources.owner_account, 'session-owner',
                       'session-owner:' || sources.source_path || '#' || sources.owner_seq
                FROM temp.attribution_batch
                CROSS JOIN cc_message_sources AS sources USING(message_key)
                WHERE sources.owner_account IS NOT NULL
                  AND NOT EXISTS (SELECT 1 FROM cc_replayed_sources AS copies
                                  WHERE copies.message_key = sources.message_key
                                    AND copies.source_path = sources.source_path)
                ORDER BY sources.rowid;

                INSERT INTO temp.attribution_candidate (message_key, account, evidence, input)
                SELECT sources.message_key, '~conflict', 'session-owner',
                       'session-owner-conflict:' || sources.source_path
                FROM temp.attribution_batch
                CROSS JOIN cc_message_sources AS sources USING(message_key)
                WHERE sources.owner_conflict <> 0
                  AND NOT EXISTS (SELECT 1 FROM cc_replayed_sources AS copies
                                  WHERE copies.message_key = sources.message_key
                                    AND copies.source_path = sources.source_path)
                ORDER BY sources.rowid;

                INSERT INTO temp.attribution_candidate (message_key, account, evidence, input)
                SELECT message_key,
                       substr(packed, 1, instr(packed, '|') - 1),
                       'session-owner-parent',
                       'session-owner-parent:' || substr(packed, instr(packed, '|') + 1)
                FROM (
                    SELECT sources.message_key, sources.rowid AS source_order,
                           (SELECT segments.owner_account || '|' || segments.path || '#' || segments.seq
                            FROM cc_owner_segments AS segments
                            WHERE segments.path = sources.parent_path
                              AND segments.starts_at IS NOT NULL
                              AND segments.starts_at <= sources.observed_at
                            ORDER BY segments.starts_at DESC, segments.seq DESC
                            LIMIT 1) AS packed
                    FROM temp.attribution_batch
                    CROSS JOIN cc_message_sources AS sources USING(message_key)
                    WHERE sources.owner_account IS NULL
                      AND sources.owner_rejected = 0
                      AND sources.parent_path IS NOT NULL)
                WHERE packed IS NOT NULL
                ORDER BY source_order;

                INSERT INTO temp.attribution_candidate (message_key, account, evidence, input)
                SELECT desktop.message_key, substr(lower(desktop.account_key), 1, $hashLength), 'desktop',
                       'desktop:' || COALESCE(receipt.source, 'receipt')
                FROM temp.attribution_batch
                CROSS JOIN cc_desktop_message_accounts AS desktop USING(message_key)
                LEFT JOIN cc_desktop_account_evidence AS receipt
                  ON receipt.message_key = desktop.message_key AND receipt.account_key = desktop.account_key
                ORDER BY desktop.rowid;

                INSERT INTO temp.attribution_candidate (message_key, account, evidence, input)
                SELECT batch.message_key, roots.mapped_account, 'instance-dir',
                       'instance-dir:' || roots.root_path || '@' || roots.mapped_since
                FROM temp.attribution_batch AS batch
                JOIN cc_messages AS messages USING(message_key)
                JOIN (
                    SELECT sources.message_key,
                           MIN(COALESCE(sources.root_path, '')) AS root_path,
                           COUNT(DISTINCT COALESCE(sources.root_path, '')) AS roots
                    FROM temp.attribution_batch
                    CROSS JOIN cc_message_sources AS sources USING(message_key)
                    GROUP BY sources.message_key) AS seen USING(message_key)
                JOIN cc_instance_roots AS roots ON roots.root_path = seen.root_path
                WHERE $instance = 1
                  AND seen.roots = 1
                  AND NOT EXISTS (SELECT 1 FROM cc_replayed_sources AS copies
                                  WHERE copies.message_key = batch.message_key)
                  AND roots.mapping_state = 'sole-principal'
                  AND roots.mapped_account IS NOT NULL
                  AND roots.mapped_since IS NOT NULL
                  AND lower(substr(messages.source_path, 1, length(roots.root_path) + 1))
                      = lower(roots.root_path || $separator)
                  AND messages.observed_at >= roots.mapped_since
                ORDER BY batch.message_key;

                DELETE FROM temp.attribution_candidate WHERE account IS NULL;

                INSERT INTO temp.attribution_decision (message_key, account, evidence, evidence_set, inputs)
                SELECT batch.message_key,
                       CASE WHEN COUNT(DISTINCT candidate.account) = 1 AND MIN(candidate.account) <> '~conflict'
                            THEN MIN(candidate.account) END,
                       CASE WHEN COUNT(candidate.account) = 0 THEN 'none'
                            WHEN COUNT(DISTINCT candidate.account) > 1 OR MIN(candidate.account) = '~conflict' THEN 'conflict'
                            WHEN SUM(candidate.evidence = 'session-owner') > 0 THEN 'session-owner'
                            WHEN SUM(candidate.evidence = 'session-owner-parent') > 0 THEN 'session-owner-parent'
                            WHEN SUM(candidate.evidence = 'desktop') > 0 THEN 'desktop'
                            ELSE 'instance-dir' END,
                       GROUP_CONCAT(DISTINCT candidate.evidence),
                       GROUP_CONCAT(DISTINCT candidate.input)
                FROM temp.attribution_batch AS batch
                LEFT JOIN temp.attribution_candidate AS candidate USING(message_key)
                GROUP BY batch.message_key;

                INSERT INTO cc_attribution_decisions (
                    message_key, account, evidence, evidence_set, inputs, rules, decided_at)
                SELECT decision.message_key, decision.account, decision.evidence,
                       decision.evidence_set, decision.inputs, $rules, $now
                FROM temp.attribution_decision AS decision
                LEFT JOIN cc_message_attribution AS current USING(message_key)
                LEFT JOIN cc_attribution_decisions AS logged ON logged.decision_id = current.decision_id
                WHERE current.message_key IS NULL
                   OR current.account IS NOT decision.account
                   OR current.evidence IS NOT decision.evidence
                   OR current.evidence_set IS NOT decision.evidence_set
                   -- A full rescan can enqueue unaffected older rows too.
                   -- Retain the actual decision time when evidence, inputs
                   -- and the instance-directory option are all unchanged.
                   OR current.rules NOT IN ($rules, $v1, $v2)
                   OR logged.inputs IS NOT decision.inputs;

                INSERT INTO cc_message_attribution (
                    message_key, account, evidence, evidence_set, decision_id, rules, updated_at)
                SELECT decision.message_key, decision.account, decision.evidence, decision.evidence_set,
                       latest.decision_id, latest.rules, latest.decided_at
                FROM temp.attribution_decision AS decision
                JOIN cc_attribution_decisions AS latest ON latest.decision_id = (
                    SELECT MAX(logged.decision_id) FROM cc_attribution_decisions AS logged
                    WHERE logged.message_key = decision.message_key)
                WHERE true
                ON CONFLICT(message_key) DO UPDATE SET
                    account = excluded.account,
                    evidence = excluded.evidence,
                    evidence_set = excluded.evidence_set,
                    decision_id = excluded.decision_id,
                    rules = excluded.rules,
                    updated_at = excluded.updated_at;

                DELETE FROM cc_attribution_dirty
                WHERE message_key IN (SELECT message_key FROM temp.attribution_batch);
                """;
            AddParameter(candidates, "$hashLength", ClaudeCodeTranscriptParser.OwnerHashLength);
            AddParameter(candidates, "$instance", options.InstanceDirectory ? 1 : 0);
            AddParameter(candidates, "$separator", Path.DirectorySeparatorChar.ToString());
            AddParameter(candidates, "$rules", options.Signature);
            AddParameter(candidates, "$v1", options.ForVersion("1"));
            AddParameter(candidates, "$v2", options.ForVersion("2"));
            AddParameter(candidates, "$now", Format(now));
            await candidates.ExecuteNonQueryAsync(cancellationToken);
        }
        await ExecuteAsync(connection, transaction, cleanup, cancellationToken);

        long remaining;
        await using (var count = connection.CreateCommand())
        {
            count.Transaction = transaction;
            count.CommandText = "SELECT COUNT(*) FROM cc_attribution_dirty;";
            remaining = Convert.ToInt64(await count.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        }

        var changed = !Equals(prior, await watermark.ExecuteScalarAsync(cancellationToken));
        return (new(processed, remaining, modeChanged), changed);
    }

    /// <summary>
    /// A T3 instance directory maps to an account only while every identity
    /// seen for it agrees: its .claude.json and backups, and every
    /// session-owner record of its transcripts. The mapping starts when the
    /// directory was first used (firstStartTime), else at its first owner
    /// record, so copies of older sessions placed there never qualify.
    /// </summary>
    private static async Task RefreshInstanceMappingsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var rows = new List<(string Root, string? Identity, int Principals, string? FirstStart,
            string? Mapped, string? Since, string? State, string? LastOwner, string? Owner)>();
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText =
                """
                SELECT roots.root_path, roots.identity_account, roots.identity_principals, roots.first_start_at,
                       roots.mapped_account, roots.mapped_since, roots.mapping_state,
                       (SELECT MAX(segments.owner_account) FROM cc_owner_segments AS segments
                        WHERE segments.root_path = roots.root_path),
                       (SELECT MIN(segments.owner_account) FROM cc_owner_segments AS segments
                        WHERE segments.root_path = roots.root_path)
                FROM cc_instance_roots AS roots;
                """;
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add((
                    reader.GetString(0),
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.IsDBNull(2) ? 0 : reader.GetInt32(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7),
                    reader.IsDBNull(8) ? null : reader.GetString(8)));
            }
        }

        // The index answers for the first and the last owner and for one owner's earliest start; to count the owners it
        // had to go through every segment of the directory after every round.
        async Task<string?> OwnerSinceAsync(string root, string? owner)
        {
            if (owner is null) return null;
            await using var earliest = connection.CreateCommand();
            earliest.Transaction = transaction;
            earliest.CommandText = "SELECT MIN(starts_at) FROM cc_owner_segments WHERE root_path = $root AND owner_account = $owner;";
            AddParameter(earliest, "$root", root);
            AddParameter(earliest, "$owner", owner);
            return await earliest.ExecuteScalarAsync(cancellationToken) as string;
        }

        foreach (var row in rows)
        {
            var principals = new HashSet<string>(StringComparer.Ordinal);
            if (row.Identity is not null)
            {
                principals.Add(row.Identity);
            }

            if (row.Owner is not null)
            {
                principals.Add(row.Owner);
            }

            string state;
            string? account = null;
            string? since = null;
            if (row.Principals > 1 || row.Owner != row.LastOwner || principals.Count > 1)
            {
                state = "multiple-principals";
            }
            else if (principals.Count == 0)
            {
                state = "no-identity";
            }
            else
            {
                since = row.FirstStart ?? await OwnerSinceAsync(row.Root, row.Owner);
                state = since is null ? "no-start-time" : "sole-principal";
                account = since is null ? null : principals.Single();
            }

            if (string.Equals(state, row.State, StringComparison.Ordinal)
                && string.Equals(account, row.Mapped, StringComparison.Ordinal)
                && string.Equals(since, row.Since, StringComparison.Ordinal))
            {
                continue;
            }

            await using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText =
                """
                UPDATE cc_instance_roots SET mapped_account = $account, mapped_since = $since,
                    mapping_state = $state, mapping_checked_at = $now
                WHERE root_path = $root;
                INSERT OR IGNORE INTO cc_attribution_dirty (message_key)
                SELECT message_key FROM cc_message_sources WHERE root_path = $root;
                """;
            AddParameter(update, "$account", account);
            AddParameter(update, "$since", since);
            AddParameter(update, "$state", state);
            AddParameter(update, "$now", Format(now));
            AddParameter(update, "$root", row.Root);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private sealed class RootStatsBuilder
    {
        public long Files { get; set; }
        public long Messages { get; set; }
        public long Shared { get; set; }
        public long Owners { get; set; }
        public long OwnerAccounts { get; set; }
    }

    internal async Task<IReadOnlyList<ClaudeRootStoreStats>> GetRootStatsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await ReadRootStatsAsync(connection, null, cancellationToken);
    }

    internal static async Task<(IReadOnlyList<ClaudeRootStoreStats>, IReadOnlyList<ClaudeInstanceMapping>)>
        ReadRootsPassAsync(ClaudeScanPasses passes, CancellationToken token)
    {
        var (value, _) = await passes.Roots.RunAsync(_ => true,
            async (connection, transaction) =>
            {
                passes.Shared = await SharedMessages.ReadAsync(connection, transaction, passes.Shared, token);
                return (await ReadRootStatsAsync(connection, transaction, token, passes.Shared.ByRoot),
                    await ReadInstanceMappingsAsync(connection, transaction, token));
            }, token);
        return value;
    }

    /// <summary>
    /// How many responses of each directory are also in another one. To count them takes a look at every stored source.
    /// The numbers stay what they are until a new source stands beside one of the same response in another directory:
    /// a source that goes or turns into another one replaces the epoch of <see cref="ClaudePageGuards"/>, and its directory
    /// is only ever entered where there was none. With such a source nothing is kept.
    /// </summary>
    /// <param name="Mark">Schema version and epoch; null when these numbers must not be used again.</param>
    internal sealed record SharedMessages(string? Mark, long LastRow, string? LastKey, IReadOnlyDictionary<string, long> ByRoot)
    {
        public static async Task<SharedMessages> ReadAsync(SqliteConnection connection, SqliteTransaction? transaction,
            SharedMessages? known, CancellationToken token)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            var epoch = await ClaudePageGuards.ReadAsync(command, token);
            command.CommandText = """
                SELECT (SELECT schema_version FROM pragma_schema_version),
                       EXISTS (SELECT 1 FROM cc_message_sources WHERE root_path IS NULL),
                       (SELECT message_key || ' ' || source_path FROM cc_message_sources WHERE rowid = $known),
                       (SELECT MAX(rowid) FROM cc_message_sources),
                       (SELECT message_key || ' ' || source_path FROM cc_message_sources ORDER BY rowid DESC LIMIT 1);
                """;
            command.Parameters.AddWithValue("$known", known?.LastRow ?? 0);
            string? mark, seen, lastKey;
            long last;
            await using (var reader = await command.ExecuteReaderAsync(token))
            {
                await reader.ReadAsync(token);
                mark = epoch is null || reader.GetBoolean(1) ? null : $"{reader.GetInt64(0)} {epoch}";
                seen = reader.IsDBNull(2) ? null : reader.GetString(2);
                last = reader.IsDBNull(3) ? 0 : reader.GetInt64(3);
                lastKey = reader.IsDBNull(4) ? null : reader.GetString(4);
            }

            if (mark is not null && known?.Mark == mark && known.LastKey is not null && seen == known.LastKey)
            {
                command.CommandText = """
                    SELECT EXISTS (SELECT 1 FROM cc_message_sources AS added CROSS JOIN cc_message_sources AS other USING (message_key)
                                   WHERE added.rowid > $known AND other.root_path <> added.root_path);
                    """;
                if (await command.ExecuteScalarAsync(token) is 0L) return known with { LastRow = last, LastKey = lastKey };
            }

            var counts = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            command.Parameters.Clear();
            command.CommandText = """
                SELECT sources.root_path, COUNT(DISTINCT sources.message_key)
                FROM cc_message_sources AS sources
                WHERE sources.message_key IN (
                    SELECT message_key FROM cc_message_sources
                    GROUP BY message_key HAVING COUNT(DISTINCT COALESCE(root_path, '')) > 1)
                GROUP BY sources.root_path;
                """;
            await using (var reader = await command.ExecuteReaderAsync(token))
                while (await reader.ReadAsync(token))
                    counts[reader.IsDBNull(0) ? string.Empty : reader.GetString(0)] = reader.GetInt64(1);
            return new(mark, last, lastKey, counts);
        }
    }

    private static async Task<IReadOnlyList<ClaudeRootStoreStats>> ReadRootStatsAsync(
        SqliteConnection connection, SqliteTransaction? transaction, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, long>? shared = null)
    {
        var stats = new Dictionary<string, RootStatsBuilder>(StringComparer.OrdinalIgnoreCase);
        RootStatsBuilder For(string root)
        {
            if (!stats.TryGetValue(root, out var builder))
            {
                builder = new RootStatsBuilder();
                stats[root] = builder;
            }

            return builder;
        }

        async Task ReadAsync(string sql, Action<RootStatsBuilder, SqliteDataReader> apply)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                apply(For(reader.IsDBNull(0) ? string.Empty : reader.GetString(0)), reader);
            }
        }

        await ReadAsync(
            "SELECT root_path, COUNT(*) FROM cc_files GROUP BY root_path;",
            (builder, reader) => builder.Files = reader.GetInt64(1));
        await ReadAsync(
            "SELECT root_path, COUNT(DISTINCT message_key) FROM cc_message_sources GROUP BY root_path;",
            (builder, reader) => builder.Messages = reader.GetInt64(1));
        shared ??= (await SharedMessages.ReadAsync(connection, transaction, null, cancellationToken)).ByRoot;
        foreach (var (root, count) in shared) For(root).Shared = count;
        await ReadAsync(
            "SELECT root_path, COUNT(*), COUNT(DISTINCT owner_account) FROM cc_owner_segments GROUP BY root_path;",
            (builder, reader) =>
            {
                builder.Owners = reader.GetInt64(1);
                builder.OwnerAccounts = reader.GetInt64(2);
            });
        return stats
            .Select(pair => new ClaudeRootStoreStats(
                pair.Key,
                pair.Value.Files,
                pair.Value.Messages,
                pair.Value.Shared,
                pair.Value.Owners,
                pair.Value.OwnerAccounts))
            .ToArray();
    }

    internal async Task<IReadOnlyList<ClaudeInstanceMapping>> GetInstanceMappingsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await ReadInstanceMappingsAsync(connection, null, cancellationToken);
    }

    private static async Task<IReadOnlyList<ClaudeInstanceMapping>> ReadInstanceMappingsAsync(
        SqliteConnection connection, SqliteTransaction? transaction, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            SELECT root_path, mapped_account, mapped_since, COALESCE(mapping_state, 'not-evaluated'),
                   identity_account, identity_org_type, identity_principals, identity_issue
            FROM cc_instance_roots ORDER BY root_path;
            """;
        var result = new List<ClaudeInstanceMapping>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new ClaudeInstanceMapping(
                reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : ParseTime(reader.GetString(2)),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? 0 : reader.GetInt32(6),
                reader.IsDBNull(7) ? null : reader.GetString(7)));
        }

        return result;
    }

    /// <summary>Totals by evidence kind over every stored response ("pending" = not yet evaluated).</summary>
    internal async Task<IReadOnlyList<ClaudeAttributionBreakdownRow>> GetAttributionBreakdownAsync(
        bool byRoot,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = byRoot
            ? $"""
              SELECT seen.root_path, COALESCE(attribution.evidence, 'pending'),
                     COALESCE(attribution.account, 'unassigned'), COUNT(*),
                     COALESCE(SUM(messages.input_tokens + messages.output_tokens + messages.cache_write_5m_tokens
                         + messages.cache_write_1h_tokens + messages.cache_read_tokens), 0),
                     COALESCE(SUM(messages.cost_usd), 0)
              FROM (SELECT DISTINCT message_key, root_path FROM cc_message_sources) AS seen
              JOIN cc_messages AS messages USING(message_key)
              LEFT JOIN cc_message_attribution AS attribution USING(message_key)
              WHERE {DeepSeekUsage.ClaudeOnly("messages.model")}
              GROUP BY 1, 2, 3
              ORDER BY 1, 2, 3;
              """
            : $"""
              SELECT NULL, COALESCE(attribution.evidence, 'pending'),
                     COALESCE(attribution.account, 'unassigned'), COUNT(*),
                     COALESCE(SUM(messages.input_tokens + messages.output_tokens + messages.cache_write_5m_tokens
                         + messages.cache_write_1h_tokens + messages.cache_read_tokens), 0),
                     COALESCE(SUM(messages.cost_usd), 0)
              FROM cc_messages AS messages
              LEFT JOIN cc_message_attribution AS attribution USING(message_key)
              WHERE {DeepSeekUsage.ClaudeOnly("messages.model")}
              GROUP BY 2, 3
              ORDER BY 2, 3;
              """;
        var result = new List<ClaudeAttributionBreakdownRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new ClaudeAttributionBreakdownRow(
                reader.IsDBNull(0) ? null : reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt64(3),
                reader.GetInt64(4),
                (decimal)reader.GetDouble(5)));
        }

        return result;
    }

    internal async Task<long> GetAttributionPendingAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM cc_attribution_dirty;";
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    /// <summary>Recent responses with their evidence and every place they were seen, for spot checks.</summary>
    internal async Task<IReadOnlyList<ClaudeAttributionRecordRow>> GetAttributionRecordsAsync(
        string? evidence,
        string? accountKey,
        int limit,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = new List<(string Key, DateTimeOffset At, string Model, long Tokens, decimal? Cost,
            string? Account, string Evidence, string? Set)>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText =
                $"""
                SELECT messages.message_key, messages.observed_at, messages.model,
                       messages.input_tokens + messages.output_tokens + messages.cache_write_5m_tokens
                           + messages.cache_write_1h_tokens + messages.cache_read_tokens,
                       messages.cost_usd, attribution.account, COALESCE(attribution.evidence, 'pending'),
                       attribution.evidence_set
                FROM cc_messages AS messages
                LEFT JOIN cc_message_attribution AS attribution USING(message_key)
                WHERE {DeepSeekUsage.ClaudeOnly("messages.model")}
                  AND ($evidence IS NULL OR COALESCE(attribution.evidence, 'pending') = $evidence)
                  AND ($account IS NULL OR COALESCE(attribution.account, 'unassigned') = $account)
                ORDER BY messages.observed_at DESC
                LIMIT $limit;
                """;
            AddParameter(command, "$evidence", evidence);
            AddParameter(command, "$account", AccountFilter(accountKey));
            AddParameter(command, "$limit", Math.Clamp(limit, 1, 500));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add((
                    reader.GetString(0),
                    ParseTime(reader.GetString(1)),
                    reader.GetString(2),
                    reader.GetInt64(3),
                    reader.IsDBNull(4) ? null : (decimal)reader.GetDouble(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7)));
            }
        }

        var result = new List<ClaudeAttributionRecordRow>(rows.Count);
        foreach (var row in rows)
        {
            var sources = new List<ClaudeAttributionSourceRow>();
            await using var command = connection.CreateCommand();
            command.CommandText =
                """
                SELECT source_path, root_path, is_subagent, owner_account, owner_seq,
                       owner_rejected OR EXISTS (SELECT 1 FROM cc_replayed_sources AS copies
                           WHERE copies.message_key = cc_message_sources.message_key
                             AND copies.source_path = cc_message_sources.source_path),
                       owner_conflict, origin
                FROM cc_message_sources WHERE message_key = $key ORDER BY first_seen_at, source_path;
                """;
            AddParameter(command, "$key", row.Key);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                sources.Add(new ClaudeAttributionSourceRow(
                    reader.GetString(0),
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.GetInt64(2) != 0,
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.GetInt32(4),
                    reader.GetInt64(5) != 0,
                    reader.GetInt64(6) != 0,
                    reader.GetString(7)));
            }

            result.Add(new ClaudeAttributionRecordRow(
                row.Key, row.At, row.Model, row.Tokens, row.Cost, row.Account, row.Evidence, row.Set, sources));
        }

        return result;
    }

    /// <summary>Sessions whose every session-owner record names one account (truncated hash).</summary>
    internal async Task<IReadOnlyDictionary<string, string>> GetSessionOwnersAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT session_id, MIN(owner_account) FROM cc_owner_segments
            WHERE session_id IS NOT NULL
            GROUP BY session_id HAVING COUNT(DISTINCT owner_account) = 1;
            """;
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result[reader.GetString(0)] = reader.GetString(1);
        }

        return result;
    }

    /// <summary>Full Desktop account keys already stored with Desktop evidence.</summary>
    internal async Task<IReadOnlyList<string>> GetDesktopAccountKeysAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT DISTINCT lower(account_key) FROM cc_desktop_message_accounts;";
        var result = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }

    private static async Task ExecuteAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
