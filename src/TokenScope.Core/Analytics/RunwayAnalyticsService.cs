using TokenScope.Core.Domain;
using TokenScope.Core.Storage;

namespace TokenScope.Core.Analytics;

public sealed class RunwayAnalyticsService
{
    private static readonly int[] BurnWindowsMinutes = [1, 5, 15, 30, 60];
    private readonly TelemetryRepository _repository;
    internal Func<CancellationToken, Task<QuotaForecastV2>>? Forecast { get; init; }

    public RunwayAnalyticsService(TelemetryRepository repository)
    {
        _repository = repository;
    }

    public async Task<RunwayAnalyticsSnapshot> GetSnapshotAsync(
        TokenAnalyticsFilter? filter = null,
        DateTimeOffset? generatedAt = null,
        CancellationToken cancellationToken = default)
    {
        var now = generatedAt ?? DateTimeOffset.UtcNow;
        filter ??= new TokenAnalyticsFilter();
        // Unfiltered burn needs no task/project/tool attribution, so it is
        // read straight from the exact ledger window (same buckets, same sum).
        var unfiltered = IsUnfiltered(filter);
        var burnTask = unfiltered
            ? _repository.GetExactTokenBurnPointsAsync(
                now.AddMinutes(-60),
                now,
                requestedBucketSeconds: 1,
                TelemetryRepository.MaximumAdvancedTokenFlowPointsPerSeries,
                cancellationToken)
            : Task.FromResult<IReadOnlyList<TokenFlowAnalysisPoint>>(
                Array.Empty<TokenFlowAnalysisPoint>());
        var flowTask = unfiltered
            ? Task.FromResult<TokenFlowAnalysisSnapshot?>(null)
            : GetFilteredFlowAsync(filter, now, cancellationToken);
        var quotaTask = Forecast is not null && generatedAt is null
            ? Forecast(cancellationToken)
            : new QuotaForecastV2Service(_repository).GetSnapshotAsync(now, cancellationToken);
        var contextSessionId = ResolveContextSessionId(filter);
        var contextTask = contextSessionId is null
            ? Task.FromResult<IReadOnlyList<ContextRunwayObservation>>(
                Array.Empty<ContextRunwayObservation>())
            : _repository.GetContextRunwayObservationsAsync(
                contextSessionId,
                now.AddHours(-6),
                cancellationToken: cancellationToken);

        await Task.WhenAll(burnTask, flowTask, quotaTask, contextTask);
        var flow = await flowTask;
        var quotaObservations = await quotaTask;
        var contextObservations = await contextTask;
        var burnPoints = flow is null
            ? await burnTask
            : flow.Series.SelectMany(static series => series.Points).ToArray();
        return new RunwayAnalyticsSnapshot(
            now,
            flow?.Filter ?? new TokenAnalyticsFilter(),
            CalculateTokenBurn(burnPoints, now),
            QuotaCompatibility.Runway(quotaObservations),
            CalculateContextRunway(
                contextSessionId,
                contextObservations,
                now));
    }

    private async Task<TokenFlowAnalysisSnapshot?> GetFilteredFlowAsync(
        TokenAnalyticsFilter filter,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        await _repository.GetAdvancedTokenFlowAsync(
            new TokenFlowQuery(
                now.AddMinutes(-60),
                now,
                BucketSeconds: 1,
                IncludeEmptyBuckets: false,
                GroupBy: "none",
                SeriesLimit: 1,
                PointLimit: TelemetryRepository.MaximumAdvancedTokenFlowPointsPerSeries,
                Filter: filter),
            cancellationToken);

    internal static bool IsUnfiltered(TokenAnalyticsFilter filter) =>
        string.IsNullOrWhiteSpace(filter.SessionId)
        && string.IsNullOrWhiteSpace(filter.ProjectId)
        && string.IsNullOrWhiteSpace(filter.Model)
        && string.IsNullOrWhiteSpace(filter.Tool)
        && string.IsNullOrWhiteSpace(filter.Agent);

    private static IReadOnlyList<TokenBurnWindow> CalculateTokenBurn(
        IEnumerable<TokenFlowAnalysisPoint> flowPoints,
        DateTimeOffset now)
    {
        var points = flowPoints
            .Where(static point => point.HasSamples)
            .OrderBy(static point => point.BucketStart)
            .ToArray();
        var result = new List<TokenBurnWindow>(BurnWindowsMinutes.Length);
        foreach (var windowMinutes in BurnWindowsMinutes)
        {
            var cutoff = now.AddMinutes(-windowMinutes);
            var selected = points.Where(
                    point => point.BucketStart.AddSeconds(point.BucketSeconds) > cutoff)
                .ToArray();
            var sampleCount = selected.Sum(static point => (long)point.SampleCount);
            if (sampleCount == 0)
            {
                result.Add(
                    new TokenBurnWindow(
                        windowMinutes,
                        "unknown",
                        "no_exact_samples_in_window",
                        null,
                        null,
                        0,
                        null,
                        null,
                        ProvenanceGrade.StaleOrUnknown));
                continue;
            }

            var totalTokens = selected.Sum(static point => point.TotalTokens);
            result.Add(
                new TokenBurnWindow(
                    windowMinutes,
                    "known",
                    null,
                    totalTokens,
                    totalTokens / (double)windowMinutes,
                    sampleCount,
                    selected[0].BucketStart,
                    selected[^1].BucketStart.AddSeconds(selected[^1].BucketSeconds),
                    ProvenanceGrade.LocalExact));
        }

        return result;
    }

    internal static ContextRunwaySnapshot CalculateContextRunway(
        string? sessionId, IReadOnlyList<ContextRunwayObservation> observations, DateTimeOffset now)
    {
        const string source = "codex_otel_response_input_tokens";
        const string rule = "成对斜率数 m，双侧各留 10% 时排序位 k=⌊(m+1)/10⌋，k≥1 需 m≥9；" +
            "n 个异时读数产生 n(n−1)/2 条斜率，最少 5 个异时读数。各对共享读数，范围仅描述本段波动。";
        var available = observations.Where(x => x.ObservedAt <= now).OrderBy(x => x.ObservedAt).ToArray();
        if (sessionId is null || available.Length == 0)
        {
            var reason = sessionId is null ? "session_filter_required" : "no_context_observations";
            return new("unknown", reason, sessionId, null, null, null, null, null, 0,
                "no_elapsed_pair", source, ProvenanceGrade.StaleOrUnknown)
            {
                CoverageMinutes = 0, ReasonCode = reason,
                Detail = sessionId is null ? "请选择要查看上下文的会话。" : "近 6 小时没有该会话的上下文读数。"
            };
        }

        var segment = KeepLatestContextSegment(available);
        var latest = segment[^1];
        var remaining = Math.Max(0, latest.ContextWindow - latest.ContextTokens);
        var stale = now - latest.ObservedAt > TimeSpan.FromMinutes(30);
        var coverage = (latest.ObservedAt - segment[0].ObservedAt).TotalMinutes;
        // Do not inflate the number of slopes with repeated observations at
        // one timestamp. The measured count remains the full segment count.
        var instants = segment.GroupBy(x => x.ObservedAt).Select(g => g.Last()).ToArray();
        var slopes = CalculatePairwiseSlopes(instants, x => x.ObservedAt, x => x.ContextTokens);
        var m = slopes.Count;
        var growth = m > 0 ? Median(slopes) : (double?)null;
        var rank = (m + 1) / 10;
        var method = m < 2 ? m == 0 ? "no_elapsed_pair" : "point_only"
            : rank == 0 ? "observed_range" : "order_statistics";

        // Slopes describe the completed interval. They are not a future workload.
        var lowRate = m >= 2 ? slopes[Math.Max(1, rank) - 1] : (double?)null;
        var highRate = m >= 2 ? slopes[m - Math.Max(1, rank)] : (double?)null;
        var code = remaining == 0 ? "context_limit_reached" :
            m == 0 ? segment.Count == 1 ? "single_context_reading" : "same_context_timestamp" :
            growth <= 0 ? "no_positive_context_growth_observed" :
            m == 1 ? "one_elapsed_context_pair" :
            rank == 0 ? "context_pair_extrema" : "context_pair_order_statistics";
        var detail = code switch
        {
            "context_limit_reached" => "最新读数已到上下文上限，剩余 0 Token。",
            "single_context_reading" => "本段只有一个读数；下一异时读数即可测增长速度。",
            "same_context_timestamp" => "本段读数时间相同，经过时间为 0。",
            "no_positive_context_growth_observed" => "本段未观测到持续增长。",
            "one_elapsed_context_pair" => "只有一条斜率，展示点值，不虚构区间。",
            "context_pair_extrema" => "展示本段斜率的实测最小至最大值。",
            _ => $"范围取第 {rank} 与第 {m + 1 - rank} 条有序斜率。"
        };
        var flat = growth <= 0 && remaining > 0;
        return new(flat ? "stable" : "known", flat ? code : null, sessionId, latest.ContextWindow,
            latest.ContextTokens, growth, null, null, segment.Count,
            method, source, m > 0 ? ProvenanceGrade.DerivedEstimate : latest.Provenance)
        {
            Latest = new(latest.ObservedAt, latest.ContextTokens, latest.ContextWindow, remaining),
            ReasonCode = code, IsStale = stale,
            Detail = (stale ? "历史读数，按末次观测时刻计算。" : "") +
                $"本段 {segment.Count} 个读数，覆盖 {coverage:G6} 分钟，{m} 条成对斜率。" + detail + rule,
            Interval = new(method, rank, lowRate, highRate, null, null, null),
            PairCount = m, DistinctTimeCount = instants.Length,
            ObservationStartedAt = segment[0].ObservedAt,
            ObservationEndedAt = latest.ObservedAt, CoverageMinutes = coverage,
            DistinctValueCount = segment.Select(x => x.ContextTokens).Distinct().Count(),
            SlopeStability = m == 0 ? "unknown" : slopes[0] == slopes[^1] ? "stable" : "mixed"
        };
    }

    private static List<ContextRunwayObservation> KeepLatestContextSegment(
        IReadOnlyList<ContextRunwayObservation> observations)
    {
        var start = 0;
        for (var index = 1; index < observations.Count; index++)
        {
            var previous = observations[index - 1];
            var current = observations[index];
            var materialDrop = Math.Max(1_024, previous.ContextTokens * 0.1);
            if (current.ContextWindow != previous.ContextWindow
                || current.ContextTokens < previous.ContextTokens - materialDrop)
            {
                start = index;
            }
        }

        return observations.Skip(start).ToList();
    }

    private static List<double> CalculatePairwiseSlopes<T>(
        IReadOnlyList<T> observations,
        Func<T, DateTimeOffset> timestamp,
        Func<T, double> value)
    {
        var slopes = new List<double>(
            observations.Count * Math.Max(0, observations.Count - 1) / 2);
        for (var left = 0; left < observations.Count - 1; left++)
        {
            for (var right = left + 1; right < observations.Count; right++)
            {
                var minutes =
                    (timestamp(observations[right]) - timestamp(observations[left]))
                    .TotalMinutes;
                if (minutes <= 0)
                {
                    continue;
                }

                var slope =
                    (value(observations[right]) - value(observations[left]))
                    / minutes;
                slopes.Add(slope);
            }
        }

        return slopes;
    }

    private static double Median(List<double> values)
    {
        values.Sort();
        var middle = values.Count / 2;
        return values.Count % 2 == 0
            ? (values[middle - 1] + values[middle]) / 2d
            : values[middle];
    }

    private static string? ResolveContextSessionId(TokenAnalyticsFilter filter)
    {
        if (!string.IsNullOrWhiteSpace(filter.SessionId))
        {
            return filter.SessionId.Trim();
        }

        const string agentPrefix = "agent:";
        return filter.Agent?.StartsWith(
                agentPrefix,
                StringComparison.OrdinalIgnoreCase) == true
            ? filter.Agent[agentPrefix.Length..].Trim()
            : null;
    }
}
