namespace TokenScope.Core.Storage;

public sealed record PlannerStatisticsResult(
    string Action,
    TimeSpan Elapsed,
    int StatisticsRows);

public sealed partial class TelemetryRepository
{
    /// <summary>
    /// Keeps SQLite planner statistics current. The production database had
    /// never been analyzed (no sqlite_stat1), so the planner guessed index
    /// selectivity for every query. The first run performs a full ANALYZE
    /// (about one second on the 641 MB ledger); later runs use
    /// PRAGMA optimize, which re-analyzes only tables whose statistics drifted.
    /// Only the internal sqlite_stat* tables are written; no row of any
    /// application table is read for change or modified.
    /// </summary>
    public async Task<PlannerStatisticsResult> RefreshPlannerStatisticsAsync(
        CancellationToken cancellationToken = default)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        await using var connection = await OpenAsync(cancellationToken);
        bool hasStatistics;
        await using (var probe = connection.CreateCommand())
        {
            probe.CommandText =
                "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'sqlite_stat1';";
            hasStatistics = Convert.ToInt64(await probe.ExecuteScalarAsync(cancellationToken)) > 0;
        }

        var action = hasStatistics ? "optimize" : "analyze";
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = hasStatistics ? "PRAGMA optimize;" : "ANALYZE;";
            command.CommandTimeout = 120;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        var rows = 0;
        await using (var count = connection.CreateCommand())
        {
            // ANALYZE created sqlite_stat1 above, or it already existed.
            count.CommandText = "SELECT COUNT(*) FROM sqlite_stat1;";
            rows = Convert.ToInt32(await count.ExecuteScalarAsync(cancellationToken));
        }

        return new PlannerStatisticsResult(
            action,
            System.Diagnostics.Stopwatch.GetElapsedTime(started),
            rows);
    }
}
