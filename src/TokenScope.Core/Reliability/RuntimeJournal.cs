using System.Globalization;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Storage;

namespace TokenScope.Core.Reliability;

/// <summary>
/// One quota poll attempt as decided by the quota collector. The journal keeps
/// these for seven days so every gap in the official quota timeline can be
/// explained (not sampled by schedule, collection failed, or service down).
/// </summary>
public sealed record QuotaPollAttemptRecord(
    DateTimeOffset AttemptedAt,
    DateTimeOffset FinishedAt,
    string Reason,
    bool PageDemanded,
    bool CodexProcessActive,
    bool HasNewActivity,
    bool Succeeded,
    string? FailureCode,
    int Windows,
    TimeSpan NextDelay,
    string CadenceKind);

public sealed record ServiceRunRecord(
    string RunId,
    DateTimeOffset StartedAt,
    DateTimeOffset LastHeartbeatAt,
    DateTimeOffset? StoppedAt,
    string? StopReason,
    int ProcessId,
    string? AppVersion,
    string? LaunchContext);

public sealed record ServiceRunGapRecord(
    string RunId,
    DateTimeOffset GapStart,
    DateTimeOffset GapEnd,
    string Reason);

/// <summary>
/// A gap in the official quota timeline and the recorded reason for it.
/// State is one of <c>not_sampled</c>, <c>collection_failed</c>,
/// <c>service_not_running</c> or <c>before_journal</c>.
/// </summary>
public sealed record QuotaSamplingGap(
    DateTimeOffset Start,
    DateTimeOffset End,
    string State,
    string Reason,
    string Detail,
    int Attempts,
    int FailedAttempts,
    IReadOnlyList<string> FailureCodes);

public sealed record QuotaSamplingCadence(
    int ActiveSeconds,
    int ProcessIdleSeconds,
    int NoProcessSeconds);

public sealed record QuotaSamplingCoverage(
    DateTimeOffset GeneratedAt,
    DateTimeOffset From,
    DateTimeOffset To,
    DateTimeOffset? JournalStartedAt,
    int AttemptRetentionDays,
    QuotaSamplingCadence Cadence,
    int Attempts,
    int SuccessfulAttempts,
    int FailedAttempts,
    IReadOnlyList<ServiceRunRecord> ServiceRuns,
    IReadOnlyList<QuotaSamplingGap> Gaps,
    IReadOnlyList<QuotaPollAttemptRecord> RecentAttempts)
{
    public string ContractId => "tokenscope.quota-sampling-coverage.v1";
}

/// <summary>
/// Small, separate SQLite journal for runtime facts that are not usage
/// evidence: service runs (start, heartbeat, stop, suspension gaps) and quota
/// poll attempts. It never touches the token or quota ledgers, so its
/// retention pruning cannot affect accounting.
/// </summary>
public sealed class RuntimeJournal
{
    public const int AttemptRetentionDays = 7;
    public const int ServiceRunRetentionDays = 90;
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SuspensionThreshold = TimeSpan.FromSeconds(180);
    private static readonly TimeSpan AlivenessGrace = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan GapThreshold = TimeSpan.FromSeconds(150);
    private static readonly TimeSpan UnexplainedGrace = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan InitialScheduleAllowance = TimeSpan.FromMinutes(2);
    public const int GapSummaryRetentionDays = 30;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _schemaGate = new(1, 1);
    private readonly TimeProvider _timeProvider;
    private bool _schemaReady;
    private long _lastPruneTicks;

    public RuntimeJournal(string databasePath, TimeProvider? timeProvider = null)
    {
        var fullPath = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        DatabasePath = fullPath;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            Pooling = true,
            DefaultTimeout = 5
        }.ToString();
    }

    public string DatabasePath { get; }

    public string? CurrentRunId { get; private set; }

    public async Task StartRunAsync(
        string runId,
        int processId,
        string? appVersion,
        string? launchContext,
        CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT OR REPLACE INTO service_runs (
                run_id, started_at, last_heartbeat_at, stopped_at, stop_reason,
                process_id, app_version, launch_context)
            VALUES ($run_id, $now, $now, NULL, NULL, $pid, $version, $context);
            """;
        command.Parameters.AddWithValue("$run_id", runId);
        command.Parameters.AddWithValue("$now", Format(now));
        command.Parameters.AddWithValue("$pid", processId);
        command.Parameters.AddWithValue("$version", (object?)appVersion ?? DBNull.Value);
        command.Parameters.AddWithValue("$context", (object?)launchContext ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
        CurrentRunId = runId;
        await PruneAsync(connection, now, force: true, cancellationToken);
    }

    /// <summary>
    /// Records liveness. A heartbeat that arrives much later than scheduled
    /// (sleep, hibernation, a stalled process) is stored as an explicit gap,
    /// so the coverage view never claims the service was sampling then.
    /// </summary>
    public async Task HeartbeatAsync(CancellationToken cancellationToken = default)
    {
        var runId = CurrentRunId;
        if (runId is null)
        {
            return;
        }

        var now = _timeProvider.GetUtcNow();
        await using var connection = await OpenAsync(cancellationToken);
        DateTimeOffset? previous = null;
        await using (var read = connection.CreateCommand())
        {
            read.CommandText = "SELECT last_heartbeat_at FROM service_runs WHERE run_id = $run_id;";
            read.Parameters.AddWithValue("$run_id", runId);
            if (await read.ExecuteScalarAsync(cancellationToken) is string text)
            {
                previous = Parse(text);
            }
        }

        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        if (previous is { } last && now - last > SuspensionThreshold)
        {
            await using var gap = connection.CreateCommand();
            gap.Transaction = transaction;
            gap.CommandText =
                """
                INSERT OR IGNORE INTO service_run_gaps (run_id, gap_start, gap_end, reason)
                VALUES ($run_id, $start, $end, 'heartbeat_missed');
                """;
            gap.Parameters.AddWithValue("$run_id", runId);
            gap.Parameters.AddWithValue("$start", Format(last));
            gap.Parameters.AddWithValue("$end", Format(now));
            await gap.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = "UPDATE service_runs SET last_heartbeat_at = $now WHERE run_id = $run_id;";
            update.Parameters.AddWithValue("$run_id", runId);
            update.Parameters.AddWithValue("$now", Format(now));
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        await PruneAsync(connection, now, force: false, cancellationToken);
    }

    public async Task StopRunAsync(string reason, CancellationToken cancellationToken = default)
    {
        var runId = CurrentRunId;
        if (runId is null)
        {
            return;
        }

        var now = _timeProvider.GetUtcNow();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE service_runs
            SET last_heartbeat_at = $now, stopped_at = $now, stop_reason = $reason
            WHERE run_id = $run_id;
            """;
        command.Parameters.AddWithValue("$run_id", runId);
        command.Parameters.AddWithValue("$now", Format(now));
        command.Parameters.AddWithValue("$reason", reason);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task RecordQuotaAttemptAsync(
        QuotaPollAttemptRecord attempt,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO quota_poll_attempts (
                attempted_at, finished_at, run_id, reason, page_demanded,
                codex_process_active, new_activity, succeeded, failure_code,
                windows, next_delay_seconds, cadence_kind)
            VALUES (
                $attempted_at, $finished_at, $run_id, $reason, $page_demanded,
                $process_active, $new_activity, $succeeded, $failure_code,
                $windows, $next_delay, $cadence);
            """;
        command.Parameters.AddWithValue("$attempted_at", Format(attempt.AttemptedAt));
        command.Parameters.AddWithValue("$finished_at", Format(attempt.FinishedAt));
        command.Parameters.AddWithValue("$run_id", (object?)CurrentRunId ?? DBNull.Value);
        command.Parameters.AddWithValue("$reason", attempt.Reason);
        command.Parameters.AddWithValue("$page_demanded", attempt.PageDemanded ? 1 : 0);
        command.Parameters.AddWithValue("$process_active", attempt.CodexProcessActive ? 1 : 0);
        command.Parameters.AddWithValue("$new_activity", attempt.HasNewActivity ? 1 : 0);
        command.Parameters.AddWithValue("$succeeded", attempt.Succeeded ? 1 : 0);
        command.Parameters.AddWithValue("$failure_code", (object?)attempt.FailureCode ?? DBNull.Value);
        command.Parameters.AddWithValue("$windows", attempt.Windows);
        command.Parameters.AddWithValue(
            "$next_delay",
            (long)Math.Round(Math.Max(0, attempt.NextDelay.TotalSeconds)));
        command.Parameters.AddWithValue("$cadence", attempt.CadenceKind);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await PruneAsync(connection, _timeProvider.GetUtcNow(), force: false, cancellationToken);
    }

    public async Task<IReadOnlyList<ServiceRunRecord>> GetRecentRunsAsync(
        int limit,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT run_id, started_at, last_heartbeat_at, stopped_at, stop_reason,
                   process_id, app_version, launch_context
            FROM service_runs
            ORDER BY started_at DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 200));
        return await ReadRunsAsync(command, cancellationToken);
    }

    public async Task<QuotaSamplingCoverage> GetQuotaSamplingCoverageAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        QuotaSamplingCadence cadence,
        CancellationToken cancellationToken = default,
        bool includeStoredSummaries = true)
    {
        if (to <= from)
        {
            throw new ArgumentException("The coverage window end must follow its start.");
        }

        var now = _timeProvider.GetUtcNow();
        await using var connection = await OpenAsync(cancellationToken);
        DateTimeOffset? journalStartedAt = null;
        await using (var first = connection.CreateCommand())
        {
            first.CommandText = "SELECT MIN(started_at) FROM service_runs;";
            if (await first.ExecuteScalarAsync(cancellationToken) is string text)
            {
                journalStartedAt = Parse(text);
            }
        }

        IReadOnlyList<ServiceRunRecord> runs;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText =
                """
                SELECT run_id, started_at, last_heartbeat_at, stopped_at, stop_reason,
                       process_id, app_version, launch_context
                FROM service_runs
                WHERE started_at < $to AND COALESCE(stopped_at, last_heartbeat_at) >= $from_padded
                ORDER BY started_at;
                """;
            command.Parameters.AddWithValue("$to", Format(to));
            command.Parameters.AddWithValue("$from_padded", Format(from - AlivenessGrace));
            runs = await ReadRunsAsync(command, cancellationToken);
        }

        var gaps = new List<ServiceRunGapRecord>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText =
                """
                SELECT run_id, gap_start, gap_end, reason
                FROM service_run_gaps
                WHERE gap_start < $to AND gap_end > $from
                ORDER BY gap_start;
                """;
            command.Parameters.AddWithValue("$to", Format(to));
            command.Parameters.AddWithValue("$from", Format(from));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                gaps.Add(new ServiceRunGapRecord(
                    reader.GetString(0),
                    Parse(reader.GetString(1)),
                    Parse(reader.GetString(2)),
                    reader.GetString(3)));
            }
        }

        var attempts = new List<QuotaPollAttemptRecord>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText =
                """
                SELECT attempted_at, finished_at, reason, page_demanded, codex_process_active,
                       new_activity, succeeded, failure_code, windows, next_delay_seconds,
                       cadence_kind
                FROM quota_poll_attempts
                WHERE attempted_at >= $from_padded AND attempted_at < $to
                ORDER BY attempted_at;
                """;
            command.Parameters.AddWithValue("$from_padded", Format(from - TimeSpan.FromDays(1)));
            command.Parameters.AddWithValue("$to", Format(to));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                attempts.Add(new QuotaPollAttemptRecord(
                    Parse(reader.GetString(0)),
                    Parse(reader.GetString(1)),
                    reader.GetString(2),
                    reader.GetInt64(3) != 0,
                    reader.GetInt64(4) != 0,
                    reader.GetInt64(5) != 0,
                    reader.GetInt64(6) != 0,
                    reader.IsDBNull(7) ? null : reader.GetString(7),
                    (int)reader.GetInt64(8),
                    TimeSpan.FromSeconds(reader.GetInt64(9)),
                    reader.GetString(10)));
            }
        }

        var alive = BuildAliveIntervals(runs, gaps, now);
        // Attempt detail is kept 7 days; older time uses the 30-day summaries.
        var detailFrom = now - TimeSpan.FromDays(AttemptRetentionDays);
        var computeFrom = includeStoredSummaries && from < detailFrom ? detailFrom : from;
        var computed = computeFrom < to
            ? ComputeGaps(computeFrom, to, now, journalStartedAt, alive, gaps, attempts).ToList()
            : new List<QuotaSamplingGap>();
        if (includeStoredSummaries && from < detailFrom)
        {
            computed.InsertRange(0, await ReadStoredGapSummariesAsync(connection, from, detailFrom, cancellationToken));
            var journalFrom = journalStartedAt ?? detailFrom;
            if (journalFrom > from)
            {
                computed.Insert(0, new QuotaSamplingGap(
                    from,
                    journalFrom < detailFrom ? journalFrom : detailFrom,
                    "before_journal",
                    "journal_not_recording",
                    "未查明：这段时间还没有采样日志，无法区分是服务未运行、无人观看还是采集失败。",
                    0,
                    0,
                    []));
            }
        }
        var inWindow = attempts.Where(item => item.AttemptedAt >= from).ToArray();
        return new QuotaSamplingCoverage(
            now,
            from,
            to,
            journalStartedAt,
            AttemptRetentionDays,
            cadence,
            inWindow.Length,
            inWindow.Count(static item => item.Succeeded),
            inWindow.Count(static item => !item.Succeeded),
            runs,
            computed,
            inWindow.TakeLast(20).ToArray());
    }

    /// <summary>
    /// Persists the gap view of the last two days as compact summaries kept
    /// for 30 days, after the 7-day attempt detail has expired.
    /// </summary>
    public async Task<int> SummarizeGapsAsync(
        QuotaSamplingCadence cadence,
        CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();
        var coverage = await GetQuotaSamplingCoverageAsync(
            now - TimeSpan.FromDays(2),
            now - TimeSpan.FromMinutes(10),
            cadence,
            cancellationToken,
            includeStoredSummaries: false);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        // A closed interval is often revisited for two days. Its computation
        // time changes only when the stored evidence changes. Retention uses gap_end.
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO quota_gap_summaries (
                gap_start, state, gap_end, reason, detail, attempts,
                failed_attempts, failure_codes, computed_at)
            VALUES ($start, $state, $end, $reason, $detail, $attempts, $failed, $codes, $now)
            ON CONFLICT(gap_start, state) DO UPDATE SET
                gap_end = excluded.gap_end, reason = excluded.reason, detail = excluded.detail,
                attempts = excluded.attempts, failed_attempts = excluded.failed_attempts,
                failure_codes = excluded.failure_codes, computed_at = excluded.computed_at
            WHERE (gap_end, reason, detail, attempts, failed_attempts, failure_codes)
               IS NOT (excluded.gap_end, excluded.reason, excluded.detail, excluded.attempts,
                       excluded.failed_attempts, excluded.failure_codes);
            """;
        var start = command.Parameters.Add("$start", SqliteType.Text);
        var state = command.Parameters.Add("$state", SqliteType.Text);
        var end = command.Parameters.Add("$end", SqliteType.Text);
        var reason = command.Parameters.Add("$reason", SqliteType.Text);
        var detail = command.Parameters.Add("$detail", SqliteType.Text);
        var attempts = command.Parameters.Add("$attempts", SqliteType.Integer);
        var failed = command.Parameters.Add("$failed", SqliteType.Integer);
        var codes = command.Parameters.Add("$codes", SqliteType.Text);
        command.Parameters.AddWithValue("$now", Format(now));
        var written = 0;
        foreach (var gap in coverage.Gaps.Where(static gap => gap.State != "before_journal"))
        {
            start.Value = Format(gap.Start);
            state.Value = gap.State;
            end.Value = Format(gap.End);
            reason.Value = gap.Reason;
            detail.Value = gap.Detail;
            attempts.Value = gap.Attempts;
            failed.Value = gap.FailedAttempts;
            codes.Value = string.Join(",", gap.FailureCodes);
            written += await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return written;
    }

    private static async Task<IReadOnlyList<QuotaSamplingGap>> ReadStoredGapSummariesAsync(
        SqliteConnection connection,
        DateTimeOffset from,
        DateTimeOffset before,
        CancellationToken cancellationToken)
    {
        var gaps = new List<QuotaSamplingGap>();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT gap_start, gap_end, state, reason, detail, attempts, failed_attempts, failure_codes
            FROM quota_gap_summaries
            WHERE gap_end > $from AND gap_start < $before
            ORDER BY gap_start;
            """;
        command.Parameters.AddWithValue("$from", Format(from));
        command.Parameters.AddWithValue("$before", Format(before));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            gaps.Add(new QuotaSamplingGap(
                Parse(reader.GetString(0)),
                Parse(reader.GetString(1)),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                (int)reader.GetInt64(5),
                (int)reader.GetInt64(6),
                reader.GetString(7).Split(',', StringSplitOptions.RemoveEmptyEntries)));
        }

        return gaps;
    }

    private static List<(DateTimeOffset Start, DateTimeOffset End)> BuildAliveIntervals(
        IReadOnlyList<ServiceRunRecord> runs,
        IReadOnlyList<ServiceRunGapRecord> gaps,
        DateTimeOffset now)
    {
        var intervals = new List<(DateTimeOffset Start, DateTimeOffset End)>();
        foreach (var run in runs)
        {
            var end = run.StoppedAt
                      ?? (now - run.LastHeartbeatAt <= AlivenessGrace
                          ? now
                          : run.LastHeartbeatAt);
            if (end <= run.StartedAt)
            {
                continue;
            }

            var pieces = new List<(DateTimeOffset Start, DateTimeOffset End)> { (run.StartedAt, end) };
            foreach (var gap in gaps.Where(item => item.RunId == run.RunId))
            {
                var next = new List<(DateTimeOffset Start, DateTimeOffset End)>();
                foreach (var piece in pieces)
                {
                    if (gap.GapEnd <= piece.Start || gap.GapStart >= piece.End)
                    {
                        next.Add(piece);
                        continue;
                    }

                    if (gap.GapStart > piece.Start)
                    {
                        next.Add((piece.Start, gap.GapStart));
                    }

                    if (gap.GapEnd < piece.End)
                    {
                        next.Add((gap.GapEnd, piece.End));
                    }
                }

                pieces = next;
            }

            intervals.AddRange(pieces);
        }

        intervals.Sort(static (left, right) => left.Start.CompareTo(right.Start));
        var merged = new List<(DateTimeOffset Start, DateTimeOffset End)>();
        foreach (var interval in intervals)
        {
            if (merged.Count > 0 && interval.Start <= merged[^1].End)
            {
                var last = merged[^1];
                merged[^1] = (last.Start, interval.End > last.End ? interval.End : last.End);
            }
            else
            {
                merged.Add(interval);
            }
        }

        return merged;
    }

    internal static IReadOnlyList<QuotaSamplingGap> ComputeGaps(
        DateTimeOffset from,
        DateTimeOffset to,
        DateTimeOffset now,
        DateTimeOffset? journalStartedAt,
        IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> alive,
        IReadOnlyList<ServiceRunGapRecord> suspensionGaps,
        IReadOnlyList<QuotaPollAttemptRecord> attempts)
    {
        var end = to < now ? to : now;
        var result = new List<QuotaSamplingGap>();
        if (end <= from)
        {
            return result;
        }

        // 1. Time before the journal existed cannot be explained.
        var cursor = from;
        if (journalStartedAt is null || journalStartedAt.Value >= end)
        {
            result.Add(new QuotaSamplingGap(
                from,
                end,
                "before_journal",
                "journal_not_recording",
                "未查明：这段时间还没有采样日志，无法区分是服务未运行、无人观看还是采集失败。",
                0,
                0,
                []));
            return result;
        }

        if (journalStartedAt.Value > from)
        {
            result.Add(new QuotaSamplingGap(
                from,
                journalStartedAt.Value,
                "before_journal",
                "journal_not_recording",
                "未查明：这段时间还没有采样日志，无法区分是服务未运行、无人观看还是采集失败。",
                0,
                0,
                []));
            cursor = journalStartedAt.Value;
        }

        // 2. Service not running (no run, or a recorded suspension inside a run).
        var running = new List<(DateTimeOffset Start, DateTimeOffset End)>();
        foreach (var interval in alive)
        {
            var start = interval.Start > cursor ? interval.Start : cursor;
            var stop = interval.End < end ? interval.End : end;
            if (stop > start)
            {
                running.Add((start, stop));
            }
        }

        var downCursor = cursor;
        foreach (var interval in running)
        {
            if (interval.Start - downCursor > TimeSpan.FromSeconds(1))
            {
                var suspended = suspensionGaps.Any(
                    gap => gap.GapStart < interval.Start && gap.GapEnd > downCursor);
                result.Add(new QuotaSamplingGap(
                    downCursor,
                    interval.Start,
                    "service_not_running",
                    suspended ? "service_suspended" : "service_stopped",
                    suspended
                        ? "TokenScope 进程在这段时间没有运行心跳（系统睡眠、休眠或进程卡住），没有额度读数。"
                        : "TokenScope 服务在这段时间没有运行，没有额度读数。",
                    0,
                    0,
                    []));
            }

            downCursor = interval.End > downCursor ? interval.End : downCursor;
        }

        if (end - downCursor > AlivenessGrace)
        {
            result.Add(new QuotaSamplingGap(
                downCursor,
                end,
                "service_not_running",
                "service_stopped",
                "TokenScope 服务在这段时间没有运行，没有额度读数。",
                0,
                0,
                []));
        }

        // 3. Inside running time: intervals between successful samples.
        foreach (var interval in running)
        {
            // A running interval starts at a service start or a resume; the
            // schedule restarts there, so no earlier cadence is carried over.
            var anchor = interval.Start;
            var inside = attempts
                .Where(item => item.AttemptedAt >= interval.Start && item.AttemptedAt <= interval.End)
                .ToArray();
            var successes = inside.Where(static item => item.Succeeded).ToList();
            var boundaries = successes.Select(static item => (DateTimeOffset?)item.AttemptedAt).ToList();
            boundaries.Add(null);
            QuotaPollAttemptRecord? previousSuccess = null;
            foreach (var boundary in boundaries)
            {
                var segmentEnd = boundary ?? interval.End;
                if (segmentEnd - anchor > GapThreshold)
                {
                    var within = inside
                        .Where(item => item.AttemptedAt > anchor && item.AttemptedAt < segmentEnd && !item.Succeeded)
                        .ToArray();
                    if (within.Length > 0)
                    {
                        var codes = within
                            .Select(static item => item.FailureCode ?? "unknown")
                            .Distinct(StringComparer.Ordinal)
                            .ToArray();
                        result.Add(new QuotaSamplingGap(
                            anchor,
                            segmentEnd,
                            "collection_failed",
                            codes[0],
                            $"服务在运行，但 {within.Length} 次额度读取失败（{string.Join("、", codes)}），这段时间没有成功的读数。",
                            within.Length,
                            within.Length,
                            codes));
                    }
                    else
                    {
                        var cadence = previousSuccess?.CadenceKind ?? "service_started";
                        var expected = previousSuccess?.NextDelay ?? InitialScheduleAllowance;
                        if (segmentEnd - anchor > expected + UnexplainedGrace)
                        {
                            // Running, no failure, yet no attempt when one was
                            // due: the journal cannot say why. Say so.
                            result.Add(new QuotaSamplingGap(
                                anchor,
                                segmentEnd,
                                "unexplained",
                                "no_attempt_recorded",
                                $"未查明：服务在运行，按计划约 {Math.Round(expected.TotalMinutes, 1):0.#} 分钟内应再次采样，但日志里没有任何尝试记录。",
                                0,
                                0,
                                []));
                        }
                        else
                        {
                            result.Add(new QuotaSamplingGap(
                                anchor,
                                segmentEnd,
                                "not_sampled",
                                cadence,
                                DescribeNotSampled(cadence, previousSuccess),
                                0,
                                0,
                                []));
                        }
                    }
                }

                if (boundary is { } success)
                {
                    anchor = success;
                    previousSuccess = successes.Last(item => item.AttemptedAt == success);
                }
            }
        }

        result.Sort(static (left, right) => left.Start.CompareTo(right.Start));
        return result;
    }

    private static string DescribeNotSampled(string cadence, QuotaPollAttemptRecord? previous)
    {
        var minutes = previous is null
            ? (double?)null
            : Math.Round(previous.NextDelay.TotalMinutes, 1);
        var schedule = minutes is null ? string.Empty : $"（按计划约每 {minutes:0.#} 分钟一次）";
        return cadence switch
        {
            "no_process" => $"没有 Codex 进程，也没有页面在看，按低频节奏采样{schedule}；两次读数之间没有采样。",
            "process_idle" => $"Codex 进程在但没有新活动，按空闲节奏采样{schedule}；两次读数之间没有采样。",
            "active" => $"有 Codex 活动或页面在看，按 1 分钟节奏采样{schedule}；读数间隔超过预期。",
            "failure_backoff" or "environment_probe" =>
                $"上一次读取失败后按退避节奏重试{schedule}；两次读数之间没有采样。",
            _ => $"服务刚启动或尚未到首次采样时间{schedule}。"
        };
    }

    private async Task PruneAsync(
        SqliteConnection connection,
        DateTimeOffset now,
        bool force,
        CancellationToken cancellationToken)
    {
        var last = Interlocked.Read(ref _lastPruneTicks);
        if (!force && last != 0 && now.UtcTicks - last < TimeSpan.FromHours(1).Ticks)
        {
            return;
        }

        Interlocked.Exchange(ref _lastPruneTicks, now.UtcTicks);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            DELETE FROM quota_poll_attempts WHERE attempted_at < $attempt_cutoff;
            DELETE FROM quota_gap_summaries WHERE gap_end < $summary_cutoff;
            DELETE FROM service_run_gaps WHERE gap_end < $run_cutoff;
            DELETE FROM service_runs
            WHERE COALESCE(stopped_at, last_heartbeat_at) < $run_cutoff;
            """;
        command.Parameters.AddWithValue("$attempt_cutoff", Format(now - TimeSpan.FromDays(AttemptRetentionDays)));
        command.Parameters.AddWithValue("$run_cutoff", Format(now - TimeSpan.FromDays(ServiceRunRetentionDays)));
        command.Parameters.AddWithValue("$summary_cutoff", Format(now - TimeSpan.FromDays(GapSummaryRetentionDays)));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await SqliteSession.ConfigureAsync(connection, cancellationToken);
        await using (var settings = connection.CreateCommand())
        {
            // The journal explains gaps in the ledgers, it is none itself. A
            // power cut may take its last entries; the file stays intact.
            settings.CommandText = "PRAGMA busy_timeout = 5000; PRAGMA synchronous = NORMAL;";
            await settings.ExecuteNonQueryAsync(cancellationToken);
        }
        if (!_schemaReady)
        {
            await _schemaGate.WaitAsync(cancellationToken);
            try
            {
                if (!_schemaReady)
                {
                    await using var command = connection.CreateCommand();
                    command.CommandText =
                        """
                        PRAGMA journal_mode = WAL;
                        CREATE TABLE IF NOT EXISTS service_runs (
                            run_id TEXT PRIMARY KEY,
                            started_at TEXT NOT NULL,
                            last_heartbeat_at TEXT NOT NULL,
                            stopped_at TEXT,
                            stop_reason TEXT,
                            process_id INTEGER NOT NULL,
                            app_version TEXT,
                            launch_context TEXT
                        );
                        CREATE INDEX IF NOT EXISTS ix_service_runs_started
                            ON service_runs(started_at);
                        CREATE TABLE IF NOT EXISTS service_run_gaps (
                            run_id TEXT NOT NULL,
                            gap_start TEXT NOT NULL,
                            gap_end TEXT NOT NULL,
                            reason TEXT NOT NULL,
                            PRIMARY KEY (run_id, gap_start)
                        );
                        CREATE TABLE IF NOT EXISTS quota_poll_attempts (
                            attempted_at TEXT NOT NULL,
                            finished_at TEXT NOT NULL,
                            run_id TEXT,
                            reason TEXT NOT NULL,
                            page_demanded INTEGER NOT NULL,
                            codex_process_active INTEGER NOT NULL,
                            new_activity INTEGER NOT NULL,
                            succeeded INTEGER NOT NULL,
                            failure_code TEXT,
                            windows INTEGER NOT NULL,
                            next_delay_seconds INTEGER NOT NULL,
                            cadence_kind TEXT NOT NULL
                        );
                        CREATE INDEX IF NOT EXISTS ix_quota_poll_attempts_time
                            ON quota_poll_attempts(attempted_at);
                        CREATE TABLE IF NOT EXISTS quota_gap_summaries (
                            gap_start TEXT NOT NULL,
                            state TEXT NOT NULL,
                            gap_end TEXT NOT NULL,
                            reason TEXT NOT NULL,
                            detail TEXT NOT NULL,
                            attempts INTEGER NOT NULL,
                            failed_attempts INTEGER NOT NULL,
                            failure_codes TEXT NOT NULL,
                            computed_at TEXT NOT NULL,
                            PRIMARY KEY (gap_start, state)
                        );
                        """;
                    await command.ExecuteNonQueryAsync(cancellationToken);
                    _schemaReady = true;
                }
            }
            finally
            {
                _schemaGate.Release();
            }
        }

        return connection;
    }

    private static async Task<IReadOnlyList<ServiceRunRecord>> ReadRunsAsync(
        SqliteCommand command,
        CancellationToken cancellationToken)
    {
        var runs = new List<ServiceRunRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            runs.Add(new ServiceRunRecord(
                reader.GetString(0),
                Parse(reader.GetString(1)),
                Parse(reader.GetString(2)),
                reader.IsDBNull(3) ? null : Parse(reader.GetString(3)),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                (int)reader.GetInt64(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7)));
        }

        return runs;
    }

    private static string Format(DateTimeOffset value) =>
        value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset Parse(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
}
