using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using TokenScope.Core.Accounting;
using TokenScope.Core.Domain;
using TokenScope.Core.Storage;

namespace TokenScope.Core.Analytics;

internal sealed partial class QuotaForecastV2Service(TelemetryRepository repository)
{
    internal static readonly TimeSpan ReadingLifetime = TimeSpan.FromMinutes(15);

    internal sealed record Options(int ResetToleranceSeconds = 180, string Quantization = "round",
        bool PromotionApproved = false, string MeterClock = "verified")
    {
        public static Options FromEnvironment()
        {
            const string key = "TOKENSCOPE_QUOTA_RESET_TOLERANCE_SECONDS";
            var raw = Environment.GetEnvironmentVariable(key);
            if (string.IsNullOrWhiteSpace(raw)) return new();
            if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
                throw new InvalidOperationException($"{key} must be a nonnegative integer.");
            return new(seconds);
        }
    }

    // The host owns one service behind its publication gate. Retain only the
    // previous generation, partitioned by the same dimensions as PriceWindows.
    internal sealed class ClosedPool
    {
        internal readonly Dictionary<(string? AccountKey, string? Account, bool HasNativeAccountId,
            string Limit, string Slot, string Plan, int Minutes, DateTimeOffset Start, DateTimeOffset Reset), (QuotaRuler Ruler, DateTimeOffset[] Gaps)> Windows = [];
    }

    private ClosedPool _closed = new();

    // What the last calculation leaves for the next one: the rows that are
    // final and the windows that have ended. Whoever takes it owns it, and
    // puts it back only after a complete calculation.
    private sealed record KeptForecast(TelemetryRepository.SettledForecast Ledger, ClosedWindows Closed);
    private KeptForecast? _kept;
    // What the weekly rounds that are over say about each model. The kept rows hold two weeks, an old round goes on counting.
    private readonly ConcurrentDictionary<OpenAiRounds, OpenAiPerModelCalibration> _rounds = new();
    // Why the last calculation had to read the whole ledger. Null: it did not.
    internal string? WholeRead { get; private set; }
    // The error after which the last calculation, itself complete, left nothing for the next one.
    internal string? NotKept { get; private set; }
    // Two heavy weeks are some 160,000 rows of 300 bytes. A ledger with more than
    // this is read whole every time instead of growing in memory. Zero: always.
    internal int MostRows { get; init; } = 400_000;
    internal (int Rows, int Windows) Kept =>
        Volatile.Read(ref _kept) is { } kept ? (kept.Ledger.Rows, kept.Closed.Lines.Values.Sum(l => l.Windows.Count)) : default;

    public async Task<QuotaForecastV2> GetSnapshotAsync(DateTimeOffset? generatedAt = null,
        CancellationToken cancellationToken = default) =>
        (await GetSnapshotWithHeroAsync(generatedAt, cancellationToken, includeHero: false)).Snapshot;

    // Publish the estimate with the same input generation as the full capacity.
    // Do not retain the ledger, or scan a second, unscoped copy on every hero request.
    internal async Task<(QuotaForecastV2 Snapshot, OpenAiPerModelCalibration? Fit)> GetSnapshotWithHeroAsync(
        DateTimeOffset? generatedAt, CancellationToken cancellationToken, bool includeHero = true)
    {
        var started = Stopwatch.GetTimestamp();
        var now = (generatedAt ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var options = Options.FromEnvironment();
        // A single answer without the per-model steps leaves nothing behind.
        var keep = includeHero && MostRows > 0;
        var refreshed = keep ? await RefreshAsync(now, options, started, cancellationToken) : null;
        // Another plan or price list than ever since the start: only the whole ledger knows its rounds.
        if (refreshed is ({ } seen, _, _) && OverviewHeroEstimates.RoundsOf(seen.Window, now) is { } rounds && !_rounds.ContainsKey(rounds))
            (refreshed, WholeRead) = (null, "rounds");
        var (snapshot, input, readMeters) = refreshed ?? await RecalculateAsync(now, options, started, keep, cancellationToken);
        var fit = includeHero ? OverviewHeroEstimates.ComputeOpenAiPerModelCalibration(input, snapshot.Window, now,
            refreshed is null ? null : now - TelemetryRepository.ForecastHistory, _rounds) : null;
        if (fit is { } meter && snapshot.Capacity is { } capacity)
        {
            var display = OverviewHeroEstimates.WithModelEstimates(capacity, snapshot.Window, meter, now);
            snapshot = snapshot with
            {
                Capacity = display,
                Windows = snapshot.Windows.Select(w => ReferenceEquals(w.Capacity, capacity)
                    ? w with { Capacity = display } : w).ToArray()
            };
        }
        return (snapshot with
        {
            Diagnostics = snapshot.Diagnostics with
            {
                ComputeMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                ReadMetersMs = readMeters
            }
        }, fit);
    }

    // Only the rows since the last cut and the windows still open. Null if
    // anything about the rest is unproven; the whole ledger then decides.
    private async Task<(QuotaForecastV2, ForecastInput, double)?> RefreshAsync(DateTimeOffset now, Options options,
        long started, CancellationToken token)
    {
        if (Interlocked.Exchange(ref _kept, null) is not { } kept)
        {
            WholeRead = "first";
            return null;
        }
        try
        {
            var (read, refused) = await repository.ReadForecastChangesAsync(kept.Ledger, now, token);
            WholeRead = refused;
            if (read is null) return null;
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var cycle = new ForecastCycle
            {
                Closed = kept.Closed, Series = read.Series,
                Cut = ReferenceEquals(read.Settled, kept.Ledger) ? null : read.Settled!.Cut
            };
            var pool = new ClosedPool();
            var snapshot = BuildSnapshot(read.Input, now, options, null, _closed, pool, cycle);
            WholeRead = cycle.Refused;
            if (snapshot is null) return null;
            _closed = pool;
            Keep(read, cycle);
            return (snapshot, read.Input, elapsed);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // Whatever is wrong with the kept rows, the whole ledger answers without them.
            WholeRead = "error: " + error.GetType().Name;
            return null;
        }
    }

    private async Task<(QuotaForecastV2, ForecastInput, double)> RecalculateAsync(DateTimeOffset now, Options options,
        long started, bool keep, CancellationToken token)
    {
        var read = await repository.ReadForecastAsync(now, live: true, settle: keep, token);
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var cycle = new ForecastCycle { Cut = read.Settled?.Cut };
        var pool = new ClosedPool();
        var snapshot = BuildSnapshot(read.Input, now, options, null, _closed, pool, cycle)!;
        _closed = pool;
        Keep(read, cycle);
        return (snapshot, read.Input, elapsed);
    }

    private void Keep(TelemetryRepository.ForecastRead read, ForecastCycle cycle)
    {
        NotKept = read.Failed ?? cycle.Failed;
        if (read.Settled is not { } settled || cycle.Next is not { } closed) return;
        settled.Keep(closed.From);
        if (settled.Rows <= MostRows) Volatile.Write(ref _kept, new(settled, closed));
    }

    internal static QuotaForecastV2 CalculateCapacity(ForecastInput input, DateTimeOffset now,
        Options? options = null) => BuildSnapshot(input, now, options ?? new(), replay: null)!;

    // Frozen, offline comparison entry point. Only this path can create or
    // consume a training archive. Live capacity shares the meter/ledger read.
    internal static QuotaForecastV2 Calculate(ForecastInput input, DateTimeOffset now, Options? options = null,
        CalibrationArchive? archive = null) => BuildSnapshot(input, now, options ?? new(), archive ?? new())!;

    // Null only for a cycle whose closed windows no longer hold.
    private static QuotaForecastV2? BuildSnapshot(ForecastInput input, DateTimeOffset now, Options options,
        CalibrationArchive? replay, ClosedPool? previousClosed = null, ClosedPool? nextClosed = null,
        ForecastCycle? cycle = null)
    {
        var tolerance = TimeSpan.FromSeconds(options.ResetToleranceSeconds);
        if (replay is not null) replay.ResetTolerance = tolerance;
        var closed = cycle?.Closed;
        if (closed is not null && closed.Tolerance != tolerance) return cycle!.Refuse("tolerance");
        // Closed windows stand for every earlier row.
        var from = closed?.From ?? DateTimeOffset.MinValue;
        var issues = new List<string>();
        var readings = QuotaRows.Keep(closed is null ? input.Readings : QuotaRows.Since(input.Readings, from),
            r => r.At <= now && r.Fetched <= now && !(r.AvailableAt > now));
        // Missing reset evidence is scoped just like an anchored meter. It
        // can indicate an account switch, but never clear an unrelated slot.
        IReadOnlyList<ForecastReading> unanchored = input.UnanchoredReadings is { Count: > 0 } rows
            ? rows : input.Unanchored is { } single ? [single] : [];
        var missing = unanchored.Where(r => QuotaEvidenceClock.Seen(r) <= now).ToArray();
        var scopes = (closed?.Accounts ?? []).Concat(readings.Concat(missing).Select(r => r.Account).OfType<string>())
            .Distinct().ToArray();
        if (closed is not null && scopes.Length != closed.Accounts.Length) return cycle!.Refuse("accounts");
        // The legacy local ledger has no account field. With one observed
        // account, provide a same-machine scenario, never a persisted mapping.
        var ambiguous = scopes.Length > 1;
        var scoped = ambiguous ? readings.Where(r => r.Account is not null).ToArray() : readings;
        var lead = scoped.Concat(missing.Where(r => r.Account is not null || !ambiguous))
            .MaxBy(r => (r.At, r.Window == "primary", r.Fetched));
        var scope = lead?.Account ?? scopes.SingleOrDefault();
        if (closed is not null && scope != closed.Scope) return cycle!.Refuse("scope");
        var scopeKey = scope is null ? "local" :
            scope.Length >= 10 && scope.All(Uri.IsHexDigit) ? scope[..10] : $"scope-{Array.IndexOf(scopes, scope)}";
        var unassigned = closed?.Anonymous == true || Array.Exists(readings, r => r.Account is null);
        if (ambiguous) issues.Add("多账户：无账户证据的调用不归入所选账户。");
        else if (unassigned) issues.Add("仅按本机单账户同窗对齐，账户作用域未逐笔核验。");
        var assigned = ambiguous ? scoped.Where(r => r.Account == scope).ToArray() : scoped;
        var pending = missing.Where(r => r.Account == scope || !ambiguous && r.Account is null)
            .GroupBy(r => (r.Limit, r.Window, r.Minutes))
            .SelectMany(group =>
            {
                var at = group.Max(r => r.At);
                return group.Where(r => r.At == at).GroupBy(r => (r.Plan, r.Used))
                    .Select(g => g.MinBy(r => QuotaEvidenceClock.Seen(r))!);
            })
            .Where(r => !assigned.Any(a => a.Limit == r.Limit && a.Window == r.Window &&
                a.Minutes == r.Minutes && a.At >= r.At) && !(closed is not null &&
                closed.Lines.TryGetValue((r.Limit, r.Window), out var line) &&
                line.Latest.TryGetValue(r.Minutes, out var latest) && latest >= r.At))
            .OrderByDescending(r => r.At).ThenByDescending(r => r.Window == "primary")
            .ThenBy(r => r.Limit, StringComparer.Ordinal).ThenBy(r => r.Minutes).ThenBy(r => r.Used).ToArray();
        input = input with { UnanchoredReadings = pending };
        // A legacy anonymous rollout with no thread identity cannot overrule
        // a conflicting poll at the same instant, even in a single-account DB.
        var anonymous = assigned.Where(r => r.Source == "codex_rollout" &&
            r.Account is null && r.Session is null).ToArray();
        var disputed = false;
        if (anonymous.Length > 0)
        {
            var polls = assigned.Where(r => r.Source == "codex_app_server")
                .ToLookup(r => (r.Limit, r.Window, r.Reset, r.At));
            var conflicts = anonymous.Where(r => polls[(r.Limit, r.Window, r.Reset, r.At)]
                .Any(p => Math.Abs(p.Used - r.Used) > 1)).Select(r => (r.Limit, r.Window, r.Reset)).ToHashSet();
            if (conflicts.Count > 0)
            {
                if (closed is not null) return cycle!.Refuse("anonymous conflict");
                disputed = true;
                assigned = assigned.Where(r => r.Source != "codex_rollout" || r.Session is not null ||
                    r.Account is not null || !conflicts.Contains((r.Limit, r.Window, r.Reset))).ToArray();
                issues.Add("匿名历史读数与同刻轮询冲突，按具名窗口的轮询序列计算。");
            }
        }
        if (closed is not null)
        {
            if (closed.Open(assigned) is not { } open) return cycle!.Refuse("closed reading");
            assigned = open;
        }
        var calls = QuotaRows.Keep(input.Calls, c => c.At >= from && c.At <= now && !(c.AvailableAt > now) && c.Tokens > 0 &&
            (c.Account is null ? !ambiguous : c.Account == scope));
        // The Gen1 time index already supplies chronological calls. Replay
        // fixtures and the combined ledger may still need the stable sort.
        for (var i = 1; i < calls.Length; i++)
        {
            if (calls[i - 1].At <= calls[i].At) continue;
            calls = calls.OrderBy(c => c.At.UtcTicks).ToArray();
            break;
        }
        DateTimeOffset[] GapsSince(DateTimeOffset since) => ambiguous
            ? input.Gaps.Concat(input.Calls.Where(c => c.Account is null && c.At >= since &&
                c.At <= now && !(c.AvailableAt > now)).Select(c => c.At)).Order().ToArray() : input.Gaps.Order().ToArray();
        var gaps = GapsSince(from);
        if (closed?.Holds(gaps) == false) return cycle!.Refuse("closed gap");
        var byLimit = QuotaRows.Partition(calls, static c => ValueTuple.Create(c.Limit));
        var results = new List<QuotaForecastV2>();
        var timelines = new List<(List<QuotaRuler> Windows, PricedCall[] Calls)>();
        var lines = new List<ClosedWindows.Series>();
        var series = assigned.ToLookup(r => (r.Limit, r.Window));
        foreach (var key in closed is null ? series.Select(g => g.Key) : cycle!.Series
            .Where(s => !ambiguous || s.Account == scope).Select(s => (s.Limit, s.Window)).Distinct())
        {
            var past = closed?.Lines.GetValueOrDefault(key);
            if (past is null && !series.Contains(key)) continue;
            // Its calls before From were handed on with the other series of its limit.
            if (closed is not null && past is null) return cycle!.Refuse("new series");
            var normalized = ResolveSparsePlans(series[key], tolerance, issues, past?.Resolved ?? 0);
            var windows = normalized.GroupBy(r => (r.Plan, r.Minutes))
                .SelectMany(g => QuotaRuler.Split(g, tolerance)).OrderBy(w => w.First.At).ToList();
            if (closed?.Precede(past, windows) == false) return cycle!.Refuse("window order");
            if (past is not null) windows.InsertRange(0, past.Windows);
            var usage = byLimit.Find(g => g.Key.Item1 == key.Limit).Rows ?? [];
            var echo = past is null ? null : new List<(QuotaRuler, ForecastCall)>();
            var priced = PriceWindows(windows, usage, options.Quantization,
                tolerance, gaps, replay is not null, previousClosed, nextClosed, now, scope, echo);
            if (echo?.SequenceEqual(past!.Echo) == false) return cycle!.Refuse("closed call");
            timelines.Add((windows, past is null ? priced : [.. past.Priced, .. priced]));
            if (cycle?.Cut is not null) lines.Add(new(key, windows, series[key], priced));
        }
        // A replacement limit needs a positive same-source witness. Limits
        // reported concurrently remain independent even with the same name.
        var replaced = new HashSet<QuotaRuler>();
        var predecessor = new Dictionary<QuotaRuler, QuotaRuler>();
        foreach (var line in timelines)
        {
            var first = line.Windows[0];
            var earlier = timelines.Select(t => t.Windows[^1]).Where(w =>
                w.Last.Limit != first.First.Limit && w.Last.Window == first.First.Window &&
                w.Last.At < first.First.At && w.Last.Plan == first.First.Plan &&
                (w.Reset - first.Reset).Duration() <= tolerance &&
                (w.Last.Source == "codex_app_server" && first.First.Source == "codex_app_server" ||
                 w.Last.Session is not null && w.Last.Session == first.First.Session)).MaxBy(w => w.Last.At);
            if (earlier is null) continue;
            predecessor[first] = earlier;
            replaced.Add(earlier);
        }
        QuotaForecastV2 Snapshot(List<QuotaRuler> windows, PricedCall[] priced, ForecastReading? absent)
        {
            var source = input with { Unanchored = absent };
            return replay is null
                ? ProjectCapacity(windows, priced, source, now, options, scope, scopeKey, ambiguous, [.. issues])
                : Project(windows, priced, source, now, options, scope, scopeKey, ambiguous, [.. issues], replay,
                    windows.Count == 0 ? null : predecessor.GetValueOrDefault(windows[0]));
        }
        foreach (var (windows, priced) in timelines)
        {
            if (replaced.Contains(windows[^1])) continue;
            if (windows[^1].Reset <= now && timelines.Any(t => t.Windows[^1].Reset > now)) continue;
            // The last window of an ended series counts again once no other one is running.
            if (windows[^1].Closed) return cycle!.Refuse("ended series");
            var slot = windows[^1].Last;
            var absent = pending.FirstOrDefault(r => r.Limit == slot.Limit && r.Window == slot.Window &&
                r.Minutes == slot.Minutes);
            results.Add(Snapshot(windows, priced, absent));
        }
        if (results.Count == 0)
        {
            if (closed is not null) return cycle!.Refuse("no window");
            results.Add(Snapshot([], calls.Select(c => PricedCall.Price(c, "unknown")).ToArray(),
                pending.FirstOrDefault()));
        }
        cycle?.Finish(() => cycle.Cut is not { } cut || disputed || lines.Count == 0 ? null : ClosedWindows.Extend(
            closed, lines, now, cut, tolerance, scope, scopes,
            before => closed?.Anonymous == true || Array.Exists(readings, r => r.Account is null && r.At < before),
            GapsSince, nextClosed));

        var selected = replay is null
            ? results.OrderByDescending(x => x.Window.Phase is not ("reset_pending" or "no_window"))
                .ThenByDescending(x => x.Window.ObservedAt).ThenByDescending(x => x.Window.WindowName == "primary")
                .ThenBy(x => x.Window.LimitId, StringComparer.Ordinal).First()
            : results.OrderBy(x => x.Binding.Metric switch
            {
                "none" or "latest" => 2,
                "reset" => 1,
                _ => 0
            })
            .ThenBy(x => x.Binding.Metric == "reset" ? x.Pace.ResetInHours :
                (x.Binding.HoursToExhaustion as Estimate)?.Value)
            .ThenByDescending(x => x.Window.ObservedAt).ThenByDescending(x => x.Window.WindowName == "primary").First();
        var capacity = results.Where(x => x.Window.Phase is not ("reset_pending" or "no_window"))
            .MaxBy(x => x.Window.WindowMinutes)?.Evidence;
        var previous = capacity is not null ? null : results.Where(x => x.Evidence.Last is not null)
            .MaxBy(x => x.Evidence.Last!.Minutes)?.Evidence;
        return selected with
        {
            CapacityEvidence = capacity,
            PreviousCapacity = previous,
            Evidence = replay is null && selected.Window.Phase is "no_window" or "reset_pending"
                ? new() : selected.Evidence,
            UnanchoredWindows = pending.Select(r =>
                new UnanchoredWindow(r.Window, r.Minutes, r.Limit, r.At, r.Used)).ToArray(),
            Windows = results.Where(x => x.Window.WindowKey is not null)
                .Select(x => new WindowOverview(x.Window, x.Pace) { Capacity = x.Capacity }).ToArray(),
            Reversals = results.SelectMany(x => x.Reversals).ToArray()
        };
    }

    internal static IEnumerable<ForecastReading> ResolveSparsePlans(
        IEnumerable<ForecastReading> series, TimeSpan tolerance, List<string> issues, int resolved = 0)
    {
        void Report()
        {
            if (resolved > 0) issues.Add($"历史上有 {resolved} 条读数没写套餐，已按同一轮里唯一出现的套餐补上，把握较低。");
        }
        // Missing metadata is not a plan transition. This series already
        // has a single account, limit and slot. Require exactly one plan
        // within the original, non-transitive reset cluster.
        if (!series.Any(r => r.Plan == "unknown"))
        {
            Report();
            return series;
        }
        var readings = series.GroupBy(r => (r.Minutes, r.Reset)).OrderBy(g => g.Key.Minutes)
            .ThenBy(g => g.Key.Reset.UtcTicks).SelectMany(g => g).ToArray();
        for (int start = 0, end; start < readings.Length; start = end)
        {
            var missing = readings[start].Plan == "unknown";
            end = start + 1;
            while (end < readings.Length && readings[end].Minutes == readings[start].Minutes &&
                   readings[end].Reset - readings[start].Reset <= tolerance)
                missing |= readings[end++].Plan == "unknown";
            // Nothing to fill in most clusters: do not collect their witnesses.
            if (!missing) continue;
            var witnesses = readings[start..end].Where(r => r.Plan != "unknown").ToArray();
            if (witnesses.Length == 0 || witnesses.Any(r => r.Plan != witnesses[0].Plan)) continue;
            var firstKnown = witnesses.Min(r => QuotaEvidenceClock.Seen(r));
            for (var i = start; i < end; i++)
            {
                if (readings[i].Plan != "unknown") continue;
                var at = QuotaEvidenceClock.Seen(readings[i]);
                readings[i] = readings[i] with
                {
                    Plan = witnesses[0].Plan, AvailableAt = at > firstKnown ? at : firstKnown
                };
                resolved++;
            }
        }
        Report();
        return readings;
    }

    internal static PricedCall[] PriceWindows(List<QuotaRuler> windows, ForecastCall[] calls,
        string mode, TimeSpan tolerance, IReadOnlyList<DateTimeOffset> gaps, bool replay = true,
        ClosedPool? previousClosed = null, ClosedPool? nextClosed = null, DateTimeOffset? now = null, string? accountKey = null,
        List<(QuotaRuler Window, ForecastCall Call)>? echo = null)
    {
        var priced = new PricedCall[calls.Length];
        var cards = new DailyCards();
        var index = 0;
        for (var i = 0; i < calls.Length; i++)
        {
            var c = calls[i];
            var (w, member) = Owner(windows, c, ref index, tolerance, replay);
            priced[i] = PricedCall.Price(c, cards.Quote(c, w.First.Plan));
            if (!member) continue;
            // A closed window has counted its calls. List them for comparison.
            if (w.Closed) echo!.Add((w, c));
            else w.Calls.Add(priced[i]);
        }
        // Retain at most the last closed window per series, not the full call history.
        var lastClosed = !replay && nextClosed is not null ? windows.FindLastIndex(w => w.Reset <= now) : -1;
        for (var i = 0; i < windows.Count; i++)
        {
            var w = windows[i];
            if (w.Closed) continue;
            if (replay && i > 0 && w.Rebased)
            {
                var prior = windows[i - 1];
                var through = QuotaEvidenceClock.First(w.First);
                if (prior.Reset == w.Reset && prior.First.Plan == w.First.Plan &&
                    prior.First.Minutes == w.First.Minutes && prior.First.Limit == w.First.Limit &&
                    prior.First.Account == w.First.Account && prior.First.Window == w.First.Window)
                    w.OpeningDebits = prior.OpeningDebits.Concat(prior.Calls)
                        .Where(c => !(c.Call.ChargeLatest <= through)).ToArray();
            }
            if (i == lastClosed && nextClosed is not null)
            {
                var key = (accountKey, w.First.Account, w.First.HasNativeAccountId, w.First.Limit,
                    w.First.Window, w.First.Plan, w.First.Minutes, w.Start, w.Reset);
                var relevant = gaps.Where(t => t >= w.Start && t <= w.Last.At).ToArray();
                // DateTimeOffset equality ignores the offset, but JSON does not.
                // Keep non-UTC evidence on the original calculation path.
                static bool Utc(DateTimeOffset? t) => t is null || t.Value.Offset == TimeSpan.Zero;
                if (!Utc(w.Start) || !Utc(w.Reset) || !Utc(w.ConfirmedAt) || !relevant.All(g => Utc(g))
                    || w.Readings.Any(r => !Utc(r.At) || !Utc(r.Fetched) || !Utc(r.Reset) || !Utc(r.EffectiveAt)
                        || !Utc(r.Earliest) || !Utc(r.Latest) || !Utc(r.AvailableAt))
                    || w.Calls.Any(c => !Utc(c.Call.At) || !Utc(c.Call.PairedReset) || !Utc(c.Call.ChargeEarliest)
                        || !Utc(c.Call.ChargeLatest) || !Utc(c.Call.AvailableAt)))
                {
                    w.Integrate(gaps);
                    continue;
                }
                // Compare complete ordered evidence, including late pairings and
                // old gaps. Same reset or same scalar count alone proves nothing.
                if (previousClosed is not null && previousClosed.Windows.TryGetValue(key, out var match)
                    && match.Ruler.ConfirmedAt == w.ConfirmedAt && match.Gaps.SequenceEqual(relevant)
                    && match.Ruler.Readings.SequenceEqual(w.Readings) && match.Ruler.Calls.SequenceEqual(w.Calls))
                    windows[i] = match.Ruler;
                else w.Integrate(gaps);
                nextClosed.Windows[key] = (windows[i], relevant);
            }
            else w.Integrate(gaps);
        }
        if (replay) RestoreRejectedRebases(windows, gaps, mode);
        return priced;
    }

    // The window whose plan prices a call, and whether the call belongs to
    // it. Calls come in time order; index follows them through the windows.
    private static (QuotaRuler Window, bool Member) Owner(List<QuotaRuler> windows, ForecastCall c, ref int index,
        TimeSpan tolerance, bool replay)
    {
        while (index + 1 < windows.Count)
        {
            var next = windows[index + 1];
            var boundary = next.First.Plan != windows[index].First.Plan ||
                next.First.Minutes != windows[index].First.Minutes || next.First.Limit != windows[index].First.Limit
                ? next.First.At : next.Start;
            if (boundary > c.At) break;
            index++;
        }
        var w = windows[index];
        // Rollouts from neighboring windows can overlap. Prefer an
        // explicit same-event reset, including the opening response.
        if (c.PairedReset is { } reset && w.First.Window == "primary" &&
            (reset - w.Reset).Duration() > tolerance)
        {
            // Search only on a mismatch. Do not capture a response
            // and its reset in a new predicate for every call.
            for (var j = windows.Count - 1; j >= 0; j--)
            {
                var candidate = windows[j];
                if ((candidate.Reset - reset).Duration() > tolerance
                    || candidate.Rebased && candidate.Start > c.At) continue;
                w = candidate;
                break;
            }
        }
        if (!replay && w.First.Window == "primary" && c.PairedReset is { } other &&
            (other - w.Reset).Duration() > tolerance) return (w, false);
        return (w, c.PairedReset is { } target && w.First.Window == "primary" &&
            (target - w.Reset).Duration() <= tolerance || c.At >= w.Start && c.At <= w.Reset);
    }

    private static void RestoreRejectedRebases(List<QuotaRuler> windows,
        IReadOnlyList<DateTimeOffset> gaps, string mode)
    {
        for (var i = 1; i < windows.Count; i++)
        {
            var w = windows[i];
            var old = windows[i - 1];
            if (w.ConfirmedAt is not { } at || old.BeforeFall() is not { } prior ||
                QuotaChanges.Rebase(old, w, prior, mode) is not { } predicted)
                continue;
            foreach (var r in w.Readings.Where(r => !r.ClockAmbiguous && r.At > at &&
                         QuotaEvidenceClock.First(r) > at && r.Used >= old.High))
            {
                var span = w.Through(r.At);
                if (span.Points == 0) continue;
                var observed = span.Quantized();
                if (!(observed.High < predicted.Low || predicted.High < observed.Low)) continue;
                // Reconstruct the old high-water ledger and all backtest
                // origins; no withdrawn calibration enters later windows.
                var restored = new QuotaRuler
                {
                    Start = old.Start, Reset = old.Reset, ConfirmedAt = old.ConfirmedAt,
                    Readings = [.. old.Readings, .. w.Readings], OpeningDebits = old.OpeningDebits
                };
                restored.Calls.AddRange(old.Calls);
                restored.Calls.AddRange(w.Calls);
                restored.Retracted.AddRange(old.Retracted);
                restored.Retracted.Add(new("H2", at, QuotaEvidenceClock.Seen(r), r.Used, predicted, observed));
                restored.Integrate(gaps);
                windows[i - 1] = restored;
                windows.RemoveAt(i--);
                break;
            }
        }
    }

    private static QuotaForecastV2 Project(List<QuotaRuler> windows, PricedCall[] calls, ForecastInput input,
        DateTimeOffset now, Options options, string? scope, string scopeKey, bool ambiguous, List<string> issues,
        CalibrationArchive archive, QuotaRuler? replacedLimit = null)
    {
        var tolerance = TimeSpan.FromSeconds(options.ResetToleranceSeconds);
        var current = windows.LastOrDefault();
        var plan = current?.Last.Plan ?? "unknown";
        var limit = current?.Last.Limit ?? "codex";
        AddMeterNotes(current, input, now, issues);

        var test = new QuotaBacktest(windows, options.Quantization, replacedLimit);
        var activity = new QuotaWallActivity(calls, windows, now);
        var calibration = new QuotaCalibration(archive, test, scopeKey, limit, current?.Last.Window ?? "primary",
            options.Quantization, now, options.PromotionApproved, activity, options.MeterClock);
        var fit = calibration.Fit;
        var decision = test.Active?.At(now);
        var cut = test.Active?.CutAt(now);
        var anchor = current;
        var sum = current?.Through(now, cut) ?? default;
        var hard = decision?.Change is { Level: "L1", State: "confirmed", To: Estimate };
        if (sum.Points == 0 && !hard && test.Previous is not null)
        {
            anchor = test.Previous;
            sum = anchor.Sum;
            cut = null;
        }
        // Closed evidence survives rotation of its original input files.
        var archived = current is not null && sum.Points == 0 && !hard
            ? fit.Training.LastOrDefault(s => s.Regime == calibration.Quality.RegimeId && s.Points > 0)
            : null;
        if (archived is not null)
            sum = new(archived.Units, archived.Points, archived.Calls,
                archived.Parts.Where(x => x.Model == CodexRateLedger.Astra63).Sum(x => x.Units), archived.Runs);
        var basis = sum.Points == 0 ? hard ? "hard_change" : "rate_card_only" :
            archived is null && anchor == current ? "current_window" : "previous_window";
        var change = decision?.Change ?? new RulerChange("L0",
            basis == "previous_window" ? "previous_window" : "none", null, null, null, null, "reset",
            basis == "previous_window" ? "上窗实测，待本窗闭合。" : "按本窗实测定标。");
        if (decision is null && windows.Count >= 2 && current is not null && current.First.Used == 0 &&
            windows[^2].Reset - current.First.At > tolerance && current.Reset - windows[^2].Reset > tolerance)
        {
            var old = windows[^2].Through(current.First.At);
            change = new("L1", "confirmed", old.Points > 0 ? old.Quantized() : null,
                current.Sum.Points > 0 ? current.Sum.Quantized() :
                    new Unavailable("no_closed_span", "新窗已归零，等待首个闭合跨度核定新标尺。"),
                current.First.At, 0, "H1_early_reset",
                $"官方窗口提前重置，上窗实测截至 {windows[^2].High:G}%，本窗从 0% 开始。");
        }
        var text = basis switch
        {
            "current_window" => $"本窗 {sum.Points:G} 个百分点、{sum.Calls:N0} 次调用定标",
            "previous_window" => $"上窗实测：{archived?.Reset ?? anchor!.Reset:yyyy-MM-dd HH:mm} UTC 重置窗的 {sum.Points:G} 点",
            "hard_change" => change.Text,
            _ => "尚无同窗可配对的上涨，保留模型用量和已知单价"
        };
        var pointBand = basis == "previous_window" ? fit.Adjacent : fit.Next;
        var tailBand = basis == "previous_window" ? fit.Adjacent : fit.Tail;
        ForecastValue Level(PredictionBand band, bool triple = false) =>
            sum.Points > 0 ? band.Apply(sum.Quantized(triple)) :
            hard && change.To is Estimate adjusted ? band.Apply(adjusted) :
            new Unavailable(current is null ? "no_official_readings" : "no_closed_span",
                "需同一制度中两次可配对的官方读数；每点 Token = 标尺 ÷ 每 Token 套餐单位。");
        var level = Level(pointBand);
        var tailLevel = Level(tailBand);
        if (change.Basis == "H1_early_reset") text += "；" + change.Text;
        if (pointBand.Count < 9)
            text += pointBand.Count == 0 ? "；尚无回测" : $"；仅 {pointBand.Count} 次检验";
        if (pointBand.Source == "previous_regime") text += "；沿用上一制度误差分布";
        text += "。1% 精度下，窗内 ±30% 的变化可能与构成波动混淆。";

        if (current?.Last.Used < current?.High)
            text += " 新会话未报告过旧高位，不能单独确认回落。后台 app-server 每 1/5/15 分钟采样，可提供同源证据。";
        if (current?.ObservationNotes.Count > 0)
        {
            text += " " + string.Join(" ", current.ObservationNotes);
            issues.AddRange(current.ObservationNotes);
        }
        // Decide the primary forecast and its training evidence first.
        // A conditional counterfactual must not become a hard-change fallback.
        if (current is not null)
        {
            var display = QuotaChangeScenarios.Describe(current, change, now, test.Active);
            if (display != change)
            {
                text += " " + display.Text;
                if (display.State is "conflict" or "undetermined") issues.Add(display.Text);
                change = display;
            }
        }
        var paired = archived?.Parts.Select(x => new PairedTokens(x.Model, x.Tier, x.Tokens)).ToArray()
            ?? anchor?.PairedByModel(cut) ?? [];
        var candidateChange = change.L2Candidate ?? change;
        var candidate = candidateChange is { State: "candidate" or "composition", At: { } since,
            From: Estimate before, To: Estimate after }
            ? new ChangeCandidate(since, after, after.Value / before.Value, "candidate", candidateChange.Text) : null;
        var ruler = new ForecastRuler(level, basis, text, sum.Points, sum.Units,
            paired.Sum(p => p.Tokens), paired, current?.Opening ?? 0, current?.Tail ?? 0,
            current?.Exclusions ?? [], current?.External ?? 0, candidate,
            basis == "previous_window" ? "adjacent_windows" : pointBand.Count > 0
                ? "order_statistic_envelope" : "endpoint_quantization", calibration.Validation.IntervalHitRate, change);
        var (credits, check) = ReadCredits(input.Balances, current, now, tolerance, ambiguous, scope);
        var window = MeterWindow(current, input, now, options.Quantization, credits.State, scope, scopeKey, issues);
        var pace = ProjectPace(calls, current, window, tailLevel, now, activity);
        var tripleTail = Level(tailBand, true);
        if (current is not null && basis == "current_window" && change.State == "none" &&
            ReserveLocalUsage(current, window, tailLevel, tripleTail, pace, activity) is { } reserve)
            window = window with { LocalReserve = reserve };
        var entry = QuotaChangeScenarios.EntryContrast(windows.Count >= 2 ? windows[^2] : null, current, change);
        ruler = ruler with { Change = QuotaChangeScenarios.WithPace(change, pace, window.RemainingPoints, entry) };
        var rows = QuotaModelProjection.Build(calls, current, now, plan, level, Level(pointBand, true),
            window, pace, basis, tailLevel, tripleTail, fit, change,
            activity.InPlan, entry);
        var (account, diagnostics) = Accounting(current, window, issues, check, options.ResetToleranceSeconds);
        diagnostics = diagnostics with
        {
            RangeLow = pointBand.Ratio?.Low, RangeHigh = pointBand.Ratio?.High,
            ChangeP05 = test.ChangeBand?.Low, ChangeP95 = test.ChangeBand?.High,
            CalibrationTests = pointBand.Count
        };
        var snapshot = new QuotaForecastV2(now, account, window, ruler,
            test.Tracks.Select((t, i) => History(t.Window, t.Decisions,
                i + 1 < windows.Count ? windows[i + 1].First.At : null, tolerance, now))
                .OrderBy(h => h.ResetsAt).ToArray(),
            rows, pace, calibration.Validation, credits, diagnostics)
        {
            Binding = SelectMetric(window, pace), Quality = calibration.Quality, Calibration = archive,
            Evidence = QuotaWindowEvidence.Build(windows, current, anchor, cut, now) with
            {
                Reading = current is null ? null : new CapacityReading(
                    current.Last.At, current.Reset, current.Last.At + ReadingLifetime,
                    window.Phase == "no_window" ? "unanchored"
                        : change.State == "conflict" ? "conflict" : window.Freshness.State,
                    window.AccountKeySource is null ? null : window.AccountKey, window.AccountKeySource),
                Level = level as Estimate, RangeCoverage = ruler.RangeCoverage
            },
            Reversals = test.Tracks.SelectMany(t => t.Decisions.Reversals()
                .Select(e => new AlarmReversal(t.Window.Key(scopeKey), e))).ToArray()
        };
        if (current is null) return CodexJointProjection.NoMeter(snapshot);
        var frozen = current.Meter.Freeze(current.Key(scopeKey), now, test.Active?.CutAt(now),
            options.MeterClock, windows.Take(windows.Count - 1).SelectMany(w => w.Meter.Lags));
        // Attach uses this argument only for the two recent workload
        // vectors. The full prefix is still in the frozen meter.
        var dayStart = now.AddHours(-24);
        var planCalls = !activity.HasCaps ? calls :
            calls.Where(c => c.Call.At > dayStart && activity.InPlan(c)).ToArray();
        var projected = new CodexJointProjection(calibration.Prior, frozen).Attach(snapshot, current, planCalls);
        return QuotaFallBoundary.Attach(projected, current);
    }

    private static RulerHistoryEntry History(QuotaRuler w, QuotaChanges? changes, DateTimeOffset? next,
        TimeSpan tolerance, DateTimeOffset now)
    {
        var sum = w.Sum;
        static string Describe(string reason) => reason switch
        {
            "no_local_usage" => "本机未见调用",
            "unknown_tier" => "未知速度档",
            "unpriced_model" => "未定价",
            _ => "采集缺口"
        };
        var notes = w.Exclusions.GroupBy(e => e.Reason)
            .Select(g => $"{Describe(g.Key)} {g.Sum(x => x.Points)} 点").ToList();
        notes.AddRange(w.ObservationNotes);
        foreach (var entry in changes?.Events.Where(e => e.Change.State is "confirmed" or "revoked") ?? [])
            notes.Add($"{entry.Change.At:O} · {entry.Change.Basis} · {entry.Change.Text}");
        if (w.Rebased) notes.Add($"跨来源确认新起点 {w.First.At:O}");
        if (w.First.Used != 0) notes.Add($"首读 {w.First.Used}%");
        var saturated = w.High == 100;
        DateTimeOffset? close = saturated ? w.Jumps.LastOrDefault()?.To ?? w.First.At :
            next < w.Reset ? next : w.Reset <= now ? w.Reset : null;
        var reason = saturated ? "exhausted" : close is null ? "open" :
            w.Reset - close > tolerance ? "early_reset" : "scheduled_reset";
        if (reason == "early_reset")
            notes.Add($"实际于 {close:O} 提前结束，已用 {w.High:G}%，剩余点数未计作消费。");
        return new(w.Reset, w.First.Plan, sum.Points > 0 ? sum.Level
            : new Unavailable("no_closed_span", "本窗尚无可计价的闭合跨度"), sum.Points, w.High,
            notes, close, reason);
    }

    private static void AddMeterNotes(QuotaRuler? current, ForecastInput input, DateTimeOffset now,
        List<string> issues)
    {
        if (current?.Last.Used < current?.High)
            issues.Add("最新读数低于本窗高位；保留原读数，待下一次轮询确认。");
        if (current is not null)
            foreach (var gap in input.Gaps.Where(g => g >= current.Start && g <= now))
                issues.Add($"本机用量基线缺口：{gap:O}");
        if (current?.Exclusions.Any(x => x.Reason == "no_local_usage") == true)
            issues.Add("官方读数上涨时未见本机调用，可能有其他共享消耗或本机漏采。");
    }

    private static (ForecastAccount, ForecastDiagnostics) Accounting(QuotaRuler? current, ForecastWindow window,
        List<string> issues, BalanceCheck? check, int tolerance)
    {
        var costs = QuotaModelProjection.Costs(current?.Calls ?? []);
        var account = new ForecastAccount("codex", window.Plan, window.LimitId,
            string.Join("+", window.Freshness.Sources.Select(s => s.Source.Replace("codex_", ""))));
        var diagnostics = new ForecastDiagnostics(0, current?.Calls.Count ?? 0,
            current?.Calls.Where(c => c.Call.Tier == "unknown").Sum(c => c.Call.Tokens) ?? 0,
            current?.Calls.Where(c => c.Standard is null || c.Call.Tier != "unknown" && c.Included is null)
                .Sum(c => c.Call.Tokens) ?? 0,
            issues, current?.Readings.Select(r => r.Reset.ToUnixTimeSeconds()).Distinct().Order().ToArray() ?? [],
            null, null, null, null, 0,
            costs, check, tolerance);
        return (account, diagnostics);
    }

    private static ForecastWindow MeterWindow(QuotaRuler? current, ForecastInput input, DateTimeOffset now,
        string mode, string state, string? scope, string scopeKey, List<string> issues)
    {
        var window = DescribeWindow(current, now, mode, state) with
        {
            WindowKey = current?.Key(scopeKey), AccountKey = scopeKey, Plan = current?.Last.Plan ?? "unknown",
            // Only the displayed reading can attest its own identity. The
            // legacy admission key is in a different (email) hash domain.
            AccountKeySource = current?.Last is { HasNativeAccountId: true, Account: { Length: 10 } key } &&
                key == scope && key == scopeKey && key.All(char.IsAsciiHexDigitLower) ? "codex_account_id" : null
        };
        var absent = input.Unanchored;
        if (absent is not null)
        {
            var conflict = input.UnanchoredReadings!.Any(r => r.Window == absent.Window &&
                r.Minutes == absent.Minutes && r.Limit == absent.Limit && r.At == absent.At &&
                (r.Used != absent.Used || r.Plan != absent.Plan));
            if (conflict) issues.Add("同一时刻缺重置时间的额度读数有冲突，各值分列。");
            window = window with
            {
                LimitId = absent.Limit, WindowName = absent.Window, WindowMinutes = absent.Minutes, ObservedAt = absent.At,
                UsedPercent = conflict ? null : absent.Used, RemainingPercent = conflict ? null : 100 - absent.Used,
                FetchedAt = absent.Fetched,
                ResetsAt = null, WindowKey = null, AccountKeySource = null, Phase = "no_window",
                RemainingPoints = new Unavailable("observations_missing", "最新读数缺重置时间，不能和旧窗口合并。"),
                Freshness = new((long)(now - absent.At).TotalSeconds, "stale", [new(absent.Source, absent.At)])
            };
        }
        return window;
    }

    private static ForecastWindow DescribeWindow(QuotaRuler? current, DateTimeOffset now, string mode, string state)
    {
        if (current is null)
            return new("primary", null, "codex", null, null, null, null, null,
                new Unavailable("no_official_readings", "等待带重置时间的官方窗口读数。"),
                new("unknown", "未读到官方窗口。"), "no_window", new(null, "stale", []));
        var latest = current.Last;
        var age = (long)(now - latest.At).TotalSeconds;
        var stale = now - latest.At > ReadingLifetime || current.Reset <= now;
        var sources = current.Readings.GroupBy(r => r.Source)
            .Select(g => new SourceAge(g.Key, g.Max(r => r.At))).OrderByDescending(s => s.Source).ToArray();
        var phase = current.Reset <= now ? "reset_pending" : latest.Used >= 100 ?
            state == "credits" ? "credits" : "exhausted" : stale ? "stale" : "active";
        var left = 100 - latest.Used;
        string text;
        ForecastValue remaining;
        if (mode == "observed")
        {
            mode = latest.Rounding;
            if (!latest.ClockAmbiguous && QuotaFallBoundary.Cell.From(latest) is { } cell)
            {
                text = $"按官方最近读数，读数分辨率 {cell.Step:G} 个百分点。";
                remaining = new Estimate(left, latest.Censor == "lower" ? 0 : (double)(100 - cell.Upper),
                    latest.Censor == "upper" ? 100 : (double)(100 - cell.Lower));
            }
            else
            {
                text = "读数时界或量化精度未核实。";
                remaining = new Unavailable("observations_missing", text);
            }
        }
        else
        {
            var floor = Math.Max(0, left - 1);
            var roundLow = Math.Max(0, left - .5);
            var roundHigh = Math.Min(100, left + .5);
            text = mode == "floor" ? $"按向下取整；四舍五入情景为 {roundLow:G} 至 {roundHigh:G} 点。"
                : $"历史首跳更接近四舍五入；若向下取整，剩余 ({floor:G}, {left:G}] 点。";
            remaining = RemainingPoints(left, mode);
        }
        if (phase == "reset_pending")
            remaining = new Unavailable("no_official_readings", "重置时间已过，所列读数为上窗结算，等待本窗读数。");
        if (phase is "credits" or "exhausted")
        {
            remaining = Estimate.Exact(0);
            text = phase == "credits" ? "套餐已用满，余额单列。" : "套餐读数已达 100%，待余额变化确认。";
        }
        return new(latest.Window, latest.Minutes, latest.Limit, latest.At, latest.Fetched, current.Reset,
            latest.Used, left, remaining, new(mode, text), phase, new(age, stale ? "stale" : "fresh", sources));
    }

    internal static Estimate RemainingPoints(double left, string mode) => left == 0 ? Estimate.Exact(0)
        : mode == "floor" ? new(left, Math.Max(0, left - 1), left)
        : new(left, Math.Max(0, left - .5), Math.Min(100, left + .5));

    // A repeated percentage can be the same cached snapshot. The charge cursor already
    // excluded the response at the last crossing. Rebuild only the open suffix; the
    // next crossing consumes it, even if the same log is reimported after a restart.
    private static LocalQuotaReserve? ReserveLocalUsage(QuotaRuler current, ForecastWindow window,
        ForecastValue tail, ForecastValue tripleTail, ForecastPace pace, QuotaWallActivity activity)
    {
        if (window.Phase != "active" || window.WindowName != "primary" ||
            window.RemainingPoints is not Estimate reported ||
            tail is not Estimate { Low: > 0, High: { } high } scale || current.Tail <= high ||
            current.Last.Used != current.High ||
            current.Jumps.Count == 0 || current.Jumps[^1].Reason is not null) return null;
        var start = current.Jumps[^1].To;
        // The owner must be present at the crossing itself. An anonymous repeat
        // neither attests identity nor invalidates the paired local responses.
        var owner = current.Readings.FirstOrDefault(r => r.HasNativeAccountId && r.At == start && r.Used == current.High &&
            r.Account is { Length: > 0 })?.Account;
        if (owner is null) return null;
        // Only a flat, integer meter whose fully priced local work exceeds a whole
        // cell even at the high scale. Settlement-bracket evidence has its own path.
        if (current.GapTimes.Any(t => t >= start) ||
            current.Readings.Any(r => r.At >= start && (r.Break || r.ClockAmbiguous ||
                r.Used != current.High || r.Step is not (null or 1) || r.Plan != current.Last.Plan ||
                r.Account is not null && r.Account != owner)) ||
            current.Calls.Any(c => c.Call.ChargeEarliest.HasValue || c.Call.ChargeLatest.HasValue) ||
            current.OpeningDebits.Length > 0) return null;
        var open = current.Calls.Where(c => c.Call.At > start).ToArray();
        if (open.Length == 0 || open.Any(c => c.Call.Account != owner || c.Call.PairedReset != current.Reset ||
            c.Call.At > current.Last.At || c.Included is null || !activity.InPlan(c)) ||
            !current.Readings.Any(r => r.HasNativeAccountId && r.Account == owner && r.At >= open[^1].Call.At)) return null;

        // The center assumes this work will be billed at the current plan rate.
        // No settlement watermark: keep the unreserved reading in the upper bound.
        Estimate Left(double units, Estimate s) => new(Math.Max(0, reported.Value - units / s.Value),
            Math.Max(0, reported.Low - units / s.Low), reported.High);
        var left = Left(current.Tail, scale);
        var budget = scale.Times(left);
        ForecastValue Hours(WallPace wall) => wall.UnitsPerHour is > 0
            ? budget.Scale(1 / wall.UnitsPerHour.Value) : wall.HoursToExhaustion;
        var astra = open.Where(c => c.Call.Model == CodexRateLedger.Astra63).Sum(c => c.Included!.Value);
        return new(start, open[^1].Call.At, open.Length, current.Tail,
            new(current.Tail / scale.Value, current.Tail / high, current.Tail / scale.Low),
            left, Hours(pace.Wall60m), Hours(pace.Wall24h))
        {
            TripleRemainingPoints = tripleTail is Estimate { Low: > 0 } triple &&
                (astra > 0 || triple.Value != scale.Value)
                ? Left(current.Tail - astra * (2d / 3), triple) : null
        };
    }

    internal static string ResetOrder(ForecastValue duration, double? reset) =>
        duration is not Estimate e || reset is null ? "unknown" :
        e.High < reset ? "exhaust_first" : e.Low > reset ? "reset_first" : "cross_reset";

    private static Binding SelectMetric(ForecastWindow window, ForecastPace pace)
    {
        var wall = pace.Wall60m.HoursToExhaustion is Estimate ? pace.Wall60m : pace.Wall24h;
        var metric = wall == pace.Wall60m ? "wall60m" : "wall24h";
        var hours = wall.HoursToExhaustion;
        if (hours is Unavailable && pace.OfficialTrend24h.HoursToExhaustion is double trend)
        {
            metric = "officialTrend24h";
            hours = Estimate.Exact(trend);
        }
        var order = ResetOrder(hours, pace.ResetInHours);
        if (hours is not Estimate known || window.Phase is "reset_pending" or "no_window")
            return new(window.WindowKey, window.WindowKey is null ? "none" : "latest", hours, "unknown",
                "尚无可比较的正向速度，按最近官方读数。");
        var reset = known.Value > pace.ResetInHours;
        return new(window.WindowKey, reset ? "reset" : metric, hours, order,
            reset ? "按点值将先重置。" : "按当前速度点值先触顶。");
    }

    private static ForecastPace ProjectPace(PricedCall[] calls, QuotaRuler? current,
        ForecastWindow window, ForecastValue level, DateTimeOffset now, QuotaWallActivity activity)
    {
        var reset = window.ResetsAt.HasValue ? Math.Max(0, (window.ResetsAt.Value - now).TotalHours) : (double?)null;
        var budget = level.Times(window.RemainingPoints);
        WallPace Wall(int hours, DateTimeOffset until)
        {
            var (all, included) = activity.AsOfNow(until, hours);
            PlanRateScenario Quote(QuotaWallActivity.Amount amount)
            {
                var rate = amount.Units / hours;
                ForecastValue duration = window.Phase is "credits" or "exhausted" ? Estimate.Exact(0)
                    : all.Tokens == 0 ? new Unavailable("idle", $"近 {hours} 小时未见本机调用。")
                    : amount.Tokens == 0 ? new Unavailable("no_closed_span", "本时段的调用均在触顶后，不计入套餐。")
                    : rate is not > 0 ? new Unavailable(amount.UnknownTier
                        ? "unknown_tier" : "unpriced", "此段有档位或价格未明的调用，保留实测 Token 速度。")
                    : budget.Scale(1 / rate.Value);
                return new(rate, duration, ResetOrder(duration, reset));
            }
            var plan = Quote(included);
            return new(plan.UnitsPerHour, all.Tokens / (double)hours, plan.HoursToExhaustion, now, plan.ResetOrder)
            {
                PostLimitTokens = all.Tokens - included.Tokens,
                AllAtPlanRate = all.Tokens != included.Tokens ? Quote(all) : null
            };
        }
        var shortPace = Wall(1, now);
        var longPace = Wall(24, now);
        var start = current?.Readings.FirstOrDefault(r => r.At >= now.AddHours(-24));
        var end = start is null ? null : current!.Last;
        double? coverage = start is not null && end!.At > start.At ? (end.At - start.At).TotalHours : null;
        double? trend = coverage is { } span ? (end!.Used - start!.Used) / span : null;
        var hours = trend > 0 && window.RemainingPoints is Estimate remaining
            ? remaining.Value / trend.Value : (double?)null;
        var official = new OfficialTrend(trend, hours.HasValue ? hours.Value :
            new Unavailable("no_positive_trend", "近 24 小时没有同窗可外推的上涨。"), now,
            hours is { } h ? ResetOrder(Estimate.Exact(h), reset) : "unknown", start?.At, end?.At, coverage);
        IdlePace? idle = null;
        if (shortPace.TokensPerHour == 0 && calls.Length > 0)
        {
            var last = calls[^1].Call.At;
            var active = Wall(1, last);
            idle = new((now - last).TotalMinutes, active.TokensPerHour,
                last.AddHours(-1), last, active.HoursToExhaustion);
        }
        var projected = shortPace.HoursToExhaustion as Estimate ?? longPace.HoursToExhaustion as Estimate;
        return new(shortPace, longPace, official, reset, reset >= 0 && projected?.Value > reset, idle);
    }

    private static (ForecastCredits, BalanceCheck?) ReadCredits(IReadOnlyList<ForecastBalance> history,
        QuotaRuler? current, DateTimeOffset now, TimeSpan tolerance, bool ambiguous, string? scope,
        bool includeRunway = true)
    {
        var unknown = new MissingCredits();
        if (current is null || current.Reset <= now) return (unknown, null);
        var values = history.Where(b => b.At <= now && b.At >= current.Start &&
                b.Limit == current.Last.Limit && b.Plan == current.Last.Plan &&
                (b.Minutes is null || b.Minutes == current.Last.Minutes) &&
                (b.Reset is null || (b.Reset.Value - current.Reset).Duration() <= tolerance) &&
                (b.Account is null ? !ambiguous : b.Account == scope))
            .OrderBy(b => b.At).ToArray();
        if (values.Length == 0 || values[^1].Balance is not { } raw) return (unknown, null);

        var end = values[^1];
        var saturated = current.First.Used >= 100 ? current.First.At : current.Jumps.Find(j => j.Y >= 100)?.To;
        DateTimeOffset? changed = null;
        ForecastBalance? first = null;
        decimal? opening = null, previous = null;
        int increases = 0, decreases = 0;
        foreach (var b in values)
        {
            decimal amount;
            if (b.BalanceE10 is { } fixedAmount)
                amount = fixedAmount / 10_000_000_000m;
            else if (!decimal.TryParse(b.Balance, NumberStyles.Number, CultureInfo.InvariantCulture, out amount))
                continue;
            if (previous is not null && previous != amount) changed = b.At;
            if (b.Used < 100)
            {
                first = null;
                opening = null;
                increases = decreases = 0;
            }
            else if (b.At >= saturated)
            {
                if (first is not null)
                {
                    if (amount < previous) decreases++;
                    if (amount > previous) increases++;
                }
                first ??= b;
                opening ??= amount;
            }
            previous = amount;
        }
        BalanceCheck? check = null;
        if (first is not null && end.At > first.At && previous is not null)
        {
            var period = current.Calls.Where(c => c.Call.At > first.At && c.Call.At <= end.At).ToArray();
            check = new(first.At, end.At, opening!.Value - previous.Value,
                period.All(c => c.Paid.HasValue) ? period.Sum(c => c.Paid) : null, increases, decreases);
        }
        var state = current.Last.Used < 100 ? "plan" : check?.NetDecrease > 0 ? "credits" : "unknown";
        var credits = new ObservedCredits(end.HasCredits, end.Unlimited, raw, changed, state);
        if (saturated is { } since && previous is { } balance && balance >= 0 && !end.Unlimited)
        {
            var paid = current.Calls.Where(c => c.Call.At > since).ToArray();
            credits = credits with { Burn = includeRunway
                ? CreditRunway.Calculate(paid, values, since, now, current.Reset, balance)
                : ObservedPaidRates(paid, since, now) };
        }
        return (credits, check);
    }
}
