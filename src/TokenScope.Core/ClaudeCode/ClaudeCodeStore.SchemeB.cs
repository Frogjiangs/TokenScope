using Microsoft.Data.Sqlite;

namespace TokenScope.Core.ClaudeCode;

public sealed partial class ClaudeCodeStore
{
    internal sealed record SchemeBUsage(ClaudeSchemeBModel[] Models, ClaudeSchemeBMinute[] Flow,
        long? Exact, bool Unsplit, string[] Reasons);

    internal sealed record SchemeBRest(long? Unassigned, long? Other, string[] Reasons, DateTimeOffset[] Invalid);

    private static long? SafeCount(decimal count, HashSet<string> reasons)
    {
        if (count is >= 0 and <= 9_007_199_254_740_991m) return (long)count;
        reasons.Add("overflow");
        return null;
    }

    private sealed class ModelTotals
    {
        internal decimal Input, Read, Five, Hour, Unsplit, Output, Subagent, Today;
        internal decimal? Side, SideUsd;
        internal decimal Total => Input + Read + Five + Hour + Unsplit + Output;
        internal readonly HashSet<string> Reasons = [];

        internal ClaudeSchemeBModel ToModel(string model)
        {
            long? Safe(decimal count) => SafeCount(count, Reasons);
            return new(model is "" or "unknown" or "<unknown>" ? null : model, Safe(Total), Safe(Subagent),
                new(Safe(Input), Safe(Read), Safe(Five), Safe(Hour), Safe(Unsplit), Safe(Output)), Reasons.ToArray())
                { Today = Safe(Today), Side = Side is { } side ? Safe(side) : null, SideUsd = SideUsd };
        }
    }

    // Match evidence to the adopted tuple, not the newest observation. Group by
    // message before accumulating: conflicting evidence cannot multiply usage.
    internal static async Task<SchemeBUsage> ReadSchemeBUsageAsync(SqliteConnection connection,
        SqliteTransaction tx, DateTimeOffset at, string account16, DateTimeOffset? through,
        DateTimeOffset[] invalid, CancellationToken token, TimeZoneInfo? zone = null, IEnumerable<ClaudeSideRow>? side = null)
    {
        zone ??= TimeZoneInfo.Local;
        // The same midnight as in the overview.
        var today = Domain.AnalyticsCalendar.Midnight(TimeZoneInfo.ConvertTime(at, zone).Date, zone);
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        // Two days of responses first, then their accounts: an account's own
        // responses are its whole history. CROSS JOIN keeps this order, and
        // the plus sign keeps the grouping from choosing the index instead.
        command.CommandText = $"""
            SELECT m.observed_at,m.model,m.is_sidechain,m.input_tokens,m.cache_read_tokens,m.output_tokens,
                   m.cache_write_5m_tokens,m.cache_write_1h_tokens,COUNT(e.split_kind),MIN(e.split_kind),
                   EXISTS(SELECT 1 FROM cc_write_evidence_v1 AS old WHERE old.message_key=m.message_key)
            FROM cc_messages AS m
            CROSS JOIN cc_message_attribution AS a ON a.message_key=m.message_key
            LEFT JOIN cc_write_evidence_v1 AS e ON e.message_key=m.message_key
              AND m.cache_write_5m_tokens=e.write_5m_tokens+e.write_unsplit_tokens
              AND m.cache_write_1h_tokens=e.write_1h_tokens
            WHERE a.account=$account16 AND m.observed_at >= $from AND m.observed_at < $to
              AND {TokenScope.Core.Analytics.DeepSeekUsage.ClaudeOnly("m.model")}
            GROUP BY +m.message_key;
            """;
        AddParameter(command, "$account16", account16);
        AddParameter(command, "$from", Format(at.AddHours(-48)));
        AddParameter(command, "$to", Format(at));
        var models = new Dictionary<string, ModelTotals>(StringComparer.Ordinal);
        // Whole minutes, as the overview draws them: the first holds the start of the hour, the last one ends now.
        var start = new DateTimeOffset(at.AddHours(-1).UtcTicks / TimeSpan.TicksPerMinute * TimeSpan.TicksPerMinute, TimeSpan.Zero);
        var buckets = new decimal[(at.UtcTicks - 1 - start.UtcTicks) / TimeSpan.TicksPerMinute + 1];
        var seen = new bool[buckets.Length];
        await using var rows = await command.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
        {
            var time = ParseTime(rows.GetString(0));
            var model = rows.GetString(1);
            if (model is "unknown" or "<unknown>") model = "";
            if (!models.TryGetValue(model, out var totals)) models[model] = totals = new();
            var input = rows.GetInt64(3);
            var read = rows.GetInt64(4);
            var output = rows.GetInt64(5);
            var five = rows.GetInt64(6);
            var hour = rows.GetInt64(7);
            var matches = rows.GetInt64(8);
            var split = matches == 1 ? rows.GetString(9) : null;
            totals.Input += input;
            totals.Read += read;
            totals.Output += output;
            if (split == "split")
            {
                totals.Five += five;
                totals.Hour += hour;
            }
            else
            {
                totals.Unsplit += (decimal)five + hour;
                totals.Reasons.Add(matches switch
                {
                    0 => rows.GetBoolean(10) ? "missing_evidence" : "legacy_ttl",
                    1 when split == "total_only" => five == 0 ? "ttl_not_provided" : "unsplit_write",
                    _ => "ttl_conflict"
                });
            }
            var count = (decimal)input + read + output + five + hour;
            if (rows.GetBoolean(2)) totals.Subagent += count;
            if (time >= today) totals.Today += count;
            if (time < start || time >= at) continue;
            var bucket = (int)((time - start).Ticks / TimeSpan.TicksPerMinute);
            buckets[bucket] += count;
            seen[bucket] = true;
        }

        foreach (var (time, _, _, model, _, timed, used) in (side ?? []).Where(row => row.Account == account16 && row.At >= at.AddHours(-48) && row.At < at))
        {
            if (!models.TryGetValue(model, out var totals)) models[model] = totals = new();
            totals.Input += used.Input;
            totals.Read += used.CacheRead;
            totals.Five += used.Write5m;
            totals.Hour += used.Write1h;
            totals.Output += used.Output;
            totals.Side = (totals.Side ?? 0) + used.Total;
            totals.SideUsd = (totals.SideUsd ?? 0) + used.Usd;
            if (time >= today) totals.Today += used.Total;
            // Of the others only the turn is known, not the minute.
            if (!timed || time < start) continue;
            var bucket = (int)((time - start).Ticks / TimeSpan.TicksPerMinute);
            buckets[bucket] += used.Total;
            seen[bucket] = true;
        }

        var reasons = new HashSet<string>();
        var invalidMinutes = invalid.Where(t => t >= start && t < at)
            .Select(t => (int)((t - start).Ticks / TimeSpan.TicksPerMinute)).ToHashSet();
        var flow = new ClaudeSchemeBMinute[buckets.Length];
        for (var i = 0; i < flow.Length; i++)
        {
            var from = start.AddMinutes(i);
            var to = from.AddMinutes(1) < at ? from.AddMinutes(1) : at;
            var gap = invalidMinutes.Contains(i) ? "invalid_usage"
                : through is null || to > through ? "collector_lag" : null;
            var value = !seen[i] && gap is not null ? null : SafeCount(buckets[i], reasons);
            flow[i] = new(from, to, value, value is null && seen[i] ? "overflow" : gap);
        }
        var data = models.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => pair.Value.ToModel(pair.Key)).ToArray();
        foreach (var model in data) reasons.UnionWith(model.Reasons);
        if (invalid.Length != 0) reasons.Add("invalid_usage");
        if (through is null || through < at) reasons.Add("collector_lag");
        var exact = models.Count == 0 && reasons.Count != 0 ? null : SafeCount(models.Values.Sum(m => m.Total), reasons);
        return new(data, flow, exact, models.Values.Any(x => x.Unsplit > 0), reasons.ToArray());
    }

    internal static async Task<SchemeBRest> ReadSchemeBRestAsync(SqliteConnection connection, SqliteTransaction tx,
        DateTimeOffset at, string? school, string? personal, bool complete, CancellationToken token, IEnumerable<ClaudeSideRow>? side = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = $"""
            SELECT a.account,m.input_tokens,m.output_tokens,m.cache_read_tokens,m.cache_write_5m_tokens,m.cache_write_1h_tokens
            FROM cc_messages AS m LEFT JOIN cc_message_attribution AS a ON a.message_key=m.message_key
            WHERE m.observed_at >= $from AND m.observed_at < $to
              AND (a.account IS NULL OR (a.account IS NOT $school AND a.account IS NOT $personal))
              AND {TokenScope.Core.Analytics.DeepSeekUsage.ClaudeOnly("m.model")};
            SELECT observed_at FROM cc_invalid_usage_v1 WHERE observed_at >= $from AND observed_at < $to;
            """;
        AddParameter(command, "$school", school);
        AddParameter(command, "$personal", personal);
        AddParameter(command, "$from", Format(at.AddHours(-48)));
        AddParameter(command, "$to", Format(at));
        decimal? unassigned = null, other = null;
        await using var rows = await command.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
        {
            var usage = (decimal)rows.GetInt64(1) + rows.GetInt64(2) + rows.GetInt64(3) + rows.GetInt64(4) + rows.GetInt64(5);
            if (rows.IsDBNull(0)) unassigned = (unassigned ?? 0) + usage;
            else other = (other ?? 0) + usage;
        }
        foreach (var row in side ?? [])
        {
            if (row.At < at.AddHours(-48) || row.At >= at) continue;
            if (row.Account is null) unassigned = (unassigned ?? 0) + row.Tokens.Total;
            else if (row.Account != school && row.Account != personal) other = (other ?? 0) + row.Tokens.Total;
        }
        List<DateTimeOffset> invalid = [];
        await rows.NextResultAsync(token);
        while (await rows.ReadAsync(token)) invalid.Add(ParseTime(rows.GetString(0)));
        var reasons = new HashSet<string>();
        if (invalid.Count > 0) reasons.Add("invalid_usage");
        if (!complete) reasons.Add("collector_lag");
        var incomplete = reasons.Count != 0;
        long? Count(decimal? value) => value is null && incomplete ? null : SafeCount(value ?? 0, reasons);
        return new(Count(unassigned), Count(other), reasons.ToArray(), invalid.ToArray());
    }
}
