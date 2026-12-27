using TokenScope.Core.Domain;

namespace TokenScope.Core.Analytics;

/// <summary>Legacy DTO adapters. One clock, one quota state, no secondary estimator.</summary>
internal static class QuotaCompatibility
{
    private static double? Value(ForecastValue value) => (value as Estimate)?.Value;
    internal static ModelQuotaForecastSnapshot ModelForecast(QuotaForecastV2 s)
    {
        var w = s.Window;
        var r = s.Ruler;
        var e = s.Evidence;
        var fit = new ModelQuotaForecastFit(e.From, e.To, s.RulerHistory.Count, e.Segments,
            r.ExcludedSpans.Count(j => j.Reason == "source_gap"),
            r.ExcludedSpans.Count(j => j.Reason == "no_local_usage"), null, null,
            s.Validation.RollingMape, null, 0)
        {
            FastTokenSharePercent = r.PairedTokens == 0 ? null : 100d *
                r.PairedTokensByModel.Where(x => x.Tier is "fast" or "ultrafast").Sum(x => x.Tokens) / r.PairedTokens,
            FastEvidenceSegmentCount = e.FastSegments,
            ServiceTierCoveragePercent = r.PairedTokens > 0 ? 100 : null,
            ExcludedUnknownTierSegmentCount = r.ExcludedSpans.Count(j => j.Reason == "unknown_tier"),
            RateCardCalibrationPoints = r.PairedPoints,
            RateCardCalibrationSegments = e.Segments
        };
        var models = s.Models.Select(m =>
        {
            var t = Value(m.TokensPerPoint);
            return new ModelQuotaForecastModel(m.ModelId, m.Label, t > 0 ? 1e6 / t : null, m.Basis,
                r.PairedTokensByModel.Where(p => p.Model == m.ModelId).Sum(x => x.Tokens),
                e.ModelCounts.GetValueOrDefault(m.ModelId), m.Recent.Tokens, m.Recent.Share,
                Value(m.Recent.Wall24h.EstimatedPointsPerHour), Value(m.RemainingTokens),
                s.Pace.Wall60m.TokensPerHour, null, null)
            {
                RecentSubagentTokens = m.Recent.SubagentTokens, RateCardTokensPerPoint = t,
                FastShare = m.TierMix.Fast, RemainingTokensAtStandard = Value(m.StandardOnly.RemainingTokens)
            };
        }).ToArray();
        var window = w.ObservedAt is { } at && w.UsedPercent is { } used
            ? new ModelQuotaForecastWindow(w.WindowName, w.WindowMinutes, used, 100 - used, at, w.ResetsAt)
            : null;
        // Same-instant conflicting readings have no single endpoint; any
        // slope through them would silently pick one value as the winner.
        var mix = new ModelQuotaForecastProjection("observed", 24,
            null, w.HasConflict ? null : s.Pace.OfficialTrend24h.PointsPerHour, null, null, null)
        {
            ObservedMixTokens = r.PairedTokens,
            ObservedMixPercentagePoints = r.PairedPoints,
            ObservedMixHasSourceGaps = r.ExcludedSpans.Any(j => j.Reason == "source_gap")
        };
        return new(s.GeneratedAt, window is null ? "unknown" : "reported",
            (r.UnitsPerPoint as Unavailable)?.ReasonCode, window, fit, models, mix)
        { Capacity = s.Capacity };
    }

    internal static QuotaRunwaySnapshot Runway(QuotaForecastV2 s)
    {
        var w = s.Window;
        var e = s.Evidence;
        var coverage = (w.ObservedAt - e.FirstAt)?.TotalMinutes ?? 0;
        var observed = s.Pace.OfficialTrend24h;
        // One guard for the top-level rate and every observed mode. A
        // same-instant conflict has no single endpoint: the readings stay in
        // the evidence counts, but no slope is derived from either value.
        var conflict = w.HasConflict || w.Phase == "conflict";
        var valid = !conflict && w.Phase is not ("no_window" or "reset_pending" or "stale") &&
            w.Freshness.State == "fresh";
        var reason = conflict ? "quota_reading_conflict" : w.Phase switch
        {
            "no_window" when w.ObservedAt is not null => "quota_reset_time_unknown",
            "no_window" => "no_official_readings",
            "reset_pending" => "quota_window_has_reset",
            "stale" => "latest_quota_sample_is_stale",
            _ => null
        };
        var source = w.Freshness.Sources.Any(x => x.Source == "codex_app_server") ? QuotaSources.CodexAppServerV2 :
            e.Last is null ? null : QuotaSources.CodexLocalJsonl;
        QuotaRunwayModeSnapshot Observed(string mode, string metric, int horizon, ObservedQuotaSlice slice)
        {
            var rate = valid && slice.PointsPerHour >= 0 ? slice.PointsPerHour : null;
            var status = rate is > 0 ? "observed" : rate is 0 ? "stable" : "unavailable";
            var missing = !valid ? reason : slice.PointsPerHour switch
            {
                null => "no_closed_span",
                < 0 => "quota_reading_decrease",
                _ => null
            };
            return new(mode, status, missing, rate, null, null, null,
                slice.Count, slice.First, slice.Last, slice.CoverageMinutes, slice.Increases,
                null, "observed", ProvenanceGrade.DerivedEstimate)
            {
                SourceMetric = metric, HorizonMinutes = horizon
            };
        }
        return new(valid ? "observed" : "unknown", reason,
            w.WindowName, w.UsedPercent, w.WindowMinutes, w.ObservedAt, w.ResetsAt,
            valid ? observed.PointsPerHour : null, null, null, null,
            e.Readings, s.Ruler.Basis, ProvenanceGrade.DerivedEstimate)
        {
            Source = source, ObservationStartedAt = e.FirstAt, ObservationEndedAt = w.ObservedAt,
            CoverageMinutes = coverage, DistinctValueCount = e.Levels,
            SourceMetric = "officialTrend24h", Pace = s.Pace,
            Modes =
            [
                Observed("recent", "officialTrend60m", 60, e.Recent),
                new("continuous_active", "unavailable", "continuous_activity_not_measured", null, null, null,
                    null, 0, null, null, 0, 0, null, "not_measured", ProvenanceGrade.DerivedEstimate),
                Observed("intermittent", "officialTrend12h", 12 * 60, e.Intermittent)
            ]
        };
    }
}
