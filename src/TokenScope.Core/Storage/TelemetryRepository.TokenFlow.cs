using Microsoft.Data.Sqlite;
using TokenScope.Core.Accounting;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    public const int MaximumTokenFlowPoints = 500;
    public const int MaximumTokenFlowHours = 24 * 90;
    internal const long ShortObservationGapSeconds = 15 * 60;

    public async Task<TokenFlowSeriesSnapshot> GetTokenFlowSeriesAsync(
        int hours = 24,
        int bucketMinutes = 5,
        bool includeEmptyBuckets = true,
        CancellationToken cancellationToken = default)
    {
        return await GetTokenFlowSeriesRangeAsync(
            hours,
            bucketMinutes,
            includeEmptyBuckets,
            from: null,
            to: null,
            allHistory: false,
            cancellationToken);
    }

    public async Task<TokenFlowSeriesSnapshot> GetTokenFlowSeriesRangeAsync(
        int hours = 24,
        int bucketMinutes = 5,
        bool includeEmptyBuckets = true,
        DateTimeOffset? from = null,
        DateTimeOffset? to = null,
        bool allHistory = false,
        CancellationToken cancellationToken = default)
    {
        hours = Math.Clamp(hours, 1, MaximumTokenFlowHours);
        var requestedBucketMinutes = Math.Clamp(bucketMinutes, 1, 24 * 60);
        var generatedAt = DateTimeOffset.UtcNow;

        if (from.HasValue != to.HasValue)
        {
            throw new ArgumentException("from and to must be supplied together.");
        }

        if (from.HasValue && from.Value >= to!.Value)
        {
            throw new ArgumentException("from must be earlier than to.");
        }

        await using var connection = await OpenAsync(cancellationToken);
        var coverage = await ReadTokenFlowCoverageAsync(
            connection,
            cancellationToken);

        var selection = allHistory
            ? "all"
            : from.HasValue ? "custom" : "relative";
        var effectiveFrom = allHistory
            ? coverage.CombinedStart ?? generatedAt.AddHours(-hours)
            : from ?? generatedAt.AddHours(-hours);
        var effectiveTo = allHistory
            ? generatedAt
            : to.HasValue && to.Value < generatedAt ? to.Value : generatedAt;
        if (effectiveFrom >= effectiveTo)
        {
            throw new ArgumentException("The effective history range is empty.");
        }

        var durationMinutes = Math.Max(
            1,
            (effectiveTo - effectiveFrom).TotalMinutes);
        var minimumBucketMinutes = Math.Max(
            1,
            (int)Math.Ceiling(durationMinutes / (MaximumTokenFlowPoints - 1)));
        bucketMinutes = Math.Max(requestedBucketMinutes, minimumBucketMinutes);

        var bucketSeconds = checked(bucketMinutes * 60L);
        // "The last hour" begins with a whole bucket. Half of one looks like use that is just starting.
        if (selection == "relative")
        {
            effectiveFrom = DateTimeOffset.FromUnixTimeSeconds(
                effectiveFrom.ToUnixTimeSeconds() / bucketSeconds * bucketSeconds);
        }
        var endBucketIndex = Math.Max(
            effectiveFrom.ToUnixTimeSeconds() / bucketSeconds,
            (effectiveTo.ToUnixTimeSeconds() - 1) / bucketSeconds);
        var unalignedWindowStart = effectiveFrom;
        var startBucketIndex = unalignedWindowStart.ToUnixTimeSeconds() / bucketSeconds;
        var windowStart = DateTimeOffset.FromUnixTimeSeconds(startBucketIndex * bucketSeconds);
        var windowEnd = effectiveTo;

        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            SELECT
                CAST(strftime('%s', observed_at) AS INTEGER) / $bucket_seconds
                    AS bucket_index,
                COALESCE(SUM(delta_input_tokens), 0),
                COALESCE(SUM(delta_cached_input_tokens), 0),
                COALESCE(SUM(delta_cache_write_input_tokens), 0),
                COALESCE(SUM(delta_output_tokens), 0),
                COALESCE(SUM(delta_reasoning_output_tokens), 0),
                COALESCE(SUM(delta_total_tokens), 0),
                MIN(CAST(strftime('%s', observed_at) AS INTEGER)),
                MAX(CAST(strftime('%s', observed_at) AS INTEGER))
            FROM ({BuildCodexUsageRowsSql("$since", "$until")})
            GROUP BY bucket_index
            ORDER BY bucket_index;
            """;
        AddParameter(command, "$bucket_seconds", bucketSeconds);
        AddParameter(
            command,
            "$since",
            effectiveFrom.UtcDateTime.ToString("O"));
        AddParameter(command, "$until", effectiveTo.UtcDateTime.ToString("O"));

        var observed = new Dictionary<long, TokenFlowPoint>();
        var bounds = new List<TokenFlowObservationBounds>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var bucketIndex = reader.GetInt64(0);
                bounds.Add(new(bucketIndex, reader.GetInt64(7), reader.GetInt64(8)));
                observed[bucketIndex] = new TokenFlowPoint(
                    DateTimeOffset.FromUnixTimeSeconds(bucketIndex * bucketSeconds),
                    bucketMinutes,
                    reader.GetInt64(1),
                    reader.GetInt64(2),
                    reader.GetInt64(3),
                    reader.GetInt64(4),
                    reader.GetInt64(5),
                    reader.GetInt64(6),
                    HasSamples: true,
                    ProvenanceGrade.LocalExact);
            }
        }

        var estimated = await ReadEstimatedTokenFlowAsync(
            connection,
            bucketSeconds,
            startBucketIndex,
            endBucketIndex,
            effectiveFrom,
            effectiveTo,
            cancellationToken);
        var sourceGapBuckets = await ReadTokenFlowSourceGapBucketsAsync(
            connection,
            bucketSeconds,
            effectiveFrom,
            effectiveTo,
            cancellationToken);

        IReadOnlyList<TokenFlowPoint> points;
        if (includeEmptyBuckets)
        {
            // The last use before the range tells whether its first buckets were quiet or not observed.
            bounds.InsertRange(0, await ReadTokenFlowBoundsAsync(connection, bucketSeconds,
                effectiveFrom.AddSeconds(-ShortObservationGapSeconds), effectiveFrom, cancellationToken));
            var continuity = new TokenFlowContinuity(bounds);
            var filled = new List<TokenFlowPoint>(
                checked((int)(endBucketIndex - startBucketIndex + 1)));
            for (var bucketIndex = startBucketIndex;
                 bucketIndex <= endBucketIndex;
                 bucketIndex++)
            {
                var point = observed.TryGetValue(bucketIndex, out var exactPoint)
                    ? exactPoint
                    : CreateEmptyTokenFlowPoint(
                        bucketIndex,
                        bucketSeconds,
                        bucketMinutes,
                        generatedAt,
                        effectiveTo,
                        coverage.ExactStart,
                        coverage.ExactEnd,
                        continuity.HasNearbyObservations(bucketIndex),
                        sourceGapBuckets.Contains(bucketIndex));
                if (estimated.TryGetValue(bucketIndex, out var estimatedUsage))
                {
                    point = WithEstimatedUsage(point, estimatedUsage);
                }

                filled.Add(point);
            }

            points = filled;
        }
        else
        {
            foreach (var (bucketIndex, estimatedUsage) in estimated)
            {
                var point = observed.TryGetValue(bucketIndex, out var exactPoint)
                    ? exactPoint
                    : new TokenFlowPoint(
                        DateTimeOffset.FromUnixTimeSeconds(bucketIndex * bucketSeconds),
                        bucketMinutes,
                        0,
                        0,
                        0,
                        0,
                        0,
                        0,
                        HasSamples: false,
                        ProvenanceGrade.DerivedEstimate)
                    {
                        CoverageState = TokenFlowCoverageStates.Estimated,
                        CoverageReason = "legacy_unknown_uniform_allocation"
                    };
                observed[bucketIndex] = WithEstimatedUsage(
                    point,
                    estimatedUsage);
            }

            points = observed.Values
                .OrderBy(static point => point.BucketStart)
                .ToArray();
        }

        var effectiveHours = selection == "relative" ? hours : checked(
            (int)Math.Ceiling((effectiveTo - effectiveFrom).TotalHours));
        return new TokenFlowSeriesSnapshot(
            generatedAt,
            effectiveHours,
            requestedBucketMinutes,
            bucketMinutes,
            MaximumTokenFlowPoints,
            windowStart,
            windowEnd,
            points)
        {
            Selection = selection,
            EffectiveFrom = effectiveFrom,
            EffectiveTo = effectiveTo,
            DatabaseCoverageStart = coverage.CombinedStart,
            DatabaseCoverageEnd = coverage.CombinedEnd,
            ExactCoverageStart = coverage.ExactStart,
            ExactCoverageEnd = coverage.ExactEnd,
            EstimatedCoverageStart = coverage.EstimatedStart,
            EstimatedCoverageEnd = coverage.EstimatedEnd
        };
    }

    private static TokenFlowPoint WithEstimatedUsage(
        TokenFlowPoint point,
        TokenUsage estimated)
    {
        return point with
        {
            EstimatedInputTokens = estimated.InputTokens,
            EstimatedCachedInputTokens = estimated.CachedInputTokens,
            EstimatedCacheWriteInputTokens = estimated.CacheWriteInputTokens,
            EstimatedOutputTokens = estimated.OutputTokens,
            EstimatedReasoningOutputTokens = estimated.ReasoningOutputTokens,
            EstimatedTotalTokens = estimated.ReportedTotalTokens,
            HasEstimatedSamples = estimated.InputTokens > 0
                || estimated.CachedInputTokens > 0
                || estimated.CacheWriteInputTokens > 0
                || estimated.OutputTokens > 0
                || estimated.ReasoningOutputTokens > 0
                || estimated.ReportedTotalTokens > 0,
            Provenance = point.HasSamples
                ? point.Provenance
                : ProvenanceGrade.DerivedEstimate,
            CoverageState = point.HasSamples
                ? TokenFlowCoverageStates.Exact
                : TokenFlowCoverageStates.Estimated,
            CoverageReason = point.HasSamples
                ? point.CoverageReason
                : "legacy_unknown_uniform_allocation"
        };
    }

    private static TokenFlowPoint CreateEmptyTokenFlowPoint(
        long bucketIndex,
        long bucketSeconds,
        int bucketMinutes,
        DateTimeOffset generatedAt,
        DateTimeOffset effectiveTo,
        DateTimeOffset? exactCoverageStart,
        DateTimeOffset? exactCoverageEnd,
        bool hasNearbyObservations,
        bool hasSourceGap)
    {
        var bucketStart = DateTimeOffset.FromUnixTimeSeconds(
            bucketIndex * bucketSeconds);
        var bucketEnd = bucketStart.AddSeconds(bucketSeconds);

        var classification = ClassifyEmptyTokenFlowBucket(
            bucketStart,
            bucketEnd,
            generatedAt,
            effectiveTo,
            exactCoverageStart,
            exactCoverageEnd,
            hasNearbyObservations,
            hasSourceGap);

        return new TokenFlowPoint(
            bucketStart,
            bucketMinutes,
            0,
            0,
            0,
            0,
            0,
            0,
            HasSamples: false,
            classification.Provenance)
        {
            CoverageState = classification.State,
            CoverageReason = classification.Reason
        };
    }

    private static (
        string State,
        string Reason,
        ProvenanceGrade Provenance) ClassifyEmptyTokenFlowBucket(
        DateTimeOffset bucketStart,
        DateTimeOffset bucketEnd,
        DateTimeOffset generatedAt,
        DateTimeOffset effectiveTo,
        DateTimeOffset? exactCoverageStart,
        DateTimeOffset? exactCoverageEnd,
        bool hasNearbyObservations,
        bool hasSourceGap)
    {
        var isCurrentPartialBucket = effectiveTo >= generatedAt.AddSeconds(-1)
            && bucketStart <= generatedAt
            && generatedAt < bucketEnd;
        var isInsideExactCoverage = exactCoverageStart is { } exactStart
            && exactCoverageEnd is { } exactEnd
            && bucketEnd > exactStart
            && bucketStart <= exactEnd;
        var coverageState = EmptyTokenFlowState(
            hasSourceGap,
            isCurrentPartialBucket,
            isInsideExactCoverage && hasNearbyObservations);
        var reason = coverageState switch
        {
            TokenFlowCoverageStates.SourceGap => "baseline_or_rebase_in_bucket",
            TokenFlowCoverageStates.Pending => "current_bucket_incomplete",
            TokenFlowCoverageStates.NoEvent => "no_token_event_in_bucket",
            _ => isInsideExactCoverage ? "continuity_not_observed" : "outside_exact_coverage"
        };
        var provenance = TokenFlowCoverageStates.BreaksContinuity(coverageState)
            ? ProvenanceGrade.StaleOrUnknown
            : ProvenanceGrade.LocalExact;
        return (coverageState, reason, provenance);
    }

    /// <summary>What a bucket without usage says. The OpenAI page and the overview both ask here.</summary>
    internal static string EmptyTokenFlowState(bool hasSourceGap, bool isRunning, bool hasNearbyObservations) =>
        hasSourceGap ? TokenFlowCoverageStates.SourceGap
        : isRunning ? TokenFlowCoverageStates.Pending
        : hasNearbyObservations ? TokenFlowCoverageStates.NoEvent
        : TokenFlowCoverageStates.Unavailable;

    /// <summary>The seconds in which the source chain began again without a usage of its own.</summary>
    internal async Task<IReadOnlySet<long>> ReadTokenFlowSourceGapsAsync(
        DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await ReadTokenFlowSourceGapBucketsAsync(connection, 1, from, to, cancellationToken);
    }

    internal readonly record struct TokenFlowObservationBounds(long Bucket, long First, long Last);

    internal sealed class TokenFlowContinuity(IReadOnlyList<TokenFlowObservationBounds> bounds)
    {
        private readonly long[] _buckets = bounds.Select(item => item.Bucket).ToArray();

        public bool HasNearbyObservations(long bucketIndex)
        {
            var index = Array.BinarySearch(_buckets, bucketIndex);
            if (index >= 0) return true;
            index = ~index;
            // Min/max dates describe the available range, not the continuity
            // between those dates. Only bridge short, bracketed quiet spells.
            return index > 0 && index < bounds.Count
                && bounds[index].First - bounds[index - 1].Last <= ShortObservationGapSeconds;
        }
    }

    private static async Task<TokenFlowContinuity> ReadTokenFlowContinuityAsync(
        SqliteConnection connection, long bucketSeconds, DateTimeOffset from,
        DateTimeOffset to, CancellationToken cancellationToken) =>
        new(await ReadTokenFlowBoundsAsync(connection, bucketSeconds,
            from.AddSeconds(-ShortObservationGapSeconds), to, cancellationToken));

    private static async Task<List<TokenFlowObservationBounds>> ReadTokenFlowBoundsAsync(
        SqliteConnection connection, long bucketSeconds, DateTimeOffset from,
        DateTimeOffset to, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT CAST(strftime('%s', observed_at) AS INTEGER) / $bucket_seconds AS bucket,
                   MIN(CAST(strftime('%s', observed_at) AS INTEGER)),
                   MAX(CAST(strftime('%s', observed_at) AS INTEGER))
            FROM ({BuildCodexUsageRowsSql("$from", "$to")})
            GROUP BY bucket ORDER BY bucket;
            """;
        AddParameter(command, "$bucket_seconds", bucketSeconds);
        AddParameter(command, "$from", from.UtcDateTime.ToString("O"));
        AddParameter(command, "$to", to.UtcDateTime.ToString("O"));
        var bounds = new List<TokenFlowObservationBounds>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            bounds.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2)));
        return bounds;
    }

    /// <summary>
    /// A baseline row is a source gap only while no exact row exists for the
    /// same raw event. History replay later publishes the exact delta under
    /// its logical key, leaving the live collector's baseline row behind; that
    /// event is covered and must not be drawn as missing data.
    /// </summary>
    private static string BuildUnsupersededBaselineSql(string baselineAlias, bool hasResponseLedger = true)
    {
        // Recovery of a baseline by a paired response closes only that gap.
        // A read-only pre-ledger snapshot has neither of these new tables.
        var responseGuard = hasResponseLedger && ActiveCodexUsageLedgerGeneration == 2 ? $"""
            AND NOT EXISTS (
                SELECT 1 FROM codex_response_token_pairs AS p
                JOIN codex_response_ledger AS r
                  ON r.issuer = p.issuer AND r.response_id = p.response_id
                 AND r.session_id = p.session_id AND r.ledger_epoch = {CodexResponseLedgerEpoch}
                WHERE p.session_id = {baselineAlias}.session_id
                  AND p.token_count_observed_at = {baselineAlias}.observed_at)
            """ : "";
        return $"""
        NOT EXISTS (
            SELECT 1
            FROM token_samples AS superseding_exact
            WHERE superseding_exact.quality_epoch = {baselineAlias}.quality_epoch
              AND superseding_exact.provider = {baselineAlias}.provider
              AND superseding_exact.session_id = {baselineAlias}.session_id
              AND superseding_exact.observed_at = {baselineAlias}.observed_at
              AND superseding_exact.is_baseline = 0
              AND superseding_exact.raw_event_key = {baselineAlias}.raw_event_key)
        {responseGuard}
        """;
    }

    private static async Task<HashSet<long>> ReadTokenFlowSourceGapBucketsAsync(
        SqliteConnection connection,
        long bucketSeconds,
        DateTimeOffset effectiveFrom,
        DateTimeOffset effectiveTo,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            SELECT DISTINCT
                CAST(strftime('%s', observed_at) AS INTEGER) / $bucket_seconds
            FROM token_samples
            WHERE provider = 'codex'
              AND quality_epoch = $quality_epoch
              AND is_baseline = 1
              AND {BuildUnsupersededBaselineSql("token_samples")}
              AND observed_at >= $since
              AND observed_at < $until;
            """;
        AddParameter(command, "$bucket_seconds", bucketSeconds);
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(command, "$since", effectiveFrom.UtcDateTime.ToString("O"));
        AddParameter(command, "$until", effectiveTo.UtcDateTime.ToString("O"));

        var result = new HashSet<long>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(reader.GetInt64(0));
        }

        return result;
    }

    private static async Task<IReadOnlyDictionary<long, TokenUsage>>
        ReadEstimatedTokenFlowAsync(
            SqliteConnection connection,
            long bucketSeconds,
            long visibleStartBucketIndex,
            long visibleEndBucketIndex,
            DateTimeOffset effectiveFrom,
            DateTimeOffset effectiveTo,
            CancellationToken cancellationToken)
    {
        var localScanStart = TimeZoneInfo.ConvertTime(
            effectiveFrom,
            TimeZoneInfo.Local).Date;
        var localScanEnd = TimeZoneInfo.ConvertTime(
            effectiveTo.AddTicks(-1),
            TimeZoneInfo.Local).Date.AddDays(1);
        var scanStart = ToUtcOffset(DateTime.SpecifyKind(
            localScanStart,
            DateTimeKind.Unspecified));
        var scanEnd = ToUtcOffset(DateTime.SpecifyKind(
            localScanEnd,
            DateTimeKind.Unspecified));

        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            SELECT
                observed_at,
                COALESCE(delta_input_tokens, 0),
                COALESCE(delta_cached_input_tokens, 0),
                COALESCE(delta_cache_write_input_tokens, 0),
                COALESCE(delta_output_tokens, 0),
                COALESCE(delta_reasoning_output_tokens, 0),
                delta_total_tokens
            FROM token_samples
            WHERE provider = 'codex'
              AND quality_epoch = $quality_epoch
              AND is_baseline = 0
              AND {BuildLegacyUnknownTokenEligibilitySql("token_samples")}
              AND observed_at >= $scan_since
              AND observed_at < $scan_until
            ORDER BY observed_at, rowid;
            """;
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(
            command,
            "$legacy_unknown",
            TokenAccountingContract.LegacyUnknownAuditProvenance);
        AddParameter(
            command,
            "$scan_since",
            scanStart.UtcDateTime.ToString("O"));
        AddParameter(
            command,
            "$scan_until",
            scanEnd.UtcDateTime.ToString("O"));

        var result = new Dictionary<long, TokenUsage>();
        var dailyUsage = new SortedDictionary<
            DateTimeOffset,
            (TokenUsage Usage, DateTimeOffset ObservedThrough)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var observedAt = DateTimeOffset.Parse(reader.GetString(0));
            var localObservedAt = TimeZoneInfo.ConvertTime(
                observedAt,
                TimeZoneInfo.Local);
            var localDayStart = DateTime.SpecifyKind(
                localObservedAt.Date,
                DateTimeKind.Unspecified);
            var localDayEnd = localDayStart.AddDays(1);
            var dayStart = ToUtcOffset(localDayStart);
            var sourceUsage = new TokenUsage(
                reader.GetInt64(1),
                reader.GetInt64(2),
                reader.GetInt64(3),
                reader.GetInt64(4),
                reader.GetInt64(5),
                reader.GetInt64(6));
            dailyUsage[dayStart] = dailyUsage.TryGetValue(
                    dayStart,
                    out var previous)
                ? (
                    AccountingHistoryReadModel.Add(
                        previous.Usage,
                        sourceUsage),
                    observedAt > previous.ObservedThrough
                        ? observedAt
                        : previous.ObservedThrough)
                : (sourceUsage, observedAt);
        }

        foreach (var (dayStart, day) in dailyUsage)
        {
            const long canonicalQuantumSeconds = 60;
            var observedThroughSeconds = day.ObservedThrough.ToUnixTimeSeconds();
            var supportEndSeconds = checked(
                ((observedThroughSeconds / canonicalQuantumSeconds) + 1)
                * canonicalQuantumSeconds);
            var supportStartSeconds = dayStart.ToUnixTimeSeconds();
            if (supportEndSeconds <= supportStartSeconds)
            {
                supportEndSeconds = checked(
                    supportStartSeconds + canonicalQuantumSeconds);
            }

            var supportEnd =
                DateTimeOffset.FromUnixTimeSeconds(supportEndSeconds);
            if (supportEnd <= effectiveFrom || dayStart >= effectiveTo)
            {
                continue;
            }

            var quantumCount = checked((int)(
                (supportEndSeconds - supportStartSeconds)
                / canonicalQuantumSeconds));
            var allocations = AccountingHistoryReadModel.AllocateUniformly(
                day.Usage,
                quantumCount);

            for (var offset = 0; offset < allocations.Count; offset++)
            {
                var quantumStartSeconds = checked(
                    supportStartSeconds
                    + (offset * canonicalQuantumSeconds));
                var quantumStart =
                    DateTimeOffset.FromUnixTimeSeconds(quantumStartSeconds);
                var quantumEnd =
                    quantumStart.AddSeconds(canonicalQuantumSeconds);
                if (quantumEnd <= effectiveFrom || quantumStart >= effectiveTo)
                {
                    continue;
                }

                var bucketIndex = quantumStartSeconds / bucketSeconds;
                if (bucketIndex < visibleStartBucketIndex
                    || bucketIndex > visibleEndBucketIndex)
                {
                    continue;
                }

                var bucketStart =
                    DateTimeOffset.FromUnixTimeSeconds(bucketIndex * bucketSeconds);
                var bucketEnd = bucketStart.AddSeconds(bucketSeconds);
                if (bucketEnd <= effectiveFrom || bucketStart >= effectiveTo)
                {
                    continue;
                }

                var allocation = allocations[offset];
                if (allocation.InputTokens == 0
                    && allocation.CachedInputTokens == 0
                    && allocation.CacheWriteInputTokens == 0
                    && allocation.OutputTokens == 0
                    && allocation.ReasoningOutputTokens == 0
                    && allocation.ReportedTotalTokens == 0)
                {
                    continue;
                }

                result[bucketIndex] = result.TryGetValue(
                        bucketIndex,
                        out var previous)
                    ? AccountingHistoryReadModel.Add(previous, allocation)
                    : allocation;
            }
        }

        return result;
    }

    /// <summary>
    /// The first and the last moment of all usage rows, as stored. To build every row of the history only for its two ends took
    /// two seconds each, for every curve that was drawn. A window at either end takes milliseconds: it grows until it holds a
    /// row that counts, and no row outside it can lie further out.
    /// </summary>
    internal static async Task<(string? First, string? Last)> ReadCodexUsageEndsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        async Task<string?> ReadAsync(string sql, string? bound = null)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            if (bound is not null) AddParameter(command, "$bound", bound);
            return await command.ExecuteScalarAsync(cancellationToken) as string;
        }

        // Where to begin: the ends of the stored records, whether they count or not. Both are read from an index.
        async Task<DateTimeOffset?> StoredAsync(string end)
        {
            var ledger = ActiveCodexUsageLedgerGeneration == 2
                ? $"UNION ALL SELECT (SELECT {end}(observed_at) FROM codex_response_ledger)"
                : "";
            return await ReadAsync(
                    $"SELECT {end}(at) FROM (SELECT (SELECT {end}(observed_at) FROM token_samples) AS at {ledger});") is { } at
                ? ParseStoredTimestamp(at)
                : null;
        }

        if (await StoredAsync("MIN") is not { } earliest || await StoredAsync("MAX") is not { } latest) return (null, null);
        string? first = null, last = null;
        foreach (var hours in new[] { 1, 24, 8 * 24, 64 * 24 })
        {
            first ??= await ReadAsync($"SELECT MIN(observed_at) FROM ({BuildCodexUsageRowsSql(windowEndParameter: "$bound")});",
                earliest.UtcDateTime.AddHours(hours).ToString("O"));
            last ??= await ReadAsync($"SELECT MAX(observed_at) FROM ({BuildCodexUsageRowsSql(windowStartParameter: "$bound")});",
                latest.UtcDateTime.AddHours(-hours).ToString("O"));
        }

        first ??= await ReadAsync($"SELECT MIN(observed_at) FROM ({BuildCodexUsageRowsSql()});");
        if (first is not null) last ??= await ReadAsync($"SELECT MAX(observed_at) FROM ({BuildCodexUsageRowsSql()});");
        return (first, last);
    }

    private static async Task<(
        DateTimeOffset? CombinedStart,
        DateTimeOffset? CombinedEnd,
        DateTimeOffset? ExactStart,
        DateTimeOffset? ExactEnd,
        DateTimeOffset? EstimatedStart,
        DateTimeOffset? EstimatedEnd)>
        ReadTokenFlowCoverageAsync(
            SqliteConnection connection,
            CancellationToken cancellationToken)
    {
        var (firstUsage, lastUsage) = await ReadCodexUsageEndsAsync(connection, cancellationToken);
        var estimatedEligibility =
            BuildLegacyUnknownTokenEligibilitySql("token_samples");
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            SELECT
                (
                    SELECT observed_at
                    FROM token_samples
                    WHERE provider = 'codex'
                      AND quality_epoch = $quality_epoch
                      AND is_baseline = 0
                      AND {estimatedEligibility}
                    ORDER BY observed_at
                    LIMIT 1
                ),
                (
                    SELECT observed_at
                    FROM token_samples
                    WHERE provider = 'codex'
                      AND quality_epoch = $quality_epoch
                      AND is_baseline = 0
                      AND {estimatedEligibility}
                    ORDER BY observed_at DESC
                    LIMIT 1
                );
            """;
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(
            command,
            "$legacy_unknown",
            TokenAccountingContract.LegacyUnknownAuditProvenance);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return (null, null, null, null, null, null);
        }

        var exactStart = firstUsage is null
            ? (DateTimeOffset?)null
            : DateTimeOffset.Parse(firstUsage);
        var exactEnd = lastUsage is null
            ? (DateTimeOffset?)null
            : DateTimeOffset.Parse(lastUsage);
        var estimatedStart = reader.IsDBNull(0)
            ? (DateTimeOffset?)null
            : DateTimeOffset.Parse(reader.GetString(0));
        var estimatedEnd = reader.IsDBNull(1)
            ? (DateTimeOffset?)null
            : DateTimeOffset.Parse(reader.GetString(1));
        DateTimeOffset? estimatedDayStart = null;
        DateTimeOffset? estimatedSupportEnd = null;
        if (estimatedStart is { } firstEstimate)
        {
            var firstLocalDay = TimeZoneInfo.ConvertTime(
                firstEstimate,
                TimeZoneInfo.Local).Date;
            estimatedDayStart = ToUtcOffset(DateTime.SpecifyKind(
                firstLocalDay,
                DateTimeKind.Unspecified));
        }
        if (estimatedEnd is { } lastEstimate)
        {
            const long canonicalQuantumSeconds = 60;
            var lastEstimateSeconds = lastEstimate.ToUnixTimeSeconds();
            estimatedSupportEnd = DateTimeOffset.FromUnixTimeSeconds(
                checked(
                    ((lastEstimateSeconds / canonicalQuantumSeconds) + 1)
                    * canonicalQuantumSeconds));
        }

        var starts = new[] { exactStart, estimatedDayStart }
            .Where(static value => value.HasValue)
            .Select(static value => value!.Value)
            .ToArray();
        var ends = new[] { exactEnd, estimatedSupportEnd }
            .Where(static value => value.HasValue)
            .Select(static value => value!.Value)
            .ToArray();
        return (
            starts.Length == 0 ? null : starts.Min(),
            ends.Length == 0 ? null : ends.Max(),
            exactStart,
            exactEnd,
            estimatedDayStart,
            estimatedSupportEnd);
    }

    private static string BuildLegacyUnknownTokenEligibilitySql(string alias)
    {
        return
            $"""
            {alias}.provenance = $legacy_unknown
            AND {alias}.is_baseline = 0
            AND {alias}.delta_total_tokens > 0
            AND COALESCE({alias}.delta_input_tokens, 0) >= 0
            AND COALESCE({alias}.delta_cached_input_tokens, 0) >= 0
            AND COALESCE({alias}.delta_cache_write_input_tokens, 0) >= 0
            AND COALESCE({alias}.delta_output_tokens, 0) >= 0
            AND COALESCE({alias}.delta_reasoning_output_tokens, 0) >= 0
            """;
    }
}
