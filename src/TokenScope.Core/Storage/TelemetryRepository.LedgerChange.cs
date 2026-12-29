using System.Globalization;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    private const string LedgerActivationKey = "codex.usage.ledger.generation";

    // Only the serving host records a transition. Never infer it from the
    // first response, a build date, a backfill, or an offline comparison.
    internal async Task RecordServingLedgerAsync(CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO settings(key, value, updated_at)
            SELECT $key, $generation, $now
            WHERE $generation = '2' OR EXISTS (SELECT 1 FROM settings WHERE key = $key)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at
            WHERE settings.value <> excluded.value;
            """;
        AddParameter(command, "$key", LedgerActivationKey);
        AddParameter(command, "$generation", ActiveCodexUsageLedgerGeneration.ToString(CultureInfo.InvariantCulture));
        AddParameter(command, "$now", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(token);
    }

    // Both comparison periods and the recorded transition are read from the
    // same WAL snapshot. The active generation is not a request parameter.
    public async Task<CodexLedgerChange> GetCodexLedgerChangeAsync(
        DateTimeOffset? generatedAt = null, CancellationToken cancellationToken = default) =>
        (await ReadLedgerComparisonAsync(generatedAt ?? DateTimeOffset.UtcNow, cancellationToken)).Change;

    internal async Task<(CodexLedgerChange Change, CodexUsageDecompositionSnapshot Detail)>
        ReadLedgerComparisonAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var zone = TimeZoneInfo.Local;
        var sevenDays = GetUsageSummaryBoundaries(now).SevenDays;
        var firstDay = TimeZoneInfo.ConvertTime(sevenDays, zone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder(_connectionString)
        {
            Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        await connection.OpenAsync(cancellationToken);
        await SqliteSession.ConfigureReadOnlyAsync(connection, cancellationToken);
        using var transaction = connection.BeginTransaction(deferred: true);
        await using var marker = connection.CreateCommand();
        marker.Transaction = transaction;
        marker.CommandText = "SELECT updated_at FROM settings WHERE key = $key AND value = $generation;";
        AddParameter(marker, "$key", LedgerActivationKey);
        AddParameter(marker, "$generation", ActiveCodexUsageLedgerGeneration.ToString(CultureInfo.InvariantCulture));
        DateTimeOffset? switchedAt = await marker.ExecuteScalarAsync(cancellationToken) is string recorded
            ? ParseStoredTimestamp(recorded) : null;
        var snapshot = await ReadCodexUsageDecompositionAsync(
            connection, transaction, DateTimeOffset.MinValue, now, zone, cancellationToken);
        var recent = new CodexUsageDecompositionBucket();
        foreach (var bucket in snapshot.Buckets)
            if (string.CompareOrdinal(bucket.Day, firstDay) >= 0) recent.Accumulate(bucket);

        var change = new CodexLedgerChange(ActiveCodexUsageLedgerGeneration, switchedAt,
            switchedAt is null ? "not_switched" : ActiveCodexUsageLedgerGeneration == 2 ? "switched" : "rolled_back",
            now, zone.Id,
            "代际 1 按累计计数的精确增量统计。代际 2 按原生响应去重，补回压缩、分支和子代理等调用，"
            + "同时更正旧计数偏差、扣除重放。两代总量只作对照，不相加。",
            Period(null, snapshot.Totals), Period(sevenDays, recent));
        return (change, snapshot);

        CodexLedgerChangePeriod Period(DateTimeOffset? start, CodexUsageDecompositionBucket totals) =>
            new(start, now, totals.LegacyTokens, totals.EffectiveTokens,
                ActiveCodexUsageLedgerGeneration == 2 ? totals.EffectiveTokens : totals.LegacyTokens,
                totals.EffectiveTokens - totals.LegacyTokens, totals.Residual, totals.Changes());
    }
}
