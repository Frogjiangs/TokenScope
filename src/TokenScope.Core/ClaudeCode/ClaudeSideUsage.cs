using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Forecast.Adapters;

namespace TokenScope.Core.ClaudeCode;

/// <summary>Counted use of one model. The amount is what the price list gives for it.</summary>
internal readonly record struct ClaudeSideTokens(long Input, long Output, long Write5m, long Write1h, long CacheRead,
    long Searches, decimal Usd = 0m)
{
    /// <summary>Every response of a conversation reads or writes the cache. A search or a page never does.</summary>
    public bool Cached => (Write5m | Write1h | CacheRead) != 0;
    public bool Any => (Input | Output | Write5m | Write1h | CacheRead | Searches) != 0;
    /// <summary>Everything that was read or written, as every page counts it.</summary>
    public long Total => Input + Output + Write5m + Write1h + CacheRead;
    public bool Negative => Input < 0 || Output < 0 || Write5m < 0 || Write1h < 0 || CacheRead < 0 || Searches < 0;

    public static ClaudeSideTokens operator +(ClaudeSideTokens a, ClaudeSideTokens b) => new(a.Input + b.Input, a.Output + b.Output,
        a.Write5m + b.Write5m, a.Write1h + b.Write1h, a.CacheRead + b.CacheRead, a.Searches + b.Searches, a.Usd + b.Usd);
    public static ClaudeSideTokens operator -(ClaudeSideTokens a) =>
        new(-a.Input, -a.Output, -a.Write5m, -a.Write1h, -a.CacheRead, -a.Searches, -a.Usd);

    /// <summary>Part <paramref name="index"/> of <paramref name="count"/> even parts, which add up to the whole.</summary>
    public ClaudeSideTokens Part(int index, int count)
    {
        long Of(long all) => (long)((decimal)all * (index + 1) / count) - (long)((decimal)all * index / count);
        return new(Of(Input), Of(Output), Of(Write5m), Of(Write1h), Of(CacheRead), Of(Searches),
            Usd * (index + 1) / count - Usd * index / count);
    }
}

/// <summary>
/// The end of a turn as Claude Code reports it to T3 Code: what every call since the last such report has used, by model.
/// That includes the calls no transcript has. The totals are those of the conversation, before and after.
/// </summary>
internal sealed record ClaudeTurnResult(string ResultId, string SessionId, string? Instance, DateTimeOffset StartedAt,
    DateTimeOffset At, double OpeningUsd, double ClosingUsd, IReadOnlyDictionary<string, ClaudeSideTokens> Models);

/// <summary>A side call Claude Code has written down: when it was sent, when it came back and, for some, what it used.</summary>
internal sealed record ClaudeSideAttempt(string Key, string SessionKey, DateTimeOffset At, DateTimeOffset? CompletedAt,
    DateTimeOffset RecordedAt, string? Account, string Model, string? Source, string? Plugin, ClaudeSideTokens? Usage, bool Answered);

/// <summary>A search or a page the conversation asked for.</summary>
internal sealed record ClaudeSideToolUse(string SessionKey, DateTimeOffset At, string? Account, string Model, string Name);

/// <summary>
/// Use of an account that the messages of its conversations do not have. <see cref="From"/> is before <see cref="At"/>
/// when only the turn is known. The call is known when Claude Code itself wrote the usage of that one down.
/// </summary>
internal sealed record ClaudeSideUsage(string SessionKey, string? Account, string Model, string Source, string? Plugin,
    DateTimeOffset From, DateTimeOffset At, DateTimeOffset RecordedAt, ClaudeSideTokens Tokens, string? CallKey);

/// <summary>What a turn has reported, less what the messages between it and the turn before account for.</summary>
internal sealed class ClaudeTurnWindow
{
    public required string SessionKey { get; init; }
    public required DateTimeOffset From { get; init; }
    public required DateTimeOffset To { get; set; }
    public required DateTimeOffset RecordedAt { get; set; }
    /// <summary>The totals go on where the turn before ended, so nothing was used between the two that neither has.</summary>
    public required bool Joined { get; init; }
    /// <summary>A turn before this one was not read, and this report has what agents still used after the end of that one.</summary>
    public required bool Missed { get; init; }
    public required Dictionary<string, ClaudeSideTokens> Rest { get; init; }
    /// <summary>Whose the messages are. Null stands for those not yet assigned.</summary>
    public HashSet<string?> Accounts { get; } = [];
    /// <summary>The conversation has a later message, so its file was read beyond this turn.</summary>
    public bool Passed { get; set; }
}

/// <summary>
/// Everything known of side calls in a period, for whoever counts them. It is worked out from the reports and the
/// messages in one reading and nothing of it is stored, so the messages and this always add up to what was reported.
/// </summary>
/// <param name="Usage">In the order of time.</param>
/// <param name="Settled">The recorded calls whose usage is in there. Those of a turn that added up without them used nothing.</param>
/// <param name="Open">Searches the conversation asked for that neither a record nor a settled turn covers.</param>
internal sealed record ClaudeSideBook(IReadOnlyList<ClaudeSideUsage> Usage, IReadOnlySet<string> Settled,
    IReadOnlyList<ClaudeSideToolUse> Open)
{
    internal static ClaudeSideBook Empty { get; } = new([], new HashSet<string>(), []);

    /// <param name="known">Only what had been recorded by then.</param>
    /// <param name="only">Only these conversations, each by its name and by the short key of it. No other one changes what they used.</param>
    internal static async Task<ClaudeSideBook> ReadAsync(SqliteConnection db, SqliteTransaction? transaction,
        DateTimeOffset from, DateTimeOffset to, DateTimeOffset known, CancellationToken token, IReadOnlyCollection<string>? only = null)
    {
        await using var command = db.CreateCommand();
        command.Transaction = transaction;
        // A ledger another version has written may be without them.
        command.CommandText = """
            SELECT COUNT(*) FROM sqlite_schema WHERE name IN ('cc_side_calls','cc_side_call_usage',
                'cc_side_tool_uses','cc_turn_usage','claude_signal_decisions','cc_message_attribution','cc_messages');
            """;
        if (Convert.ToInt64(await command.ExecuteScalarAsync(token)) != 7) return Empty;
        command.Parameters.AddWithValue("$from", ClaudeCodeStore.Format(from));
        // The turn that was running at the end reports after it.
        command.Parameters.AddWithValue("$until", ClaudeCodeStore.Format(to.AddDays(1)));
        command.Parameters.AddWithValue("$known", ClaudeCodeStore.Format(known));
        if (only is not null) command.Parameters.AddWithValue("$only", JsonSerializer.Serialize(only));

        var turns = await TurnsAsync(command, from, only is not null, token);
        await SubtractMessagesAsync(command, turns, token);
        var windows = turns.ConvertAll(static x => x.Window);
        foreach (var window in windows)
            if (window.From < from) from = window.From;
        command.Parameters["$from"].Value = ClaudeCodeStore.Format(from);
        // A call belongs to the moment its answer came.
        command.Parameters.AddWithValue("$sent", ClaudeCodeStore.Format(from.AddDays(-1)));
        var calls = await AttemptsAsync(command, only is not null, token);
        calls.RemoveAll(x => (x.CompletedAt ?? x.At) <= from);
        // Without a turn nothing is settled by what a conversation asked for.
        if (only is not null) command.Parameters["$from"].Value = ClaudeCodeStore.Format(windows.Count == 0 ? to : windows.Min(static x => x.From));
        return ClaudeSideChargeReconciler.SettleTurns(windows, calls, await ToolsAsync(command, token));
    }

    // Every turn that ended after the start, and of each conversation the one before those. This is asked for each round of a
    // limit, so it must not read the turns of other rounds: + keeps the names of the conversations from leading the search.
    internal const string TurnsOfPeriod = $"""
        SELECT t.result_id, t.session_id, t.started_at, t.observed_at, t.opening_cost_usd, t.closing_cost_usd, t.recorded_at,
               t.model, t.input_tokens, t.output_tokens, t.cache_write_5m_tokens, t.cache_write_1h_tokens, t.cache_read_tokens,
               t.web_search_requests, t.cost_usd
        FROM (SELECT p.session_id, (SELECT MAX(b.observed_at) FROM cc_turn_usage b
                  WHERE b.session_id = p.session_id AND b.observed_at <= $from AND b.recorded_at <= $known) AS before
              FROM ({ConversationsOfPeriod}) p) s
        JOIN cc_turn_usage t ON t.session_id = s.session_id AND t.observed_at >= IFNULL(s.before, $from)
        WHERE t.observed_at <= $until AND t.recorded_at <= $known
        ORDER BY t.session_id, t.observed_at, t.result_id;
        """;

    private const string ConversationsOfPeriod = """
        SELECT DISTINCT +session_id AS session_id FROM cc_turn_usage
                  WHERE observed_at > $from AND observed_at <= $until AND recorded_at <= $known
        """;

    private static async Task<List<(string Session, ClaudeTurnWindow Window)>> TurnsAsync(
        SqliteCommand command, DateTimeOffset from, bool only, CancellationToken token)
    {
        command.CommandText = only ? TurnsOfPeriod.Replace(ConversationsOfPeriod, "SELECT value AS session_id FROM json_each($only)", StringComparison.Ordinal)
            : TurnsOfPeriod;
        var turns = new List<(string, ClaudeTurnWindow)>();
        (string Id, string Session, DateTimeOffset At, double Closing) last = default;
        ClaudeTurnWindow? window = null;
        await using var row = await command.ExecuteReaderAsync(token);
        while (await row.ReadAsync(token))
        {
            var (id, session, at) = (row.GetString(0), row.GetString(1), ClaudeCodeStore.ParseTime(row.GetString(3)));
            if (id != last.Id)
            {
                var follows = session == last.Session;
                var joined = follows && Math.Abs(row.GetDouble(4) - last.Closing) < 1e-6;
                var start = joined ? last.At : ClaudeCodeStore.ParseTime(row.GetString(2));
                if (follows && last.At > start) start = last.At;
                last = (id, session, at, row.GetDouble(5));
                window = null;
                if (at <= from || ClaudeQuotaSignalKeys.ShortHash(session) is not { } key) continue;
                window = new()
                {
                    SessionKey = key, From = start, To = at, Joined = joined, Missed = !joined && row.GetDouble(4) > 1e-6,
                    Rest = new(StringComparer.Ordinal),
                    RecordedAt = ClaudeCodeStore.ParseTime(row.GetString(6))
                };
                turns.Add((session, window));
            }
            window?.Rest.Add(row.GetString(7), Tokens(row, 8) with { Usd = (decimal)row.GetDouble(14) });
        }
        return turns;
    }

    private static async Task SubtractMessagesAsync(SqliteCommand command,
        List<(string Session, ClaudeTurnWindow Window)> turns, CancellationToken token)
    {
        if (turns.Count == 0) return;
        command.Parameters.AddWithValue("$turns", JsonSerializer.Serialize(turns.Select(static x =>
            new[] { x.Session, ClaudeCodeStore.Format(x.Window.From), ClaudeCodeStore.Format(x.Window.To) })));
        command.CommandText = $"""
            SELECT w.key, m.model, SUM(m.input_tokens), SUM(m.output_tokens), SUM(m.cache_write_5m_tokens),
                   SUM(m.cache_write_1h_tokens), SUM(m.cache_read_tokens), SUM(m.web_search_requests),
                   TOTAL(m.cost_usd), substr(a.account, 1, {ClaudeQuotaSignalKeys.HashLength})
            FROM json_each($turns) w
            CROSS JOIN cc_messages m ON m.session_id = json_extract(w.value, '$[0]')
                AND m.observed_at > json_extract(w.value, '$[1]') AND m.observed_at <= json_extract(w.value, '$[2]')
            LEFT JOIN cc_message_attribution a ON a.message_key = m.message_key
            GROUP BY w.key, m.model, 10;
            """;
        await using (var row = await command.ExecuteReaderAsync(token))
            while (await row.ReadAsync(token))
            {
                var window = turns[row.GetInt32(0)].Window;
                var model = ClaudeModelPricing.NormalizeModel(row.GetString(1));
                var used = Tokens(row, 2);
                window.Rest[model] = window.Rest.GetValueOrDefault(model)
                    + -(used with { Usd = (decimal)row.GetDouble(8) + used.Searches * ClaudeModelPricing.WebSearchUsdPerRequest });
                window.Accounts.Add(row.IsDBNull(9) ? null : row.GetString(9));
            }

        command.CommandText = """
            SELECT value, (SELECT MAX(observed_at) FROM cc_messages WHERE session_id = value)
            FROM (SELECT DISTINCT json_extract(value, '$[0]') AS value FROM json_each($turns));
            """;
        var latest = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        await using (var row = await command.ExecuteReaderAsync(token))
            while (await row.ReadAsync(token))
                if (!row.IsDBNull(1)) latest[row.GetString(0)] = ClaudeCodeStore.ParseTime(row.GetString(1));
        foreach (var (session, window) in turns)
            window.Passed = latest.TryGetValue(session, out var at) && at > window.To;
    }

    private static async Task<List<ClaudeSideAttempt>> AttemptsAsync(SqliteCommand command, bool only, CancellationToken token)
    {
        command.CommandText = $"""
            SELECT s.call_key, s.session_key, s.observed_at, u.completed_at,
                   MAX(IFNULL(s.recorded_at, ''), IFNULL(u.recorded_at, ''), IFNULL(d.recorded_at, '')),
                   CASE WHEN d.reason IS NULL THEN d.account_key END, s.model, s.source, s.plugin,
                   u.input_tokens, u.output_tokens, u.cache_write_5m_tokens, u.cache_write_1h_tokens, u.cache_read_tokens,
                   u.web_search_requests, u.speed, IFNULL(u.answered, 0)
            FROM cc_side_calls s
            LEFT JOIN cc_side_call_usage u ON u.call_key = s.call_key AND u.recorded_at <= $known
            LEFT JOIN claude_signal_decisions d ON d.id = (
                SELECT id FROM claude_signal_decisions WHERE event_key = s.call_key AND recorded_at <= $known ORDER BY id DESC LIMIT 1)
            WHERE s.observed_at > $sent AND s.observed_at <= $until AND IFNULL(s.recorded_at, '') <= $known
                {(only ? "AND s.session_key IN (SELECT value FROM json_each($only))" : "")};
            """;
        var calls = new List<ClaudeSideAttempt>();
        await using var row = await command.ExecuteReaderAsync(token);
        while (await row.ReadAsync(token))
        {
            string? Text(int column) => row.IsDBNull(column) ? null : row.GetString(column);
            var model = ClaudeModelPricing.NormalizeModel(row.GetString(6));
            ClaudeSideTokens? usage = null;
            if (!row.IsDBNull(9))
            {
                var used = Tokens(row, 9);
                // Without a price it stays an open call.
                if (ClaudeModelPricing.Estimate(model, used.Input, used.Output, used.Write5m, used.Write1h, used.CacheRead, Text(15),
                        used.Searches) is { } usd) usage = used with { Usd = usd };
            }
            var at = ClaudeCodeStore.ParseTime(row.GetString(2));
            calls.Add(new(row.GetString(0), row.GetString(1), at, Text(3) is { } done ? ClaudeCodeStore.ParseTime(done) : null,
                Text(4) is { Length: > 0 } recorded ? ClaudeCodeStore.ParseTime(recorded) : at, Text(5), model, Text(7), Text(8), usage,
                row.GetInt64(16) != 0));
        }
        return calls;
    }

    private static async Task<List<ClaudeSideToolUse>> ToolsAsync(SqliteCommand command, CancellationToken token)
    {
        command.CommandText = $"""
            SELECT m.session_id, t.observed_at, substr(a.account, 1, {ClaudeQuotaSignalKeys.HashLength}), m.model, t.name
            FROM cc_side_tool_uses t JOIN cc_messages m ON m.message_key = t.message_key
            LEFT JOIN cc_message_attribution a ON a.message_key = t.message_key
            WHERE t.observed_at > $from AND t.observed_at <= $until AND t.recorded_at <= $known;
            """;
        var tools = new List<ClaudeSideToolUse>();
        await using var row = await command.ExecuteReaderAsync(token);
        while (await row.ReadAsync(token))
            if (ClaudeQuotaSignalKeys.ShortHash(row.GetString(0)) is { } session)
                tools.Add(new(session, ClaudeCodeStore.ParseTime(row.GetString(1)), row.IsDBNull(2) ? null : row.GetString(2),
                    ClaudeModelPricing.NormalizeModel(row.GetString(3)), row.GetString(4)));
        return tools;
    }

    private static ClaudeSideTokens Tokens(SqliteDataReader row, int first) => new(row.GetInt64(first), row.GetInt64(first + 1),
        row.GetInt64(first + 2), row.GetInt64(first + 3), row.GetInt64(first + 4), row.GetInt64(first + 5));
}
