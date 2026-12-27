using System.Globalization;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    // Called only by the subagent tab. One SELECT holds totals, ownership and
    // response evidence on one SQLite snapshot. Do not depend on the current
    // page of tasks, the activity ranking's range/limit, or the forecast.
    internal async Task<TodaySubagentUsage> GetTodaySubagentUsageAsync(
        DateTimeOffset to, bool showTitles, CancellationToken token = default)
    {
        var today = GetUsageSummaryBoundaries(to).Today;
        await using var db = await OpenAsync(token);
        await using var command = db.CreateCommand();
        command.CommandText = $"""
            WITH RECURSIVE
            {BuildTaskBundleCtesSql()},
            day_usage AS MATERIALIZED (
                SELECT origin, usage_key, session_id, observed_at, model, model_source,
                       session_kind, delta_total_tokens AS tokens
                FROM ({BuildCodexUsageRowsSql("$today", "$until")})
                WHERE delta_total_tokens > 0
            ),
            totals AS (
                SELECT COALESCE(SUM(tokens), 0) AS exact_tokens,
                       COALESCE(SUM(tokens) FILTER (WHERE session_kind='subagent'), 0) AS sub_tokens,
                       COALESCE(SUM(tokens) FILTER (WHERE session_kind IN ('root','fork')), 0) AS other_tokens
                FROM day_usage
            ),
            traced AS MATERIALIZED (
                SELECT d.*, COUNT(*) OVER (PARTITION BY origin, session_id, observed_at) AS same_time_rows
                FROM day_usage d
                WHERE session_kind IS NULL OR session_kind NOT IN ('root','fork')
            ),
            -- A token-count timestamp is a lookup key, not proof that every
            -- positive delta represents one call. Require one row each way.
            matches AS (
                SELECT t.origin, t.usage_key, r.parent_session_id, r.root_session_id,
                       r.record_model, r.total_tokens
                FROM traced t
                JOIN codex_response_token_pairs p
                  ON p.session_id=t.session_id AND p.token_count_observed_at=t.observed_at
                JOIN codex_response_ledger r
                  ON r.issuer=p.issuer AND r.response_id=p.response_id
                    AND r.session_id=t.session_id AND r.ledger_epoch={CodexResponseLedgerEpoch}
                WHERE t.origin='legacy_sample'
                UNION ALL
                SELECT t.origin, t.usage_key, r.parent_session_id, r.root_session_id,
                       r.record_model, r.total_tokens
                FROM traced t
                JOIN codex_response_ledger r
                  ON r.session_id=t.session_id AND r.observed_at=t.observed_at
                    AND r.issuer || ':' || r.response_id=t.usage_key
                    AND r.ledger_epoch={CodexResponseLedgerEpoch}
                WHERE t.origin='response'
            ),
            evidence AS MATERIALIZED (
                SELECT origin, usage_key, COUNT(*) AS candidates,
                       MIN(parent_session_id) AS parent_id, MIN(root_session_id) AS root_id,
                       MIN(record_model) AS record_model, MIN(total_tokens) AS amount
                FROM matches GROUP BY origin, usage_key
            ),
            linked AS (
                SELECT t.*, e.candidates, e.amount, e.record_model,
                       CASE WHEN e.candidates=1 THEN NULLIF(LOWER(e.root_id), LOWER(t.session_id)) END AS root_key,
                       CASE WHEN m.unresolved_parent=0 AND m.is_auxiliary=1 THEN m.task_key END AS catalog_key,
                       CASE WHEN p.unresolved_parent=0 AND p.task_key<>LOWER(t.session_id) THEN p.task_key END AS parent_key
                FROM traced t
                LEFT JOIN evidence e ON e.origin=t.origin AND e.usage_key=t.usage_key
                LEFT JOIN task_members m ON m.provider='codex' AND m.member_session_key=LOWER(t.session_id)
                LEFT JOIN task_members p ON p.provider='codex' AND e.candidates=1
                    AND p.member_session_key=LOWER(COALESCE(e.parent_id,e.root_id))
            )
            SELECT totals.exact_tokens, totals.sub_tokens, totals.other_tokens, l.session_id, l.observed_at,
                   l.tokens, l.session_kind, l.model, l.model_source, l.origin, l.same_time_rows,
                   l.candidates, l.amount, l.record_model, l.catalog_key, l.parent_key, l.root_key,
                   COALESCE(title.manual_alias, CASE WHEN $titles THEN title.official_title END)
            FROM totals
            LEFT JOIN linked l ON 1
            LEFT JOIN task_title_keys title ON title.provider='codex'
                AND title.session_key=COALESCE(l.catalog_key, l.parent_key);
            """;
        AddParameter(command, "$today", today.UtcDateTime.ToString("O"));
        AddParameter(command, "$until", to.UtcDateTime.ToString("O"));
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(command, "$titles", showTitles);
        var entries = new List<SubagentEntry>();
        long exact = 0, subagents = 0, other = 0;
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            exact = reader.GetInt64(0);
            subagents = reader.GetInt64(1);
            other = reader.GetInt64(2);
            if (!reader.IsDBNull(3)) entries.Add(ReadSubagentEntry(reader));
        }

        var rows = entries.GroupBy(x => (x.Task, x.Title, x.Session, x.Model, x.Source,
                x.ParentIssue, x.MeterIssue, x.RoleIssue, Hour: x.At.ToUnixTimeSeconds() / 3600))
            .Select(group =>
            {
                var k = group.Key;
                var reasons = new[] { k.RoleIssue, k.ParentIssue, k.MeterIssue }.OfType<string>().ToArray();
                var status = k.RoleIssue is not null ? "unverified" : reasons.Length == 0 ? "attributed" : "unsplit";
                return new SubagentUsageRow(status, k.Task is null ? null : ShortTaskKey(k.Task), k.Title,
                    ShortTaskKey(k.Session), k.Model, k.Source, group.Min(x => x.At), group.Max(x => x.At),
                    group.Sum(x => x.Tokens), group.Count(), k.MeterIssue is null or "no_record_model"
                        ? group.Count() : null, reasons);
            })
            .OrderByDescending(row => row.LastAt).ThenBy(row => row.SessionKey, StringComparer.Ordinal)
            .ThenBy(row => row.ModelId, StringComparer.Ordinal).ToArray();
        long Sum(string status) => rows.Where(row => row.Status == status).Sum(row => row.Tokens);
        var attributed = Sum("attributed");
        var unsplit = Sum("unsplit");
        var unverified = Sum("unverified");
        if (attributed + unsplit != subagents || subagents + other + unverified != exact)
            throw new InvalidDataException("今日子代理明细与同一快照的精确账不符。");
        return new(today, to, TimeZoneInfo.Local.Id, ActiveCodexUsageLedgerGeneration, exact,
            subagents, attributed, unsplit, unverified, other, rows);
    }

    private sealed record SubagentEntry(string? Task, string? Title, string Session,
        string? Model, string Source, DateTimeOffset At, long Tokens,
        string? ParentIssue, string? MeterIssue, string? RoleIssue);

    private static SubagentEntry ReadSubagentEntry(SqliteDataReader r)
    {
        string? Text(int field) => r.IsDBNull(field) ? null : r.GetString(field);
        var role = Text(6) switch
        {
            "subagent" => null,
            "fork_ambiguous" => "fork_ambiguous",
            _ => "role_unverified"
        };
        var catalog = Text(14);
        var parent = Text(15);
        var root = Text(16);
        var task = catalog ?? parent;
        var conflict = catalog is not null && parent is not null && catalog != parent
            || root is not null && task is not null && root != task;
        if (conflict) task = null;
        var parentIssue = conflict ? "parent_conflict" : task is null ? "parent_missing" : null;
        var amount = r.GetInt64(5);
        var meter = r.IsDBNull(11) ? "unpaired"
            : r.GetInt64(11) != 1 || Text(9) == "legacy_sample" && r.GetInt64(10) != 1 ? "ambiguous_response"
            : r.GetInt64(12) != amount ? "amount_mismatch"
            : string.IsNullOrWhiteSpace(Text(13)) ? "no_record_model" : null;
        var model = meter == "ambiguous_response" ? null : Text(7);
        var source = model is null ? "unknown" : meter is null ? "record"
            : meter == "amount_mismatch" && !string.IsNullOrWhiteSpace(Text(13)) ? "unallocated_record"
            : Text(8) == "model_event" ? "model_event" : "turn_evidence";
        return new(task, task is null ? null : Text(17), r.GetString(3), model, source,
            DateTimeOffset.Parse(r.GetString(4), CultureInfo.InvariantCulture), amount, parentIssue, meter, role);
    }

    // Same suffix the task list uses for UUIDs. No response IDs, paths or prompts.
    private static string ShortTaskKey(string key) => Guid.TryParse(key, out var id)
        ? id.ToString("N")[^12..] : key[..Math.Min(key.Length, 12)];
}
