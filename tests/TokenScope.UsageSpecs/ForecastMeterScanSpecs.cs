using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

// The forecast walks its ledgers in storage order and in two ranges. These
// specs restate the published order and duplicate rules over plain contract
// rows, so a changed scan, key encoding or sort cannot pass unnoticed.
internal static class ForecastMeterScanSpecs
{
    private const string A = "aa11111111", B = "bb22222222";
    private static readonly DateTimeOffset Start = new(2026, 11, 2, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Until = Start.AddDays(2);
    private static readonly long Reset = Start.AddDays(6).ToUnixTimeSeconds();

    private sealed record Slot(ForecastReading? Primary, ForecastReading? Secondary,
        ForecastBalance? PrimaryBalance, ForecastBalance? SecondaryBalance)
    {
        public ForecastReading Clock => (Primary ?? Secondary)!;
        public IEnumerable<ForecastReading> Readings => new[] { Primary, Secondary }.OfType<ForecastReading>();
        public IEnumerable<ForecastBalance> Balances => new[] { PrimaryBalance, SecondaryBalance }.OfType<ForecastBalance>();
    }

    private sealed record Meter(List<Slot> Slots, List<DateTimeOffset> Gaps, List<ForecastReading> Aliases);

    public static async Task NativeOrderAsync()
    {
        var root = Directory.CreateTempSubdirectory("tokenscope-meter-scan-");
        try
        {
            var (rows, links) = Ledger(new Random(83));
            var published = new Dictionary<bool, string>();
            foreach (var packed in new[] { true, false })
            {
                var path = Path.Combine(root.FullName, packed ? "packed.db" : "first-layout.db");
                var db = new TelemetryRepository(path);
                await db.InitializeAsync(runAccountingQualityDiagnostic: false);
                if (!packed) await CreateFirstLayoutAsync(path);
                await db.InsertCodexRateLimitObservationsAsync(rows);
                await db.InsertCodexRateLimitAccountLinksAsync(links);
                Check(await IsPackedAsync(path) == packed, "The fixture did not create the intended table layout.");

                // The oracle reads the virtual contract columns and the SQL
                // scope view, neither of which the forecast scan uses.
                var stored = await db.GetCodexRateLimitObservationsAsync(Start.AddDays(-1), Start.AddDays(9));
                Check(stored.Count == rows.Count, "The fixture lost observations.");
                foreach (var live in new[] { false, true })
                {
                    var layout = $"{(packed ? "packed" : "first layout")}, {(live ? "live" : "replay")}";
                    foreach (var halves in new[] { false, true })
                    {
                        var expected = Expect(stored, live, halves);
                        Check(expected.Slots.Count > 100 && expected.Gaps.Count > 5 && expected.Aliases.Count > 10,
                            $"{layout}: the fixture no longer covers duplicates and conflicts.");
                        var actual = await ReadNativeAsync(path, live, halves);
                        var label = $"{layout}, {(halves ? "two ranges" : "one range")}";
                        Same(expected.Slots, actual.Slots, label + ": snapshots");
                        Same(expected.Gaps, actual.Gaps, label + ": conflicts");
                        Same(expected.Aliases, actual.Aliases, label + ": aliases");
                    }

                    var meter = Expect(stored, live, halves: true);
                    var reads = await Task.WhenAll(Enumerable.Range(0, 4).Select(
                        _ => db.ReadQuotaForecastAsync(Until, CancellationToken.None, live)));
                    foreach (var input in reads)
                    {
                        Same(meter.Slots.SelectMany(slot => slot.Readings).Where(r => r.Reset != default), input.Readings,
                            layout + ": published readings");
                        Same(meter.Slots.SelectMany(slot => slot.Balances), input.Balances, layout + ": published balances");
                        Same(meter.Gaps, input.Gaps.Take(meter.Gaps.Count), layout + ": published gaps");
                    }
                    var text = JsonSerializer.Serialize(reads[0]);
                    Check(reads.All(input => JsonSerializer.Serialize(input) == text),
                        layout + ": ranges sharing one account map disagreed between reads.");
                    Check(published.TryAdd(live, text) || published[live] == text,
                        layout + ": the table layout changed the forecast input.");
                }
            }
            Console.WriteLine($"PASS native scan: {rows.Count} observations, both layouts, one and two ranges, replay and live.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    // Every branch the scan decides on: packed, lowercase, short and
    // non-ASCII keys, keys sharing their first half, tags that look like
    // packed markers, missing and zero numbers, and clocks around the cutoff.
    private static (List<CodexRateLimitObservation> Rows, List<CodexRateLimitAccountLink> Links) Ledger(Random random)
    {
        T Pick<T>(params T[] values) => values[random.Next(values.Length)];
        string Digest()
        {
            var bytes = new byte[16];
            random.NextBytes(bytes);
            return Convert.ToHexString(bytes);
        }

        List<string> keys = ["7", "8", "7z-legacy", "8-legacy", "ABCDEFGHIJKLMNOP", "\uFFFD-key", "\U0001F600-key"];
        while (keys.Count < 40) keys.Add(Digest().ToLowerInvariant());
        while (keys.Count < 100)
        {
            var digest = Digest();
            keys.Add(digest);
            keys.Add(digest[..16] + Digest()[16..]);
        }
        while (keys.Count < 1200) keys.Add(Digest());
        var shuffled = keys.ToArray();
        random.Shuffle(shuffled);

        var equivalences = new List<string>();
        while (equivalences.Count < 48)
        {
            var digest = Digest();
            equivalences.Add(digest);
            equivalences.Add(digest.ToLowerInvariant());
            equivalences.Add(digest[..16] + Digest()[16..]);
        }

        string[] threads = ["0f2c6a6e-5f0e-4f35-9c1e-0c8c1d8f0a11", "7d6b1c52-98f1-47a0-8a44-9a7b0f1f7c22", "会话-é", "0"];
        var rows = new List<CodexRateLimitObservation>();
        foreach (var key in shuffled)
        {
            var rollout = random.Next(8) != 0;
            var thread = rollout ? Pick(threads) : null;
            var at = rows.Count % 40 == 0 ? Until.AddTicks(3_000 * random.Next(-5, 6))
                : Start.AddMinutes(random.Next(47 * 60)).AddTicks(random.Next(10_000_000));
            rows.Add(new CodexRateLimitObservation
            {
                SourceEventKey = key,
                EquivalenceKey = random.Next(2) == 0 ? Pick(equivalences.ToArray()) : Digest(),
                Source = random.Next(30) == 0 ? "other-provider"
                    : rollout ? CodexRateLimitObservationSources.CodexJsonl : CodexRateLimitObservationSources.CodexAppServer,
                ThreadId = thread,
                PageId = Pick<string?>(null, "", "p1", "p2"),
                OriginThreadId = random.Next(4) == 0 ? Pick<string?>(null, "0", "forked-session") : thread,
                EventOrdinal = Pick<long?>(null, 0, 3, 5, 9),
                ObservedAt = at,
                ObservedAtRaw = random.Next(6) switch
                {
                    0 => at.ToOffset(TimeSpan.FromHours(2)).ToString("O", CultureInfo.InvariantCulture),
                    1 => at.AddMilliseconds(40).UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                    2 => "unknown",
                    3 => CodexRateLimitObservationExtractor.FormatUtcMilliseconds(at),
                    _ => at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)
                },
                FetchedAt = Pick<DateTimeOffset?>(null, at, at, at.AddMinutes(random.Next(90)), at.AddHours(random.Next(60))),
                IngestedAt = at.AddHours(random.Next(30)),
                LimitId = Pick<string?>("codex", "codex", "codex", "codex", "premium", "base_model_inference", "0", "other", null),
                PlanType = Pick<string?>("pro", "pro", " Plus ", "PRO", "0", null),
                PrimaryUsedPercent = Pick<double?>(0, 0, 0.5, 12, 37, 99, 100, 100.5, -1, null),
                PrimaryWindowMinutes = Pick<long?>(300, 300, 10080, 10080, 10080, 10080, 10080, 0, -5, null),
                PrimaryResetsAtUnix = Pick<long?>(Reset, Reset, Reset + 1800, null),
                SecondaryUsedPercent = Pick<double?>(0, 12, null, null),
                SecondaryWindowMinutes = Pick<long?>(10080, 10080, 0, null),
                SecondaryResetsAtUnix = Pick<long?>(Reset, Reset + 60, null),
                CreditsBalanceText = Pick<string?>("0", "12.50", "9999999", null),
                CreditsBalanceE10 = Pick<long?>(0, 125_000_000_000, null),
                CreditsHasCredits = Pick<bool?>(true, true, false, null),
                CreditsUnlimited = Pick<bool?>(false, false, true, null)
            });
        }

        // Every link is older than the first event, so the scope view (which
        // has no cutoff) and the forecast must agree on each account.
        var links = new List<CodexRateLimitAccountLink>();
        for (var i = 0; i < rows.Count; i += 7)
            links.Add(CodexRateLimitObservationExtractor.CreateAccountLink("observation", rows[i].SourceEventKey, null,
                Pick(A, B), CodexRateLimitAccountEvidence.AppServerAccountHash, null, Start, Start));
        CodexRateLimitAccountLink Page(string thread, string page, long? from, string account) =>
            CodexRateLimitObservationExtractor.CreateAccountLink("thread_page", thread + "|" + page, from, account,
                CodexRateLimitAccountEvidence.RolloutCreatorAccountHash, null, Start, Start);
        // Page "p2" has no evidence, so its rows stay anonymous.
        foreach (var thread in threads)
        {
            links.Add(Page(thread, "", null, A));
            links.Add(Page(thread, "p1", 5, A));
        }
        links.Add(Page(threads[^1], "p1", 9, B));
        return (rows, links);
    }

    private sealed class Groups
    {
        private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);
        private readonly List<string> _order = [];
        public List<ForecastReading> Aliases { get; } = [];
        public IEnumerable<(string Group, Slot Slot)> InOrder => _order.Select(group => (group, _slots[group]));

        // The earliest usable copy wins, the first key on a tie, and takes
        // the place of the group's first key.
        public void Add(string group, Slot slot)
        {
            if (_slots.TryAdd(group, slot))
            {
                _order.Add(group);
                return;
            }
            var current = _slots[group];
            var keep = Clock(current).CompareTo(Clock(slot)) <= 0;
            _slots[group] = keep ? current : slot;
            Aliases.AddRange((keep ? slot : current).Readings);
        }

        private static (DateTimeOffset, DateTimeOffset, DateTimeOffset) Clock(Slot slot) =>
            (Max(slot.Clock.AvailableAt, Max(slot.Clock.At, slot.Clock.Fetched)), slot.Clock.Fetched, slot.Clock.At);
    }

    private static Meter Expect(IEnumerable<CodexRateLimitObservation> stored, bool live, bool halves)
    {
        var gaps = new List<DateTimeOffset>();
        Groups lower = new(), upper = new();
        // SQLite orders text by its UTF-8 bytes, not by UTF-16 code units.
        foreach (var row in stored.OrderBy(
                     entry => Convert.ToHexString(Encoding.UTF8.GetBytes(entry.SourceEventKey)), StringComparer.Ordinal))
        {
            if (Decode(row, live, gaps) is not { } slot) continue;
            var group = string.Join('\n', row.EquivalenceKey, row.AccountScopeHash is not null,
                row.AccountScopeHash ?? row.OriginThreadId ?? row.SourceEventKey);
            (halves && string.CompareOrdinal(row.SourceEventKey, "8") >= 0 ? upper : lower).Add(group, slot);
        }
        lower.Aliases.AddRange(upper.Aliases);
        foreach (var (group, slot) in upper.InOrder.ToArray()) lower.Add(group, slot);
        return new(lower.InOrder.Select(entry => entry.Slot).ToList(), gaps, lower.Aliases);
    }

    private static Slot? Decode(CodexRateLimitObservation row, bool live, List<DateTimeOffset> gaps)
    {
        var rollout = row.Source == CodexRateLimitObservationSources.CodexJsonl;
        if (row.LimitId is not { } limit || !rollout && row.Source != CodexRateLimitObservationSources.CodexAppServer) return null;
        var at = row.ObservedAt;
        if (rollout && DateTimeOffset.TryParse(row.ObservedAtRaw, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var exact)
            && exact.ToUnixTimeMilliseconds() == at.ToUnixTimeMilliseconds()) at = exact;
        var fetched = row.FetchedAt ?? at;
        if (at > Until || fetched > Until || (live && row.IngestedAt > Until)) return null;
        DateTimeOffset? available = row.FetchedAt is null ? null : Max(at, fetched);
        if (live) available = Max(available, Max(at, row.IngestedAt));
        if (row.AccountState == "conflict")
        {
            gaps.Add(at);
            return null;
        }
        var account = row.AccountScopeHash;
        if (account is not null) available = Max(available, at);
        var plan = (row.PlanType ?? "unknown").Trim().ToLowerInvariant();

        (ForecastReading?, ForecastBalance?) Window(string name, double? percent, long? length, long? resetsAt)
        {
            if (percent is not { } used || length is not { } minutes || minutes <= 0 || used is < 0 or > 100) return default;
            var reset = resetsAt is { } unix ? DateTimeOffset.FromUnixTimeSeconds(unix) : default;
            var reading = new ForecastReading(at, fetched, reset, used, rollout ? "codex_rollout" : "codex_app_server",
                account, plan, limit, (int)minutes, name, Session: row.OriginThreadId,
                HasNativeAccountId: account is not null, AvailableAt: available);
            var balance = reset == default || row.CreditsBalanceText is null
                || row.CreditsHasCredits is not { } has || row.CreditsUnlimited is not { } unlimited ? null
                : new ForecastBalance(at, row.CreditsBalanceText, has, unlimited, plan, limit, reset, account,
                    row.CreditsBalanceE10, used, (int)minutes, row.OriginThreadId);
            return (reading, balance);
        }

        var (primary, main) = Window("primary", row.PrimaryUsedPercent, row.PrimaryWindowMinutes, row.PrimaryResetsAtUnix);
        var (secondary, other) = Window("secondary", row.SecondaryUsedPercent, row.SecondaryWindowMinutes, row.SecondaryResetsAtUnix);
        return primary is null && secondary is null ? null : new(primary, secondary, main, other);
    }

    private static DateTimeOffset Max(DateTimeOffset? earlier, DateTimeOffset time) =>
        earlier is { } value && value > time ? value : time;

    private sealed record Response(string Id, string Fingerprint, DateTimeOffset At, DateTimeOffset Inserted,
        long Tokens, string? Model, string Kind, int Epoch, bool Paired);

    // Two ranges must list exactly the calls of one scan, in its order: the
    // responses by time and key, then the samples no response covers.
    public static async Task CallOrderAsync() => await WithResponsesAsync(async (path, db, rows) =>
    {
        var generation = TelemetryRepository.ActiveCodexUsageLedgerGeneration;
        foreach (var (until, live) in new[]
                 {
                     (Start.AddDays(1), false), (Start.AddDays(1), true), (Start.AddDays(3), true),
                     (Start.AddMinutes(61), false), (Start.AddMinutes(20), false), (Start.AddMinutes(-1), false)
                 })
        {
            var label = $"calls until {until:O}, {(live ? "live" : "replay")}";
            var whole = await ReadCallsAsync(path, until, live, "All");
            var ranges = await ReadCallsAsync(path, until, live, "First", "Second");
            Same(whole, ranges, label);
            Same(whole.Select(call => call.Tokens),
                (await db.ReadQuotaForecastAsync(until, CancellationToken.None, live)).Calls.Select(call => call.Tokens),
                label + ": published order");
            if (generation != 2) continue;

            var expected = rows.Where(row => row.Epoch == TelemetryRepository.CodexResponseLedgerEpoch
                    && row.At <= until && (!live || row.Inserted <= until))
                .GroupBy(row => row.Id, StringComparer.Ordinal)
                .Select(copies => copies.OrderBy(row => row.Fingerprint, StringComparer.Ordinal).First())
                .Where(row => row.Model?.StartsWith("claude/", StringComparison.Ordinal) != true)
                .OrderBy(row => row.At).ThenBy(row => row.Id, StringComparer.Ordinal)
                .Select(row => Describe(row.Tokens, row.At, row.Model?.Trim().ToLowerInvariant() ?? "(unknown)",
                    row.Kind == "subagent", row.Paired && row.At.AddSeconds(1) <= until))
                .Concat(Uncovered.Where(sample => sample.At <= until)
                    .Select(sample => Describe(sample.Tokens, sample.At, "(unknown)", false, false)));
            Same(expected, ranges.Select(call => Describe(
                call.Tokens, call.At, call.Model, call.Subagent, call.PairedReset is not null)), label + ": rows");
        }
        Console.WriteLine($"PASS call ranges: {rows.Count} responses with ties, variants, late imports and uncovered samples.");
    });

    private static string Describe(long tokens, DateTimeOffset at, string model, bool subagent, bool paired) =>
        $"{tokens} at {at:O} {model}{(subagent ? " subagent" : "")}{(paired ? " paired" : "")}";

    // The second range must carry a real share of the responses. Without
    // this, one connection reads them all while the other returns nothing.
    public static async Task CallBalanceAsync() => await WithResponsesAsync(async (path, _, rows) =>
    {
        var generation = TelemetryRepository.ActiveCodexUsageLedgerGeneration;
        if (generation != 2)
        {
            Console.WriteLine("SKIP call balance: this build reads the legacy ledger.");
            return;
        }
        var first = await ReadCallsAsync(path, Start.AddDays(1), false, "First");
        var second = (await ReadCallsAsync(path, Start.AddDays(1), false, "Second"))
            .Where(call => Uncovered.All(sample => sample.Tokens != call.Tokens)).ToList();
        Check(first.Count > rows.Count / 3 && second.Count > rows.Count / 3,
            $"The response ranges are {first.Count} and {second.Count} calls: one connection does all the work.");
        Check(first.Max(call => call.At) < second.Min(call => call.At), "Responses of one instant were split across ranges.");
    });

    private static readonly (long Tokens, DateTimeOffset At)[] Uncovered =
        [(900_001, Start.AddMinutes(-30)), (900_002, Start.AddMinutes(30).AddTicks(3)), (900_003, Start.AddMinutes(600))];

    private static async Task WithResponsesAsync(Func<string, TelemetryRepository, List<Response>, Task> run)
    {
        var root = Directory.CreateTempSubdirectory("tokenscope-call-scan-");
        try
        {
            var path = Path.Combine(root.FullName, "calls.db");
            var db = new TelemetryRepository(path);
            await db.InitializeAsync(runAccountingQualityDiagnostic: false);
            foreach (var (tokens, at) in Uncovered)
            {
                var usage = new TokenUsage(tokens, 0, 0, 0, 0, tokens);
                var session = "uncovered-" + tokens;
                await db.InsertTokenSampleAsync(new TokenSample(session, "codex", session, at, usage, usage,
                    false, ProvenanceGrade.LocalExact)
                {
                    LogicalEventKey = EventKeyFactory.CreateLogicalToken("codex", session, 1), TokenOrdinal = 1,
                    SemanticFingerprint = EventKeyFactory.CreateTokenSemanticFingerprint(at, usage, usage, null)
                });
            }

            var rows = new List<Response>();
            for (var i = 0; i < 600; i++)
            {
                // Five responses share each instant, in an order unlike their ids.
                var at = Start.AddMinutes(i / 5).AddTicks(17);
                var id = $"r{i * 37 % 600:000}";
                var model = i % 13 == 0 ? "claude/other" : i % 4 == 0 ? " GPT-6.2-Astra " : i % 4 == 1 ? null : "gpt-6.3-astra";
                var inserted = i % 11 == 0 ? Start.AddDays(2) : at;
                var kind = i % 3 == 0 ? "subagent" : "main";
                rows.Add(new(id, "b", at, inserted, 1_000 + i, model, kind,
                    TelemetryRepository.CodexResponseLedgerEpoch, i % 7 == 0));
                if (i % 50 == 0)
                    rows.Add(new(id, "a", at, Start.AddDays(2), 100_000 + i, model, kind,
                        TelemetryRepository.CodexResponseLedgerEpoch, i % 7 == 0));
                if (i % 60 == 0)
                    rows.Add(new("older-epoch-" + i, "a", at, at, 200_000 + i, model, kind,
                        TelemetryRepository.CodexResponseLedgerEpoch - 1, false));
            }
            await using (var cx = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                await cx.OpenAsync();
                using var tx = cx.BeginTransaction();
                using var cmd = cx.CreateCommand();
                cmd.Transaction = tx;
                foreach (var row in rows)
                {
                    cmd.Parameters.Clear();
                    cmd.CommandText = """
                        INSERT INTO codex_response_ledger
                          (issuer,response_id,content_fingerprint,ledger_epoch,session_id,turn_id,observed_at,
                           source_path,source_ordinal,source_line_offset,input_tokens,cached_input_tokens,
                           cache_write_input_tokens,output_tokens,reasoning_output_tokens,total_tokens,
                           session_kind,inserted_at,record_model)
                        VALUES ('issuer',$id,$fp,$epoch,'s','t',$at,'file',1,1,$tokens,0,0,0,0,$tokens,$kind,$inserted,$model);
                        """;
                    cmd.Parameters.AddWithValue("$id", row.Id);
                    cmd.Parameters.AddWithValue("$fp", row.Fingerprint);
                    cmd.Parameters.AddWithValue("$epoch", row.Epoch);
                    cmd.Parameters.AddWithValue("$at", row.At.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
                    cmd.Parameters.AddWithValue("$tokens", row.Tokens);
                    cmd.Parameters.AddWithValue("$kind", row.Kind);
                    cmd.Parameters.AddWithValue("$inserted", row.Inserted.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
                    cmd.Parameters.AddWithValue("$model", (object?)row.Model ?? DBNull.Value);
                    await cmd.ExecuteNonQueryAsync();
                    if (!row.Paired) continue;
                    cmd.CommandText = """
                        INSERT OR IGNORE INTO codex_response_token_pairs
                          (issuer,response_id,session_id,token_count_observed_at,token_count_ordinal,source_path)
                        VALUES ('issuer',$id,'s',$countAt,1,'file');
                        """;
                    cmd.Parameters.AddWithValue("$countAt",
                        row.At.AddSeconds(1).UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
                    await cmd.ExecuteNonQueryAsync();
                }
                tx.Commit();
            }
            await run(path, db, rows);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    // The readers are private; the replay tool reaches them the same way.
    private static readonly Type Repository = typeof(TelemetryRepository);
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Static;

    private static T Get<T>(object source, string name) =>
        (T)source.GetType().GetProperty(name)!.GetValue(source)!;

    private static async Task<object[]> ReadRangesAsync(string reader, string path, DateTimeOffset until, bool live, string[] ranges)
    {
        await using var cx = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await cx.OpenAsync();
        using var tx = cx.BeginTransaction(deferred: true);
        var cursor = Activator.CreateInstance(Repository.GetNestedType("MeterCursor", BindingFlags.NonPublic)!, cx, tx, live)!;
        var results = new List<object>();
        foreach (var range in ranges)
        {
            var part = Enum.Parse(Repository.GetNestedType("MeterRange", BindingFlags.NonPublic)!, range);
            var task = (Task)Repository.GetMethod(reader, Hidden)!.Invoke(null, [cursor, until, part, CancellationToken.None])!;
            await task;
            results.Add(Get<object>(task, "Result"));
        }
        return [.. results];
    }

    private static async Task<Meter> ReadNativeAsync(string path, bool live, bool halves)
    {
        var ranges = halves ? new[] { "First", "Second" } : new[] { "All" };
        var parts = await ReadRangesAsync("ReadNativeForecastMeterAsync", path, Until, live, ranges);
        if (halves) parts[0].GetType().GetMethod("Append")!.Invoke(parts[0], [parts[1]]);
        static TValue? Field<TValue>(object snapshot, string name) where TValue : class =>
            (TValue?)snapshot.GetType().GetProperty(name)!.GetValue(snapshot);
        var slots = Get<System.Collections.IEnumerable>(parts[0], "Snapshots").Cast<object>().Select(snapshot => new Slot(
            Field<ForecastReading>(snapshot, "Primary"), Field<ForecastReading>(snapshot, "Secondary"),
            Field<ForecastBalance>(snapshot, "PrimaryBalance"), Field<ForecastBalance>(snapshot, "SecondaryBalance"))).ToList();
        Check(Get<int>(parts[0], "Count") == slots.Count, "The snapshot count differs from the snapshots.");
        return new(slots, Get<List<DateTimeOffset>>(parts[0], "Gaps"), Get<List<ForecastReading>>(parts[0], "PairAliases"));
    }

    private static async Task<List<ForecastCall>> ReadCallsAsync(string path, DateTimeOffset until, bool live, params string[] ranges)
    {
        var parts = await ReadRangesAsync("ReadForecastCallMetersAsync", path, until, live, ranges);
        var batches = Array.CreateInstance(parts[0].GetType(), parts.Length);
        for (var i = 0; i < parts.Length; i++) batches.SetValue(parts[i], i);
        // A reset for every count instant exposes which calls carry a pair.
        var resets = new Dictionary<(DateTimeOffset At, string Session), ForecastReading>();
        for (var minute = 0; minute < 120; minute++)
        {
            var at = Start.AddMinutes(minute).AddTicks(17).AddSeconds(1);
            resets.Add((at, "s"), new(at, at, Start.AddDays(5), 1, "codex_rollout", Session: "s"));
        }
        return (List<ForecastCall>)Repository.GetMethod("PairCalls", Hidden)!.Invoke(null, [batches, resets])!;
    }

    private static async Task<bool> IsPackedAsync(string path)
    {
        await using var cx = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await cx.OpenAsync();
        using var cmd = cx.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_xinfo('codex_rate_limit_observations') WHERE name='_observed_ms'";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync()) == 1;
    }

    // The table of contract v0.2, as its first builds created it.
    private static async Task CreateFirstLayoutAsync(string path)
    {
        await using var cx = new SqliteConnection($"Data Source={path};Pooling=False");
        await cx.OpenAsync();
        using var cmd = cx.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE codex_rate_limit_observations (
                source_event_key TEXT PRIMARY KEY, equivalence_key TEXT NOT NULL, source TEXT NOT NULL,
                thread_id TEXT, page_id TEXT, origin_thread_id TEXT, event_ordinal INTEGER, line_number INTEGER,
                line_offset INTEGER, collection_item TEXT, first_event_key TEXT, first_scan_file_id INTEGER,
                observed_at TEXT NOT NULL, observed_at_raw TEXT NOT NULL, fetched_at TEXT, ingested_at TEXT NOT NULL,
                limit_id TEXT, limit_name TEXT, plan_type TEXT, primary_used_percent REAL,
                primary_window_minutes INTEGER, primary_resets_at_unix INTEGER, secondary_used_percent REAL,
                secondary_window_minutes INTEGER, secondary_resets_at_unix INTEGER, credits_balance_text TEXT,
                credits_balance_e10 INTEGER, credits_has_credits INTEGER, credits_unlimited INTEGER,
                rate_limit_reached_type TEXT, spend_control_reached_json TEXT, individual_limit_json TEXT,
                extra_json TEXT, parse_warnings TEXT
            ) WITHOUT ROWID;
            """;
        await cmd.ExecuteNonQueryAsync();
    }

    // Serialized text also separates equal instants with different offsets.
    private static void Same<T>(IEnumerable<T> expected, IEnumerable<T> actual, string label)
    {
        var want = expected.Select(value => JsonSerializer.Serialize(value)).ToArray();
        var got = actual.Select(value => JsonSerializer.Serialize(value)).ToArray();
        for (var i = 0; i < Math.Max(want.Length, got.Length); i++)
            if (i >= want.Length || i >= got.Length || want[i] != got[i])
                throw new InvalidOperationException($"{label}: item {i} of {want.Length} (read {got.Length}) differs."
                    + $"\n  expected {(i < want.Length ? want[i] : "nothing")}\n  read     {(i < got.Length ? got[i] : "nothing")}");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
