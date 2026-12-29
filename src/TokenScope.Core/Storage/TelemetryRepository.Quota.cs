using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    // A rollout can move from sessions to archived_sessions or a decoded
    // replay directory. EventKeyFactory includes the path, so event_key alone
    // cannot identify a reading in the legacy quota projection. Its timestamps
    // are UTC round-trip strings; range bounds preserve the session/time index.
    // Prefix is either the incoming parameter marker or a trusted SQL alias.
    private static string SameRolloutQuotaReadingSql(string prefix) =>
        $"""
        prior.quality_epoch = {prefix}quality_epoch
        AND prior.provider = {prefix}provider
        AND prior.session_id = {prefix}session_id
        AND prior.observed_at BETWEEN (substr({prefix}observed_at, 1, 23) || '0000Z')
                                  AND (substr({prefix}observed_at, 1, 23) || '9999Z')
        AND prior.source = {prefix}source
        AND prior.window_name = {prefix}window_name
        AND prior.window_minutes IS {prefix}window_minutes
        AND prior.resets_at IS {prefix}resets_at
        AND prior.used_percent = {prefix}used_percent
        AND prior.plan_type IS {prefix}plan_type
        """;

    // Filter admitted rows, not the audit ledger. A rejected copy must never
    // suppress an accepted one. Preserve series boundaries and account scopes.
    internal static string BuildQuotaSeriesRowsSql() =>
        $"""
        SELECT current_reading.* FROM admitted_quota_samples_v12 AS current_reading
        WHERE current_reading.provider <> 'codex'
           OR current_reading.source <> '{QuotaSources.CodexLocalJsonl}'
           OR NULLIF(TRIM(current_reading.session_id), '') IS NULL
           OR NOT EXISTS (
               SELECT 1 FROM admitted_quota_samples_v12 AS prior
               WHERE {SameRolloutQuotaReadingSql("current_reading.")}
                 AND prior.event_key <> current_reading.event_key
                 AND prior.account_scope_hash IS current_reading.account_scope_hash
                 AND prior.series_key IS current_reading.series_key
                 AND (prior.break_before, COALESCE(prior.fetched_at, prior.observed_at), prior.event_key)
                   > (current_reading.break_before,
                      COALESCE(current_reading.fetched_at, current_reading.observed_at),
                      current_reading.event_key))
        """;

    public async Task<IReadOnlyList<QuotaWindowStatus>> GetQuotaWindowsAsync(
        string provider = "codex",
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await ReadQuotaWindowStatusesAsync(
            connection,
            provider,
            DateTimeOffset.UtcNow,
            cancellationToken);
    }

    private static async Task<IReadOnlyList<QuotaWindowStatus>> ReadQuotaWindowStatusesAsync(
        SqliteConnection connection,
        string provider,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        bool lastOwners = false)
    {
        // Keep the admitted sample and its revocable observation evidence on
        // the same WAL snapshot, including during a collector handoff.
        await using var transaction = connection.BeginTransaction(deferred: true);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // Each window and each of its sources is one seek to the next name in the index. DISTINCT walked through every reading.
        command.CommandText =
            """
            WITH RECURSIVE windows(name) AS (
                SELECT MIN(window_name)
                FROM quota_samples
                    INDEXED BY ix_quota_samples_window_source_time
                WHERE quality_epoch = $quality_epoch
                  AND provider = $provider

                UNION ALL

                SELECT (
                    SELECT MIN(later.window_name)
                    FROM quota_samples AS later
                        INDEXED BY ix_quota_samples_window_source_time
                    WHERE later.quality_epoch = $quality_epoch
                      AND later.provider = $provider
                      AND later.window_name > windows.name
                )
                FROM windows
                WHERE windows.name IS NOT NULL
            ),
            sources(window_name, source) AS (
                SELECT windows.name, (
                    SELECT MIN(samples.source)
                    FROM quota_samples AS samples
                        INDEXED BY ix_quota_samples_window_source_time
                    WHERE samples.quality_epoch = $quality_epoch
                      AND samples.provider = $provider
                      AND samples.window_name = windows.name
                )
                FROM windows
                WHERE windows.name IS NOT NULL

                UNION ALL

                SELECT sources.window_name, (
                    SELECT MIN(later.source)
                    FROM quota_samples AS later
                        INDEXED BY ix_quota_samples_window_source_time
                    WHERE later.quality_epoch = $quality_epoch
                      AND later.provider = $provider
                      AND later.window_name = sources.window_name
                      AND later.source > sources.source
                )
                FROM sources
                WHERE sources.source IS NOT NULL
            ),
            source_windows AS (
                SELECT window_name, source
                FROM sources
                WHERE source IS NOT NULL
            ),
            candidate_keys(event_key) AS (
                SELECT (
                    SELECT samples.event_key
                    FROM quota_samples AS samples
                        INDEXED BY ix_quota_samples_window_source_time
                    INNER JOIN quota_sample_admissions AS admissions
                        ON admissions.event_key = samples.event_key
                       AND admissions.admission_state = 'accepted'
                    WHERE samples.provider = $provider
                      AND samples.quality_epoch = $quality_epoch
                      AND samples.window_name = source_windows.window_name
                      AND samples.source = source_windows.source
                      AND samples.fetched_at IS NOT NULL
                    ORDER BY
                        samples.fetched_at DESC,
                        samples.observed_at DESC,
                        samples.event_key DESC
                    LIMIT 1
                )
                FROM source_windows

                UNION ALL

                SELECT (
                    SELECT samples.event_key
                    FROM quota_samples AS samples
                        INDEXED BY ix_quota_samples_window_source_time
                    INNER JOIN quota_sample_admissions AS admissions
                        ON admissions.event_key = samples.event_key
                       AND admissions.admission_state = 'accepted'
                    WHERE samples.provider = $provider
                      AND samples.quality_epoch = $quality_epoch
                      AND samples.window_name = source_windows.window_name
                      AND samples.source = source_windows.source
                      AND samples.fetched_at IS NULL
                    ORDER BY
                        samples.observed_at DESC,
                        samples.event_key DESC
                    LIMIT 1
                )
                FROM source_windows
            ),
            ranked AS (
                SELECT
                    samples.window_name,
                    samples.used_percent,
                    samples.window_minutes,
                    samples.resets_at,
                    samples.plan_type,
                    samples.provenance,
                    samples.observed_at,
                    samples.source,
                    samples.session_id,
                    samples.event_key,
                    samples.material_fingerprint,
                    samples.account_scope_hash,
                    COALESCE(samples.fetched_at, samples.observed_at)
                        AS effective_fetched_at,
                    ROW_NUMBER() OVER (
                        PARTITION BY
                            samples.window_name COLLATE NOCASE,
                            COALESCE(
                                NULLIF(TRIM(samples.source), ''),
                                'codex_jsonl')
                                COLLATE NOCASE
                        ORDER BY
                            COALESCE(
                                samples.fetched_at,
                                samples.observed_at) DESC,
                            samples.observed_at DESC,
                            samples.event_key DESC
                    ) AS source_rank
                FROM candidate_keys
                INNER JOIN admitted_quota_samples_v12 AS samples
                    ON samples.event_key = candidate_keys.event_key
                WHERE candidate_keys.event_key IS NOT NULL
            )
            SELECT
                window_name,
                used_percent,
                window_minutes,
                resets_at,
                plan_type,
                provenance,
                observed_at,
                source,
                effective_fetched_at,
                session_id,
                event_key,
                material_fingerprint,
                account_scope_hash
            FROM ranked
            WHERE source_rank = 1
            ORDER BY
                effective_fetched_at DESC,
                observed_at DESC,
                window_name COLLATE NOCASE,
                source COLLATE NOCASE;
            """;
        AddParameter(command, "$provider", provider);
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);

        var candidates = new List<QuotaSampleCandidate>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var windowName = reader.GetString(0);
            var usedPercent = reader.GetDouble(1);
            if (string.IsNullOrWhiteSpace(windowName)
                || double.IsNaN(usedPercent)
                || double.IsInfinity(usedPercent)
                || usedPercent < 0
                || !TryReadTimestamp(reader, 6, out var observedAt)
                || !TryReadTimestamp(reader, 8, out var fetchedAt))
            {
                continue;
            }

            DateTimeOffset? resetsAt = null;
            if (!reader.IsDBNull(3)
                && DateTimeOffset.TryParse(reader.GetString(3), out var parsedReset))
            {
                resetsAt = parsedReset;
            }

            var provenance = ProvenanceGrade.StaleOrUnknown;
            if (!reader.IsDBNull(5))
            {
                Enum.TryParse(reader.GetString(5), out provenance);
            }

            var source = reader.IsDBNull(7) || string.IsNullOrWhiteSpace(reader.GetString(7))
                ? QuotaSources.CodexLocalJsonl
                : reader.GetString(7);
            candidates.Add(
                new QuotaSampleCandidate(
                    windowName,
                    usedPercent,
                    reader.IsDBNull(2) ? null : reader.GetInt32(2),
                    resetsAt,
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    provenance,
                    observedAt,
                    fetchedAt,
                    source,
                    reader.IsDBNull(9) ? null : reader.GetString(9),
                    reader.GetString(10),
                    reader.IsDBNull(11) ? null : reader.GetString(11),
                    reader.IsDBNull(12) ? null : reader.GetString(12)));
        }
        await reader.DisposeAsync();

        // Codex stores a reading every few seconds while it works. One stored since
        // the caller took its time is the newest there is, not one from the future.
        var clock = DateTimeOffset.UtcNow;
        foreach (var item in candidates)
            if (item.FetchedAt > now && item.FetchedAt <= clock) now = item.FetchedAt;

        if (provider == "codex" && candidates.Count != 0)
            await ResolveLiveQuotaIdentitiesAsync(command, candidates, now, lastOwners, cancellationToken);
        var waiting = provider == "codex" && candidates.Count != 0
            ? await ReadWaitingQuotaAsync(command, candidates, cancellationToken)
            : [];

        return candidates
            .GroupBy(static item => item.WindowName, StringComparer.OrdinalIgnoreCase)
            .Select(group => SelectQuotaWindow(group, now, waiting.GetValueOrDefault(group.Key), lastOwners))
            .OrderBy(static item => WindowOrder(item.WindowName))
            .ThenBy(static item => item.WindowName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    // The newest official reading of each window, where a reset has still to be confirmed for it.
    private static async Task<Dictionary<string, QuotaWaitingReading>> ReadWaitingQuotaAsync(
        SqliteCommand command,
        IEnumerable<QuotaSampleCandidate> candidates,
        CancellationToken cancellationToken)
    {
        var waiting = new Dictionary<string, QuotaWaitingReading>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in candidates.Where(static item => item.Source == QuotaSources.CodexAppServerV2)
                     .Select(static item => item.WindowName).Distinct(StringComparer.Ordinal))
        {
            command.Parameters.Clear();
            command.CommandText =
                """
                SELECT newest.observed_at, newest.used_percent, newest.resets_at
                FROM (
                    SELECT event_key, observed_at, used_percent, resets_at
                    FROM quota_samples INDEXED BY ix_quota_samples_window_source_time
                    WHERE quality_epoch = $quality_epoch AND provider = 'codex'
                      AND window_name = $window_name AND source = $source AND fetched_at IS NOT NULL
                    ORDER BY fetched_at DESC, observed_at DESC
                    LIMIT 1
                ) AS newest
                INNER JOIN quota_sample_admissions AS admissions ON admissions.event_key = newest.event_key
                WHERE admissions.admission_state = 'pending'
                  AND admissions.reason_code IN ('awaiting_reset_confirmation', 'awaiting_previous_candidate');
                """;
            AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
            AddParameter(command, "$window_name", name);
            AddParameter(command, "$source", QuotaSources.CodexAppServerV2);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken) && TryReadTimestamp(reader, 0, out var at))
                waiting[name] = new(at, Math.Min(100, reader.GetDouble(1)), TryReadTimestamp(reader, 2, out var reset) ? reset : null);
        }
        return waiting;
    }

    private static QuotaWindowStatus SelectQuotaWindow(
        IEnumerable<QuotaSampleCandidate> windowCandidates,
        DateTimeOffset now,
        QuotaWaitingReading? waiting,
        bool lastOwners)
    {
        // An old window is judged as at the last moment that it was current: nothing has been read since.
        var judgedAt = lastOwners && windowCandidates.Max(static item => item.FetchedAt + FreshFor(item)) is var last && last < now
            ? last : now;
        var latestBySource = windowCandidates
            .GroupBy(static item => item.Source, StringComparer.OrdinalIgnoreCase)
            .Select(
                static group => group
                    .OrderByDescending(static item => item.FetchedAt)
                    .ThenByDescending(static item => item.ObservedAt)
                    .First())
            .Select(item => new EvaluatedQuotaCandidate(item, IsStale(item, judgedAt)))
            .ToArray();
        var selected = latestBySource
                           .Where(static item => !item.IsStale)
                           .OrderByDescending(static item => item.Sample.FetchedAt)
                           .ThenByDescending(static item => SourcePriority(item.Sample.Source))
                           .FirstOrDefault()
                       ?? latestBySource
                           .OrderByDescending(static item => item.Sample.FetchedAt)
                           .ThenByDescending(static item => SourcePriority(item.Sample.Source))
                           .First();
        var freshAlternatives = latestBySource
            .Where(item =>
                !item.IsStale
                && !string.Equals(
                    item.Sample.Source,
                    selected.Sample.Source,
                    StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var hasConflict = !selected.IsStale && (selected.Sample.AccountConflict
            || freshAlternatives.Any(alternative =>
                QuotaValuesConflict(selected.Sample, alternative.Sample)
                || selected.Sample.AccountKey is { } key
                   && alternative.Sample.AccountKey is { } other && key != other));

        // Either source can have the newest anonymous receipt. Keep a
        // verified reading from the other source separate, never transfer
        // its time or account to that newest receipt.
        var lead = selected.Sample;
        var peer = !hasConflict && !selected.IsStale && lead.AccountKey is null &&
            lead.Source is QuotaSources.CodexAppServerV2 or QuotaSources.CodexLocalJsonl
            ? (lastOwners ? latestBySource.Where(a => a.Sample.Source != lead.Source && !IsStale(a.Sample, lead.FetchedAt))
                : freshAlternatives).Select(a => a.Sample).FirstOrDefault(a =>
                a.Source is (QuotaSources.CodexLocalJsonl or QuotaSources.CodexAppServerV2) &&
                a.AccountKey is not null && !a.AccountConflict &&
                a.ObservedAt <= lead.ObservedAt && a.WindowMinutes == lead.WindowMinutes &&
                a.PlanType == lead.PlanType && a.ResetsAt == lead.ResetsAt && a.UsedPercent == lead.UsedPercent)
            : null;
        // Something newer has been read, so this is no longer the present reading, however recent it is.
        // A rollout may have shown the reset before the polls did: then the page has what the waiting poll says.
        if (waiting?.ObservedAt <= lead.ObservedAt
            || (waiting?.ResetsAt - lead.ResetsAt)?.Duration() <= TimeSpan.FromSeconds(120)
               && Math.Abs(waiting!.UsedPercent - lead.Used) <= 1) waiting = null;
        var stale = IsStale(lead, now) || waiting is not null;
        return new QuotaWindowStatus(
            selected.Sample.WindowName,
            selected.Sample.Used,
            selected.Sample.WindowMinutes,
            selected.Sample.ResetsAt,
            selected.Sample.PlanType,
            selected.Sample.Source,
            selected.Sample.ObservedAt,
            selected.Sample.FetchedAt,
            stale,
            stale,
            hasConflict,
            stale
                ? ProvenanceGrade.StaleOrUnknown
                : selected.Sample.Provenance)
        {
            Waiting = waiting,
            AccountKey = hasConflict ? null : selected.Sample.AccountKey,
            VerifiedPeer = peer?.AccountKey is { } key ? (key, peer.ObservedAt) : null
        };
    }

    private static bool IsStale(QuotaSampleCandidate candidate, DateTimeOffset now)
    {
        return now - candidate.FetchedAt > FreshFor(candidate)
               || candidate.ResetsAt is not null && candidate.ResetsAt <= now;
    }

    private static TimeSpan FreshFor(QuotaSampleCandidate candidate) =>
        TimeSpan.FromMinutes(Math.Min(15, Math.Max(2, (candidate.WindowMinutes ?? 150) / 10.0)));

    private static bool QuotaValuesConflict(
        QuotaSampleCandidate left,
        QuotaSampleCandidate right)
    {
        if (left.ObservedAt > right.ObservedAt ? BeganAfter(left, right) : BeganAfter(right, left))
        {
            return false;
        }

        if (Math.Abs(left.Used - right.Used) > 1 && !GrewTo(left, right))
        {
            return true;
        }

        if (left.WindowMinutes is not null
            && right.WindowMinutes is not null
            && left.WindowMinutes != right.WindowMinutes)
        {
            return true;
        }

        if (left.ResetsAt is not null
            && right.ResetsAt is not null
            && Math.Abs((left.ResetsAt.Value - right.ResetsAt.Value).TotalSeconds) > 120)
        {
            return true;
        }

        return left.PlanType is not null
               && right.PlanType is not null
               && !string.Equals(
                   left.PlanType,
                   right.PlanType,
                   StringComparison.OrdinalIgnoreCase);
    }

    // An early reset starts the window again between two readings, with a new end or with the one it had. The
    // reading from before it no longer speaks for the present and contradicts nothing. Without this both sources
    // had to report again first. Usage only grows until the end, and a source that lags never halves it.
    private static bool BeganAfter(QuotaSampleCandidate newer, QuotaSampleCandidate older)
    {
        var tolerance = TimeSpan.FromSeconds(120);
        return newer.WindowMinutes is { } minutes && older.WindowMinutes == minutes
            && newer.ResetsAt is { } end && older.ResetsAt is { } before
            && ((end - before).Duration() <= tolerance
                ? newer.Used < older.Used - 1 && newer.Used <= older.Used / 2
                : end > before && end - TimeSpan.FromMinutes(minutes) >= older.ObservedAt - tolerance);
    }

    // The two sources seldom report at the same moment, and what is used in between raises the later one. That is no
    // contradiction while it is the one shown and both name the same round. Whose they are is compared on its own.
    private static bool GrewTo(QuotaSampleCandidate shown, QuotaSampleCandidate other) =>
        shown.ObservedAt > other.ObservedAt && shown.Used > other.Used
        && shown.WindowMinutes is { } minutes && other.WindowMinutes == minutes
        && (shown.ResetsAt - other.ResetsAt)?.Duration() <= TimeSpan.FromSeconds(120);

    private static int SourcePriority(string source)
    {
        return string.Equals(
            source,
            QuotaSources.CodexAppServerV2,
            StringComparison.OrdinalIgnoreCase)
            ? 1
            : 0;
    }

    private static int WindowOrder(string windowName)
    {
        return windowName.ToLowerInvariant() switch
        {
            "primary" => 0,
            "secondary" => 1,
            _ => 2
        };
    }

    private static bool TryReadTimestamp(
        SqliteDataReader reader,
        int index,
        out DateTimeOffset timestamp)
    {
        timestamp = default;
        return !reader.IsDBNull(index)
               && DateTimeOffset.TryParse(reader.GetString(index), out timestamp);
    }

    private sealed record QuotaSampleCandidate(
        string WindowName,
        double UsedPercent,
        int? WindowMinutes,
        DateTimeOffset? ResetsAt,
        string? PlanType,
        ProvenanceGrade Provenance,
        DateTimeOffset ObservedAt,
        DateTimeOffset FetchedAt,
        string Source,
        string? SessionId,
        string EventKey,
        string? MaterialFingerprint,
        string? AdmissionScope)
    {
        public string? AccountKey { get; init; }
        public bool AccountConflict { get; init; }

        /// <summary>A limit that is overdrawn is used up. By how much stays in the ledger, where the account of a reading is found by its raw number.</summary>
        public double Used => Math.Min(100, UsedPercent);
    }

    private sealed record EvaluatedQuotaCandidate(
        QuotaSampleCandidate Sample,
        bool IsStale);
}
