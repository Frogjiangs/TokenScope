using Microsoft.Data.Sqlite;
using TokenScope.Core.Monitoring;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    private const int DashboardSnapshotConsistencyAttempts = 3;

    internal async Task<DashboardSnapshot> GetConsistentDashboardSnapshotAsync(
        bool includeDetailedTitles,
        CancellationToken cancellationToken)
    {
        await StartupReadAhead.WaitAsync(cancellationToken);
        await using var revisionConnection = await OpenAsync(cancellationToken);
        for (var attempt = 0;
             attempt < DashboardSnapshotConsistencyAttempts;
             attempt++)
        {
            var sourceRevision = await ReadDataVersionAsync(
                revisionConnection,
                cancellationToken);
            var generatedAt = DateTimeOffset.UtcNow;
            var usage = await GetUsageSummaryAsync(
                generatedAt,
                cancellationToken);
            var live = (await GetDashboardLiveSnapshotAsync(
                sessionLimit: 24,
                includeDerivedTitles: includeDetailedTitles,
                usage,
                cancellationToken)) with { GeneratedAt = generatedAt };
            var native = await GetNativeTelemetrySummaryAsync(
                live,
                cancellationToken);
            var publishedRevision = await ReadDataVersionAsync(
                revisionConnection,
                cancellationToken);
            if (sourceRevision == publishedRevision)
            {
                return new DashboardSnapshot(
                    generatedAt,
                    live,
                    usage,
                    native with { GeneratedAt = generatedAt });
            }
        }

        throw new DashboardSnapshotConsistencyException(
            "Dashboard source changed during three consecutive snapshot reads.");
    }

    private static async Task<long> ReadDataVersionAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA data_version;";
        return Convert.ToInt64(
            await command.ExecuteScalarAsync(cancellationToken));
    }
}

internal sealed class DashboardSnapshotConsistencyException : Exception
{
    public DashboardSnapshotConsistencyException(string message)
        : base(message)
    {
    }
}
