using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;
using TokenScope.Core.IO;

namespace TokenScope.Core.Storage;

/// <summary>
/// Forecast rows of the ledger, read once. A refresh reads the rows from a cut on again and takes the earlier
/// ones from memory, after the same snapshot has shown that none of them was added, withdrawn or reassigned.
/// Rows belong to a side of the cut by their own time, never by the order in which they arrived. The ledgers are
/// append-only, so it is enough to look at what was written since the last read: rows behind the last known row
/// number, and the sessions of rollout files that moved. The few tables that change in place are compared by
/// content. If anything lies before the cut, the caller reads the whole ledger.
/// </summary>
public sealed partial class TelemetryRepository
{
    // A response can reach the ledger some minutes after it was issued. Leave
    // that much open behind every read, and prove a new cut once an hour.
    private static readonly TimeSpan SettleAfter = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan SettleEvery = TimeSpan.FromMinutes(60);
    private static readonly TimeSpan SettleWithin = TimeSpan.FromHours(6);
    // After a night or a pause the rows since the cut are still a fraction of the ledger.
    private static readonly TimeSpan RefreshWithin = TimeSpan.FromDays(2);
    // Per-model steps look back two weeks, the open windows at most as far.
    internal static readonly TimeSpan ForecastHistory = TimeSpan.FromDays(14);

    // Null where the system names no file: nothing is then kept, and every read is a whole one.
    internal Func<string, string?> DatabaseIdentity { get; init; } = static path => SourceGeneration.TryRead(path)?.Identity;

    internal sealed record ForecastRead(ForecastInput Input)
    {
        // Null if the next read has to start over.
        public SettledForecast? Settled { get; init; }
        // The error that left it nothing to start from.
        public string? Failed { get; init; }
        // Series in the order in which the whole ledger lists them.
        public IReadOnlyList<(string? Account, string Limit, string Window)> Series { get; init; } = [];
    }

    // A gap keeps the position it has in the published list.
    internal readonly record struct ForecastGap(DateTimeOffset At, int Kind, UInt128 Place, int Slot) : IComparable<ForecastGap>
    {
        public const int Baseline = 0, Conflict = 1, Merge = 2, NativePair = 3, LegacyPair = 4, AliasPair = 5, CrossAliasPair = 6;
        public int CompareTo(ForecastGap other) => (Kind, Place, Slot).CompareTo((other.Kind, other.Place, other.Slot));
    }

    // Native rows are published by source key, then the legacy rows by number.
    internal readonly record struct ForecastPlaced(bool Legacy, UInt128 Place, ForecastReading Row) : IComparable<ForecastPlaced>
    {
        public int CompareTo(ForecastPlaced other) =>
            (Legacy, Place, Row.Window != "primary").CompareTo((other.Legacy, other.Place, other.Row.Window != "primary"));
    }

    private sealed record RecentForecast(DateTimeOffset Until, LegacyForecastMeter Legacy, NativeForecastMeter Native,
        MergedForecastMeter Meters, ForecastCallBatch[] Usage, List<ForecastCall> Calls)
    {
        public int Samples => Usage.Sum(part => part.Samples);
    }

    // What can change in place and decides about rows before the cut. Two
    // equal records mean that it did not.
    internal sealed record SettledProof(string Database, string Counts, string Pending, string Awaited, string Uncovered);

    // When a rollout file was last written to the ledger, and what the
    // response ledgers hold of a session before the cut.
    internal readonly record struct RolloutMark(string Session, DateTimeOffset Updated);
    internal readonly record struct SessionRows(long Responses, long Pairs, long Contexts, string? First);

    /// <summary>The rows before <see cref="Cut"/> that a refresh still needs, with the facts it has to check.</summary>
    internal sealed class SettledForecast
    {
        // Always a whole second: every spelling of a UTC time sorts correctly
        // against it, with any number of decimals.
        public required DateTimeOffset Cut { get; init; }
        public required DateTimeOffset Until { get; set; }
        internal List<ForecastReading> Readings { get; private set; } = [];
        internal List<ForecastCall> Calls { get; private set; } = [];
        internal List<ForecastCall> Samples { get; private set; } = [];
        internal List<ForecastBalance> Balances { get; private set; } = [];
        internal List<ForecastGap> Gaps { get; init; } = [];
        internal List<ForecastPlaced> Resetless { get; init; } = [];
        internal Dictionary<(string? Account, string Limit, string Window), ForecastPlaced> Series { get; init; } = [];
        internal HashSet<(string?, string, string, string, int, DateTimeOffset, double)> Levels { get; private set; } = [];
        internal HashSet<string> LegacyAccounts { get; init; } = [];
        internal HashSet<string> Pages { get; init; } = [];
        internal bool HasNative { get; init; }
        internal bool NamesNative { get; init; }
        internal bool SplitLegacy { get; init; }
        internal string[] Turns { get; init; } = [];
        internal string[] Undecided { get; init; } = [];
        internal Dictionary<string, bool> SampleSessions { get; init; } = [];
        internal long LastLink { get; init; }
        // As of the last read: the last row of each numbered ledger with a
        // digest of these rows, and every rollout file.
        internal (string Numbers, string Rows) End { get; set; }
        internal Dictionary<long, RolloutMark> Files { get; init; } = [];
        internal Dictionary<string, SessionRows> Sessions { get; private set; } = [];
        internal SettledProof? Proof { get; private set; }
        private object? _recent;
        private DateTimeOffset _open;

        internal int Rows => Readings.Count + Calls.Count + Samples.Count;

        // Rows added by the read that proved this cut, until Keep takes them.
        internal void Append(object recent, SettledProof proof, Dictionary<string, SessionRows> sessions, SettledForecast? earlier)
        {
            (_recent, Proof, Sessions) = (recent, proof, earlier?.Sessions ?? sessions);
            if (earlier is null) return;
            foreach (var (session, rows) in sessions) Sessions[session] = rows;
            (Readings, Calls, Samples, Balances, Levels) =
                (earlier.Readings, earlier.Calls, earlier.Samples, earlier.Balances, earlier.Levels);
        }

        /// <summary>Drop what no later refresh asks for: rows before both the open windows and the last two weeks.</summary>
        internal void Keep(DateTimeOffset open)
        {
            // Between two cuts nothing is added and no window closes.
            if (_recent is null && open == _open) return;
            _open = open;
            var from = Until - ForecastHistory;
            if (open < from) from = open;
            if (_recent is RecentForecast recent)
            {
                var (readings, calls) = (recent.Meters.Readings, recent.Calls);
                Readings.AddRange(readings.Where(r => r.At >= from && r.At < Cut).OrderBy(r => r.At.UtcTicks));
                Calls.AddRange(calls.Take(calls.Count - recent.Samples).Where(c => c.At >= from && c.At < Cut));
                Samples.AddRange(calls.Skip(calls.Count - recent.Samples).Where(c => c.At >= from && c.At < Cut));
                Balances.AddRange(recent.Meters.Balances.Where(b => b.At >= open && b.At < Cut).OrderBy(b => b.At.UtcTicks));
                _recent = null;
            }
            Readings = From(Readings, from, static r => r.At);
            Calls = From(Calls, from, static c => c.At);
            Samples = From(Samples, from, static c => c.At);
            Balances = From(Balances, open, static b => b.At);
            // The first row of a level measures its delay. Rows of a closed
            // window never come back, so its levels need no memory.
            Levels = [];
            for (var i = First(Readings, open, static r => r.At); i < Readings.Count; i++)
                if (CrossingLevel(Readings[i]) is { } level) Levels.Add(level);
        }

        // Rows are in time order. A list that shrank gives its memory back.
        private static List<T> From<T>(List<T> rows, DateTimeOffset from, Func<T, DateTimeOffset> at)
        {
            var first = First(rows, from, at);
            if (first == 0 && rows.Capacity - rows.Count <= rows.Count / 8 + 64) return rows;
            var kept = new List<T>(rows.Count - first);
            for (var i = first; i < rows.Count; i++) kept.Add(rows[i]);
            return kept;
        }

        internal static int First<T>(IReadOnlyList<T> rows, DateTimeOffset from, Func<T, DateTimeOffset> at)
        {
            int low = 0, high = rows.Count;
            while (low < high)
            {
                var middle = low + (high - low) / 2;
                if (at(rows[middle]) < from) low = middle + 1;
                else high = middle;
            }
            return low;
        }
    }

    private static (string? Account, string Limit, string Plan, string Window, int Minutes, DateTimeOffset Reset, double Used)?
        CrossingLevel(ForecastReading row) =>
        row.Session is null || !(row.Used > 0) || row.Source != "codex_rollout" ? null
            : (row.Account, row.Limit, row.Plan, row.Window, row.Minutes, row.Reset, row.Used);

    /// <summary>
    /// The ledger at <paramref name="until"/>, from <paramref name="settled"/> and the rows since its cut.
    /// Null with a reason if the snapshot does not prove the settled rows; nothing may then be reused.
    /// The input is the published one without rows that no calculation reads: readings, calls and balances
    /// are in time order, those of one instant in published order.
    /// </summary>
    internal Task<(ForecastRead? Read, string? Refused)> ReadForecastChangesAsync(
        SettledForecast settled, DateTimeOffset until, CancellationToken token) =>
        // SQLite answers on the calling thread.
        Task.Run(async () => await ReadChangesAsync(settled, until, token), token);

    private async Task<(ForecastRead? Read, string? Refused)> ReadChangesAsync(
        SettledForecast settled, DateTimeOffset until, CancellationToken token)
    {
        if (until < settled.Until) return (null, "clock");
        if (until - settled.Cut > RefreshWithin) return (null, "age");
        await using var db = await OpenForecastMeterDbAsync(token);
        using var pinned = await PinForecastMeterSnapshotAsync(db, live: true, token);
        var cursor = pinned with { From = settled.Cut };

        var proof = await ReadSettledProofAsync(cursor, settled, settled.Cut, until, token);
        if (proof is null || proof != settled.Proof || !await WrittenSinceCutAsync(cursor, settled, token)) return (null, "rows");
        if (!await LinksLeaveSettledRowsAsync(cursor, settled, token)) return (null, "links");

        var legacy = await ReadLegacyForecastMeterAsync(cursor, until, MeterRange.All, token);
        DeduplicateLegacyRollout(legacy.Readings, legacy.Rows);
        var native = await ReadNativeForecastMeterAsync(cursor, until, MeterRange.All, token);
        ForecastCallBatch[] usage = [await ReadForecastCallMetersAsync(cursor, until, MeterRange.All, token)];
        if (!native.Digests || !InTimeOrder(usage) || legacy.Readings.Exists(r => r.At < settled.Cut)
            || usage[0].First < settled.Cut) return (null, "order");

        var meters = MergeRecentForecastMeters(legacy, native, settled);
        // Settled legacy rows were matched against what was known of the
        // whole ledger then. A first named account changes their meaning.
        if ((native.Count != 0 || settled.HasNative) != settled.HasNative
            || meters.NamesNative != settled.NamesNative || meters.SplitLegacy != settled.SplitLegacy)
            return (null, "accounts");
        ReadCrossingLags(cursor.Db, cursor.Tx, meters.Readings, until, live: true, token, settled.Levels);
        var calls = PairCalls(usage, meters.Resets);

        var recent = new RecentForecast(until, legacy, native, meters, usage, calls);
        var next = until - settled.Cut < SettleEvery ? null
            : await SettleAsync(cursor, recent, settled, token);
        var read = new ForecastRead(Join(settled, recent)) { Series = OrderSeries(settled, meters), Settled = next ?? settled };
        settled.Until = until;
        return (read, null);
    }

    private static ForecastInput Join(SettledForecast settled, RecentForecast recent)
    {
        var meters = recent.Meters;
        var readings = new List<ForecastReading>(settled.Readings.Count + meters.Readings.Count);
        readings.AddRange(settled.Readings);
        readings.AddRange(meters.Readings.OrderBy(r => r.At.UtcTicks));
        var balances = new List<ForecastBalance>(settled.Balances.Count + meters.Balances.Count);
        balances.AddRange(settled.Balances);
        balances.AddRange(meters.Balances.OrderBy(b => b.At.UtcTicks));
        // The samples that no response covers follow every response.
        var responses = recent.Calls.Count - recent.Samples;
        var calls = new List<ForecastCall>(settled.Calls.Count + settled.Samples.Count + recent.Calls.Count);
        calls.AddRange(settled.Calls);
        calls.AddRange(recent.Calls.GetRange(0, responses));
        calls.AddRange(settled.Samples);
        calls.AddRange(recent.Calls.GetRange(responses, recent.Samples));
        return new(readings, calls, meters.Gaps.Concat(settled.Gaps).Order().Select(gap => gap.At).ToList(), balances,
            meters.Unanchored.MaxBy(r => r.At), meters.Unanchored);
    }

    private static (string?, string, string)[] OrderSeries(SettledForecast? settled, MergedForecastMeter meters) =>
        FirstPlaces(settled, meters, DateTimeOffset.MaxValue).OrderBy(entry => entry.Value).Select(entry => entry.Key).ToArray();

    private static Dictionary<(string? Account, string Limit, string Window), ForecastPlaced> FirstPlaces(
        SettledForecast? settled, MergedForecastMeter meters, DateTimeOffset before)
    {
        var first = settled is null ? [] : new Dictionary<(string?, string, string), ForecastPlaced>(settled.Series);
        for (var i = 0; i < meters.Readings.Count; i++)
        {
            var row = meters.Readings[i];
            if (row.At >= before) continue;
            var place = new ForecastPlaced(i >= meters.Natives, meters.Places[i], row);
            var key = (row.Account, row.Limit, row.Window);
            // The rows of one read already come in published order.
            if (!first.TryAdd(key, place) && settled is not null && place.CompareTo(first[key]) < 0) first[key] = place;
        }
        return first;
    }

    private static bool InTimeOrder(ForecastCallBatch[] usage)
    {
        DateTimeOffset? last = null, sample = null;
        foreach (var part in usage)
            for (var i = 0; i < part.Count; i++)
            {
                var at = part[i].At;
                if (i < part.Count - part.Samples)
                {
                    if (sample is not null || at < last) return false;
                    last = at;
                }
                else
                {
                    // Samples have no key to order those of one instant.
                    if (at <= sample) return false;
                    sample = at;
                }
            }
        return true;
    }

    private static DateTimeOffset WholeSecond(DateTimeOffset at) =>
        new(at.UtcTicks - at.UtcTicks % TimeSpan.TicksPerSecond, TimeSpan.Zero);

    /// <summary>
    /// Choose a new cut for the rows of this read and record what proves them. Null if some row before it can
    /// still change by the passing of time alone, or if the ledger has a form whose order cannot be restored.
    /// </summary>
    private async Task<SettledForecast?> SettleAsync(MeterCursor cursor, RecentForecast recent, SettledForecast? earlier,
        CancellationToken token)
    {
        var (until, legacy, native, meters, usage, _) = recent;
        if (ActiveCodexUsageLedgerGeneration != 2 || !native.Digests || !InTimeOrder(usage)
            || !await HasForecastLedgersAsync(cursor, token)) return null;
        var cut = WholeSecond(until - SettleAfter);
        foreach (var open in new[] { legacy.Open, native.Open }.Concat(usage.Select(part => part.Open)))
            if (open < cut) cut = WholeSecond(open.Value);
        // A response and its count belong to the same side.
        for (DateTimeOffset? last = null; last != cut;)
        {
            last = cut;
            foreach (var part in usage)
            {
                for (var i = 0; i < part.Count; i++)
                    if (part[i].At < cut && part[i].CountAt >= cut) cut = WholeSecond(part[i].At);
                foreach (var (at, count) in part.Reversed)
                    if (count < cut && at >= cut) cut = WholeSecond(count);
            }
        }
        if (until - cut > SettleWithin || earlier is not null && cut <= earlier.Cut) return null;

        var files = earlier?.Files ?? [];
        var touched = earlier is not null ? await ReadSessionsBetweenAsync(cursor, earlier.Cut, cut, token)
            : await ReadMovedSessionsAsync(cursor, files, token);
        var undecided = await ReadUndecidedAsync(cursor, earlier, cut, token);
        var lastLink = await ReadLinkPositionAsync(cursor, until, token);
        var sessions = new Dictionary<string, bool>(earlier?.SampleSessions ?? [], StringComparer.Ordinal);
        foreach (var (session, turn) in usage.SelectMany(part => part.SampleSessions))
            sessions[session] = turn || sessions.GetValueOrDefault(session);
        var next = new SettledForecast
        {
            Cut = cut, Until = until, HasNative = earlier?.HasNative == true || native.Count != 0,
            NamesNative = meters.NamesNative, SplitLegacy = meters.SplitLegacy, LastLink = lastLink,
            Gaps = [.. (earlier?.Gaps ?? []).Concat(meters.Gaps.Where(g => g.Kind != ForecastGap.Baseline && g.At < cut)).Order()],
            Resetless = Reduce((earlier?.Resetless ?? []).Concat(meters.Resetless.Where(r => r.Row.At < cut)).Order()),
            Series = FirstPlaces(earlier, meters, cut), Undecided = undecided, SampleSessions = sessions,
            LegacyAccounts = [.. earlier?.LegacyAccounts ?? [], .. legacy.Readings.Where(r => r.Reset != default && r.At < cut)
                .Select(r => r.Account).OfType<string>()],
            Pages = [.. earlier?.Pages ?? [], .. native.Pages],
            Turns = [.. (earlier?.Turns ?? []).Concat(usage.SelectMany(part => part.Awaited).Where(r => r.At < cut)
                .Select(r => r.Turn)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
            Files = files, End = earlier?.End ?? await ReadLedgerEndAsync(cursor, null, token)
        };
        if (await ReadSettledProofAsync(cursor, next, cut, until, token) is not { } proof) return null;
        next.Append(recent, proof, await ReadSessionRowsAsync(cursor, cut, touched!, token), earlier);
        return next;
    }

    // The first observation layout has no index on time, and an older
    // database may not have every ledger. Both are always read whole.
    private static async Task<bool> HasForecastLedgersAsync(MeterCursor cursor, CancellationToken token)
    {
        using var cmd = cursor.Db.CreateCommand();
        cmd.Transaction = cursor.Tx;
        cmd.CommandText = """
            SELECT (SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN (
                       'codex_rate_limit_observations','codex_rate_limit_account_links','codex_response_ledger',
                       'codex_response_token_pairs','codex_response_turn_contexts','codex_response_ledger_sources',
                       'codex_model_events','sessions','token_samples','quota_samples','quota_sample_admissions'))
                 + (SELECT COUNT(*) FROM pragma_table_xinfo('codex_rate_limit_observations')
                    WHERE name IN ('_observed_ms','_ingested_ms'))
            """;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(token)) == 13;
    }

    // LatestUnanchored lists groups by their first row and then reads only
    // the rows of the latest instant.
    private static List<ForecastPlaced> Reduce(IEnumerable<ForecastPlaced> rows) =>
        rows.GroupBy(r => (r.Row.HasNativeAccountId, r.Row.Account, r.Row.Limit, r.Row.Window, r.Row.Minutes))
            .SelectMany(group =>
            {
                var latest = group.Max(r => r.Row.At);
                return group.Where((r, i) => i == 0 || r.Row.At == latest);
            }).Order().ToList();

    // An admission is final once decided. Until then it can still withdraw
    // its reading or name an account.
    private static async Task<string[]> ReadUndecidedAsync(MeterCursor cursor, SettledForecast? earlier, DateTimeOffset cut,
        CancellationToken token)
    {
        using var cmd = CreateForecastMeterCommand(cursor with { From = earlier?.Cut }, cut);
        cmd.CommandText = earlier is null ? """
            SELECT a.event_key FROM quota_sample_admissions a NOT INDEXED CROSS JOIN quota_samples q ON q.event_key=a.event_key
            WHERE a.admission_state='pending' AND q.observed_at < $until
            """ : """
            SELECT q.event_key FROM quota_samples q JOIN quota_sample_admissions a ON a.event_key=q.event_key
            WHERE q.provider='codex' AND q.quality_epoch=$epoch AND q.observed_at >= $from AND q.observed_at < $until
              AND a.admission_state='pending'
            """;
        var keys = new HashSet<string>(earlier?.Undecided ?? [], StringComparer.Ordinal);
        using var r = await cmd.ExecuteReaderAsync(token);
        while (r.Read()) keys.Add(r.GetString(0));
        return [.. keys.Order(StringComparer.Ordinal)];
    }

    // Links after the returned row number are examined by every refresh. One
    // that is not known yet stays among them until its time has come.
    private static async Task<long> ReadLinkPositionAsync(MeterCursor cursor, DateTimeOffset until, CancellationToken token)
    {
        using var cmd = CreateForecastMeterCommand(cursor, until);
        AddParameter(cmd, "$link_until", Parsing.CodexRateLimitObservationExtractor.FormatUtcMilliseconds(until));
        cmd.CommandText = """
            SELECT COALESCE((SELECT MIN(rowid) - 1 FROM codex_rate_limit_account_links
                             WHERE recorded_at > $link_until OR evidence_observed_at > $link_until),
                            (SELECT MAX(rowid) FROM codex_rate_limit_account_links), 0)
            """;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(token));
    }

    // The last row numbers, or the rows that had these numbers. A database
    // restored in place has lost them, or has written them again.
    private static async Task<(string Numbers, string Rows)> ReadLedgerEndAsync(MeterCursor cursor, string? numbers,
        CancellationToken token)
    {
        using var cmd = CreateForecastMeterCommand(cursor, default);
        if (numbers is null)
        {
            cmd.CommandText = """
                SELECT json_array((SELECT MAX(rowid) FROM codex_rate_limit_observations), (SELECT MAX(rowid) FROM quota_samples),
                    (SELECT MAX(rowid) FROM quota_sample_admissions), (SELECT MAX(rowid) FROM token_samples),
                    (SELECT MAX(rowid) FROM codex_rate_limit_account_links))
                """;
            numbers = (string)(await cmd.ExecuteScalarAsync(token))!;
        }
        AddParameter(cmd, "$end", numbers);
        return (numbers, await HashAsync(cmd, """
            SELECT (SELECT json_array(hex(_event_key), _observed_ms, _ingested_ms) FROM codex_rate_limit_observations
                    WHERE rowid=json_extract($end, '$[0]')),
                   (SELECT json_array(event_key, observed_at) FROM quota_samples WHERE rowid=json_extract($end, '$[1]')),
                   (SELECT event_key FROM quota_sample_admissions WHERE rowid=json_extract($end, '$[2]')),
                   (SELECT json_array(event_key, observed_at) FROM token_samples WHERE rowid=json_extract($end, '$[3]')),
                   (SELECT json_array(link_key, recorded_at) FROM codex_rate_limit_account_links
                    WHERE rowid=json_extract($end, '$[4]'))
            """, token));
    }

    /// <summary>
    /// Whether everything written since the last read lies behind the cut. Later rows of a numbered ledger follow its
    /// last one. The three response ledgers have no order of arrival, but each of their rows comes from the rollout
    /// file of its session, and the writer moves the row of that file in the same transaction. So only sessions of
    /// files that moved can hold more than before.
    /// </summary>
    private static async Task<bool> WrittenSinceCutAsync(MeterCursor cursor, SettledForecast settled, CancellationToken token)
    {
        if (await ReadLedgerEndAsync(cursor, settled.End.Numbers, token) != settled.End) return false;
        using var cmd = CreateForecastMeterCommand(cursor, settled.Cut);
        AddParameter(cmd, "$since", settled.Cut.ToUnixTimeMilliseconds());
        AddParameter(cmd, "$end", settled.End.Numbers);
        // The unary + keeps the search on the row numbers.
        cmd.CommandText = """
            SELECT EXISTS (SELECT 1 FROM codex_rate_limit_observations
                       WHERE rowid > COALESCE(json_extract($end, '$[0]'), 0) AND +_observed_ms < $since)
                OR EXISTS (SELECT 1 FROM quota_samples
                       WHERE rowid > COALESCE(json_extract($end, '$[1]'), 0) AND +provider='codex' AND +observed_at < $from)
                OR EXISTS (SELECT 1 FROM quota_sample_admissions a CROSS JOIN quota_samples q ON q.event_key=a.event_key
                       WHERE a.rowid > COALESCE(json_extract($end, '$[2]'), 0) AND +q.provider='codex' AND +q.observed_at < $from)
                OR EXISTS (SELECT 1 FROM token_samples
                       WHERE rowid > COALESCE(json_extract($end, '$[3]'), 0) AND +provider='codex' AND +observed_at < $from)
            """;
        if (Convert.ToInt64(await cmd.ExecuteScalarAsync(token)) != 0) return false;
        if (await ReadMovedSessionsAsync(cursor, settled.Files, token) is not { } moved) return false;
        foreach (var (session, rows) in await ReadSessionRowsAsync(cursor, settled.Cut, moved, token))
            if (rows != settled.Sessions.GetValueOrDefault(session)) return false;
        settled.End = await ReadLedgerEndAsync(cursor, null, token);
        return true;
    }

    // The sessions of files that were written since the marks were taken,
    // which then move on. Every transaction of the writer leaves its time
    // on the row of the file. Null if a file is no longer listed.
    private static async Task<HashSet<string>?> ReadMovedSessionsAsync(MeterCursor cursor, Dictionary<long, RolloutMark> marks,
        CancellationToken token)
    {
        using var cmd = CreateForecastMeterCommand(cursor, default);
        cmd.CommandText = "SELECT rowid, updated_at, session_id, source_path FROM codex_response_ledger_sources";
        var moved = new HashSet<string>(StringComparer.Ordinal);
        var (missing, first) = (marks.Count, marks.Count == 0);
        using var r = await cmd.ExecuteReaderAsync(token);
        var row = new MeterRow(r);
        while (r.Read())
        {
            var (file, updated) = (row.Int64(0), ReadMeterTime(row.Bytes(1), r, 1));
            if (marks.TryGetValue(file, out var known))
            {
                missing--;
                if (known.Updated == updated) continue;
                moved.Add(known.Session);
            }
            // A record ahead of the one that names the session is booked under
            // the name of the file, also when a known file is read again.
            if (!first) moved.Add(CanonicalSessionIdentity.Resolve(r.GetString(3), null).CanonicalSessionId);
            marks[file] = new(r.GetString(2), updated);
            moved.Add(marks[file].Session);
        }
        return missing == 0 ? moved : null;
    }

    // Sessions with something in the time by which the cut moves.
    private static async Task<HashSet<string>> ReadSessionsBetweenAsync(MeterCursor cursor, DateTimeOffset from,
        DateTimeOffset cut, CancellationToken token)
    {
        using var cmd = CreateForecastMeterCommand(cursor with { From = from }, cut);
        cmd.CommandText = """
            SELECT session_id FROM codex_response_ledger WHERE observed_at >= $from AND observed_at < $until
            UNION SELECT session_id FROM codex_response_turn_contexts WHERE observed_at >= $from AND observed_at < $until
            UNION SELECT session_id FROM codex_response_ledger_sources WHERE first_record_at >= $from AND first_record_at < $until
            """;
        var sessions = new HashSet<string>(StringComparer.Ordinal);
        using var r = await cmd.ExecuteReaderAsync(token);
        while (r.Read()) sessions.Add(r.GetString(0));
        return sessions;
    }

    // Counted along the time indexes of the sessions. Where the responses of
    // a session begin decides which older token samples they cover.
    private static async Task<Dictionary<string, SessionRows>> ReadSessionRowsAsync(MeterCursor cursor, DateTimeOffset cut,
        HashSet<string> sessions, CancellationToken token)
    {
        using var cmd = CreateForecastMeterCommand(cursor with { From = cut }, cut);
        AddParameter(cmd, "$sessions", JsonSerializer.Serialize(sessions));
        cmd.CommandText = """
            SELECT k.value,
                (SELECT COUNT(*) FROM codex_response_ledger WHERE session_id=k.value AND observed_at < $from),
                (SELECT COUNT(*) FROM codex_response_token_pairs WHERE session_id=k.value)
                    - (SELECT COUNT(DISTINCT p.response_id) FROM codex_response_ledger l CROSS JOIN codex_response_token_pairs p
                       ON p.issuer=l.issuer AND p.response_id=l.response_id
                       WHERE l.session_id=k.value AND l.observed_at >= $from AND p.session_id=k.value),
                (SELECT COUNT(*) FROM codex_response_turn_contexts WHERE session_id=k.value AND observed_at < $from),
                (SELECT MIN(first_record_at) FROM codex_response_ledger_sources
                 WHERE session_id=k.value AND records_seen > 0 AND first_record_at < $from)
            FROM json_each($sessions) k
            """;
        var rows = new Dictionary<string, SessionRows>(sessions.Count, StringComparer.Ordinal);
        using var r = await cmd.ExecuteReaderAsync(token);
        while (r.Read())
            rows.Add(r.GetString(0), new(r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.IsDBNull(4) ? null : r.GetString(4)));
        return rows;
    }

    /// <summary>
    /// The state of everything that decides about rows before <paramref name="cut"/> and can change in place. Null if
    /// the snapshot cannot be tied to one database, or if a row before the cut waits for a later clock.
    /// </summary>
    private async Task<SettledProof?> ReadSettledProofAsync(MeterCursor cursor, SettledForecast settled, DateTimeOffset cut,
        DateTimeOffset until, CancellationToken token)
    {
        // The path can lead to another file than the one read here only
        // if it was replaced, and then its identity differs from the last one.
        if (DatabaseIdentity(_databasePath) is not { Length: > 0 } identity) return null;
        using var cmd = CreateForecastMeterCommand(cursor with { From = cut }, until);
        AddParameter(cmd, "$turns", JsonSerializer.Serialize(settled.Turns));
        AddParameter(cmd, "$undecided", JsonSerializer.Serialize(settled.Undecided));
        cmd.CommandText = "PRAGMA schema_version";
        var database = $"{identity}|{await cmd.ExecuteScalarAsync(token)}";
        // The tables belong to that version of the schema, and so do the row
        // numbers: a VACUUM can change them, but it raises the version too.
        if (settled.Proof is { } known && known.Database != database) return null;

        // A response with variants must not have them on both sides of the
        // cut: the smallest one is counted, whichever side it is on. Plain
        // columns under DISTINCT would walk the whole primary key instead.
        cmd.CommandText = """
            WITH recent AS MATERIALIZED (
                SELECT DISTINCT +issuer AS issuer, +response_id AS response_id FROM codex_response_ledger WHERE observed_at >= $from)
            SELECT json_array(
                (SELECT COUNT(*) FROM token_samples
                 WHERE quality_epoch=$epoch AND provider='codex' AND is_baseline=1 AND observed_at < $from),
                (SELECT COUNT(*) FROM token_samples WHERE quality_epoch < $epoch),
                (SELECT COUNT(*) FROM quota_samples WHERE quality_epoch < $epoch)),
                EXISTS (SELECT 1 FROM recent r CROSS JOIN codex_response_ledger v
                        ON v.issuer=r.issuer AND v.response_id=r.response_id WHERE v.observed_at < $from)
            """;
        string counts;
        using (var r = await cmd.ExecuteReaderAsync(token))
        {
            r.Read();
            counts = r.GetString(0);
            if (r.GetBoolean(1)) return null;
        }

        var pending = settled.Undecided.Length == 0 ? "" : await HashAsync(cmd, """
            SELECT a.event_key, a.admission_state, a.account_scope_hash, a.break_before, a.reason_code, a.created_at, a.decided_at
            FROM json_each($undecided) k JOIN quota_sample_admissions a ON a.event_key=k.value ORDER BY k.key
            """, token);
        var awaited = "";
        if (settled.Turns.Length != 0)
        {
            const string contexts = """
                FROM json_each($turns) k JOIN codex_response_turn_contexts c ON c.turn_id=k.value
                """;
            cmd.CommandText = $"SELECT EXISTS (SELECT 1 {contexts} WHERE c.observed_at > $until)";
            if (Convert.ToInt64(await cmd.ExecuteScalarAsync(token)) != 0) return null;
            awaited = await HashAsync(cmd, $"SELECT c.turn_id, c.session_id, c.model, c.observed_at {contexts} ORDER BY k.key", token);
        }
        var uncovered = "";
        if (settled.SampleSessions.Count != 0)
        {
            AddParameter(cmd, "$sessions", JsonSerializer.Serialize(settled.SampleSessions.Keys.Order(StringComparer.Ordinal)));
            AddParameter(cmd, "$turned", JsonSerializer.Serialize(
                settled.SampleSessions.Where(s => s.Value).Select(s => s.Key).Order(StringComparer.Ordinal)));
            cmd.CommandText = """
                SELECT EXISTS (SELECT 1 FROM json_each($sessions) k JOIN sessions s
                    ON s.provider='codex' AND s.session_id=k.value WHERE s.started_at > $until)
                """;
            if (Convert.ToInt64(await cmd.ExecuteScalarAsync(token)) != 0) return null;
            uncovered = await HashAsync(cmd, """
                SELECT m.session_id, m.observed_at, m.model, m.service_tier
                FROM json_each($sessions) k JOIN codex_model_events m ON m.quality_epoch=$epoch AND m.session_id=k.value
                WHERE m.observed_at < $from ORDER BY k.key, m.observed_at, m.model
                """, token) + await HashAsync(cmd, """
                SELECT s.session_id, s.quality_epoch, s.session_kind, s.started_at
                FROM json_each($sessions) k JOIN sessions s ON s.provider='codex' AND s.session_id=k.value ORDER BY k.key
                """, token) + await HashAsync(cmd, """
                SELECT COUNT(*) FROM json_each($turned) k JOIN codex_response_ledger r ON r.session_id=k.value
                JOIN codex_response_turn_contexts c ON c.turn_id=r.turn_id AND c.session_id=r.session_id
                WHERE r.observed_at >= $from AND c.observed_at < $from
                """, token);
        }
        return new(database, counts, pending, awaited, uncovered);
    }

    // Lengths keep neighbouring values apart; a null is not an empty text.
    private static async Task<string> HashAsync(SqliteCommand cmd, string sql, CancellationToken token)
    {
        cmd.CommandText = sql;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var length = new byte[4];
        using var r = await cmd.ExecuteReaderAsync(token);
        while (r.Read())
            for (var column = 0; column < r.FieldCount; column++)
            {
                var text = r.IsDBNull(column) ? null : Encoding.UTF8.GetBytes(r.GetString(column));
                BitConverter.TryWriteBytes(length, text?.Length ?? -1);
                hash.AppendData(length);
                if (text is not null) hash.AppendData(text);
            }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    // A link names an observation or a page of a rollout, or withdraws an
    // earlier link. Only links to rows from the cut on leave the settled
    // rows as they are.
    private static async Task<bool> LinksLeaveSettledRowsAsync(MeterCursor cursor, SettledForecast settled, CancellationToken token)
    {
        using var cmd = CreateForecastMeterCommand(cursor, settled.Until);
        AddParameter(cmd, "$last", settled.LastLink);
        AddParameter(cmd, "$since", settled.Cut.ToUnixTimeMilliseconds());
        cmd.CommandText = """
            WITH fresh AS MATERIALIZED (
                SELECT COALESCE(old.scope_kind, l.scope_kind) AS kind, COALESCE(old.scope_ref, l.scope_ref) AS ref
                FROM codex_rate_limit_account_links l LEFT JOIN codex_rate_limit_account_links old
                  ON l.relation='revokes' AND old.link_key=l.revokes_link_key
                WHERE l.rowid > $last AND l.relation IN ('asserts','revokes'))
            SELECT ref FROM fresh WHERE kind='thread_page'
            UNION ALL
            SELECT NULL FROM fresh CROSS JOIN codex_rate_limit_observations o ON o.source_event_key=fresh.ref
            WHERE fresh.kind='observation' AND +o._observed_ms < $since
            """;
        using var r = await cmd.ExecuteReaderAsync(token);
        while (r.Read())
            if (r.IsDBNull(0) || settled.Pages.Contains(r.GetString(0))) return false;
        return true;
    }
}
