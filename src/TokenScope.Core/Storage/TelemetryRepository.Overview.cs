using Microsoft.Data.Sqlite;
using TokenScope.Core.Accounting;
using TokenScope.Core.Analytics;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    // Checkpoints and quota-only commits dirty the full dashboard, not its
    // immutable usage rows. Advance after commit, including late model evidence.
    private long _overviewUsageRevision;
    internal long OverviewUsageRevision => Interlocked.Read(ref _overviewUsageRevision);

    // Each revision identifies one session a commit can affect, or null if
    // the previous ledger cannot safely be patched. A commit that affects
    // several sessions takes a revision for each. Losing old hints only costs
    // a full read. No log is persisted and readers never consume other
    // readers' changes.
    private readonly string?[] _overviewSessions = new string?[256];
    private const int MostNamedSessions = 32;
    // The sessions of commits under way, entered before anybody can see such
    // a commit and taken out after its revision. A reader that has pinned its
    // SQLite snapshot finds every commit in it either here or announced, so it
    // never applies part of a transaction that has displaced a row in a
    // different session. It need not read everything to be sure of that: a
    // page that is opened again starts a commit itself and reads meanwhile.
    private readonly List<IReadOnlyCollection<string>> _overviewCommits = [];
    private Task CommitOverviewAsync(System.Data.Common.DbTransaction transaction,
        bool changed, CancellationToken token, string? session = null) =>
        CommitOverviewAsync(transaction, changed, token, session is null ? Array.Empty<string>() : new[] { session });

    // No session at all means that nobody knows whose rows have changed.
    private async Task CommitOverviewAsync(System.Data.Common.DbTransaction transaction,
        bool changed, CancellationToken token, IReadOnlyCollection<string> sessions)
    {
        if (!changed)
        {
            await transaction.CommitAsync(token);
            return;
        }
        if (sessions.Count > MostNamedSessions) sessions = [];
        lock (_overviewSessions) _overviewCommits.Add(sessions);
        try
        {
            await transaction.CommitAsync(token);
            lock (_overviewSessions)
            {
                var next = _overviewUsageRevision;
                if (sessions.Count == 0) _overviewSessions[++next % _overviewSessions.Length] = null;
                else foreach (var session in sessions) _overviewSessions[++next % _overviewSessions.Length] = session;
                Interlocked.Exchange(ref _overviewUsageRevision, next);
            }
        }
        finally { lock (_overviewSessions) _overviewCommits.Remove(sessions); }
    }

    internal HashSet<string>? ChangedOverviewSessions(long previous, long current)
    {
        if (previous >= current) return null;
        lock (_overviewSessions) return AnnouncedSessions(previous, current);
    }

    // What a snapshot of the database that is pinned already can have in it that the ledger of this revision
    // has not: what has been announced since, and what is being committed. Null when nobody knows whose it is.
    private HashSet<string>? OverviewSessionsSince(long revision)
    {
        lock (_overviewSessions)
        {
            if (AnnouncedSessions(revision, _overviewUsageRevision) is not { } result) return null;
            foreach (var commit in _overviewCommits)
            {
                if (commit.Count == 0 || !commit.All(IsPlainSession)) return null;
                result.UnionWith(commit);
            }
            return result;
        }
    }

    // Null as well when these revisions have been overwritten by later ones. Only with the lock.
    private HashSet<string>? AnnouncedSessions(long previous, long current)
    {
        if (_overviewUsageRevision - previous > _overviewSessions.Length) return null;
        var result = new HashSet<string>(StringComparer.Ordinal);
        for (long n = previous + 1; n <= current; n++)
        {
            var id = _overviewSessions[n % _overviewSessions.Length];
            if (id is null || !IsPlainSession(id)) return null;
            result.Add(id);
        }
        return result;
    }

    private static bool IsPlainSession(string id) => !string.IsNullOrWhiteSpace(id) && id == id.Trim().ToLowerInvariant();

    // Two views are read at the same time, and the one that looked at the clock first may come second. Models are
    // shown for 48 hours; they are kept this much longer, so that the second one finds all it has to show.
    internal static readonly TimeSpan OverviewClockMargin = TimeSpan.FromSeconds(30);

    internal async Task<Domain.QuotaWindowStatus?> ReadOverviewLeadAsync(DateTimeOffset at, CancellationToken token)
        => (await ReadOverviewQuotaAsync(at, token, lastOwners: true)).Lead;

    /// <param name="lastOwners">Also tells whose a reading is that has become old since. Nothing else says so for it.</param>
    internal async Task<Domain.QuotaAssessment> ReadOverviewQuotaAsync(DateTimeOffset at, CancellationToken token,
        bool lastOwners = false)
    {
        await using var db = await OpenAsync(token);
        var windows = await ReadQuotaWindowStatusesAsync(db, "codex", at, token, lastOwners);
        return Domain.QuotaAssessmentPolicy.Assess(windows, null, null, Domain.ProvenanceGrade.StaleOrUnknown, at);
    }

    internal Task<OverviewLedger> ReadOverviewCodexForCacheAsync(DateTimeOffset at, CancellationToken token) =>
        ReadOverviewCodexAsync(at, token, at.AddDays(1));

    // Same two eligibility gates as UsageSummary, without its machine-local calendar.
    // The turn lookup is positive evidence only; token_samples has no turn identity.
    internal async Task<OverviewLedger> ReadOverviewCodexAsync(DateTimeOffset at, CancellationToken token,
        DateTimeOffset? through = null, OverviewLedger? prior = null, HashSet<string>? changed = null,
        long? expectedUsage = null)
    {
        await using var db = await OpenAsync(token);
        await using var tx = db.BeginTransaction(deferred: true);
        if (changed is { Count: > 0 })
        {
            // BEGIN DEFERRED has not read a page yet. Establish the view
            // while we can still fall back without reading any usage twice.
            bool same = prior?.End is { } end && await ReadLedgerEndAsync(db, tx, end.Row, token) == end;
            changed = same && expectedUsage is { } chosen && OverviewSessionsSince(chosen) is { } later ? [.. changed, .. later] : null;
        }
        // Attribute the actual query only after pinning the read snapshot.
        // Calls outside the dashboard cache are not cache misses.
        async Task<OverviewLedger> ReadAsync()
        {
            var ledger = await ReadOverviewCodexRowsAsync(db, tx, at, through ?? at, token, prior, changed);
            var last = await ReadLedgerEndAsync(db, tx, null, token);
            await tx.CommitAsync(token);
            return ledger with { End = last };
        }
        if (!expectedUsage.HasValue || CollectorMetrics is not { } metrics) return await ReadAsync();
        var local = prior?.CanReplaceSessions == true && changed is { Count: > 0 };
        return await metrics.MeasureAsync(local ? "overview.usage.codex.sessions" : "overview.usage.codex.read", ReadAsync);
    }

    /// <summary>
    /// Whether this is still the ledger that ended there. The revision only counts what this application
    /// stores. That somebody put a copy back shows in the file alone.
    /// </summary>
    internal async Task<bool> StillHasAsync(OverviewLedgerEnd end, CancellationToken token)
    {
        await using var db = await OpenAsync(token);
        return await ReadLedgerEndAsync(db, null, end.Row, token) == end;
    }

    // The last sample there is, or what stands in the place of an earlier last one.
    private static async Task<OverviewLedgerEnd> ReadLedgerEndAsync(SqliteConnection db, SqliteTransaction? tx, long? row,
        CancellationToken token)
    {
        await using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            SELECT (SELECT schema_version FROM pragma_schema_version), last.id,
                   (SELECT event_key FROM token_samples WHERE rowid = last.id)
            FROM (SELECT COALESCE($row, (SELECT MAX(rowid) FROM token_samples), 0) AS id) AS last;
            """;
        command.Parameters.AddWithValue("$row", (object?)row ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync(token);
        await reader.ReadAsync(token);
        return new(reader.GetInt64(0), reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    // The extra cache day only widens the read horizon. The 48-hour model
    // cutoff belongs to the actual observation clock, including its first day.
    internal static async Task<OverviewLedger> ReadOverviewCodexRowsAsync(SqliteConnection db,
        SqliteTransaction tx, DateTimeOffset at, DateTimeOffset through, CancellationToken token,
        OverviewLedger? prior = null, HashSet<string>? changed = null)
    {
        var refreshSessions = prior?.CanReplaceSessions == true && changed is { Count: > 0 };
        var sessionParameter = refreshSessions ? "$session" : null;
        var detail = at.AddHours(-48) - OverviewClockMargin;
        await using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = $"""
            SELECT observed_at, CASE WHEN observed_at >= $detail THEN model END,
                   delta_input_tokens, delta_output_tokens, session_id, 0, turn_id
            FROM ({BuildCodexUsageRowsSql(windowEndParameter: "$to", sessionIdExpression: sessionParameter, includeTurnId: true)})
            UNION ALL
            SELECT s.observed_at, NULL, s.delta_total_tokens, 0, s.session_id, 1, NULL
            FROM token_samples AS s
            WHERE s.provider = 'codex' AND s.quality_epoch = $quality_epoch
              AND s.observed_at < $to AND {BuildLegacyUnknownTokenEligibilitySql("s")}
              {(refreshSessions ? "AND s.session_id = $session" : "")};
            """;
        AddParameter(command, "$to", through.UtcDateTime.ToString("O"));
        AddParameter(command, "$detail", detail.UtcDateTime.ToString("O"));
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(command, "$legacy_unknown", TokenAccountingContract.LegacyUnknownAuditProvenance);
        var rows = new Dictionary<string, List<OverviewNativeRow>>(StringComparer.Ordinal);
        var turns = new Dictionary<string, Dictionary<string, OverviewAnchor>>(StringComparer.Ordinal);
        bool canonical = true;
        var text = new SqliteReadText();
        void Anchor(string? session, string rawTurn, DateTimeOffset time, decimal amount)
        {
            var turn = rawTurn.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(session) || turn.Length == 0) return;
            if (!turns.TryGetValue(session, out var of)) turns.Add(session, of = new(StringComparer.Ordinal));
            var previous = of.GetValueOrDefault(turn);
            of[turn] = new(previous is not null && previous.At > time ? previous.At : time, (previous?.Tokens ?? 0) + amount);
        }
        async Task ReadRowsAsync()
        {
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                if (reader.IsDBNull(2) || reader.IsDBNull(3)) continue;
                var model = reader.IsDBNull(1) ? null : text.Read(reader, 1);
                var time = SqliteReadText.Timestamp(reader, 0);
                var amount = (decimal)reader.GetInt64(2) + reader.GetInt64(3);
                var rawSession = reader.IsDBNull(4) ? null : text.Read(reader, 4);
                var session = rawSession?.Trim().ToLowerInvariant();
                if (session != rawSession || string.IsNullOrEmpty(session)) canonical = false;
                if (!rows.TryGetValue(session ?? "", out var of)) rows.Add(session ?? "", of = []);
                of.Add(new(time, string.IsNullOrWhiteSpace(model) || model == "unknown" ? null : model,
                    amount, session, Estimated: reader.GetBoolean(5)));
                if (!reader.IsDBNull(6)) Anchor(session, reader.GetString(6), time, amount);
            }
        }

        if (refreshSessions)
        {
            // Re-evaluate the *whole* affected session, including late
            // responses, old checkpoints, counter gaps and turn anchors.
            var id = command.Parameters.Add("$session", SqliteType.Text);
            foreach (var session in changed!)
            {
                rows.TryAdd(session, []);
                id.Value = session;
                await ReadRowsAsync();
            }
        }
        else
        {
            await ReadRowsAsync();
        }

#if !CODEX_RESPONSE_LEDGER_V2
        // In generation 1 usage is cumulative-only. Native turn proof still
        // comes from the response ledger independently of those samples.
        command.CommandText = $"""
            SELECT session_id, turn_id, observed_at, input_tokens, output_tokens
            FROM ({BuildCodexResponseUsageSql()})
            WHERE observed_at < $to AND NULLIF(trim(turn_id),'') IS NOT NULL;
            """;
        await using (var reader = await command.ExecuteReaderAsync(token))
        {
            while (await reader.ReadAsync(token))
            {
                Anchor(text.Read(reader, 0).Trim().ToLowerInvariant(), reader.GetString(1), SqliteReadText.Timestamp(reader, 2),
                    (decimal)reader.GetInt64(3) + reader.GetInt64(4));
            }
        }
#endif
        var usage = (refreshSessions ? prior!.Usage : OverviewUsage.None(detail)).Replace(rows, turns, detail);
        return new(usage) { CanReplaceSessions = canonical && ActiveCodexUsageLedgerGeneration == 2 };
    }
}
