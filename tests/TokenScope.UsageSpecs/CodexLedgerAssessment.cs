using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Storage;

// Opt-in D-01 gate on a private, frozen database+WAL copy. No initialization,
// event identifiers or conversation content are needed to audit the buckets.
internal static class CodexLedgerAssessment
{
    internal static async Task RunAsync(string database, DateTimeOffset until, string output)
    {
        var clock = Stopwatch.StartNew();
        var repository = new TelemetryRepository(database);
        var (change, detail) = await repository.ReadLedgerComparisonAsync(until, CancellationToken.None);
        var elapsed = clock.ElapsedMilliseconds;
        var generation = change.ActiveLedgerGeneration;
        var expected = detail.Buckets.ToDictionary(b => (b.Day, b.Model, b.ServiceTier),
            b => generation == 1 ? b.LegacyTokens : b.EffectiveTokens);
        var actual = new Dictionary<(string, string?, string?), long>();
        await using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        await db.OpenAsync();
        await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            SELECT observed_at, model, service_tier, delta_total_tokens, origin
            FROM ({TelemetryRepository.BuildCodexUsageRowsSql(windowEndParameter: "$end")})
            """;
        cmd.Parameters.AddWithValue("$end", until.UtcDateTime.ToString("O"));
        long recent = 0, total = 0;
        var origins = new Dictionary<string, int>();
        using var reader = await cmd.ExecuteReaderAsync();
        while (reader.Read())
        {
            var at = reader.GetDateTimeOffset(0);
            var day = at.LocalDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var key = (day, reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2));
            var tokens = reader.GetInt64(3);
            var origin = reader.GetString(4);
            origins[origin] = origins.GetValueOrDefault(origin) + 1;
            actual[key] = actual.GetValueOrDefault(key) + tokens;
            if (at >= change.Last7Days.From!.Value) recent += tokens;
            total += tokens;
        }

        var different = actual.Keys.Union(expected.Keys)
            .Where(key => actual.GetValueOrDefault(key) != expected.GetValueOrDefault(key))
            .Select(key => new { day = key.Item1, model = key.Item2, tier = key.Item3,
                actual = actual.GetValueOrDefault(key), expected = expected.GetValueOrDefault(key) }).ToArray();
        var residuals = detail.Buckets.Count(b => b.Residual != 0);
        var archive = await repository.ReadCalibrationAsync(until, CancellationToken.None);
        var calibration = new { spans = archive.Spans.Count, journal = archive.Journal.Count,
            scores = archive.Scores.Count, events = archive.Events.Count };
        Console.WriteLine($"Generation {generation} read-only calibration: {JsonSerializer.Serialize(calibration)}");
        var result = new { generation, origins, total, recent, calibration, comparisonMs = elapsed, elapsedMs = clock.ElapsedMilliseconds,
            buckets = detail.Buckets.Count, residuals, different, change, detail };
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(result, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Console.WriteLine($"Generation {generation}: all={total}, last7Days={recent}, buckets={detail.Buckets.Count}, " +
                          $"different={different.Length}, residuals={residuals}, comparisonMs={elapsed}.");
        if (total != change.Lifetime.ActiveTokens || recent != change.Last7Days.ActiveTokens
            || residuals != 0 || different.Length != 0 || change.Lifetime.ResidualTokens != 0 || change.Last7Days.ResidualTokens != 0)
            throw new InvalidOperationException("The active usage view and the ledger-change comparison disagree.");
    }
}
