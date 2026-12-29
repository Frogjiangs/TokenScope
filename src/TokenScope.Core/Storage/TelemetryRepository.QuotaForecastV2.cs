using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Globalization;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Accounting;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    // The dashboard and all its writers share this repository. This clock is
    // local to the life of the in-memory cache, not a ledger generation or a
    // meter timestamp: late backfills can precede the last visible reading.
    private long _forecastInputRevision;
    internal long ForecastInputRevision => Interlocked.Read(ref _forecastInputRevision);
    private void MarkForecastInputCommitted() => Interlocked.Increment(ref _forecastInputRevision);

    // Integration hook: WS-E supplies BuildCodexUsageRowsSql() when its
    // schema and generation switch are part of the same build. Never add
    // the response projection to the legacy stream.
    static partial void SelectEffectiveForecastSource(ref string? usageSql, MeterRange range, bool recent);

    private enum MeterRange { All, First, Second }

    private readonly record struct MeterCursor(SqliteConnection Db, SqliteTransaction Tx, bool Live) : IDisposable
    {
        // The account evidence of this snapshot, when two ranges share it.
        public CodexObservationScopeIndex? Scopes { get; init; }
        // Read only the rows from this instant on. Null reads the whole ledger.
        public DateTimeOffset? From { get; init; }
        public void Dispose() => Tx.Dispose();
    }

    // Read both contiguous halves of each ordered scan. Pin every cursor
    // before dispatch: if the observer saw a commit across pinning, revert
    // to the original single WAL snapshot for all three full reads.
    internal async Task<ForecastInput> ReadQuotaForecastAsync(DateTimeOffset until, CancellationToken token,
        bool live = false) => (await ReadForecastAsync(until, live, settle: false, token)).Input;

    internal async Task<ForecastRead> ReadForecastAsync(DateTimeOffset until, bool live, bool settle, CancellationToken token)
    {
        await using var observer = await OpenForecastMeterDbAsync(token);
        await using var legacyA = await OpenForecastMeterDbAsync(token);
        await using var legacyB = await OpenForecastMeterDbAsync(token);
        await using var nativeA = await OpenForecastMeterDbAsync(token);
        await using var nativeB = await OpenForecastMeterDbAsync(token);
        await using var usageA = await OpenForecastMeterDbAsync(token);
        await using var usageB = await OpenForecastMeterDbAsync(token);

        // Open handles before the fence; page mapping must not widen the
        // interval in which a concurrent commit requires a serial read.
        var before = await ReadDataVersionAsync(observer, token);
        using var original = await PinForecastMeterSnapshotAsync(legacyA, live, token);
        using var legacyEnd = await PinForecastMeterSnapshotAsync(legacyB, live, token);
        using var nativeStart = await PinForecastMeterSnapshotAsync(nativeA, live, token);
        using var nativeEnd = await PinForecastMeterSnapshotAsync(nativeB, live, token);
        using var usageStart = await PinForecastMeterSnapshotAsync(usageA, live, token);
        using var usageEnd = await PinForecastMeterSnapshotAsync(usageB, live, token);
        var unchanged = before == await ReadDataVersionAsync(observer, token);

        LegacyForecastMeter legacy;
        NativeForecastMeter native;
        MergedForecastMeter meters;
        ForecastCallBatch[] usage;
        if (unchanged)
        {
            Task<T[]> Scan<T>(MeterCursor first, MeterCursor second,
                Func<MeterCursor, DateTimeOffset, MeterRange, CancellationToken, Task<T>> read) =>
                Task.WhenAll(Task.Run(() => read(first, until, MeterRange.First, token), token),
                             Task.Run(() => read(second, until, MeterRange.Second, token), token));

            async Task<LegacyForecastMeter> Legacy()
            {
                var halves = await Scan(original, legacyEnd, ReadLegacyForecastMeterAsync);
                halves[0].Append(halves[1]);
                return halves[0];
            }

            async Task<NativeForecastMeter> Native()
            {
                // Both halves resolve accounts from the same links at the
                // same snapshot. Read that map once and share it read-only.
                var scopes = await Task.Run(() => ReadForecastScopesAsync(nativeStart, until, token), token);
                var halves = await Scan(nativeStart with { Scopes = scopes }, nativeEnd with { Scopes = scopes },
                    ReadNativeForecastMeterAsync);
                halves[0].Append(halves[1]);
                return halves[0];
            }

            // Merging reads no connection. Do it as soon as both meters are
            // in, beside the longer usage scans instead of after them.
            async Task<(LegacyForecastMeter, NativeForecastMeter, MergedForecastMeter)> Meters()
            {
                var nativeTask = Native();
                var legacyTask = Legacy();
                await Task.WhenAll(legacyTask, nativeTask);
                var (rollouts, observations) = (await legacyTask, await nativeTask);
                return (rollouts, observations, await Task.Run(() => MergeForecastMeters(rollouts, observations), token));
            }

            var metersTask = Meters();
            var usageTask = Scan(usageStart, usageEnd, ReadForecastCallMetersAsync);
            await Task.WhenAll(metersTask, usageTask);
            (legacy, native, meters) = await metersTask;
            usage = await usageTask;
        }
        else
        {
            legacy = await ReadLegacyForecastMeterAsync(original, until, MeterRange.All, token);
            DeduplicateLegacyRollout(legacy.Readings, legacy.Rows);
            native = await ReadNativeForecastMeterAsync(original, until, MeterRange.All, token);
            usage = [await ReadForecastCallMetersAsync(original, until, MeterRange.All, token)];
            meters = MergeForecastMeters(legacy, native);
        }

        // Pair calls against the frozen reset map while the only remaining
        // reader fills lag evidence in the separate observation list.
        var pairedCalls = Task.Run(() => PairCalls(usage, meters.Resets), token);
        var lags = Task.Run(() => ReadCrossingLags(original.Db, original.Tx, meters.Readings, until, live, token), token);
        await Task.WhenAll(pairedCalls, lags);
        var calls = await pairedCalls;
        var read = new ForecastRead(new(meters.Readings, calls, meters.Gaps.ConvertAll(gap => gap.At), meters.Balances,
            meters.Unanchored.MaxBy(r => r.At), meters.Unanchored));
        if (!settle || !live) return read;
        try
        {
            return read with { Settled = await SettleAsync(original, new(until, legacy, native, meters, usage, calls), null, token) };
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // What the next read could start from is no part of this one.
            return read with { Failed = error.GetType().Name };
        }
    }

    private static List<ForecastCall> PairCalls(ForecastCallBatch[] usage,
        Dictionary<(DateTimeOffset At, string Session), ForecastReading> resets)
    {
        // Keep the already ordered ranges instead of copying every wide
        // call record to a second array just before projecting it.
        var calls = new List<ForecastCall>(usage.Sum(part => part.Count));
        foreach (var part in usage)
        for (int i = 0; i < part.Count; i++)
        {
            ref readonly var meter = ref part[i];
            var paired = meter.CountAt is { } time ? resets.GetValueOrDefault((time, meter.Session)) : null;
            var available = meter.AvailableAt;
            if (paired is not null) available = Latest(available, Arrival(paired));
            calls.Add(new(meter.At, meter.Model, meter.Tier, meter.Input, meter.CachedInput, meter.Output,
                meter.Reasoning, meter.Tokens, meter.Subagent, meter.CacheWrite,
                paired?.Account, paired?.Reset == default(DateTimeOffset) ? null : paired?.Reset,
                paired?.Limit ?? "codex", AvailableAt: available is { } known ? Latest(known, meter.At) : null)
                { HasNativeAccountId = paired?.HasNativeAccountId == true });
        }
        return calls;
    }

    private static ForecastReading EarlierObservation(ForecastReading a, ForecastReading b) =>
        (Arrival(a), a.Fetched, a.At).CompareTo((Arrival(b), b.Fetched, b.At)) <= 0 ? a : b;

    private static bool SameMeterValue(ForecastReading a, ForecastReading b) =>
        a.Window == b.Window && a.Limit == b.Limit && a.Minutes == b.Minutes
        && a.Used == b.Used && a.Reset == b.Reset && a.Plan == b.Plan;

    private static MergedForecastMeter MergeForecastMeters(LegacyForecastMeter legacy, NativeForecastMeter native) =>
        MergeRecentForecastMeters(legacy, native, null);

    // Every rule below compares rows of one millisecond, so recent rows can be
    // merged alone. Only two facts about the whole ledger enter: whether any
    // native row names an account, and whether legacy rows name several.
    private static MergedForecastMeter MergeRecentForecastMeters(LegacyForecastMeter legacy, NativeForecastMeter native,
        SettledForecast? settled)
    {
        var readings = legacy.Readings;
        var places = legacy.Rows;
        var natives = 0;
        var gaps = new List<ForecastGap>(legacy.Gaps.Count + native.Gaps.Count);
        foreach (var at in legacy.Gaps) gaps.Add(new(at, ForecastGap.Baseline, default, 0));
        for (var i = 0; i < native.Gaps.Count; i++) gaps.Add(new(native.Gaps[i], ForecastGap.Conflict, native.GapPlaces[i], 0));
        var balances = new List<ForecastBalance>(native.Count);
        var tagged = false;
        var split = false;
        if (native.Count != 0 || settled?.HasNative == true)
        {
            var combined = new List<ForecastReading>(native.Count);
            places = new List<UInt128>(native.Count);
            var nativeKeys = new Dictionary<(long, string?, string, string, string), int>(native.Count);
            void AddNative(UInt128 place, ForecastReading? row, ForecastBalance? balance)
            {
                if (row is null) return;
                nativeKeys.TryAdd(ForecastMeterIdentity(row), combined.Count);
                combined.Add(row);
                places.Add(place);
                if (balance is not null) balances.Add(balance);
            }
            foreach (var (source, snapshot) in native.Entries)
            {
                AddNative(source.Place, snapshot.Primary, snapshot.PrimaryBalance);
                AddNative(source.Place, snapshot.Secondary, snapshot.SecondaryBalance);
            }
            natives = combined.Count;
            tagged = settled?.NamesNative == true || combined.Any(o => o.Account is not null && o.Reset != default);
            var originalScopes = readings.Where(o => o.Reset != default).Select(o => o.Account).OfType<string>()
                .Concat(settled?.LegacyAccounts ?? []).Distinct().Count();
            split = originalScopes > 1;
            var aliases = native.PairAliases.ToLookup(ForecastMeterIdentity);
            bool AliasExists(ForecastReading row)
            {
                foreach (var copy in aliases[ForecastMeterIdentity(row)])
                    if (SameMeterValue(row, copy)) return true;
                return false;
            }
            for (var i = 0; i < readings.Count; i++)
            {
                var (row, place) = (readings[i], legacy.Rows[i]);
                // An admission without a reset must not lose its own scope
                // merely because a native reader reported the same value.
                if (row.Reset == default)
                {
                    combined.Add(row);
                    places.Add(place);
                    continue;
                }
                var identity = ForecastMeterIdentity(row);
                if (nativeKeys.TryGetValue(identity, out var index))
                {
                    var witness = combined[index];
                    if (row.Break) gaps.Add(new(row.At, ForecastGap.Merge, place, 0));
                    if (SameMeterValue(row, witness))
                    {
                        // A weaker anonymous copy cannot move a verified
                        // account's first visibility into the past.
                        if (witness.Account is null && row.Account is null)
                            combined[index] = EarlierObservation(witness, row);
                        continue;
                    }
                    gaps.Add(new(row.At, ForecastGap.Merge, place, 1));
                }
                else if (aliases.Count != 0 && AliasExists(row))
                {
                    // The non-winning native copy is still the exact source
                    // for this session. Do not reinsert it as anonymous.
                    if (row.Break) gaps.Add(new(row.At, ForecastGap.Merge, place, 0));
                    continue;
                }
                if (tagged && split) gaps.Add(new(row.At, ForecastGap.Merge, place, 2));
                else
                {
                    combined.Add(tagged && row.Account is not null ? row with { Account = null } : row);
                    places.Add(place);
                }
            }
            readings = combined;
        }

        var resets = new Dictionary<(DateTimeOffset At, string Session), ForecastReading>(readings.Count);
        var ambiguous = new HashSet<(DateTimeOffset, string)>();
        void Pair(ForecastReading row, int kind, UInt128 place)
        {
            if (row.Window != "primary" || row.Session is null) return;
            var key = (row.At, row.Session);
            if (ambiguous.Contains(key) || resets.TryAdd(key, row)) return;
            var prior = resets[key];
            if (prior.Account == row.Account && prior.HasNativeAccountId == row.HasNativeAccountId
                && SameMeterValue(prior, row)) resets[key] = EarlierObservation(prior, row);
            else
            {
                resets.Remove(key);
                ambiguous.Add(key);
                gaps.Add(new(row.At, kind, place, 0));
            }
        }
        for (var i = 0; i < readings.Count; i++)
            Pair(readings[i], i < natives ? ForecastGap.NativePair : ForecastGap.LegacyPair, places[i]);
        for (var i = 0; i < native.PairAliases.Count; i++)
            Pair(native.PairAliases[i], native.AliasPlaces[i].Kind, native.AliasPlaces[i].Place);

        // Set the rows without a reset aside, and keep the places in step.
        var resetless = new List<ForecastPlaced>();
        var (kept, keptNatives) = (0, natives);
        for (var i = 0; i < readings.Count; i++)
        {
            var row = readings[i];
            if (row.Reset == default)
            {
                resetless.Add(new(i >= natives, places[i], row));
                if (i < natives) keptNatives--;
                continue;
            }
            readings[kept] = row;
            places[kept++] = places[i];
        }
        readings.RemoveRange(kept, readings.Count - kept);
        places.RemoveRange(kept, places.Count - kept);
        return new(readings, places, keptNatives, gaps, balances,
            LatestUnanchored(settled is null ? resetless : resetless.Concat(settled.Resetless).Order()), resets, resetless, tagged, split);
    }

    private static ForecastReading[] LatestUnanchored(IEnumerable<ForecastPlaced> rows) =>
        rows.Select(r => r.Row).GroupBy(r => (r.HasNativeAccountId, r.Account, r.Limit, r.Window, r.Minutes))
            .SelectMany(group =>
            {
                var latest = group.Max(r => r.At);
                // Keep conflicting observations at the latest instant instead
                // of resolving them by input order.
                return group.Where(r => r.At == latest).GroupBy(r => (r.Plan, r.Used))
                    .Select(equivalent => equivalent.Aggregate(EarlierObservation));
            }).ToArray();

    // Only a candidate needs this check. The ordinary usage projection picks
    // one variant of each response, which alone cannot establish completeness.
    internal async Task<bool> HasCleanCodexLedgerAsync(DateTimeOffset since, CancellationToken token)
    {
        await using var db = await OpenForecastMeterDbAsync(token);
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT EXISTS (SELECT 1 FROM codex_response_ledger_sources)
              AND NOT EXISTS (SELECT 1 FROM codex_response_ledger_sources
                              WHERE records_invalid > 0 OR oversized_lines_skipped > 0 OR owner_metadata_mismatch <> 0)
              AND NOT EXISTS (
                SELECT 1 FROM codex_response_ledger r
                WHERE r.observed_at >= $since AND r.ledger_epoch = $epoch AND EXISTS (
                    SELECT 1 FROM codex_response_ledger v
                    WHERE v.issuer = r.issuer AND v.response_id = r.response_id
                      AND v.ledger_epoch = r.ledger_epoch AND v.content_fingerprint <> r.content_fingerprint))
            """;
        AddParameter(cmd, "$since", since.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        AddParameter(cmd, "$epoch", CodexResponseLedgerEpoch);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(token)) == 1;
    }

    private async Task<SqliteConnection> OpenForecastMeterDbAsync(CancellationToken token)
    {
        var builder = new SqliteConnectionStringBuilder(_connectionString)
        {
            Mode = SqliteOpenMode.ReadOnly, Pooling = false
        };
        var db = new SqliteConnection(builder.ToString());
        try
        {
            await db.OpenAsync(token);
            await SqliteSession.ConfigureAsync(db, token);
            using var command = db.CreateCommand();
            // Map the complete compact-meter and response-pair pages during
            // these reads, not just the first 256 MiB of the history database.
            command.CommandText = "PRAGMA query_only=ON; PRAGMA temp_store=MEMORY; PRAGMA mmap_size=2147483648;";
            await command.ExecuteNonQueryAsync(token);
            return db;
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    private static DateTimeOffset Latest(DateTimeOffset? earlier, DateTimeOffset time) =>
        earlier is { } value && value > time ? value : time;

    private static DateTimeOffset Arrival(ForecastReading reading) =>
        Latest(reading.AvailableAt, Latest(reading.At, reading.Fetched));

    private static async Task<MeterCursor> PinForecastMeterSnapshotAsync(SqliteConnection db, bool live, CancellationToken token)
    {
        var tx = db.BeginTransaction(deferred: true);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        // BEGIN DEFERRED alone has not established the WAL read snapshot.
        command.CommandText = "SELECT rowid FROM sqlite_schema LIMIT 1;";
        await command.ExecuteScalarAsync(token);
        return new(db, tx, live);
    }

    private static SqliteCommand CreateForecastMeterCommand(MeterCursor cursor, DateTimeOffset until)
    {
        var (db, tx, _) = cursor;
        var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        AddParameter(cmd, "$epoch", CurrentQualityEpoch);
        AddParameter(cmd, "$until", until.UtcDateTime.ToString("O"));
        if (cursor.From is { } from) AddParameter(cmd, "$from", from.UtcDateTime.ToString("O"));
        AddParameter(cmd, "$rollout", QuotaSources.CodexLocalJsonl);
        AddParameter(cmd, "$poll", QuotaSources.CodexAppServerV2);
        return cmd;
    }

    private static (long At, string? Session, string Window, string Limit, string Source)
        ForecastMeterIdentity(ForecastReading row) =>
        (row.Source == "codex_rollout" ? row.At.UtcTicks : row.At.ToUnixTimeMilliseconds(),
            row.Session, row.Window, row.Limit, row.Source);

    // Rows holds the row number of every reading.
    private sealed record LegacyForecastMeter(List<ForecastReading> Readings, List<UInt128> Rows, List<DateTimeOffset> Gaps)
    {
        // The earliest row left out because one of its clocks lies ahead.
        public DateTimeOffset? Open { get; set; }

        public void Append(LegacyForecastMeter later)
        {
            Readings.AddRange(later.Readings);
            Rows.AddRange(later.Rows);
            Open = Earliest(Open, later.Open);
            DeduplicateLegacyRollout(Readings, Rows);
        }
    }

    private static DateTimeOffset? Earliest(DateTimeOffset? a, DateTimeOffset? b) => a is null || b < a ? b : a;

    private readonly record struct NativeSnapshot(ForecastReading? Primary, ForecastReading? Secondary,
        ForecastBalance? PrimaryBalance, ForecastBalance? SecondaryBalance)
    {
        public ForecastReading Clock => (Primary ?? Secondary)!;
    }

    // Source and equivalence keys are uppercase hex digests, packed as 16
    // bytes. Compare those bytes instead of decoding two strings per row.
    // Lowercase, mixed and legacy spellings keep their text and sort among
    // the digests exactly as SQLite orders the decoded column.
    private readonly record struct NativeKey(ulong High, ulong Low, string? Text) : IComparable<NativeKey>
    {
        private static readonly SearchValues<char> Hex = SearchValues.Create("0123456789ABCDEF");

        public static NativeKey Parse(string text) =>
            text.Length == 32 && !text.AsSpan().ContainsAnyExcept(Hex)
                ? new(ulong.Parse(text.AsSpan(0, 16), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture),
                    ulong.Parse(text.AsSpan(16), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture), null)
                : new(0, 0, text);

        public static NativeKey Read(MeterRow row, int column)
        {
            if (row.Type(column) != SQLitePCL.raw.SQLITE_BLOB) return Parse(row.Reader.GetString(column));
            var bytes = row.Bytes(column);
            return bytes.Length == 16
                ? new(BinaryPrimitives.ReadUInt64BigEndian(bytes), BinaryPrimitives.ReadUInt64BigEndian(bytes[8..]), null)
                : Parse(Convert.ToHexString(bytes));
        }

        // The decoded keys below "8" and the rest are the two ranges whose
        // duplicate order the forecast has always published.
        public bool Lower => Text is null ? High < 1UL << 63 : string.CompareOrdinal(Text, "8") < 0;

        // Where a complete read publishes the row. Only digests have a place.
        public UInt128 Place => new(High, Low);

        // A fingerprint only: rows with equal marks still compare whole keys.
        public ulong Mark => Text is null ? High : (uint)Text.GetHashCode();

        public int CompareTo(NativeKey other)
        {
            if (Text is not null || other.Text is not null)
                return SqliteTextOrder.Compare(ToString(), other.ToString());
            var order = High.CompareTo(other.High);
            return order != 0 ? order : Low.CompareTo(other.Low);
        }

        public override string ToString() => Text ?? $"{High:X16}{Low:X16}";
    }

    // Avoid concatenating a long, repeated account suffix into every key.
    // Verified identities and unscoped session fallbacks remain distinct.
    private readonly record struct NativeGroup(NativeKey Equivalence, string Identity, bool Scoped);

    private record struct NativeRow(NativeKey Source, NativeKey Equivalence, NativeSnapshot Snapshot)
    {
        public readonly NativeGroup Group => new(Equivalence,
            Snapshot.Clock.Account ?? Snapshot.Clock.Session ?? Source.ToString(), Snapshot.Clock.HasNativeAccountId);
    }

    // One range of the native ledger. Rows arrive in storage order and are
    // sorted once by source key. Equivalent copies are rare, so only those
    // are grouped; the whole ledger never enters a dictionary.
    private sealed class NativeForecastMeter
    {
        private readonly MeterPages<NativeRow> _rows = new();
        private readonly List<(NativeKey Source, DateTimeOffset At)> _conflicts = [];
        private int[] _order = [];
        private NativeForecastMeter? _later;

        public List<DateTimeOffset> Gaps { get; } = [];
        public List<UInt128> GapPlaces { get; } = [];
        public List<ForecastReading> PairAliases { get; } = [];
        public List<(int Kind, UInt128 Place)> AliasPlaces { get; } = [];
        public int Count { get; private set; }

        // False if a source key is no digest. Such a ledger is always read whole.
        public bool Digests { get; private set; } = true;
        // The earliest row left out because one of its clocks lies ahead.
        public DateTimeOffset? Open { get; private set; }
        // Every rollout page the scan came across.
        public HashSet<string> Pages { get; } = new(StringComparer.Ordinal);

        public void Wait(DateTimeOffset at) => Open = Earliest(Open, at);

        public IEnumerable<NativeSnapshot> Snapshots => Entries.Select(entry => entry.Snapshot);

        // Distinct snapshots in source key order, after Append or Complete.
        public IEnumerable<(NativeKey Source, NativeSnapshot Snapshot)> Entries
        {
            get
            {
                int i = 0, j = 0, others = _later is null ? 0 : _later._rows.Count;
                while (i < _rows.Count || j < others)
                {
                    var own = j == others || (i < _rows.Count && Key(i).CompareTo(_later!.Key(j)) < 0);
                    var next = own ? this : _later!;
                    var row = next._rows[next._order[own ? i++ : j++]];
                    if (row.Snapshot.Primary is not null || row.Snapshot.Secondary is not null)
                        yield return (row.Source, row.Snapshot);
                }
            }
        }

        private NativeKey Key(int position) => _rows[_order[position]].Source;

        public void Add(NativeKey source, NativeKey equivalence, NativeSnapshot snapshot) =>
            _rows.Add(new(source, equivalence, snapshot));

        public void AddConflict(NativeKey source, DateTimeOffset at) => _conflicts.Add((source, at));

        public void Sort()
        {
            var prefixes = new ulong[_rows.Count];
            _order = new int[prefixes.Length];
            var unique = true;
            for (var i = 0; i < prefixes.Length; i++)
            {
                var key = _rows[i].Source;
                prefixes[i] = key.High;
                unique &= key.Text is null;
                _order[i] = i;
            }
            Digests = unique && _conflicts.TrueForAll(static conflict => conflict.Source.Text is null);
            if (unique)
            {
                Array.Sort(prefixes, _order);
                for (var i = 1; i < prefixes.Length; i++) unique &= prefixes[i] != prefixes[i - 1];
            }
            // Eight bytes order every pair of real digests. Compare whole
            // keys only if two share them or a key is not a digest at all.
            if (!unique) Array.Sort(_order, (a, b) => _rows[a].Source.CompareTo(_rows[b].Source));
        }

        public void Append(NativeForecastMeter later)
        {
            _later = later;
            Digests &= later.Digests;
            Open = Earliest(Open, later.Open);
            Pages.UnionWith(later.Pages);
            Complete(halves: true);
        }

        // A copy can sit in either range, so pair them once both are in.
        public void Complete(bool halves)
        {
            var ranges = new List<NativeForecastMeter> { this };
            if (_later is not null) ranges.Add(_later);
            foreach (var (source, at) in ranges.SelectMany(range => range._conflicts).OrderBy(gap => gap.Source))
            {
                Gaps.Add(at);
                GapPlaces.Add(source.Place);
            }
            Count = ranges.Sum(range => range._rows.Count);

            var seen = new HashSet<ulong>(Count);
            var repeated = new HashSet<ulong>();
            foreach (var range in ranges)
            for (var i = 0; i < range._rows.Count; i++)
            {
                var mark = range._rows[i].Equivalence.Mark;
                if (!seen.Add(mark)) repeated.Add(mark);
            }
            if (repeated.Count == 0) return;

            var copies = new List<(NativeForecastMeter Range, int Row)>();
            foreach (var range in ranges)
            for (var i = 0; i < range._rows.Count; i++)
                if (repeated.Contains(range._rows[i].Equivalence.Mark)) copies.Add((range, i));
            copies.Sort((a, b) => a.Range._rows[a.Row].Source.CompareTo(b.Range._rows[b.Row].Source));

            // Source key order decides between copies with the same evidence
            // clock. Two key ranges have always listed their own aliases
            // first and those across the ranges last; gaps follow that order.
            var winners = new Dictionary<NativeGroup, NativeSnapshot>();
            var upper = new Dictionary<NativeGroup, NativeSnapshot>();
            var upperPlaces = new List<UInt128>();
            foreach (var (range, i) in copies)
            {
                var copy = range._rows[i];
                var second = halves && !copy.Source.Lower;
                Choose(second ? upper : winners, copy.Group, copy.Snapshot, ForecastGap.AliasPair, copy.Source.Place);
                if (second && upper.Count > upperPlaces.Count) upperPlaces.Add(copy.Source.Place);
            }
            // Nothing leaves the dictionary before this, so it lists its groups by their first key.
            var next = 0;
            foreach (var (group, snapshot) in upper)
                Choose(winners, group, snapshot, ForecastGap.CrossAliasPair, upperPlaces[next++]);

            // The winner takes the place of the group's first source key.
            foreach (var (range, i) in copies)
            {
                ref var copy = ref range._rows[i];
                if (winners.Remove(copy.Group, out var winner))
                {
                    copy.Snapshot = winner;
                    continue;
                }
                copy.Snapshot = default;
                Count--;
            }
        }

        private void Choose(Dictionary<NativeGroup, NativeSnapshot> groups, NativeGroup group, NativeSnapshot candidate,
            int kind, UInt128 place)
        {
            if (groups.TryAdd(group, candidate)) return;
            var current = groups[group];
            var keep = ReferenceEquals(EarlierObservation(current.Clock, candidate.Clock), current.Clock);
            var other = keep ? candidate : current;
            if (!keep) groups[group] = candidate;
            // Analysis deduplicates equivalent cross-source observations,
            // but each exact rollout pairing has its own arrival clock.
            foreach (var alias in new[] { other.Primary, other.Secondary })
            {
                if (alias is null) continue;
                PairAliases.Add(alias);
                AliasPlaces.Add((kind, place));
            }
        }
    }

    // Places runs beside Readings; the first Natives rows are native ones.
    private sealed record MergedForecastMeter(
        List<ForecastReading> Readings, List<UInt128> Places, int Natives, List<ForecastGap> Gaps,
        List<ForecastBalance> Balances, IReadOnlyList<ForecastReading> Unanchored,
        Dictionary<(DateTimeOffset At, string Session), ForecastReading> Resets,
        List<ForecastPlaced> Resetless, bool NamesNative, bool SplitLegacy);

    private readonly record struct ForecastCallMeter(
        DateTimeOffset At, string Session, string Model, string Tier, long Input, long CachedInput,
        long Output, long Reasoning, long Tokens, long CacheWrite, bool Subagent, DateTimeOffset? CountAt,
        DateTimeOffset? AvailableAt);

    // A single dense array doubles past hundreds of thousands of wide
    // records. Keep input order, grow a page at a time, and release all
    // account-bearing pages with this read. No shared array pool.
    private class MeterPages<T> where T : struct
    {
        private const int PageSize = 512;
        private readonly List<T[]> _pages = [];
        public int Count { get; private set; }
        public ref T this[int i] => ref _pages[i / PageSize][i % PageSize];
        public void Add(in T row)
        {
            var offset = Count % PageSize;
            if (offset == 0) _pages.Add(new T[PageSize]);
            _pages[^1][offset] = row;
            Count++;
        }
    }

    private sealed class ForecastCallBatch : MeterPages<ForecastCallMeter>
    {
        // The samples no response covers follow every response.
        public int Samples { get; set; }
        // Responses whose turn context has not been seen, with their turn.
        public List<(DateTimeOffset At, string Turn)> Awaited { get; } = [];
        // Sessions of the uncovered samples, and whether only the turn left a sample uncovered.
        public Dictionary<string, bool> SampleSessions { get; } = new(StringComparer.Ordinal);
        // The earliest row or pair left out because one of its clocks lies ahead.
        public DateTimeOffset? Open { get; private set; }
        public void Wait(DateTimeOffset at) => Open = Earliest(Open, at);
        // The earliest response or count of the scan, listed or not, and the
        // responses that are dated after their own count.
        public DateTimeOffset? First { get; private set; }
        public List<(DateTimeOffset At, DateTimeOffset CountAt)> Reversed { get; } = [];
        public void See(DateTimeOffset at, DateTimeOffset? countAt)
        {
            First = Earliest(First, countAt < at ? countAt : at);
            if (countAt < at) Reversed.Add((at, countAt.Value));
        }
    }

    // The provider's typed getters ask SQLite for the column type again
    // before every value. A full scan reads each value once, directly, from
    // the statement its reader has already stepped.
    private sealed class MeterRow(SqliteDataReader reader)
    {
        private readonly SQLitePCL.sqlite3_stmt _statement = reader.Handle!;
        public SqliteDataReader Reader { get; } = reader;
        public int Type(int column) => SQLitePCL.raw.sqlite3_column_type(_statement, column);
        public bool IsNull(int column) => Type(column) == SQLitePCL.raw.SQLITE_NULL;

        // A missing number reads as zero, so only a zero needs the type.
        public long Int64(int column) => SQLitePCL.raw.sqlite3_column_int64(_statement, column);
        public double Double(int column) => SQLitePCL.raw.sqlite3_column_double(_statement, column);
        public long? Int64OrNull(int column)
        {
            var value = Int64(column);
            return value == 0 && IsNull(column) ? null : value;
        }

        // Empty for NULL too. The bytes last until the next step, or until
        // the provider decodes the same column.
        public ReadOnlySpan<byte> Bytes(int column) => SQLitePCL.raw.sqlite3_column_blob(_statement, column);
    }

    // Neighbouring rows mostly repeat a session, plan or balance. Compare
    // with the previous row before hashing, and keep the normalized value.
    private sealed class RepeatedText(Func<string, string>? normalize = null, int maxEntries = int.MaxValue)
    {
        private readonly SqliteReadText _spellings = new();
        private byte[] _bytes = [];
        private int _length = -1;
        private string _value = "";

        public string? ReadOrNull(MeterRow row, int column) =>
            row.Bytes(column).IsEmpty && row.IsNull(column) ? null : Read(row, column);

        public string Read(MeterRow row, int column)
        {
            var bytes = row.Bytes(column);
            if (bytes.Length == _length && bytes.SequenceEqual(_bytes.AsSpan(0, _length))) return _value;
            // Copy first: decoding may move the bytes SQLite returned.
            if (_bytes.Length < bytes.Length) _bytes = new byte[bytes.Length];
            bytes.CopyTo(_bytes);
            _length = bytes.Length;
            var text = _spellings.Read(row.Reader, column, maxEntries);
            return _value = normalize is null ? text : normalize(text);
        }
    }

    // A rollout page owns a run of consecutive rows. Look up its account
    // evidence when the page changes, not for every observation in it.
    private sealed class NativePages(CodexObservationScopeIndex scopes)
    {
        private readonly RepeatedText _threads = new(), _pages = new();
        private string? _page;
        public string? Thread { get; private set; }
        public List<StatusAccountLink>? Links { get; private set; }

        public void Read(MeterRow row, int threadColumn, int pageColumn, HashSet<string> seen)
        {
            var thread = _threads.ReadOrNull(row, threadColumn);
            var page = row.IsNull(pageColumn) ? "" : _pages.Read(row, pageColumn);
            if (ReferenceEquals(thread, Thread) && ReferenceEquals(page, _page)) return;
            (Thread, _page) = (thread, page);
            Links = null;
            if (thread is null) return;
            var key = thread + "|" + page;
            seen.Add(key);
            Links = scopes.Page(key);
        }
    }

    private static async Task<string?> ResolveForecastUsageSqlAsync(SqliteCommand cmd, CancellationToken token,
        MeterRange range = MeterRange.All, bool recent = false)
    {
        string? usageSql = null;
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='codex_response_ledger'";
        if (await cmd.ExecuteScalarAsync(token) is not null)
            SelectEffectiveForecastSource(ref usageSql, range, recent);
        return usageSql;
    }

    private static DateTimeOffset ReadMeterTime(SqliteDataReader reader, int index) =>
        ReadMeterTime(SQLitePCL.raw.sqlite3_column_blob(reader.Handle, index), reader, index);

    private static DateTimeOffset? ReadMeterTimeOrNull(MeterRow row, int index)
    {
        var text = row.Bytes(index);
        return text.IsEmpty && row.IsNull(index) ? null : ReadMeterTime(text, row.Reader, index);
    }

    private static DateTimeOffset ReadMeterTime(ReadOnlySpan<byte> text, SqliteDataReader reader, int index)
    {
        // Parse the native 7-digit UTC format while SQLite owns the bytes.
        // Never narrow to milliseconds. Older offsets and other encodings
        // continue through the provider's existing timestamp conversion.
        return text.Length == 28 && text[^1] == 'Z' &&
            Utf8Parser.TryParse(text, out DateTime instant, out var consumed, 'O') && consumed == text.Length
                ? new DateTimeOffset(instant) : reader.GetDateTimeOffset(index);
    }

    private static async Task<LegacyForecastMeter> ReadLegacyForecastMeterAsync(
        MeterCursor cursor, DateTimeOffset until, MeterRange range, CancellationToken token)
    {
        using var cmd = CreateForecastMeterCommand(cursor, until);
        var partition = range == MeterRange.All ? "" :
            $"AND q.rowid {(range == MeterRange.First ? "<=" : ">")} (SELECT MAX(rowid)/2 FROM quota_samples)";

        // A whole ledger collects the few admissions that say something first.
        // Recent rows look up their own, and return to row order.
        const string telling = "(a.account_scope_hash IS NOT NULL OR a.break_before=1 OR a.admission_state='rejected')";
        var (evidence, source, order) = cursor.From is not null
            ? ("", $"quota_samples q LEFT JOIN quota_sample_admissions a ON a.event_key=q.event_key AND {telling}",
                "AND q.observed_at >= $from ORDER BY q.rowid")
            : ($"""
                WITH evidence AS MATERIALIZED (
                    SELECT event_key, account_scope_hash, admission_state, break_before, reason_code, created_at, decided_at
                    FROM quota_sample_admissions a NOT INDEXED WHERE {telling}
                )
                """, "quota_samples q NOT INDEXED LEFT JOIN evidence a ON a.event_key=q.event_key", "");

        // The legacy parser admits only the canonical codex account limit.
        // Rollout snapshots do not require the poller's email admission.
        cmd.CommandText = $"""
            {evidence}
            SELECT q.observed_at, NULLIF(q.fetched_at, q.observed_at), q.resets_at, q.used_percent, q.source,
                   a.account_scope_hash, q.plan_type, q.window_minutes, q.window_name,
                   a.break_before, a.reason_code, q.session_id, a.decided_at, a.created_at, q.rowid
            FROM {source}
            WHERE q.provider='codex' AND q.quality_epoch=$epoch
              {partition}
              AND q.provenance='OfficialLive' AND q.observed_at <= $until
              AND q.window_minutes>0
              AND q.used_percent BETWEEN 0 AND 100
              AND ((q.source=$poll AND (a.admission_state='accepted' OR EXISTS (
                    SELECT 1 FROM quota_sample_admissions old WHERE old.event_key=q.event_key
                      AND old.admission_state='accepted' AND old.reason_code='legacy_current_v12')))
                OR (q.source=$rollout AND COALESCE(a.admission_state,'pending')!='rejected'))
              {order}
            """;
        var meter = new LegacyForecastMeter([], [], []);
        var strings = new SqliteReadText();
        using (var r = await cmd.ExecuteReaderAsync(token))
        {
            while (r.Read())
            {
                token.ThrowIfCancellationRequested();
                var at = ReadMeterTime(r, 0);
                var fetched = r.IsDBNull(1) ? at : ReadMeterTime(r, 1);
                DateTimeOffset? available = r.IsDBNull(1) ? null : Latest(at, fetched);
                if (!r.IsDBNull(12)) available = Latest(available, Latest(at, ReadMeterTime(r, 12)));
                if (cursor.Live && !r.IsDBNull(13)) available = Latest(available, Latest(at, ReadMeterTime(r, 13)));
                if (available > until)
                {
                    meter.Open = Earliest(meter.Open, at);
                    continue;
                }
                var reading = new ForecastReading(at, fetched,
                    r.IsDBNull(2) ? default : ReadMeterTime(r, 2), r.GetDouble(3),
                    strings.Read(r, 4) == QuotaSources.CodexAppServerV2 ? "codex_app_server" : "codex_rollout",
                    r.IsDBNull(5) ? null : strings.Read(r, 5),
                    r.IsDBNull(6) ? "unknown" : strings.Read(r, 6).Trim().ToLowerInvariant(),
                    "codex", r.GetInt32(7), strings.Read(r, 8),
                    !r.IsDBNull(9) && r.GetBoolean(9),
                    !r.IsDBNull(10) && r.GetString(10) == "confirmed_reset_candidate",
                    r.IsDBNull(11) ? null : strings.Read(r, 11), AvailableAt: available);
                meter.Readings.Add(reading);
                meter.Rows.Add((UInt128)r.GetInt64(14));
            }
        }

        if (range == MeterRange.Second) return meter;
        var usageSql = await ResolveForecastUsageSqlAsync(cmd, token);
        cmd.CommandText = $"""
            SELECT DISTINCT b.observed_at FROM token_samples b
            WHERE b.provider='codex' AND b.quality_epoch=$epoch AND b.is_baseline=1
              AND b.observed_at <= $until AND {BuildUnsupersededBaselineSql("b", usageSql is not null)}
            ORDER BY b.observed_at
            """;
        using (var r = await cmd.ExecuteReaderAsync(token))
            while (r.Read()) meter.Gaps.Add(r.GetDateTimeOffset(0));

        return meter;
    }

    private static async Task<NativeForecastMeter> ReadNativeForecastMeterAsync(
        MeterCursor cursor, DateTimeOffset until, MeterRange range, CancellationToken token)
    {
        var scopes = cursor.Scopes ?? await ReadForecastScopesAsync(cursor, until, token);
        if (scopes is null) return new();
        using var cmd = CreateForecastMeterCommand(cursor, until);
        return await ReadForecastObservationsAsync(cmd, scopes, until, range, cursor.Live, cursor.From, token);
    }

    private static async Task<CodexObservationScopeIndex?> ReadForecastScopesAsync(
        MeterCursor cursor, DateTimeOffset until, CancellationToken token)
    {
        using var cmd = CreateForecastMeterCommand(cursor, until);
        cmd.CommandText = """
            SELECT count(*) FROM sqlite_master
            WHERE (type='table' AND name='codex_rate_limit_observations')
               OR (type='view' AND name='codex_rate_limit_observation_scopes_v2')
            """;
        if (Convert.ToInt64(await cmd.ExecuteScalarAsync(token)) != 2) return null;
        return await ReadCodexObservationScopeIndexAsync(cmd, token, until, cursor.Live, cursor.From);
    }

    private static async Task<ForecastCallBatch> ReadForecastCallMetersAsync(
        MeterCursor cursor, DateTimeOffset until, MeterRange range, CancellationToken token)
    {
        using var cmd = CreateForecastMeterCommand(cursor, until);
        var usageSql = await ResolveForecastUsageSqlAsync(cmd, token, range, cursor.From is not null);
        AddParameter(cmd, "$live", cursor.Live);
        var calls = new ForecastCallBatch();
        if (range == MeterRange.Second && usageSql is null) return calls;
        if (range != MeterRange.All && usageSql is not null)
        {
            // The split is not a record limit. Ties stay in one partition.
            // With no response at that rank the second range reads them all.
            cmd.CommandText = ActiveCodexUsageLedgerGeneration == 1 ? "SELECT COUNT(*) / 2 FROM token_samples" : """
                SELECT observed_at FROM codex_response_ledger WHERE observed_at <= $until
                ORDER BY observed_at LIMIT 1 OFFSET (SELECT COUNT(*) / 2 FROM codex_response_ledger)
                """;
            AddParameter(cmd, "$middle", await cmd.ExecuteScalarAsync(token) ?? "");
        }
        var models = usageSql is null ? await ReadModelTimelineAsync(cmd, token) : null;
        cmd.CommandText = usageSql is not null ? $"""
            SELECT t.observed_at, t.session_id, t.delta_input_tokens,
                   t.delta_cached_input_tokens, t.delta_output_tokens,
                   t.delta_reasoning_output_tokens, t.delta_total_tokens,
                   t.delta_cache_write_input_tokens, t.model, t.service_tier,
                   t.session_kind='subagent', t.token_count_observed_at, t.available_at, t.awaited, t.replaced
            FROM ({usageSql}) AS t WHERE +t.observed_at <= $until
            """ : $"""
            SELECT t.observed_at, t.session_id, t.delta_input_tokens,
                   t.delta_cached_input_tokens, t.delta_output_tokens,
                   t.delta_reasoning_output_tokens, t.delta_total_tokens,
                   t.delta_cache_write_input_tokens
            FROM token_samples t NOT INDEXED
            WHERE t.provider='codex' AND t.quality_epoch=$epoch AND t.observed_at <= $until
              AND {BuildCanonicalExactTokenEligibilitySql("t")}
            """;
        var sessions = new RepeatedText();
        var names = new RepeatedText(static text => text.Trim().ToLowerInvariant());
        var tiers = new RepeatedText(CodexRateLedger.Tier);
        using (var r = await cmd.ExecuteReaderAsync(token))
        {
            var row = new MeterRow(r);
            while (r.Read())
            {
                token.ThrowIfCancellationRequested();
                var at = ReadMeterTime(row.Bytes(0), r, 0);
                var session = sessions.Read(row, 1);
                var awaited = usageSql is null || row.IsNull(13) ? null : r.GetString(13);
                var sample = awaited is "+" or "-";
                if (sample) calls.SampleSessions[session] = awaited == "+" || calls.SampleSessions.GetValueOrDefault(session);
                else if (awaited is "") calls.Wait(at);
                else if (awaited is not null) calls.Awaited.Add((at, awaited));
                // The native response timestamp prices the call. Only the
                // paired token_count timestamp selects its quota observation.
                var countAt = usageSql is null || ActiveCodexUsageLedgerGeneration == 1 ? at : ReadMeterTimeOrNull(row, 11);
                calls.See(at, countAt);
                var context = models?.GetValueOrDefault(session)?.At(at);
                var model = usageSql is null ? context?.Model : names.ReadOrNull(row, 8);
                var tier = usageSql is null ? context?.Tier : tiers.ReadOrNull(row, 9);
                if (countAt > until)
                {
                    calls.Wait(at);
                    countAt = null;
                }
                var subagent = usageSql is null ? context?.Subagent ?? false : row.Int64(10) != 0;
                var available = usageSql is null ? context?.AvailableAt : ReadMeterTimeOrNull(row, 12);
                if (available > until)
                {
                    calls.Wait(at);
                    continue;
                }
                // Another copy of this response counts. What this one waits for
                // is noted above: a sample beside its count goes by this one.
                if (usageSql is not null && row.Int64(14) != 0) continue;
                // Other-provider responses share the local log, not the Codex allowance.
                if (model?.StartsWith("claude/", StringComparison.OrdinalIgnoreCase) == true) continue;
                if (sample) calls.Samples++;
                calls.Add(new(at, session, model ?? "(unknown)", tier ?? "unknown",
                    row.Int64(2), row.Int64(3), row.Int64(4), row.Int64(5),
                    row.Int64(6), row.Int64(7), subagent, countAt, available));
            }
        }

        return calls;
    }

    // A rollout copied to an archive can have two path-derived event keys.
    // Do not apply this key to polls, anonymous evidence or the WS-A meter.
    internal static void DeduplicateLegacyRollout(List<ForecastReading> readings) => DeduplicateLegacyRollout(readings, null);

    private static void DeduplicateLegacyRollout(List<ForecastReading> readings, List<UInt128>? rows)
    {
        var seen = new Dictionary<(string? Account, string Session, long At, string Window,
            int Minutes, DateTimeOffset Reset, double Used, string Plan), int>(readings.Count);
        var count = 0;
        for (var i = 0; i < readings.Count; i++)
        {
            var row = readings[i];
            if (row.Source == "codex_rollout" && !string.IsNullOrEmpty(row.Session))
            {
                var key = (row.Account, row.Session, row.At.ToUnixTimeMilliseconds(), row.Window,
                    row.Minutes, row.Reset, row.Used, row.Plan);
                if (seen.TryGetValue(key, out var pos))
                {
                    var existing = readings[pos];
                    readings[pos] = EarlierObservation(existing, row) with
                    {
                        Break = existing.Break || row.Break,
                        ConfirmedReset = existing.ConfirmedReset || row.ConfirmedReset
                    };
                    continue;
                }
                seen.Add(key, count);
            }
            if (rows is not null) rows[count] = rows[i];
            readings[count++] = row;
        }
        readings.RemoveRange(count, readings.Count - count);
        rows?.RemoveRange(count, rows.Count - count);
    }

    // WS-A v0.2 owns both objects. A legacy email scope and the new
    // truncated account-ID namespace must never be compared as raw peers.
    private static async Task<NativeForecastMeter> ReadForecastObservationsAsync(SqliteCommand cmd,
        CodexObservationScopeIndex scopes, DateTimeOffset until, MeterRange range, bool live, DateTimeOffset? from,
        CancellationToken token)
    {
        cmd.CommandText = """
            SELECT EXISTS(SELECT 1 FROM pragma_table_xinfo('codex_rate_limit_observations')
                          WHERE name='_observed_ms');
            """;
        var packed = Convert.ToInt64(await cmd.ExecuteScalarAsync(token)) != 0;
        // Read the packed values themselves. The contract columns would turn
        // both keys, the times and the tags into text for every row. A NULL
        // origin column means the row's own thread, zero a missing origin.
        var columns = packed ? $"""
            o._event_key, o._equiv_key, o.thread_id, o.page_id,
            CASE WHEN o._origin IS 0 THEN NULL WHEN o._origin IS NULL THEN 0 ELSE o._origin END, o.event_ordinal,
            o._observed_ms, o._raw_time, o._fetched_ms, {(live ? "o._ingested_ms" : "NULL")}, o._source=0,
            CASE WHEN o._plan IS 0 THEN NULL ELSE COALESCE(o._plan, 'unknown') END,
            CASE WHEN o._limit IS 0 THEN NULL ELSE o.limit_id END
            """ : $"""
            o.source_event_key, o.equivalence_key, o.thread_id, o.page_id,
            CASE WHEN o.origin_thread_id IS NULL THEN 0 WHEN o.origin_thread_id=o.thread_id THEN NULL
                 ELSE o.origin_thread_id END, o.event_ordinal,
            o.observed_at, o.observed_at_raw, o.fetched_at, {(live ? "o.ingested_at" : "NULL")}, o.source='codex_jsonl',
            NULLIF(COALESCE(o.plan_type, 'unknown'), 'pro'), NULLIF(o.limit_id, 'codex')
            """;
        var eligible = packed ? "o._observed_ms < $exclusive AND o._limit IS NOT NULL AND o._source IN (0,1)"
            : "o.observed_at < $exclusive AND o.limit_id IS NOT NULL AND o.source IN ('codex_jsonl','codex_app_server')";
        // Walk each half of the packed table once in rowid order. Going
        // through the key index would seek the table again for every row.
        // The first layout has no rowid; its table is ordered by source key.
        // Recent rows are few: only the packed layout has an index on their time.
        if (from is { } since)
        {
            if (!packed) throw new InvalidOperationException("The first observation layout is always read whole.");
            AddParameter(cmd, "$since", since.ToUnixTimeMilliseconds());
        }
        var partition = from is not null ? "AND o._observed_ms >= $since" : range == MeterRange.All ? "" : packed
            ? $"AND o.rowid {(range == MeterRange.First ? "<=" : ">")} (SELECT MAX(rowid)/2 FROM codex_rate_limit_observations)"
            : $"AND o.source_event_key {(range == MeterRange.First ? "<" : ">=")} '8'";
        cmd.CommandText = $"""
            SELECT {columns},
                   o.primary_used_percent, o.primary_window_minutes, o.primary_resets_at_unix,
                   o.secondary_used_percent, o.secondary_window_minutes, o.secondary_resets_at_unix,
                   CASE WHEN o.credits_balance_text IS NOT NULL
                        THEN 1 + 2*(o.credits_has_credits<>0) + 4*(o.credits_unlimited<>0) END,
                   o.credits_balance_text, o.credits_balance_e10
            FROM codex_rate_limit_observations o {(packed && from is null ? "NOT INDEXED" : "")}
            WHERE {eligible} {partition}
            """;
        var exclusive = until.AddMilliseconds(1);
        AddParameter(cmd, "$exclusive", packed
            ? exclusive.ToUnixTimeMilliseconds()
            : (object)exclusive.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"));

        var meter = new NativeForecastMeter();
        var pages = new NativePages(scopes);
        var origins = new RepeatedText();
        var plans = new RepeatedText(static text => text.Trim().ToLowerInvariant());
        var limits = new RepeatedText();
        // Balances repeat within a read, but a meter can also report
        // a distinct value on every event. Bound only this text cache.
        var balances = new RepeatedText(maxEntries: 16_384);
        using var r = await cmd.ExecuteReaderAsync(token);
        var row = new MeterRow(r);
        while (r.Read())
        {
            token.ThrowIfCancellationRequested();
            var at = packed ? DateTimeOffset.FromUnixTimeMilliseconds(row.Int64(6)) : r.GetDateTimeOffset(6);
            var rollout = row.Int64(10) != 0;
            // The packed timestamp is a millisecond index. JSONL preserves
            // its original instant, also used by the response-pair key.
            // Never round a nearby response into a match.
            if (rollout && !row.IsNull(7)
                && (SqliteReadText.TryUtc(r, 7, out var exact) ||
                    DateTimeOffset.TryParse(r.GetString(7), CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out exact))
                && exact.ToUnixTimeMilliseconds() == at.ToUnixTimeMilliseconds())
                at = exact;
            var polled = ReadNativeTime(row, 8, packed);
            var fetched = polled ?? at;
            if (at > until || fetched > until)
            {
                meter.Wait(at);
                continue;
            }
            DateTimeOffset? available = polled is null ? null : Latest(at, fetched);
            if (ReadNativeTime(row, 9, packed) is { } inserted)
            {
                if (inserted > until)
                {
                    meter.Wait(at);
                    continue;
                }
                available = Latest(available, Latest(at, inserted));
            }
            var key = NativeKey.Read(row, 0);
            pages.Read(row, 2, 3, meter.Pages);
            var account = CodexObservationScopeIndex.Combine(scopes.Direct(key), pages.Links,
                pages.Links is null ? null : row.Int64OrNull(5));
            if (account.Conflict)
            {
                meter.AddConflict(key, at);
                continue;
            }
            var scope = account.Hash;
            if (account.AvailableAt is { } linked) available = Latest(available, Latest(at, linked));
            var session = row.Type(4) switch
            {
                SQLitePCL.raw.SQLITE_NULL => pages.Thread,
                SQLitePCL.raw.SQLITE_INTEGER => null,
                _ => origins.Read(row, 4)
            };
            var source = rollout ? "codex_rollout" : "codex_app_server";
            var plan = row.IsNull(11) ? "pro" : plans.Read(row, 11);
            var limit = row.IsNull(12) ? "codex" : limits.Read(row, 12);
            var credits = row.Int64(19);
            ForecastReading? primary = null, secondary = null;
            ForecastBalance? mainBalance = null, secondBalance = null;
            for (var index = 13; index <= 16; index += 3)
            {
                // No window lasts zero minutes, but 0% used is a reading.
                var length = row.Int64(index + 1);
                if (length == 0) continue;
                var used = row.Double(index);
                if (used == 0 && row.IsNull(index)) continue;
                var minutes = checked((int)length);
                if (minutes <= 0 || used is < 0 or > 100) continue;
                var reset = row.Int64OrNull(index + 2) is { } unix ? DateTimeOffset.FromUnixTimeSeconds(unix) : default;
                var reading = new ForecastReading(at, fetched, reset, used, source, scope, plan, limit, minutes,
                    index == 13 ? "primary" : "secondary", Session: session, HasNativeAccountId: scope is not null,
                    AvailableAt: available);
                if (index == 13) primary = reading;
                else secondary = reading;
                if (reset == default || credits == 0) continue;
                var balance = new ForecastBalance(at, balances.Read(row, 20), (credits & 2) != 0, (credits & 4) != 0,
                    plan, limit, reset, scope, row.Int64OrNull(21), used, minutes, session);
                if (index == 13) mainBalance = balance;
                else secondBalance = balance;
            }
            if (primary is not null || secondary is not null)
                meter.Add(key, NativeKey.Read(row, 1), new(primary, secondary, mainBalance, secondBalance));
        }
        meter.Sort();
        // Recent rows follow the order a complete read gets from its two ranges.
        if (range == MeterRange.All) meter.Complete(halves: from is not null);
        return meter;
    }

    private static DateTimeOffset? ReadNativeTime(MeterRow row, int column, bool packed)
    {
        if (!packed) return row.IsNull(column) ? null : row.Reader.GetDateTimeOffset(column);
        return row.Int64OrNull(column) is { } milliseconds ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds) : null;
    }

    private sealed record ExecutionContextAt(string Model, string Tier, bool Subagent, DateTimeOffset? AvailableAt);
    private sealed class ModelTimeline(bool subagent, DateTimeOffset? started)
    {
        private readonly List<DateTimeOffset> _times = [];
        private readonly List<ExecutionContextAt> _values = [];
        private string? _tierModel;
        private string _tier = "unknown";

        public void Append(DateTimeOffset at, string model, string tier)
        {
            // A settings change without evidence for the executing model
            // cannot transfer speed or ownership between models.
            if (tier.Length != 0 || model == "(unknown)")
            {
                _tierModel = model;
                _tier = CodexRateLedger.Tier(tier);
            }
            _times.Add(at);
            _values.Add(new(model, model == _tierModel ? _tier : "unknown", subagent, started));
        }

        public ExecutionContextAt? At(DateTimeOffset at)
        {
            var i = _times.BinarySearch(at);
            if (i < 0) i = ~i - 1;
            return i >= 0 ? _values[i] : null;
        }
    }

    private static async Task<Dictionary<string, ModelTimeline>> ReadModelTimelineAsync(
        SqliteCommand cmd, CancellationToken token)
    {
        cmd.CommandText = """
            SELECT m.session_id, m.observed_at,
                   CASE WHEN COUNT(*)=1 THEN MIN(m.model) ELSE '(unknown)' END,
                   CASE WHEN COUNT(*)=1 THEN MIN(m.service_tier) ELSE '' END,
                   COALESCE(s.session_kind='subagent',0), s.started_at
            FROM codex_model_events m
            LEFT JOIN sessions s ON s.provider='codex' AND s.session_id=m.session_id
                 AND s.quality_epoch=m.quality_epoch AND (s.started_at IS NULL OR s.started_at <= $until)
            WHERE m.quality_epoch=$epoch AND m.observed_at <= $until
            GROUP BY m.session_id, m.observed_at ORDER BY m.session_id, m.observed_at
            """;
        using var r = await cmd.ExecuteReaderAsync(token);
        var timelines = new Dictionary<string, ModelTimeline>(StringComparer.Ordinal);
        while (r.Read())
        {
            var id = r.GetString(0);
            if (!timelines.TryGetValue(id, out var series))
                timelines.Add(id, series = new ModelTimeline(r.GetBoolean(4),
                    r.IsDBNull(5) ? null : ReadMeterTime(r, 5)));
            series.Append(r.GetDateTimeOffset(1), r.GetString(2).Trim().ToLowerInvariant(), r.GetString(3));
        }
        return timelines;
    }
}
