using System.Text.Json;
using TokenScope.Core.Analytics;
using TokenScope.Core.Collectors;
using TokenScope.Core.Domain;
using TokenScope.Core.Hosting;
using TokenScope.Core.IO;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;
using TokenScope.Core.T3Code;

internal static class QuotaHistoryContinuitySpecs
{
    private static readonly DateTimeOffset Start = new(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset End = Start.AddDays(42);
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public static Task SampledAsync() => WithRepositoryAsync(async repository =>
    {
        var scope = TelemetryRepository.CreateAccountReadEmailScopeV12("chatgpt", "history@example.test")!;
        DateTimeOffset At(int i) => Start.AddMinutes(40 * i);
        var samples = new List<QuotaSampleEnvelopeV12>();
        for (var i = 0; i <= 1500; i++)
        {
            Add("primary", i);
            if (i != 750) Add("secondary", i);
        }
        await repository.StoreQuotaSamplesV12Async(samples);
        var history = await repository.GetQuotaHistoryAsync(42, End, default);
        var shown = Enumerable.Range(0, 1501).Where(i => i != 750).Select(At).ToArray();
        // Both lines display the same 80-minute interval. Only the first had a reading in it.
        foreach (var window in new[] { "secondary", "primary" })
        {
            var points = history.Points.Where(p => p.WindowName == window).ToArray();
            if (!points.Select(p => p.ObservedAt).SequenceEqual(shown) || points.Any(p => p.SeriesKey is null))
                throw new InvalidOperationException($"{window}: unexpected selection or account ({points.Length} readings).");
            CheckHistoryAndOverview(history, window,
                at => window == "primary" || at < At(751) ? Start : At(751), sampled: window == "primary");
        }
        // Both edges of the overscan are outside the view. Even with only one point left,
        // the first service interruption can be between the original start and that point.
        CheckOverview(history, "primary", _ => Start, At(749), At(752));
        CheckOverview(history, "primary", _ => Start, At(751), At(752));
        CheckOverview(history, "secondary", _ => At(751), At(751), At(752), sampled: false);
        var single = await repository.GetQuotaHistoryAsync(1, At(1), default);
        if (single.Points.Count != 2) throw new InvalidOperationException("Expected a single reading per window.");
        CheckHistoryAndOverview(single, "primary", _ => Start, sampled: false);

        void Add(string window, int i) => samples.Add(TelemetryRepository.CreateQuotaEnvelopeV12(
            new QuotaSampleWrite($"{window}-{i}", "codex", null, At(i),
                new QuotaWindow(window, 30, 60_480, End, "pro", ProvenanceGrade.OfficialLive)
                    { Source = QuotaSources.CodexAppServerV2, FetchedAt = At(i) }), scope));
    });

    public static Task BoundariesAsync() => WithRepositoryAsync(async repository =>
    {
        // One interval is exactly 60 minutes. Reading 750 is missing, and a local cycle changes at 1000.
        DateTimeOffset At(int i) => Start.AddMinutes(40 * i + (i < 250 ? 0 : 20));
        var batch = new List<QuotaSampleWrite>();
        for (var i = 0; i <= 1501; i++)
        {
            if (i == 750) continue;
            batch.Add(new($"local-{i}", "codex", "rollout", At(i),
                new QuotaWindow("primary", i < 1000 ? 70 : 5, 40_320, i < 1000 ? At(1000) : At(1000).AddDays(28),
                    "pro", ProvenanceGrade.OfficialLive) { Source = QuotaSources.CodexLocalJsonl, FetchedAt = At(i) }));
        }
        await repository.CommitCollectorBatchAsync([], batch, null, null, null,
            new CollectorCheckpoint("local.jsonl", 1, 1, End, null, End),
            new SourceContinuityMarker("collector", "local.jsonl", 1, "test", End));
        var history = await repository.GetQuotaHistoryAsync(42, End, default);
        var times = history.Points.Select(p => p.ObservedAt).ToHashSet();
        if (times.Count != 1500 || !times.IsSupersetOf([At(0), At(749), At(751), At(999), At(1000), At(1501)])
            || times.Contains(At(750)) || history.Points.Any(p => p.SeriesKey is not null || p.BreakBefore != (p.ObservedAt == At(1000)))
            || history.LocalBoundaries.Count != 1 || history.ResetEvents.Count != 0)
            throw new InvalidOperationException("Sampling lost a gap endpoint or changed a local boundary.");
        DateTimeOffset Since(DateTimeOffset at) => at >= At(1000) ? At(1000) : at >= At(751) ? At(751) : Start;
        CheckHistoryAndOverview(history, "primary", Since);
        CheckOverview(history, "primary", Since, At(749), At(1001));
        CheckOverview(history, "primary", Since, At(250), At(1100));
    });

    public static Task ResetAsync() => WithRepositoryAsync(async repository =>
    {
        // Every interval exceeds an hour. The ordinary stride would skip the first new reading.
        DateTimeOffset At(int i) => Start.AddMinutes(61 * i);
        var scope = TelemetryRepository.CreateAccountReadEmailScopeV12("chatgpt", "history@example.test")!;
        await repository.StoreQuotaSamplesV12Async([.. Enumerable.Range(0, 1501).Select(i =>
            TelemetryRepository.CreateQuotaEnvelopeV12(new QuotaSampleWrite($"sparse-{i}", "codex", null, At(i),
                new QuotaWindow("primary", i < 750 ? 70 : 5, 61 * 751, i < 750 ? At(750) : At(1501),
                    "pro", ProvenanceGrade.OfficialLive) { Source = QuotaSources.CodexAppServerV2, FetchedAt = At(i) }), scope))]);
        var history = await repository.GetQuotaHistoryAsync(64, Start.AddDays(64), default);
        var times = history.Points.Select(p => p.ObservedAt).ToHashSet();
        if (times.Count != 1500 || !times.IsSupersetOf([At(0), At(749), At(750), At(1500)])
            || history.ResetEvents is not [{ BeforeUsedPercent: 70, AfterUsedPercent: 5 } reset]
            || reset.ObservedAt != At(750) || reset.SeriesKey is null || history.LocalBoundaries.Count != 0)
            throw new InvalidOperationException($"Expected both sides of one official reset at 750. "
                + $"Read {times.Count} points, {history.ResetEvents.Count} resets, {history.LocalBoundaries.Count} local transitions.");
        CheckHistoryAndOverview(history, "primary", at => at);
        if (Project(history, "primary").Where(p => p.Reset).SingleOrDefault() is not { Gap: "reset" } marked
            || marked.At != reset.ObservedAt)
            throw new InvalidOperationException("An isolated reading lost its confirmed reset.");
        if (Project(history with { ResetEvents = [] }, "primary").Any(p => p.Reset))
            throw new InvalidOperationException("The overview inferred an extra reset despite an empty confirmed event list.");
    });

    public static Task OverviewResetAsync() => WithRepositoryAsync(async repository =>
    {
        var scope = TelemetryRepository.CreateAccountReadEmailScopeV12("chatgpt", "history@example.test")!;
        DateTimeOffset At(int minute) => Start.AddMinutes(minute);
        await repository.StoreQuotaSamplesV12Async([.. Enumerable.Range(0, 2996).Select(i =>
            TelemetryRepository.CreateQuotaEnvelopeV12(new QuotaSampleWrite($"minute-{i}", "codex", null, At(i),
                new QuotaWindow("primary", i is >= 11 and <= 31 ? 20 : 80, 10_080, Start.AddDays(7),
                    "pro", ProvenanceGrade.OfficialLive) { Source = QuotaSources.CodexAppServerV2, FetchedAt = At(i) }), scope))]);
        var history = await repository.GetQuotaHistoryAsync(3, Start.AddDays(3), default);
        if (history.ResetEvents is not [{ SeriesKey: not null } reset] || reset.ObservedAt != At(11)
            || history.Points.Count != 1500 || history.Points.Any(p => p.ObservedAt == At(31)))
            throw new InvalidOperationException($"Expected one reset at minute 11 confirmed by omitted minute 31. "
                + $"Read {history.Points.Count} points and {history.ResetEvents.Count} resets.");
        var overview = Project(history, "primary");
        if (overview.Where(p => p.Reset).Select(p => p.At).SingleOrDefault() != reset.ObservedAt
            || overview.Single(p => p.At == reset.ObservedAt).Gap != "reset")
            throw new InvalidOperationException("The overview lost the reset when its confirming reading was omitted.");

        // A matching display prefix is not the full account identity. Neither another account nor
        // another window can supply this reset, even at precisely the same time.
        var foreign = history with { ResetEvents = [reset with { SeriesKey = reset.SeriesKey + "-other" },
            reset with { WindowName = "secondary" }] };
        if (Project(foreign, "primary").Any(p => p.Reset) || Project(history, "primary", days: 2).Any(p => p.Reset))
            throw new InvalidOperationException("A different series, window or date range supplied the reset.");

        // Interleave a local line in the same window. Its confirming reading is also omitted.
        DateTimeOffset Local(int minute) => At(minute).AddSeconds(20);
        await repository.CommitCollectorBatchAsync([], [.. Enumerable.Range(0, 2996).Select(i =>
            new QuotaSampleWrite($"local-minute-{i}", "codex", "rollout", Local(i),
                new QuotaWindow("primary", i is >= 11 and <= 31 ? 20 : 80, 10_080, Start.AddDays(7),
                    "pro", ProvenanceGrade.OfficialLive) { Source = QuotaSources.CodexLocalJsonl, FetchedAt = Local(i) }))],
            null, null, null, new CollectorCheckpoint("local.jsonl", 1, 1, End, null, End),
            new SourceContinuityMarker("collector", "local.jsonl", 1, "test", End));
        var both = await repository.GetQuotaHistoryAsync(3, Start.AddDays(3), default);
        if (both.Points.Count != 3000 || both.Points.Any(p => p.ObservedAt == Local(31))
            || both.ResetEvents is not [var official] || official != reset)
            throw new InvalidOperationException("The second source changed the selection or the confirmed account resets.");
        DateTimeOffset Since(DateTimeOffset at) => at.Second == 0 ? Start : Local(0);
        CheckHistoryAndOverview(both, "primary", Since);
        CheckOverview(both, "primary", Since, At(11), At(1500));
        foreach (var line in LocalDashboardHost.OpenAiLines(both, At(11), At(1500)))
            if (!line.ResetsFromHistory || line.Points.Where(p => p.Reset).SingleOrDefault()?.At !=
                (line.ScopeKey == "legacy" ? Local(11) : At(11)))
                throw new InvalidOperationException("A clipped line lost its reset confirmed before sampling.");
    });

    public static Task ResetOverflowAsync() => WithRepositoryAsync(async repository =>
    {
        // Three sustained drops and a rollover every five hours. Both sides of the resets
        // exceed the point budget even in the 45-day view, where the resets alone would fit.
        var scope = new QuotaAccountScopeV12(new string('a', 64), TelemetryRepository.AccountReadEmailScopeSourceV12);
        DateTimeOffset At(int i) => Start.AddMinutes(i * 30);
        var end = At(4000);
        var samples = new List<QuotaSampleEnvelopeV12>();
        for (var i = 0; i < 4000; i++)
        {
            Add("primary", i % 10 is 1 or 4 or 7 ? 80 : 20, 10);
            Add("secondary", 30, 336);

            void Add(string window, int used, int cycle) => samples.Add(TelemetryRepository.CreateQuotaEnvelopeV12(
                new QuotaSampleWrite(window + i, "codex", null, At(i),
                    new QuotaWindow(window, used, cycle * 30, At((i / cycle + 1) * cycle), "pro", ProvenanceGrade.OfficialLive)
                        { Source = QuotaSources.CodexAppServerV2, FetchedAt = At(i) }), scope));
        }
        await repository.StoreQuotaSamplesV12Async(samples);
        foreach (var days in new[] { 90, 45 })
        {
            var history = await repository.GetQuotaHistoryAsync(days + 1, end, default);
            var from = end.AddDays(-days);
            foreach (var window in new[] { "primary", "secondary" })
            {
                var raw = history.Points.Where(p => p.WindowName == window).ToArray();
                var kept = raw.Where(p => p.ObservedAt >= from).ToDictionary(p => p.ObservedAt);
                var resets = history.ResetEvents.Where(r => r.WindowName == window && r.ObservedAt >= from)
                    .ToDictionary(r => r.ObservedAt);
                var expected = window == "primary" ? (days == 90 ? 1599 : 864) : (days == 90 ? 11 : 6);
                if (raw.Length != 1500 || resets.Count != expected)
                    throw new InvalidOperationException($"{days}d {window}: read {raw.Length} points and {resets.Count} resets.");

                var points = Lines(history, window, from, end).Single().Points;
                var marked = points.Where(p => p.Reset).Select(p => p.At).ToHashSet();
                var crossed = points.Zip(points.Skip(1)).Count(pair => !pair.Second.Reset && pair.Second.Gap is null
                    && resets.Keys.Any(at => pair.First.At < at && at < pair.Second.At));
                if (!marked.SetEquals(resets.Keys) || crossed != 0)
                    throw new InvalidOperationException($"{days}d {window}: {resets.Count} resets, {marked.Count} marked, "
                        + $"{resets.Keys.Except(marked).Count()} missed, {marked.Except(resets.Keys).Count()} extra, {crossed} crossings.");
                if (!points.Select(p => p.At).SequenceEqual(kept.Keys.Union(resets.Keys).Order())
                    || points.Any(p => p.Gap != (p.Reset ? "reset" : null)
                        || (kept.TryGetValue(p.At, out var original)
                            ? p.UsedPercent != original.UsedPercent || p.ResetAt != original.ResetsAt
                            : p.UsedPercent != resets[p.At].AfterUsedPercent || p.ResetAt != null)))
                    throw new InvalidOperationException($"{days}d {window}: changed, duplicated or invented a reading.");
            }

            var primary = history.Points.Where(p => p.WindowName == "primary").ToArray();
            var times = primary.Select(p => p.ObservedAt).ToHashSet();
            var omitted = history.ResetEvents.First(r => r.WindowName == "primary" && r.ObservedAt >= from && !times.Contains(r.ObservedAt));
            var at = omitted.ObservedAt;
            // A cut can leave a reset as the only visible reading, or put it just beyond either edge.
            if (Lines(history, "primary", at, at.AddTicks(1)).Single().Points is not [{ Reset: true, Gap: "reset", ResetAt: null } only]
                || only.At != at || only.UsedPercent != omitted.AfterUsedPercent
                || Lines(history, "primary", at.AddMinutes(-1), at).Length != 0
                || Lines(history, "primary", at.AddTicks(1), at.AddMinutes(1)).Length != 0)
                throw new InvalidOperationException("A clipped reset moved to the wrong side of a display boundary.");

            // Same prefix, wrong window and local observations must never supply or acquire account resets.
            var mixed = history with
            {
                Points = [.. primary, .. primary.Select(p => p with { SeriesKey = null, Source = QuotaSources.CodexLocalJsonl })],
                ResetEvents = [omitted, omitted with { SeriesKey = omitted.SeriesKey + "-other" },
                    omitted with { WindowName = "secondary" }, omitted with { SeriesKey = null }]
            };
            var lines = LocalDashboardHost.OpenAiLines(mixed, from, end);
            if (lines.Length != 2 || lines.Single(l => l.ScopeKey == "legacy").Points.Any(p => p.Reset || p.At == at)
                || lines.Single(l => l.ScopeKey != "legacy").Points.Where(p => p.Reset).Single().At != at)
                throw new InvalidOperationException("An unrelated reset affected the overview.");
        }
    });

    public static Task AccountSwitchAsync() => CheckAccountSwitch(sampled: false);
    public static Task SampledAccountSwitchAsync() => CheckAccountSwitch(sampled: true);

    private static Task CheckAccountSwitch(bool sampled)
    {
        // One admission series per window, but native accounts A -> B -> A. Only the
        // middle drop has its high, low and confirming reading in the same account run.
        const string a = "abcdef0123", b = "fedcba9876";
        var primary = new string('1', 64);
        var windows = new[] { ("primary", primary, 300), ("secondary", new string('2', 64), 10080) };
        int[] used = [80, 20, 20, 80, 15, 15, 80, 20, 20];
        int Offset(int i) => i is >= 1 and <= 6 ? 2 : 0;
        DateTimeOffset At(int i) => Start.AddMinutes(i * 30 + Offset(i)).AddTicks(1234567);
        var days = sampled ? 45 : 1;
        var to = At(used.Length);
        var from = to.AddDays(-days);
        var points = new List<QuotaHistoryPoint>();
        var runs = new List<QuotaHistoryAccountRun>();
        foreach (var (window, series, minutes) in windows)
        {
            runs.Add(new(window, series, At(0), At(0), a));
            runs.Add(new(window, series, At(1), At(6), b) { ResetTimes = window == "primary" ? [At(4)] : [] });
            runs.Add(new(window, series, At(7), At(8), a));
            for (var i = 0; i < used.Length; i++)
            {
                // The cap omitted both a switch and a real reset. The return to A survived.
                if (sampled && window == "primary" && i is 1 or 4) continue;
                var value = window == "primary" ? used[i] : 30;
                points.Add(new(At(i), window, value, 100 - value, Start.AddMinutes(minutes + Offset(i)),
                    QuotaSources.CodexAppServerV2, ProvenanceGrade.OfficialLive)
                {
                    SeriesKey = series, WindowMinutes = minutes, SampledSince = sampled ? At(0) : null,
                    HasLaterInRun = sampled && i < used.Length - 1
                });
            }
        }
        QuotaResetEvent Drop(int i) => new(At(i), "primary", used[i - 1], used[i]) { SeriesKey = primary };
        var history = new QuotaHistorySnapshot(to, from.AddDays(-1), to, points.OrderBy(p => p.ObservedAt).ToArray(),
            [Drop(1), Drop(4), Drop(7)]) { AccountRuns = runs };
        foreach (var legacy in new[] { history with { AccountRuns = null }, history with { AccountRuns = [] } })
        {
            var line = Lines(legacy, "primary", from, to).Single();
            if (!line.Points.Where(p => p.Reset).Select(p => p.At).SequenceEqual([At(1), At(4), At(7)]))
                throw new InvalidOperationException("History without account evidence lost its original resets.");
        }

        var lines = LocalDashboardHost.OpenAiLines(history, from, to);
        var views = OverviewUsageProjector.Build(new("quota-history", TimeZoneInfo.Utc, Days: days), to,
            OverviewLedger.Missing, OverviewLedger.Missing, OverviewT3.Missing, new([], lines));
        var shown = views.Overview.QuotaHistory.Where(l => l.Provider == "openai").ToArray();
        var json = JsonSerializer.Serialize(new { lines, shown }, Web);
        if (lines.Length != 2 || shown.Length != 2 || json.Contains(a) || json.Contains(b))
            throw new InvalidOperationException("An account switch split a series or exposed a native account key.");
        foreach (var (window, series, minutes) in windows)
        {
            var raw = lines.Single(l => l.PoolKey == window && l.ScopeKey == series[..16]);
            var projected = shown.Single(l => l.PoolKey == window && l.ScopeKey == series[..16]);
            if (projected.Points.Length != used.Length || raw.Points.Length != used.Length)
                throw new InvalidOperationException($"{days}d {window}: expected {used.Length} readings, "
                    + $"got {raw.Points.Length} then {projected.Points.Length}.");
            for (var i = 0; i < used.Length; i++)
            {
                var p = projected.Points[i];
                var switched = i is 1 or 7;
                var reset = window == "primary" && i == 4;
                DateTimeOffset? deadline = sampled && window == "primary" && i is 1 or 4
                    ? null : Start.AddMinutes(minutes + Offset(i));
                if (p.At != At(i) || p.UsedPercent != (window == "primary" ? used[i] : 30)
                    || p.ResetAt != deadline
                    || p.Reset != reset || p.Gap != (switched ? "gap" : reset ? "reset" : null)
                    || switched && (raw.Points[i].Gap != "gap" || raw.Points[i].Reset))
                    throw new InvalidOperationException($"{days}d {window} reading {i} at {p.At:O}: "
                        + $"used={p.UsedPercent}, reset={p.Reset}, gap={p.Gap}, expected switch={switched}, reset={reset}.");
            }
        }
        return Task.CompletedTask;
    }

    public static Task IndependentAccountResetAsync() => CheckIndependentAccountReset(sampled: false);
    public static async Task SampledIndependentAccountResetAsync()
    {
        await CheckEqualHighReadings(extraReading: true);
        await CheckEqualHighReadings(extraReading: false);
        await CheckIndependentAccountReset(sampled: true);
    }

    private static Task CheckEqualHighReadings(bool extraReading) => WithRepositoryAsync(async repository =>
    {
        // B's visible points are identical. When a second 80% reading exists at minute 20,
        // it is the only point omitted by the cap and the actual predecessor of the reset.
        DateTimeOffset At(int minute) => Start.AddMinutes(minute).AddTicks(1234567);
        var polls = Enumerable.Range(-747, 748).Select(i => ("A", i, 0, i + 300)).ToList();
        polls.AddRange([("B", 5, 79, 60), ("B", 10, 80, 60)]);
        if (extraReading) polls.Add(("B", 20, 80, 60));
        polls.AddRange([("B", 60, 0, 360), ("B", 65, 1, 360)]);
        polls.AddRange(Enumerable.Range(66, 748).Select(i => ("A", i, 0, i + 300)));
        await StorePollsAsync(repository, At, polls);

        var history = await repository.GetQuotaHistoryWithAccountsAsync(7, At(1000), default);
        var b = history.AccountRuns!.Single(r => r.From == At(5));
        if (history.Points.Count != 1500 || !history.Points.Where(p => p.ObservedAt >= At(5) && p.ObservedAt <= At(65))
                .Select(p => p.ObservedAt).SequenceEqual([At(5), At(10), At(60), At(65)])
            || history.ResetEvents.Count != 0 || !b.ResetTimes.SequenceEqual([At(60)])
            || b.AdditionalResets is not [{ BeforeUsedPercent: 80, AfterUsedPercent: 0 } reset] || reset.ObservedAt != At(60))
            throw new InvalidOperationException("Expected B's 80% to 0% reset with only the first high reading visible.");
        CheckBeforeTime(reset, At(extraReading ? 20 : 10));
    });

    private static void CheckBeforeTime(QuotaResetEvent reset, DateTimeOffset expected)
    {
        var json = JsonSerializer.SerializeToElement(reset, Web);
        if (!json.TryGetProperty("beforeObservedAt", out var before) || before.GetRawText() != JsonSerializer.Serialize(expected, Web))
            throw new InvalidOperationException($"Expected beforeObservedAt {expected:O} for reset at {reset.ObservedAt:O}.");
    }

    private static QuotaResetEvent[] WithoutBeforeTimes(IReadOnlyList<QuotaResetEvent> resets)
    {
        var events = JsonSerializer.SerializeToNode(resets, Web)!.AsArray();
        foreach (var e in events) e!.AsObject().Remove("beforeObservedAt");
        return events.Deserialize<QuotaResetEvent[]>(Web)!;
    }

    private static Task CheckIndependentAccountReset(bool sampled) => WithRepositoryAsync(async repository =>
    {
        // Two native accounts share one admission series. A's unused window ending at
        // 05:00 must not hide B's rollover at 01:00.
        DateTimeOffset At(int minute) => Start.AddMinutes(minute);
        var polls = new List<(string, int, int, int)>();
        // With 750 readings on either side, the ordinary 1,500-point stride omits 01:00.
        (int Minute, int Used, int Due)[] readings = [(0, 0, 300), (10, 79, 60), (20, 80, 60), (60, 0, 360), (65, 1, 360)];
        if (sampled)
            for (var i = -747; i < 0; i++) polls.Add(("A", i, 0, i + 300));
        foreach (var (minute, used, due) in readings)
            polls.Add((minute == 0 ? "A" : "B", minute, used, due));
        if (sampled)
            for (var i = 66; i <= 814; i++) polls.Add(("A", i, 0, i + 300));
        await StorePollsAsync(repository, At, polls);

        var later = Start.AddDays(1).AddMinutes(5);
        var failures = new List<string>();
        if (!sampled)
        {
            await Check(1, later, includesA: false);
            await Check(1, At(70), includesA: true);
        }
        await Check(7, later, includesA: true);
        if (failures.Count != 0) throw new InvalidOperationException(string.Join(Environment.NewLine, failures));

        async Task Check(int days, DateTimeOffset to, bool includesA)
        {
            var history = await repository.GetQuotaHistoryWithAccountsAsync(days, to, default);
            var runs = history.AccountRuns!.OrderBy(r => r.From).ToArray();
            var b = runs.Single(r => r.From == At(10));
            if (b.Through != At(65) || b.SeriesKey is null || history.Points.Any(p => p.SeriesKey != b.SeriesKey)
                || runs.Length != (sampled ? 3 : includesA ? 2 : 1) || includesA && runs[0].AccountKey == b.AccountKey)
                throw new InvalidOperationException($"{days}d: expected one verified B run from 00:10 through 01:05.");
            if (sampled ? history.Points.Count != 1500 || history.Points[0].SampledSince is null
                : !history.Points.Select(p => (p.ObservedAt, p.UsedPercent, p.ResetsAt)).SequenceEqual(
                    readings.Skip(includesA ? 0 : 1).Select(r => (At(r.Minute), (double)r.Used, (DateTimeOffset?)At(r.Due)))))
                throw new InvalidOperationException($"{days}d: unexpected selection of {history.Points.Count} readings.");

            var points = Project(history, "primary");
            var first = points.Single(p => p.At == At(10));
            CheckBeforeTime((includesA ? b.AdditionalResets! : history.ResetEvents).Single(), At(20));
            var retained = history.Points.Any(p => p.ObservedAt == At(60));
            var resets = points.Where(p => p.Reset).ToArray();
            if (!b.ResetTimes.SequenceEqual([At(60)]) || runs.Any(r => r != b && r.ResetTimes.Count != 0)
                || first.Gap != (includesA ? "gap" : null) || first.Reset || first.UsedPercent != 79
                || resets is not [{ Gap: "reset", UsedPercent: 0 } reset] || reset.At != At(60)
                || points.Count(p => p.At == At(60)) != 1)
                failures.Add($"{days}d to {to:MM-dd HH:mm}: expected only B's 01:00 reset. B times={b.ResetTimes.Count}, "
                    + $"overview={resets.Length}, retained={retained}, B start gap={first.Gap}, reset={first.Reset}.");
        }
    });

    public static Task AccountReturnResetAsync() => CheckAccountReturn(sameDeadline: false);
    public static Task AccountReturnDipAsync() => CheckAccountReturn(sameDeadline: true);

    public static Task LegacyUnscopedPollAsync() => CheckLegacyUnscopedPoll(sampled: false);
    public static Task SampledLegacyUnscopedPollAsync() => CheckLegacyUnscopedPoll(sampled: true);

    public static async Task LegacyForeignPollAsync()
    {
        foreach (var count in new[] { 200, 1600 })
            await WithRepositoryAsync(async repository =>
            {
                // A is read locally every ten minutes and really resets at three quarters. B, signed in for a moment at one half,
                // has used nothing yet; that one poll came without an address.
                const int week = 10_080;
                DateTimeOffset At(int i) => Start.AddMinutes(10 * i);
                int refill = count * 3 / 4;
                var end = At(count);
                await repository.CommitCollectorBatchAsync([], [.. Enumerable.Range(0, count).Select(i =>
                    new QuotaSampleWrite($"a-{i}", "codex", "rollout", At(i), new QuotaWindow("primary", i < refill ? 60 : 5, week,
                        i < refill ? At(refill).AddMinutes(-1) : At(refill).AddMinutes(week), "pro", ProvenanceGrade.OfficialLive)
                        { Source = QuotaSources.CodexLocalJsonl, FetchedAt = At(i) }))],
                    null, null, null, new CollectorCheckpoint("local.jsonl", 1, 1, end, null, end),
                    new SourceContinuityMarker("collector", "local.jsonl", 1, "test", end));
                var at = At(count / 2).AddMinutes(5);
                var json = JsonSerializer.Serialize(new { accountId = "fixture-B", rateLimitsByLimitId = new { codex = new { planType = "pro",
                    primary = new { usedPercent = 0, windowDurationMins = week, resetsAt = at.AddMinutes(week).ToUnixTimeSeconds() } } } });
                var native = CodexRateLimitObservationExtractor.ExtractFromAppServerResult(json, at, at);
                var fetch = CodexAppServerQuotaClient.ParseRateLimitsResult(json, at) with
                {
                    RateLimitObservations = native.Observations, RateLimitAccountLinks = native.AccountLinks
                };
                await new CodexQuotaCollector(repository, _ => Task.FromResult(fetch)).CollectOnceAsync();
                foreach (var history in new[] { await repository.GetQuotaHistoryAsync(12, end, default), await repository.GetQuotaHistoryWithAccountsAsync(12, end, default) })
                {
                    var points = Lines(history, "primary", end.AddDays(-12), end).Single().Points;
                    var resets = points.Where(p => p.Reset).Select(p => p.At).ToArray();
                    if (!resets.SequenceEqual([At(refill)]) || points.Any(p => p.UsedPercent == 0))
                        throw new InvalidOperationException($"{count} readings of A, really reset at {At(refill):MM-dd HH:mm}, B polled at {at:MM-dd HH:mm}: "
                            + $"resets at [{string.Join(", ", resets.Select(r => r.ToString("MM-dd HH:mm")))}], {points.Count(p => p.UsedPercent == 0)} readings of B on the line.");
                }
            });
    }

    private static Task CheckLegacyUnscopedPoll(bool sampled) => WithRepositoryAsync(async repository =>
    {
        // Four legacy cycles of codex_local_jsonl readings (two idle rollovers plus one local boundary)
        // with one verified unscoped codex_app_server_v2 poll inside cycle 1, alongside a V12 series
        // that switches native accounts in the same primary window.
        const int windowMinutes = 1_440;
        var perCycle = sampled ? 376 : 15;
        var step = sampled ? 3 : 30;
        var start0 = Start;
        var reset0 = start0.AddMinutes(windowMinutes);
        var start1 = reset0.AddMinutes(60);
        var reset1 = start1.AddMinutes(windowMinutes);
        var start2 = reset1.AddMinutes(60);
        var reset2 = start2.AddMinutes(windowMinutes);
        var preBoundary = reset2.AddMinutes(-10);
        var start3 = reset2.AddMinutes(5);
        var reset3 = reset2.AddMinutes(windowMinutes);
        var pollAt = start1.AddMinutes(5 * step);
        var pollAfter = start1.AddMinutes(6 * step);
        var cycle1End = start1.AddMinutes((perCycle - 1) * step);

        var localBatch = new List<QuotaSampleWrite>();
        var cycles = new[] { (start0, reset0), (start1, reset1), (start2, reset2), (start3, reset3) };
        for (var c = 0; c < cycles.Length; c++)
        {
            var (cycleStart, cycleReset) = cycles[c];
            for (var j = 0; j < perCycle; j++)
            {
                var at = cycleStart.AddMinutes(j * step);
                var used = 5 + (int)(75L * j / (perCycle - 1));
                if (c == 1 && j == 5)
                {
                    var json = JsonSerializer.Serialize(new
                    {
                        accountId = "fixture-A",
                        rateLimitsByLimitId = new
                        {
                            codex = new
                            {
                                planType = "pro",
                                primary = new
                                {
                                    usedPercent = used,
                                    windowDurationMins = windowMinutes,
                                    resetsAt = cycleReset.ToUnixTimeSeconds()
                                }
                            }
                        }
                    });
                    var native = CodexRateLimitObservationExtractor.ExtractFromAppServerResult(json, at, at);
                    var fetch = CodexAppServerQuotaClient.ParseRateLimitsResult(json, at) with
                    {
                        AccountScopeHash = null,
                        AccountScopeProvenance = null,
                        RateLimitObservations = native.Observations,
                        RateLimitAccountLinks = native.AccountLinks
                    };
                    await new CodexQuotaCollector(repository, _ => Task.FromResult(fetch)).CollectOnceAsync();
                    continue;
                }

                localBatch.Add(new($"legacy-c{c}-{j}", "codex", "rollout", at,
                    new QuotaWindow("primary", used, windowMinutes, cycleReset, "pro", ProvenanceGrade.OfficialLive)
                    { Source = QuotaSources.CodexLocalJsonl, FetchedAt = at }));
            }
            if (c == 2)
                localBatch.Add(new("legacy-c2-tail", "codex", "rollout", preBoundary,
                    new QuotaWindow("primary", 85, windowMinutes, reset2, "pro", ProvenanceGrade.OfficialLive)
                    { Source = QuotaSources.CodexLocalJsonl, FetchedAt = preBoundary }));
        }

        var end = start3.AddMinutes(perCycle * step + 60);
        await repository.CommitCollectorBatchAsync([], localBatch, null, null, null,
            new CollectorCheckpoint("local.jsonl", 1, 1, end, null, end),
            new SourceContinuityMarker("collector", "local.jsonl", 1, "test", end));

        // Add a V12 series (SeriesKey != null) with an account switch (A -> B) and a verified reset inside B,
        // offset by +20 seconds so it never shares an instant with the local readings.
        var v12Base = start0.AddSeconds(20);
        await StorePollsAsync(repository, m => v12Base.AddMinutes(m),
        [
            ("fixture-A", 0, 90, 240),
            ("fixture-B", 10, 69, 30),
            ("fixture-B", 15, 70, 30),
            ("fixture-B", 30, 0, 330),
            ("fixture-B", 35, 1, 330)
        ]);

        var history = await repository.GetQuotaHistoryWithAccountsAsync(10, end, default);
        var keyA = CodexRateLimitObservationExtractor.AccountScopeHash("fixture-A");
        var legacyPoints = history.Points.Where(p => p.SeriesKey is null && p.WindowName == "primary").ToArray();
        var legacyRuns = history.AccountRuns!.Where(r => r.SeriesKey is null && r.WindowName == "primary").ToArray();
        if (legacyRuns is not [{ AccountKey: var runKey, From: var runFrom, Through: var runThrough } legacyRun]
            || runKey != keyA || runFrom != pollAt || runThrough != pollAt || legacyRun.ResetTimes.Count != 0)
            throw new InvalidOperationException($"Expected one preserved unscoped AccountRun at {pollAt:O}, found {legacyRuns.Length}.");
        if (sampled ? legacyPoints.Length != 1500 || legacyPoints[0].SampledSince is null
            : legacyPoints.Length != perCycle * 4 + 1 || legacyPoints[0].SampledSince is not null)
            throw new InvalidOperationException($"Unexpected legacy point selection: {legacyPoints.Length} (sampled={sampled}).");
        if (!legacyPoints.Any(p => p.ObservedAt == pollAt && p.Source == QuotaSources.CodexAppServerV2)
            || !legacyPoints.Any(p => p.ObservedAt == pollAfter)
            || history.LocalBoundaries.Count != 1)
            throw new InvalidOperationException("Expected the unscoped poll, its neighbor, and one local boundary to survive.");

        var from = end.AddDays(-10);
        var rawLines = LocalDashboardHost.OpenAiLines(history, from, end);
        var rawLegacy = rawLines.Single(l => l.ScopeKey == "legacy" && l.PoolKey == "primary");
        if (rawLegacy.ResetsFromHistory != sampled)
            throw new InvalidOperationException($"Expected legacy ResetsFromHistory={sampled}, got {rawLegacy.ResetsFromHistory}.");

        var projected = Lines(history, "primary", from, end);
        if (projected.Length != 2)
            throw new InvalidOperationException($"Expected legacy and V12 overview lines, found {projected.Length}.");

        var legacyLine = projected.Single(l => l.ScopeKey == "legacy");
        DateTimeOffset[] expectedResets = [start1, start2, start3];
        var actualResets = legacyLine.Points.Where(p => p.Reset).Select(p => p.At).ToArray();
        if (!actualResets.SequenceEqual(expectedResets))
            throw new InvalidOperationException($"Legacy overview lost resets (sampled={sampled}): "
                + $"expected {expectedResets.Length}, got {actualResets.Length}.");
        if (legacyLine.Points.Single(p => p.At == start1).Gap != "reset"
            || legacyLine.Points.Single(p => p.At == start2).Gap != "reset"
            || legacyLine.Points.Single(p => p.At == start3).Gap != "gap")
            throw new InvalidOperationException("Legacy overview marked the wrong gap kind on resets.");
        var pollPoint = legacyLine.Points.Single(p => p.At == pollAt);
        var nextPoint = legacyLine.Points.Single(p => p.At == pollAfter);
        if (pollPoint.Gap is not null || pollPoint.Reset || nextPoint.Gap is not null || nextPoint.Reset)
            throw new InvalidOperationException("The unscoped poll introduced a spurious gap or reset on the legacy line.");
        var extraGaps = legacyLine.Points.Where(p => p.Gap == "gap" && p.At != start3).ToArray();
        if (extraGaps.Length != 0)
            throw new InvalidOperationException($"Unexpected gap(s) on legacy line: {extraGaps.Length}.");
        if (sampled && legacyLine.Points.Single(p => p.At == cycle1End).ContinuousSince != start1)
            throw new InvalidOperationException("The unscoped poll split continuous coverage of the sampled legacy run.");

        // Verify the V12 line still uses its verified AccountRuns in the same snapshot.
        var v12Line = projected.Single(l => l.ScopeKey != "legacy");
        var v12Switch = v12Line.Points.Single(p => p.At == v12Base.AddMinutes(10));
        if (v12Switch.Gap != "gap" || v12Switch.Reset
            || !v12Line.Points.Where(p => p.Reset).Select(p => p.At).SequenceEqual([v12Base.AddMinutes(30)]))
            throw new InvalidOperationException("Filtering legacy runs broke V12 AccountRuns attribution.");
    });

    private static async Task CheckAccountReturn(bool sameDeadline)
    {
        // Only the week includes A's 16:55 poll. When A returns at 17:35 its value is still 90%.
        var start = new DateTimeOffset(2026, 12, 23, 17, 0, 0, TimeSpan.Zero);
        var to = start.AddDays(1);
        DateTimeOffset At(int minute) => start.AddMinutes(minute).AddTicks(1234567);
        static (DateTimeOffset, double?, DateTimeOffset?) Reading(QuotaHistoryPoint p) => (p.ObservedAt, p.UsedPercent, p.ResetsAt);
        await Check("A"); // Same readings, one login throughout the dip: keep the original suppression.
        await Check("B");

        Task Check(string owner) => WithRepositoryAsync(async repository =>
        {
            (string, int, int, int)[] middle = sameDeadline
                ? [(owner, 5, 87, 235), (owner, 10, 88, 235), (owner, 25, 88, 235), (owner, 30, 89, 235)]
                : [(owner, 5, 69, 25), (owner, 10, 70, 25), (owner, 25, 0, 325), (owner, 30, 1, 325)];
            (string Account, int Minute, int Used, int Due)[] polls =
                [("A", -5, 90, 235), .. middle, ("A", 35, 90, 235), ("A", 40, 90, 235),
                    ("B", 1432, 0, 1732), ("B", 1436, 0, 1736)];
            await StorePollsAsync(repository, At, polls);
            var all = polls.Select(p => (At(p.Minute), (double?)p.Used, (DateTimeOffset?)start.AddMinutes(p.Due))).ToArray();
            foreach (var days in new[] { 1, 7 })
            {
                var plain = await repository.GetQuotaHistoryAsync(days, to, default);
                var legacy = days == 1 ? all[1..] : [all[0], .. all[5..]];
                DateTimeOffset[] rawResets = days == 1 && !sameDeadline ? [At(25), At(1432)] : [At(1432)];
                if (plain.AccountRuns is not null || JsonSerializer.Serialize(plain, Web).Contains("beforeObservedAt")
                    || !plain.Points.Select(Reading).SequenceEqual(legacy)
                    || !plain.ResetEvents.Select(r => r.ObservedAt).SequenceEqual(rawResets))
                    throw new InvalidOperationException($"{days}d: ordinary history changed ({plain.Points.Count} readings, "
                        + $"{plain.ResetEvents.Count} resets).");

                var history = await repository.GetQuotaHistoryWithAccountsAsync(days, to, default);
                var runs = history.AccountRuns!.OrderBy(r => r.From).ToArray();
                if (owner == "A")
                {
                    var original = history with { AccountRuns = null, ResetEvents = WithoutBeforeTimes(history.ResetEvents) };
                    if (runs.Length != 2 || runs[0].Through != At(40) || runs[0].AccountKey == runs[1].AccountKey
                        || JsonSerializer.Serialize(original, Web) != JsonSerializer.Serialize(plain, Web))
                        throw new InvalidOperationException($"{days}d: same-account noise changed the original filtering.");
                    continue;
                }

                var expected = days == 1 ? all[1..] : all;
                var points = Project(history, "primary");
                if (!history.Points.Select(Reading).SequenceEqual(expected)
                    || !points.Select(p => (p.At, p.UsedPercent, p.ResetAt)).SequenceEqual(expected)
                    || runs.Length != (days == 1 ? 3 : 4))
                    throw new InvalidOperationException($"{days}d: expected {expected.Length} readings including all four from B. "
                        + $"Detail={history.Points.Count}, overview={points.Length}, runs={runs.Length}, "
                        + $"verified resets={runs.Sum(r => r.ResetTimes.Count)}, overview resets={points.Count(p => p.Reset)}.");

                var b = runs[^3];
                DateTimeOffset[] resets = sameDeadline ? [] : [At(25)];
                var events = history.ResetEvents.Concat(b.AdditionalResets ?? [])
                    .Where(e => e.SeriesKey == b.SeriesKey && e.WindowName == b.WindowName && b.ResetTimes.Contains(e.ObservedAt))
                    .ToArray();
                foreach (var e in events) CheckBeforeTime(e, At(10));
                QuotaResetEvent[] expectedEvents = sameDeadline ? [] : [new(At(25), "primary", 70, 0) { SeriesKey = b.SeriesKey }];
                if (b.From != At(5) || b.Through != At(30) || b.AccountKey != runs[^1].AccountKey
                    || b.AccountKey == runs[^2].AccountKey || days == 7 && runs[0].AccountKey != runs[^2].AccountKey
                    || b.SeriesKey is null || history.Points.Any(p => p.SeriesKey != b.SeriesKey)
                    || !b.ResetTimes.SequenceEqual(resets) || runs.Any(r => r != b && r.ResetTimes.Count != 0)
                    || !WithoutBeforeTimes(events).SequenceEqual(expectedEvents)
                    || !points.Where(p => p.Reset).Select(p => p.At).SequenceEqual(resets))
                    throw new InvalidOperationException($"{days}d: expected only B's {resets.Length} verified resets in detail and overview.");
            }
        });
    }

    private static async Task StorePollsAsync(TelemetryRepository repository, Func<int, DateTimeOffset> atMinute,
        IEnumerable<(string Account, int Minute, int Used, int Due)> polls)
    {
        var scope = new QuotaAccountScopeV12(new string('a', 64), TelemetryRepository.AccountReadEmailScopeSourceV12);
        var samples = new List<QuotaSampleEnvelopeV12>();
        var observations = new List<CodexRateLimitObservation>();
        var links = new List<CodexRateLimitAccountLink>();
        foreach (var (accountId, minute, usedPercent, due) in polls)
        {
            var at = atMinute(minute);
            var json = JsonSerializer.Serialize(new
            {
                accountId,
                rateLimits = new { limitId = "codex", planType = "pro",
                    primary = new { usedPercent, windowDurationMins = 300, resetsAt = atMinute(due).ToUnixTimeSeconds() } }
            });
            var native = CodexRateLimitObservationExtractor.ExtractFromAppServerResult(json, at, at);
            observations.AddRange(native.Observations);
            links.AddRange(native.AccountLinks);
            var window = CodexAppServerQuotaClient.ParseRateLimitsResult(json, at).Windows.Single();
            var key = EventKeyFactory.CreateCodexQuotaPoll(window.Source, window.WindowName, window.ResetsAt, at);
            samples.Add(TelemetryRepository.CreateQuotaEnvelopeV12(new(key, "codex", null, at, window), scope));
        }
        await repository.StoreQuotaSamplesV12Async(samples);
        await repository.InsertCodexRateLimitObservationsAsync(observations);
        await repository.InsertCodexRateLimitAccountLinksAsync(links);
    }

    private static OverviewPoint[] Project(QuotaHistorySnapshot history, string window, int? days = null) =>
        Lines(history, window, history.WindowStart, history.WindowEnd, days).Single().Points;

    private static OverviewLine[] Lines(QuotaHistorySnapshot history, string window, DateTimeOffset from, DateTimeOffset to, int? days = null)
    {
        var length = days ?? (int)Math.Ceiling((to - from).TotalDays);
        var views = OverviewUsageProjector.Build(new("quota-history", TimeZoneInfo.Utc, Days: length), to,
            OverviewLedger.Missing, OverviewLedger.Missing, OverviewT3.Missing,
            new([], LocalDashboardHost.OpenAiLines(history, from, to)));
        return views.Overview.QuotaHistory.Where(l => l.Provider == "openai" && l.PoolKey == window).ToArray();
    }

    private static void CheckHistoryAndOverview(QuotaHistorySnapshot history, string window,
        Func<DateTimeOffset, DateTimeOffset> since, bool sampled = true)
    {
        var rows = JsonSerializer.SerializeToElement(history, Web).GetProperty("points").EnumerateArray();
        foreach (var line in rows.Where(p => p.GetProperty("windowName").GetString() == window)
            .GroupBy(p => p.GetProperty("seriesKey").GetString()))
            CheckRows(line.ToArray(), "observedAt", since, sampled);
        CheckOverview(history, window, since, history.WindowStart, history.WindowEnd, sampled);
    }

    private static void CheckOverview(QuotaHistorySnapshot history, string window, Func<DateTimeOffset, DateTimeOffset> since,
        DateTimeOffset from, DateTimeOffset to, bool sampled = true)
    {
        var lines = Lines(history, window, from, to);
        var sources = history.Points.Where(p => p.WindowName == window && p.ObservedAt >= from && p.ObservedAt < to)
            .GroupBy(p => p.SeriesKey).ToArray();
        if (lines.Length != sources.Length || sources.Length == 0)
            throw new InvalidOperationException("Unexpected number of overview lines.");
        foreach (var source in sources)
        {
            var line = lines.Single(l => l.ScopeKey == (source.Key is null ? "legacy" : source.Key[..16]));
            if (!line.Points.Select(p => p.At).SequenceEqual(source.Select(p => p.ObservedAt))
                || source.Zip(line.Points).Any(pair => pair.First.BreakBefore && pair.Second.Gap != "gap"))
                throw new InvalidOperationException("The overview changed a timestamp or a local break.");
            CheckRows(JsonSerializer.SerializeToElement(line, Web).GetProperty("points").EnumerateArray().ToArray(),
                "at", since, sampled);
        }
    }

    private static void CheckRows(JsonElement[] rows, string timeKey, Func<DateTimeOffset, DateTimeOffset> since, bool sampled)
    {
        var times = rows.Select(r => r.GetProperty(timeKey).GetDateTimeOffset()).ToArray();
        var expected = times.GroupBy(since).Where(g => g.Last() != g.Key && sampled).Select(g => (g.Last(), g.Key)).ToArray();
        var actual = rows.Where(r => r.TryGetProperty("continuousSince", out _))
            .Select(r => (r.GetProperty(timeKey).GetDateTimeOffset(), r.GetProperty("continuousSince").GetDateTimeOffset())).ToArray();
        if (!actual.SequenceEqual(expected))
            throw new InvalidOperationException($"{timeKey}: expected continuousSince only on {expected.Length} run ends, found {actual.Length}.");

        // Decode only the wire data, backwards within this source and window. A genuine gap
        // without a proof still uses the one-hour rule, including on unsampled packets.
        var origins = new DateTimeOffset?[rows.Length];
        DateTimeOffset? proof = null;
        for (var i = rows.Length - 1; i >= 0; i--)
        {
            if (rows[i].TryGetProperty("continuousSince", out var start)) proof = start.GetDateTimeOffset();
            if (proof > times[i]) proof = null;
            origins[i] = proof;
        }
        for (var i = 0; i < rows.Length; i++)
        {
            var broken = timeKey == "at" ? rows[i].GetProperty("gap").GetString() == "gap" : rows[i].GetProperty("breakBefore").GetBoolean();
            origins[i] ??= i == 0 || broken || times[i] - times[i - 1] > TimeSpan.FromHours(1) ? times[i] : origins[i - 1];
            if (origins[i] != since(times[i]))
                throw new InvalidOperationException($"{timeKey} at {times[i]:O}: recovered the wrong run start {origins[i]:O}.");
        }
    }

    private static async Task WithRepositoryAsync(Func<TelemetryRepository, Task> run)
    {
        var root = Directory.CreateTempSubdirectory("tokenscope-quota-continuity-");
        try
        {
            var repository = new TelemetryRepository(Path.Combine(root.FullName, "spec.db"));
            await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
            await run(repository);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }
}
