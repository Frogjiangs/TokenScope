using Microsoft.Data.Sqlite;
using TokenScope.Core.Accounting;
using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    // What this computer used, whatever the account: each response once, under the model that served it
    // (WS-E, C-03), and the subagents of the local day.
    internal async Task<RecentLedgerUsage> GetRecentLedgerAsync(
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var from = now.AddHours(-24);
        var today = GetUsageSummaryBoundaries(now).Today;
        await using var connection = await OpenAsync(cancellationToken);
        await EnsureResponseLedgerSchemaAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            SELECT
                COALESCE(usage.model, ''),
                SUM(CASE WHEN usage.observed_at >= $recent_from THEN usage.delta_total_tokens ELSE 0 END),
                COUNT(CASE WHEN usage.observed_at >= $recent_from AND usage.delta_total_tokens > 0 THEN 1 END),
                SUM(CASE WHEN usage.observed_at >= $recent_from AND usage.session_kind = 'subagent'
                         THEN usage.delta_total_tokens ELSE 0 END),
                SUM(CASE WHEN usage.observed_at >= $today AND usage.session_kind = 'subagent'
                         THEN usage.delta_total_tokens ELSE 0 END)
            FROM ({BuildCodexUsageRowsSql("$window_start", "$window_end")}) AS usage
            GROUP BY COALESCE(usage.model, '');
            """;
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(command, "$recent_from", from.UtcDateTime.ToString("O"));
        AddParameter(command, "$today", today.UtcDateTime.ToString("O"));
        // The day the clocks go back has 25 hours.
        AddParameter(command, "$window_start", (today < from ? today : from).UtcDateTime.ToString("O"));
        AddParameter(command, "$window_end", now.UtcDateTime.ToString("O"));

        var models = new List<RecentModelUsage>();
        long subagentsToday = 0;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var (model, calls) = (reader.GetString(0), reader.GetInt64(2));
            subagentsToday += reader.GetInt64(4);
            if (calls > 0)
                models.Add(new(model.Length == 0 ? null : model, reader.GetInt64(1), calls, reader.GetInt64(3)));
        }

        return new(from, now,
            models.OrderByDescending(r => r.Tokens).ThenBy(r => r.ModelId, StringComparer.Ordinal).ToArray(),
            subagentsToday, today);
    }

    public async Task<UsageCapacityEstimateSnapshot> GetUsageCapacityEstimateAsync(
        DateTimeOffset? generatedAt = null,
        CancellationToken cancellationToken = default) =>
        GetUsageCapacityEstimate(
            await new QuotaForecastV2Service(this).GetSnapshotAsync(generatedAt, cancellationToken));

    internal static UsageCapacityEstimateSnapshot GetUsageCapacityEstimate(QuotaForecastV2 forecast)
    {
        var now = forecast.GeneratedAt;

        // The overview and per-model capacity refer to the very same meter.
        // The legacy card is the longest live cycle. Use that cycle's
        // capacity and observation together, never another pool's prices.
        var cycle = forecast.Windows.Where(v => v.Phase is not ("reset_pending" or "no_window"))
            .MaxBy(v => v.WindowMinutes);
        ForecastWindow w = cycle ?? forecast.Window;
        // An offline replay may retain an expired ruler. Its observation belongs in PreviousCycle.
        var e = cycle is null ? new QuotaWindowEvidence() : forecast.CapacityEvidence ?? forecast.Evidence;
        var tokens = e.Aligned.ReportedTotalTokens;
        UsageCapacityPriceEstimate Price(decimal? amount, string currency, string url) =>
            new(amount, currency, amount is not null ? tokens : 0, amount is null ? tokens : 0,
                amount is null ? "unpriced" : CodexRateLedger.CardVersion, url);
        var observed = w.ObservedAt.HasValue && w.UsedPercent.HasValue;
        var current = observed && w.ResetsAt > now && w.Phase != "no_window";
        // Conflicting same-instant readings exist; they are not missing.
        var reason = w.HasConflict ? "conflict" : !observed ? "no_official_readings" :
            w.ResetsAt is null ? "missing_reset_boundary" :
            w.ResetsAt <= now ? "reset_pending" :
            w.Phase is "active" or "exhausted" ? "reported" : w.Phase;
        var past = forecast.PreviousCapacity?.Last;
        return new UsageCapacityEstimateSnapshot(now,
            current ? "reported" : "unavailable", reason,
            w.WindowName, w.WindowMinutes, e.From.HasValue && e.To.HasValue ? e.Points : null,
            e.Readings, e.From, e.To, (e.To - e.From)?.TotalHours, e.Aligned, null,
            Price(e.Credits, "CREDITS", CodexRateLedger.CreditsUrl),
            Price(e.ApiUsd, "USD", CodexRateLedger.ApiUrl),
            current ? "meter" : "unavailable", "canonical_exact_current_quality_epoch",
            e.Last?.Source == "codex_app_server" ? QuotaSources.CodexAppServerV2 :
                e.Last is null ? null : QuotaSources.CodexLocalJsonl)
        {
            Capacity = cycle is null ? forecast.Capacity : cycle.Capacity,
            CurrentCycleReading = e.Reading,
            CurrentCycleUsedPercent = current ? w.UsedPercent : null,
            CurrentCycleExactTokens = !current || e.Last is null ? null : e.CycleTokens,
            CurrentCycleStartedAt = e.Start, CurrentCycleAnchorAt = w.HasConflict ? null : e.HighAt,
            CurrentCycleAnchorUsedPercent = w.HasConflict ? null : e.High, EstimateMethod = "capacity_only_v1",
            PreviousCycle = past is null ? null : new PriorCapacityReading(past.Window, past.Minutes,
                past.At, past.Reset, past.Used, null, false,
                past.Reset <= now ? "reset_pending" : "missing_reset_boundary")
        };
    }
}
