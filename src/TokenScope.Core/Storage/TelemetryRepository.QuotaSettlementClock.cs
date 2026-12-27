using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    // Measure only a response whose own token_count announced the new level.
    // The first hit per exact reset second is a superset of possible crossings;
    // the analytical window sweep will discard jitter repeats and lower readings.
    // Both ledger generations must consult the same native clock, not the
    // legacy observation time (which would trivially give a delay of zero).
    private static void ReadCrossingLags(SqliteConnection db, SqliteTransaction tx,
        List<ForecastReading> readings, DateTimeOffset until, bool live, CancellationToken token,
        HashSet<(string?, string, string, string, int, DateTimeOffset, double)>? measured = null)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT COUNT(*) FROM sqlite_master WHERE type='table'
                AND name IN ('codex_response_token_pairs','codex_response_ledger')
            """;
        if (Convert.ToInt32(cmd.ExecuteScalar()) != 2) return;
        // Seek the exact count pair first, then the response PK prefix.
        // Unary + keeps the TEXT session equality as a residual check:
        // otherwise SQLite scans the whole session for every crossing.
        // Keep all fingerprint variants so a second match disqualifies the lag.
        cmd.CommandText = """
            SELECT r.observed_at, r.inserted_at
            FROM codex_response_token_pairs p
            CROSS JOIN codex_response_ledger r
                ON r.issuer=p.issuer AND r.response_id=p.response_id AND +r.session_id=p.session_id
            WHERE p.session_id=$session AND p.token_count_observed_at=$countAt
              AND r.observed_at <= $until AND (NOT $live OR r.inserted_at <= $until)
            """;
        AddParameter(cmd, "$until", until.UtcDateTime.ToString("O"));
        AddParameter(cmd, "$live", live);
        var session = cmd.Parameters.Add("$session", SqliteType.Text);
        var at = cmd.Parameters.Add("$countAt", SqliteType.Text);
        cmd.Prepare();
        var potential = new Dictionary<(string? Account, string Limit, string Plan, string Window,
            int Minutes, DateTimeOffset Reset, double Used), int>();
        for (var i = 0; i < readings.Count; i++)
        {
            var row = readings[i];
            if (row.Session is null || !(row.Used > 0) || row.Source != "codex_rollout") continue;
            var key = (row.Account, row.Limit, row.Plan, row.Window, row.Minutes, row.Reset, row.Used);
            // An earlier read has measured the first reading of this level.
            if (measured?.Contains(key) == true) continue;
            if (!potential.TryGetValue(key, out var first) || row.At < readings[first].At) potential[key] = i;
        }
        foreach (var i in potential.Values)
        {
            token.ThrowIfCancellationRequested();
            var r = readings[i];
            session.Value = r.Session!;
            at.Value = r.At.UtcDateTime.ToString("O");
            using var result = cmd.ExecuteReader();
            if (!result.Read()) continue;
            var lag = r.At - ReadMeterTime(result, 0);
            var known = live ? Latest(Arrival(r), ReadMeterTime(result, 1)) : Arrival(r);
            if (lag >= TimeSpan.Zero && !result.Read()) readings[i] = r with { ResponseLag = lag, AvailableAt = known };
        }
    }
}
