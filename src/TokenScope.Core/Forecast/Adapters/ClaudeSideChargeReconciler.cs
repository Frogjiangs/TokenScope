using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.ClaudeCode.Forecast;
using TokenScope.Core.Forecast.Adapters;

namespace TokenScope.Core.Forecast.Adapters
{
    internal readonly record struct ClaudeCostSnapshot(DateTimeOffset At, DateTimeOffset RecordedAt, decimal TotalUsd);
    internal readonly record struct ClaudeLedgerEntry(DateTimeOffset At, DateTimeOffset RecordedAt, decimal Usd);
    internal sealed record ClaudeCostSession(string SessionKey, bool Settleable,
        IReadOnlyList<ClaudeCostSnapshot> Snapshots, IReadOnlyList<ClaudeLedgerEntry> Ledger);
    internal readonly record struct ClaudeSettlement(string Account, string? Org, string? Model,
        UnifiedCall? Charge, (DateTimeOffset From, DateTimeOffset To)? Gap);

    internal static class ClaudeSideChargeReconciler
    {
        private const decimal Tolerance = 0.005m;

        internal static IReadOnlyList<ClaudeSettlement> Settle(
            ClaudeSnapshot snapshot, ClaudeQuotaEvidence evidence, CancellationToken token)
        {
            if (snapshot.Side.Length == 0 && evidence.CostSessions.Count == 0) return [];
            var result = new List<ClaudeSettlement>();
            var owners = snapshot.Calls
                .Where(c => c.Account is not null && evidence.Messages.TryGetValue(c.Key, out var info)
                    && info.RecordedAt <= snapshot.K)
                .Select(c => (evidence.Messages[c.Key].SessionKey, Account: c.Account!, c.Org))
                .Distinct().ToLookup(x => x.SessionKey, StringComparer.Ordinal);
            var side = snapshot.Side.ToLookup(x => evidence.SideSessions.GetValueOrDefault(x.Key) ?? "",
                StringComparer.Ordinal);
            var charges = new Dictionary<string, UnifiedCall>(StringComparer.Ordinal);
            foreach (var group in evidence.CostSessions.GroupBy(x => x.SessionKey, StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                // cc_side_calls only stores the short session hash. An ambiguous
                // match cannot identify which full-session counter to debit.
                if (group.Count() != 1) continue;
                var session = group.First();
                if (!session.Settleable) continue;
                var states = session.Snapshots.Where(x => x.At <= snapshot.T && x.RecordedAt <= snapshot.K).ToArray();
                if (states.Length < 2) continue;
                var calls = side[session.SessionKey].ToArray();
                if (calls.Any(x => x.Model is not null && !ClaudeModelPricing.TryGetPrice(x.Model, out _))) continue;
                var ledger = session.Ledger.Where(x => x.At <= snapshot.T && x.RecordedAt <= snapshot.K)
                    .OrderBy(x => x.At).ToArray();

                // Preserve ingestion order. A stale replay cannot close a bracket.
                if (states.Where((s, i) => s.TotalUsd < 0 || i > 0 && s.At < states[i - 1].At).Any()) continue;
                int first = 0, entry = 0, next = 0;
                while (first < states.Length)
                {
                    var last = first;
                    while (last + 1 < states.Length && states[last + 1].TotalUsd >= states[last].TotalUsd - Tolerance)
                        last++;
                    // A restart resets the reported counter only. The ledger cursor already
                    // points just after the previous segment's final snapshot.
                    var start = entry;
                    while (entry < ledger.Length && ledger[entry].At <= states[last].At) entry++;
                    decimal residual = states[last].TotalUsd;
                    var visible = states[last].RecordedAt;
                    for (var j = start; j < entry; j++)
                    {
                        residual -= ledger[j].Usd;
                        visible = ClaudeSnapshot.Max(visible, ledger[j].RecordedAt);
                    }

                    // Ignore transient residuals from a partly written main message. Only a
                    // real, bracketed side call can receive a charge, even for tiny WebFetch fees.
                    decimal allocated = 0m;
                    while (next < calls.Length && calls[next].At <= states[first].At) next++;
                    var cursor = start;
                    while (cursor < entry && ledger[cursor].At <= states[first].At) cursor++;
                    for (var k = first + 1; k <= last; k++)
                    {
                        var previous = states[k - 1];
                        var current = states[k];
                        // R(k) - R(k-1) = C(k) - C(k-1) - ledger(previous, current].
                        var delta = current.TotalUsd - previous.TotalUsd;
                        while (cursor < entry && ledger[cursor].At <= current.At) delta -= ledger[cursor++].Usd;
                        var from = next;
                        while (next < calls.Length && calls[next].At <= current.At) next++;
                        if (next == from || delta <= 0 || residual <= 0) continue;
                        var available = ClaudeSnapshot.Max(visible, previous.RecordedAt, current.RecordedAt);
                        allocated += Allocate(calls[from..next], delta, residual, available, charges);
                    }
                    // A settled bracket cannot explain the rest of the segment's balance.
                    if (residual - allocated > Tolerance && states[first].At < states[last].At)
                    {
                        foreach (var owner in owners[session.SessionKey])
                            result.Add(new(owner.Account, owner.Org, null, null, (states[first].At, states[last].At)));
                    }
                    first = last + 1;
                }
            }

            // Choose one outcome per side call after reconciliation. Missing snapshots,
            // resets, unpriced sessions and undecided ownership cannot create token rows.
            foreach (var s in snapshot.Side)
            {
                var gap = (s.At, s.At.AddSeconds(120));
                if (s.AccountKey is { } account)
                {
                    result.Add(charges.TryGetValue(s.Key, out var charge)
                        ? new(account, s.OrgKey, s.Model, charge, null)
                        : new(account, s.OrgKey, s.Model, null, gap));
                }
                else if (evidence.SideSessions.TryGetValue(s.Key, out var key))
                {
                    foreach (var owner in owners[key])
                        result.Add(new(owner.Account, owner.Org, s.Model, null, gap));
                }
            }
            return result;
        }

        /// <summary>
        /// The calls with their own usage, and for each turn what is left of its report after those and the messages: that is
        /// what the calls without a record have used. A turn that does not add up is left alone until it does.
        /// The unified forecast does not take these in yet: it is misled by the many short stretches they open.
        /// </summary>
        /// <param name="turns">By conversation, in the order of time.</param>
        internal static ClaudeSideBook SettleTurns(IReadOnlyList<ClaudeTurnWindow> turns,
            IReadOnlyList<ClaudeSideAttempt> calls, IReadOnlyList<ClaudeSideToolUse> tools)
        {
            var usage = new List<ClaudeSideUsage>();
            var settled = new HashSet<string>(StringComparer.Ordinal);
            var callsOf = calls.ToLookup(x => x.SessionKey, StringComparer.Ordinal);
            var toolsOf = tools.ToLookup(x => x.SessionKey, StringComparer.Ordinal);
            var closed = new List<ClaudeTurnWindow>();
            foreach (var session in turns.GroupBy(x => x.SessionKey, StringComparer.Ordinal))
            {
                var windows = new List<ClaudeTurnWindow>();
                foreach (var turn in session)
                {
                    foreach (var x in callsOf[session.Key])
                        if (x is { Usage: { } used, CompletedAt: { } at } && Within(turn, at)) Add(turn.Rest, x.Model, -used);
                    // A response at the end of a turn can be reported in one and dated in the other. Only both together add up.
                    if (windows.Count > 0 && turn.Joined && (Negative(turn) || Negative(windows[^1])) && Merged(windows[^1], turn) is { } both)
                        windows[^1] = both;
                    else windows.Add(turn);
                }

                for (var i = 0; i < windows.Count; i++)
                {
                    var turn = windows[i];
                    if (Negative(turn)) continue;
                    var rest = turn.Rest.Where(x => x.Value.Any && ClaudeModelPricing.TryGetPrice(x.Key, out _)).ToArray();
                    // It looks like a response the ledger does not have yet. It is a call without a record once the
                    // conversation was read beyond this turn, and the next one adds up without it. After a turn that was missed
                    // it can also be an agent's response from between the two, which the ledger does have.
                    if (rest.Any(x => x.Value.Cached)
                        && !(!turn.Missed && turn.Passed && i + 1 < windows.Count && !Negative(windows[i + 1]))) continue;
                    var ended = callsOf[session.Key].Where(x => x is { Usage: null, CompletedAt: { } at } && Within(turn, at)).ToArray();
                    // The messages say whose the turn was, also where the calls of the conversation are of nobody known.
                    var accounts = ended.Where(x => x.Account is not null).Select(x => x.Account).Concat(turn.Accounts).Distinct().Take(2).ToArray();
                    if (rest.Any(x => x.Value.Usd <= 0m)) continue;
                    var account = accounts is [{ } one] ? one : null;

                    foreach (var (model, left) in rest)
                    {
                        var source = left.Cached ? "unrecorded" : left.Searches > 0 ? "WebSearch" : "WebFetch";
                        var moments = left.Cached ? [] : ended.Where(x => x.Answered && x.Model == model)
                            .Select(x => x.CompletedAt!.Value).Order().ToArray();
                        if (moments.Length == 0 && !left.Cached)
                            moments = toolsOf[session.Key].Where(x => Within(turn, x.At) && x.Name == source
                                && (source == "WebFetch" || x.Model == model)).Select(x => x.At).Order().ToArray();
                        if (moments.Length == 0)
                            usage.Add(new(session.Key, account, model, source, null, turn.From, turn.To, turn.RecordedAt, left, null));
                        // The sum is exact. Calls of one kind and model cost about the same, so each moment gets an even part.
                        for (var n = 0; n < moments.Length; n++)
                            usage.Add(new(session.Key, account, model, source, null, moments[n], moments[n], turn.RecordedAt,
                                left.Part(n, moments.Length), null));
                    }
                    // Of nobody known, or of two, it is in the totals like the messages. For the limit of an account it stays open.
                    if (rest.Length > 0 && account is null) continue;
                    settled.UnionWith(ended.Select(x => x.Key));
                    closed.Add(turn);
                }
            }

            var ownersOf = turns.Where(x => x.Accounts is { Count: 1 }).ToLookup(x => x.SessionKey, StringComparer.Ordinal);
            foreach (var x in calls)
                if (x is { Usage: { } used, CompletedAt: { } at })
                {
                    var account = x.Account ?? ownersOf[x.SessionKey].FirstOrDefault(turn => Within(turn, at))?.Accounts.Single();
                    usage.Add(new(x.SessionKey, account, x.Model, x.Source ?? "other", x.Plugin, at, at, x.RecordedAt, used, x.Key));
                    if (account is not null) settled.Add(x.Key);
                }

            var closedOf = closed.ToLookup(x => x.SessionKey, StringComparer.Ordinal);
            var open = tools.Where(x => x.Name == "WebSearch" && !closedOf[x.SessionKey].Any(turn => Within(turn, x.At))
                && !callsOf[x.SessionKey].Any(call => call.Source == x.Name && call.At >= x.At)).ToArray();
            return new(usage.OrderBy(x => x.At).ToArray(), settled, open);

            static bool Within(ClaudeTurnWindow turn, DateTimeOffset at) => at > turn.From && at <= turn.To;
            static bool Negative(ClaudeTurnWindow turn) => turn.Rest.Values.Any(x => x.Negative);
            static void Add(Dictionary<string, ClaudeSideTokens> to, string model, ClaudeSideTokens used) =>
                to[model] = to.GetValueOrDefault(model) + used;
            static ClaudeTurnWindow? Merged(ClaudeTurnWindow first, ClaudeTurnWindow second)
            {
                var both = new ClaudeTurnWindow
                {
                    SessionKey = first.SessionKey, From = first.From, To = second.To, Joined = first.Joined, Missed = first.Missed, Passed = second.Passed,
                    RecordedAt = ClaudeSnapshot.Max(first.RecordedAt, second.RecordedAt), Rest = new(first.Rest, StringComparer.Ordinal)
                };
                foreach (var (model, used) in second.Rest) Add(both.Rest, model, used);
                both.Accounts.UnionWith(first.Accounts);
                both.Accounts.UnionWith(second.Accounts);
                return Negative(both) ? null : both;
            }
        }

        private static decimal Allocate(ClaudeSideFact[] bracket, decimal delta, decimal residual,
            DateTimeOffset available, Dictionary<string, UnifiedCall> charges)
        {
            if (residual <= Tolerance && !bracket.All(x => x.Kind.Equals("WebFetch", StringComparison.OrdinalIgnoreCase)))
                return 0m;
            // Quarantined copies or mixed owners cannot share an inferred dollar amount.
            if (bracket.Any(x => x.AccountKey is null || x.AccountKey != bracket[0].AccountKey
                || x.OrgKey != bracket[0].OrgKey)) return 0m;
            foreach (var s in bracket)
                available = ClaudeSnapshot.Max(available, s.RecordedAt, s.EvidenceThrough);
            var weight = bracket.Sum(Weight);
            var left = delta;
            for (var i = 0; i < bracket.Length; i++)
            {
                var s = bracket[i];
                // The split is estimated. Assign the remainder to the final call to preserve the exact total.
                var amount = i == bracket.Length - 1 ? left : delta * Weight(s) / weight;
                left -= amount;
                charges.Add(s.Key, new(s.At, "claude", s.Model ?? "(unknown)", "standard",
                    0, 0, 0, 0, 0, AvailableAt: available, SideChargeUsd: amount));
            }
            return delta;
        }

        private static decimal Weight(ClaudeSideFact call) => call.Kind.ToLowerInvariant() switch
        {
            "compact" => 0.9m,
            "keep-warm" when call.EstimatedUsd is > 0 => call.EstimatedUsd.Value,
            "fork" => 0.5m,
            "webfetch" => 0.004m,
            _ => 0.113m
        };
    }
}

namespace TokenScope.Core.ClaudeCode
{
    public sealed partial class ClaudeQuotaSignalStore
    {
        // Use the same WAL snapshot and native attribution path as ReadForecastInputAsync.
        // The extra joins are private to the unified adapter and never change the ledger.
        internal async Task<ClaudeQuotaEvidence> ReadUnifiedQuotaAsync(
            DateTimeOffset asOf, bool live, CancellationToken token)
        {
            var t = asOf.ToUniversalTime();
            var input = new ClaudeForecastInput(t, t) { Live = live };
            if (ForecastBindings is not { } bindings) return new(input);
            await using var group = await OpenSnapshotGroupAsync(4, token);
            var since = t.AddDays(-35);
            var db = new NativeRead(group.Primary.Db, group.Primary.Tx, t, t, bindings.Identities, since);
            List<ClaudeIdentityLink> links;
            List<ClaudeIdentityBridge> bridges;
            List<ClaudePlanFact> profiles;
            List<ClaudeReadingFact> readings;
            List<(ClaudeSideFact Fact, string Session)> side;
            NativeRead.Meter meter;
            if (group.Parallel is { Length: 3 } extra)
            {
                var metaTask = Task.Run(async () =>
                {
                    var l = await db.LinksAsync(token);
                    var b = await db.BridgesAsync(l, live ? bindings.Logins : null, token);
                    var (p, r) = await db.SignalsAsync(l, token);
                    var s = await db.SideAsync(live, token);
                    return (l, b, p, r, s);
                }, token);
                var meterTask = new NativeRead(extra[0].Db, extra[0].Tx, t, t, bindings.Identities, since)
                    .ResponsesParallelAsync(
                        new NativeRead(extra[1].Db, extra[1].Tx, t, t, bindings.Identities, since),
                        new NativeRead(extra[2].Db, extra[2].Tx, t, t, bindings.Identities, since),
                        includeMessages: true,
                        token);
                await Task.WhenAll(metaTask, meterTask);
                (links, bridges, profiles, readings, side) = await metaTask;
                meter = await meterTask;
            }
            else
            {
                links = await db.LinksAsync(token);
                bridges = await db.BridgesAsync(links, live ? bindings.Logins : null, token);
                (profiles, readings) = await db.SignalsAsync(links, token);
                meter = await db.ResponsesAsync(token, includeMessages: true);
                side = await db.SideAsync(live, token);
            }
            var (messages, sessions) = await ReadUnifiedCostsAsync(
                group.Primary.Db, group.Primary.Tx, t, since, meter.Charges, token, meter.Messages);
            await group.CommitAsync(token);
            return new(input with
            {
                Links = links, Bridges = bridges, Profiles = profiles, Readings = readings,
                Calls = meter.Calls, Decisions = meter.Decisions,
                SideCalls = side.ConvertAll(x => NativeRead.Estimated(x.Fact, meter.Main.GetValueOrDefault(x.Session)))
            })
            {
                Messages = messages, CostSessions = sessions,
                SideSessions = side.ToDictionary(x => x.Fact.Key, x => x.Session, StringComparer.Ordinal)
            };
        }

        internal static async Task<(Dictionary<string, ClaudeMessageInfo> Messages, List<ClaudeCostSession> Sessions)>
            ReadUnifiedCostsAsync(SqliteConnection connection, SqliteTransaction tx, DateTimeOffset asOf, DateTimeOffset since,
                IReadOnlyDictionary<long, string> charges, CancellationToken token,
                Dictionary<string, ClaudeMessageInfo>? precomputedMessages = null)
        {
            static DateTimeOffset Time(SqliteDataReader row, int index) => ClaudeQuotaSignalKeys.ParseTime(row.GetString(index));
            await using var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='cc_cost_state_snapshots';";
            var hasSnapshots = await command.ExecuteScalarAsync(token) is not null;
            command.Parameters.AddWithValue("$t", ClaudeQuotaSignalKeys.Format(asOf));
            command.Parameters.AddWithValue("$since", ClaudeQuotaSignalKeys.Format(since));
            var snapshots = new Dictionary<string, List<ClaudeCostSnapshot>>(StringComparer.Ordinal);
            // Old ledgers retain only the last total in cc_sessions. It is not a
            // timestamped pair and must never be used to invent an opening balance.
            if (hasSnapshots)
            {
                command.CommandText = """
                    SELECT session_id,observed_at,recorded_at,total_cost_usd
                    FROM cc_cost_state_snapshots
                    WHERE observed_at <= $t AND recorded_at <= $t AND session_id IN (
                        SELECT session_id FROM cc_cost_state_snapshots
                        WHERE observed_at BETWEEN $since AND $t AND recorded_at <= $t)
                    ORDER BY id;
                    """;
                await using var rows = await command.ExecuteReaderAsync(token);
                while (await rows.ReadAsync(token))
                {
                    var session = rows.GetString(0);
                    if (!snapshots.TryGetValue(session, out var list)) snapshots.Add(session, list = []);
                    list.Add(new(Time(rows, 1), Time(rows, 2), rows.GetDecimal(3)));
                }
            }

            // Fast path: ResponsesAsync already populated per-charge Messages in the same
            // observation pass. When no cost-state snapshots exist, skip the duplicate 35d scan.
            if (precomputedMessages is not null && snapshots.Count == 0)
                return (precomputedMessages, []);

            // Reconstruct the accepted revision visible at K. When precomputedMessages is
            // supplied, only query sessions that actually have cost snapshots (including
            // older messages, subagents and foreign models in those sessions).
            command.CommandText = precomputedMessages is not null
                ? """
                    SELECT m.rowid,m.session_id,m.observed_at,m.model,m.speed,o.first_seen_at,
                           o.input_tokens,o.output_tokens,o.cache_write_5m_tokens,o.cache_write_1h_tokens,
                           o.cache_read_tokens,o.web_search_requests
                    FROM cc_messages m
                    JOIN cc_message_observations o ON o.rowid=(
                        SELECT a.rowid FROM cc_message_observations a
                        WHERE a.message_key=m.message_key AND a.first_seen_at <= $t AND
                          (a.accepted=1 OR (a.accepted IS NULL AND (
                            a.origin='stored-before-provenance' OR
                            (a.source_path=m.source_path AND a.rowid=(
                                SELECT MIN(x.rowid) FROM cc_message_observations x
                                WHERE x.message_key=m.message_key AND x.source_path=m.source_path)) OR
                            (a.input_tokens=m.input_tokens AND a.output_tokens=m.output_tokens AND
                             a.cache_write_5m_tokens=m.cache_write_5m_tokens AND a.cache_write_1h_tokens=m.cache_write_1h_tokens
                             AND a.cache_read_tokens=m.cache_read_tokens AND a.web_search_requests=m.web_search_requests))))
                        ORDER BY CASE WHEN a.accepted=1 THEN a.rowid END DESC,a.first_seen_at DESC,a.rowid DESC LIMIT 1)
                    WHERE m.observed_at <= $t
                      AND m.session_id IN (SELECT value FROM json_each($sessions));
                    """
                : """
                    WITH wanted(id) AS (
                        SELECT rowid FROM cc_messages WHERE observed_at BETWEEN $since AND $t
                        UNION ALL
                        SELECT rowid FROM cc_messages WHERE observed_at < $since
                          AND session_id IN (SELECT value FROM json_each($sessions)))
                    SELECT m.rowid,m.session_id,m.observed_at,m.model,m.speed,o.first_seen_at,
                           o.input_tokens,o.output_tokens,o.cache_write_5m_tokens,o.cache_write_1h_tokens,
                           o.cache_read_tokens,o.web_search_requests
                    FROM wanted w JOIN cc_messages m ON m.rowid=w.id
                    JOIN cc_message_observations o ON o.rowid=(
                        SELECT a.rowid FROM cc_message_observations a
                        WHERE a.message_key=m.message_key AND a.first_seen_at <= $t AND
                          (a.accepted=1 OR (a.accepted IS NULL AND (
                            a.origin='stored-before-provenance' OR
                            (a.source_path=m.source_path AND a.rowid=(
                                SELECT MIN(x.rowid) FROM cc_message_observations x
                                WHERE x.message_key=m.message_key AND x.source_path=m.source_path)) OR
                            (a.input_tokens=m.input_tokens AND a.output_tokens=m.output_tokens AND
                             a.cache_write_5m_tokens=m.cache_write_5m_tokens AND a.cache_write_1h_tokens=m.cache_write_1h_tokens
                             AND a.cache_read_tokens=m.cache_read_tokens AND a.web_search_requests=m.web_search_requests))))
                        ORDER BY CASE WHEN a.accepted=1 THEN a.rowid END DESC,a.first_seen_at DESC,a.rowid DESC LIMIT 1);
                    """;
            command.Parameters.AddWithValue("$sessions", JsonSerializer.Serialize(snapshots.Keys));
            var messages = precomputedMessages ?? new Dictionary<string, ClaudeMessageInfo>(StringComparer.Ordinal);
            var ledger = snapshots.Keys.ToDictionary(x => x, _ => new List<ClaudeLedgerEntry>(), StringComparer.Ordinal);
            var unpriced = new HashSet<string>(StringComparer.Ordinal);
            var keys = new Dictionary<string, string>(StringComparer.Ordinal);
            await using var row = await command.ExecuteReaderAsync(token);
            while (await row.ReadAsync(token))
            {
                var session = row.GetString(1);
                if (!keys.TryGetValue(session, out var key))
                {
                    if (ClaudeQuotaSignalKeys.ShortHash(session) is not { } shortKey) continue;
                    keys.Add(session, key = shortKey);
                }
                var received = Time(row, 5);
                var searches = row.GetInt64(11);
                if (precomputedMessages is null && charges.TryGetValue(row.GetInt64(0), out var charge))
                    messages.Add(charge, new(key, searches, received));
                if (!ledger.TryGetValue(session, out var entries)) continue;
                var usd = ClaudeModelPricing.Estimate(row.GetString(3), row.GetInt64(6), row.GetInt64(7),
                    row.GetInt64(8), row.GetInt64(9), row.GetInt64(10), NullableString(row, 4), searches);
                if (usd is null) unpriced.Add(session);
                else entries.Add(new(Time(row, 2), received, usd.Value));
            }

            var sessions = new List<ClaudeCostSession>();
            foreach (var (session, states) in snapshots)
                if (ClaudeQuotaSignalKeys.ShortHash(session) is { } sessionKey)
                    sessions.Add(new(sessionKey, !unpriced.Contains(session), states, ledger[session]));
            return (messages, sessions);
        }
    }
}
