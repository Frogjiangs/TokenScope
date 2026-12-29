using Microsoft.Data.Sqlite;
using TokenScope.Core.Storage;

/// <summary>The first and the last moment of all usage, read from a small window, equal those of the whole history.</summary>
internal static class UsageEndsSpecs
{
    private static readonly DateTimeOffset At = new(2026, 12, 28, 9, 0, 0, TimeSpan.Zero);

    public static async Task EndsEqualWholeHistoryAsync()
    {
        var (both, none, apart) = (0, 0, 0);
        await RandomSeeds.RunAsync("ends of the usage", 60, async seed =>
        {
            var random = new Random(seed);
            var root = Directory.CreateTempSubdirectory("usage-ends-");
            try
            {
                var path = Path.Combine(root.FullName, "codex.db");
                await new TelemetryRepository(path).InitializeAsync();
                await using var db = new SqliteConnection($"Data Source={path};Pooling=False");
                await db.OpenAsync();
                // Mostly records that do not count, some of them far outside of those that do.
                var span = random.Next(3) switch { 0 => 2, 1 => 40, _ => 400 };
                var counting = random.Next(4) == 0 ? 0 : random.Next(1, 6);
                for (var n = 0; n < 24; n++)
                {
                    var counts = n < counting;
                    var at = At.AddDays(-random.NextDouble() * span * (counts ? .3 : 1) - (counts ? span * random.NextDouble() * .5 : 0));
                    await using var sql = db.CreateCommand();
                    sql.CommandText = random.Next(2) == 0
                        ? """
                          INSERT INTO codex_response_ledger
                              (issuer,response_id,content_fingerprint,ledger_epoch,session_id,turn_id,observed_at,source_path,source_ordinal,
                               source_line_offset,input_tokens,cached_input_tokens,cache_write_input_tokens,output_tokens,
                               reasoning_output_tokens,total_tokens,session_kind,inserted_at)
                          VALUES ('issuer',$id,'fp',$epoch,'s','t',$at,'file',$n,$n,8,0,0,2,0,10,'main',$at);
                          """
                        : """
                          INSERT INTO token_samples
                              (event_key,raw_event_key,logical_event_key,token_ordinal,semantic_fingerprint,provider,session_id,observed_at,
                               input_tokens,cached_input_tokens,cache_write_input_tokens,output_tokens,reasoning_output_tokens,total_tokens,
                               delta_input_tokens,delta_cached_input_tokens,delta_cache_write_input_tokens,delta_output_tokens,
                               delta_reasoning_output_tokens,delta_total_tokens,is_baseline,provenance,quality_epoch)
                          VALUES ($id,$id,$id,$n,$id,'codex','old',$at,8,0,0,2,0,10,8,0,0,2,0,10,$baseline,$provenance,$quality);
                          """;
                    sql.Parameters.AddWithValue("$id", "r" + n);
                    sql.Parameters.AddWithValue("$n", n);
                    sql.Parameters.AddWithValue("$epoch", TelemetryRepository.CodexResponseLedgerEpoch - (counts ? 0 : 1));
                    sql.Parameters.AddWithValue("$quality", TelemetryRepository.CurrentQualityEpoch);
                    sql.Parameters.AddWithValue("$baseline", counts ? 0 : 1);
                    sql.Parameters.AddWithValue("$provenance", "LocalExact");
                    sql.Parameters.AddWithValue("$at", at.UtcDateTime.ToString("O"));
                    await sql.ExecuteNonQueryAsync();
                }

                async Task<string?> WholeAsync(string order)
                {
                    await using var sql = db.CreateCommand();
                    sql.CommandText = $"SELECT observed_at FROM ({TelemetryRepository.BuildCodexUsageRowsSql()}) ORDER BY observed_at {order} LIMIT 1;";
                    return await sql.ExecuteScalarAsync() as string;
                }

                var whole = (await WholeAsync("ASC"), await WholeAsync("DESC"));
                var ends = await TelemetryRepository.ReadCodexUsageEndsAsync(db, default);
                if (ends != whole) throw new InvalidOperationException($"seed {seed}: {ends}, but the whole history has {whole}.");
                if (whole.Item1 is null) Interlocked.Increment(ref none);
                else if (whole.Item1 == whole.Item2) Interlocked.Increment(ref both);
                else Interlocked.Increment(ref apart);
            }
            finally { SqliteConnection.ClearAllPools(); root.Delete(true); }
        });
        if (apart < 15 || none < 5) throw new InvalidOperationException($"The histories prove little: {apart} with two ends, {both} with one, {none} with none.");
        Console.WriteLine($"PASS ends of the usage: {apart} histories with two ends, {both} with one moment, {none} without usage");
    }
}
