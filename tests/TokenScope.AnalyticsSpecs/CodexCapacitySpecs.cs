using System.Text.Json;
using TokenScope.Core.Accounting;
using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;
using TokenScope.Core.Hosting;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

internal static class CodexCapacitySpecs
{
    private const string Sol = "gpt-6.2-sol", Astra = CodexRateLedger.Astra63, Account = "abcdef0123";
    private static readonly DateTimeOffset Start = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Reset = Start.AddDays(7);
    private static DateTimeOffset At(int minute) => Start.AddMinutes(minute);
    private static ForecastReading Read(int minute, int used) => new(At(minute), At(minute), Reset, used,
        "codex_rollout", Account, Earliest: At(minute), Latest: At(minute), HasNativeAccountId: true);
    private static ForecastCall Call(int minute) => new(At(minute), Sol, "standard", 1_000_000, 0, 0, 0,
        1_000_000, Account: Account, PairedReset: Reset, ChargeLatest: At(minute));
    private static QuotaForecastV2 Snapshot(ForecastInput input, int minute = 2) =>
        QuotaForecastV2Service.CalculateCapacity(input, At(minute));
    private static string CapacityJson(QuotaForecastV2 result) =>
        JsonSerializer.Serialize(result.Capacity, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    private static void Require(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }

    // A session can repeat the limits of a round that nobody had read while it
    // ran. The next round of that slot was then first read after its end.
    public static Task LateRound()
    {
        static ForecastReading Short(int minute, int used, int reset) =>
            Read(minute, used) with { Window = "secondary", Minutes = 300, Reset = At(reset) };
        ForecastInput input = new([Read(0, 40), Read(1, 60), Short(0, 5, 290)], [Call(1)], [], []);
        var expected = Snapshot(input);
        var late = Snapshot(input with { Readings = [.. input.Readings, Short(1, 80, -60)] });
        Require(expected.Window is { WindowName: "primary", UsedPercent: 60 } &&
            JsonSerializer.Serialize(late.Window) == JsonSerializer.Serialize(expected.Window) &&
            CapacityJson(late) == CapacityJson(expected), "A late reading of one slot changed the answer of another.");
        var alone = Snapshot(new([Short(0, 5, 290), Short(1, 80, -60)], [], [], []));
        Require(alone.Window.Phase == "reset_pending" && alone.Capacity!.Models.All(m => m.RemainingTokens is null),
            "A round that is over was quoted.");
        // Read before that end as well, the running round is still split there.
        var split = QuotaRuler.Split([Short(-90, 1, 290), Short(0, 5, 290), Short(1, 80, -60)], TimeSpan.FromMinutes(3));
        Require(split.Select(w => w.Readings.Length).SequenceEqual([1, 1, 1]) && split[^1].First.Used == 5 && split[^1].Start == At(-60),
            "The end of the late round no longer splits a round read on both sides of it.");
        return Task.CompletedTask;
    }

    public static async Task RunAsync()
    {
        ForecastInput input = new([Read(0, 40), Read(1, 60)], [Call(1)], [], []);
        var first = Snapshot(input);
        var astra = first.Capacity!.Models.Single(m => m.ModelId == Astra);
        var sol = first.Capacity.Models.Single(m => m.ModelId == Sol);
        // 50 plan units for 20 points (+/- one step). End cell leaves 39..41.
        Require(astra.FullTokens == new CodexTokenRange(238095, 26315789) &&
            astra.RemainingTokens == new CodexTokenRange(92857, 10789473) &&
            sol.FullTokens == new CodexTokenRange(952380, 105263157) &&
            sol.RemainingTokens == new CodexTokenRange(371428, 43157894),
            "Wrong standard-tier component envelope or endpoint quantization.");
        Require(astra.ByPrice is { Input.UnitsPerMillion: 200m, Cached.UnitsPerMillion: 10m, Output.UnitsPerMillion: 1000m }
            && astra.ByPrice.Input.FullTokens == new CodexTokenRange(1_190_476, 1_315_789)
            && astra.ByPrice.Input.RemainingTokens == new CodexTokenRange(464_285, 539_473)
            && sol.ByPrice is { Input.UnitsPerMillion: 50m, Cached.UnitsPerMillion: 2.5m, Output.UnitsPerMillion: 250m }
            && sol.ByPrice.Output.RemainingTokens.Low == sol.RemainingTokens?.Low
            && sol.ByPrice.Cached.RemainingTokens.High == sol.RemainingTokens?.High,
            "Component equivalents must use the raw scale and applicable prices, not personal ratios.");
        Require(first is { Calibration: null, Ruler.Joint: null, Binding.Metric: "latest",
                Binding.HoursToExhaustion: Unavailable, Pace.Wall60m.HoursToExhaustion: Unavailable,
                Pace.OfficialTrend24h.HoursToExhaustion: Unavailable, Quality.ScoringClock: "none" } &&
            first.Models.All(m => m.HoursAtCurrentThroughput is Unavailable && m.Scenarios.Count == 0 &&
                m.Joint is null && m.RemainingTokens is Unavailable) &&
            first.Diagnostics.ModelCosts.Single() is { Tokens: 1_000_000, IncludedUnits: 50, ApiUsd: 2 } &&
            first.Pace.Wall60m.TokensPerHour == 1_000_000 && first.Pace.OfficialTrend24h.PointsPerHour == 1200,
            "Personal projections survived or accounting/velocity disappeared.");

        // Change both earlier history and current model, cache, tier and
        // output proportions. Keep the same 50 settled units and readings.
        var output = Call(1) with { Model = Astra, Input = 0, Output = 50_000, Tokens = 50_000 };
        var cached = Call(1) with { Input = 10_000_000, Cached = 10_000_000, Tokens = 10_000_000, Tier = "fast" };
        var otherModel = Call(1) with { Model = "gpt-6.1-terra", Input = 2_000_000, Tokens = 2_000_000 };
        foreach (var replaced in new[] { output, cached, otherModel })
        {
            var changed = Snapshot(input with
            {
                Readings = [Read(-5, 0) with { Reset = Start }, Read(-4, 45) with { Reset = Start }, .. input.Readings],
                Calls = [Call(-4) with { Model = "gpt-6.1-terra", PairedReset = Start }, replaced,
                    Call(2) with { ChargeLatest = null }]
            });
            // Only the previous Terra rows may change its new conditional
            // estimate. Fixed quotes and both unrelated models stay identical.
            var terra = changed.Capacity!.Models.Single(m => m.ModelId == "gpt-6.1-terra");
            var fixedTerra = first.Capacity!.Models.Single(m => m.ModelId == terra.ModelId);
            Require(terra.HistoryMix is { Calls: 1, UncachedInputTokens: 1_000_000 } &&
                first.Capacity.BasisText == changed.Capacity.BasisText &&
                first.Capacity.Models.SequenceEqual(changed.Capacity.Models.Select(m => m == terra
                    ? m with { HistoryMix = null, HistoryMixReason = fixedTerra.HistoryMixReason } : m)) &&
                changed.Window.LocalReserve is null &&
                changed.Window.Unsettled is { Calls: 1, Units: 50, Tokens: 1_000_000 } &&
                changed.Ruler.OpenTailUnits == 50 && changed.Pace.Wall60m.TokensPerHour != first.Pace.Wall60m.TokensPerHour &&
                changed.Diagnostics.ModelCosts.Any(m => m.ModelId == replaced.Model),
                "Prior usage, model mix or unclosed debits changed the included capacity.");
        }
        var unknownTail = Snapshot(input with { Calls = [Call(1), Call(2) with { Model = "unlisted" }] });
        Require(CapacityJson(first) == CapacityJson(unknownTail) &&
                unknownTail.Window.Unsettled is { Units: null, UnpricedTokens: 1_000_000 } &&
                unknownTail.Models.Single(m => m.ModelId == "unlisted").Recent.Tokens == 1_000_000,
            "An unknown open debit changed the candidate list or was removed from the ledger.");

        var empty = Snapshot(new([], [], [], []));
        Require(empty.Window.Phase == "no_window" && empty.Capacity is { Version: 1 } &&
                empty.Capacity.Models.Take(2).Select(m => m.ModelId).SequenceEqual([Astra, Sol]) &&
                empty.Capacity.Models.All(m => m.FullTokens is null && m.RemainingTokens is null),
            "No-meter case fabricated numbers or dropped common models.");
        var noPrice = Snapshot(input with { Readings = input.Readings.Select(r => r with { Plan = "business" }).ToArray() });
        Require(noPrice.Window.RemainingPercent == 40 && noPrice.Capacity!.Models.All(m => m.FullTokens is null &&
                m.RemainingTokens is null && m.BasisText.Contains("费率")), "Wrong tariff or lost official percentage.");
        foreach (var broken in new[] {
            input with { Gaps = [At(1)] },
            input with { Calls = [Call(1) with { Model = "unlisted" }] },
            input with { Calls = [Call(1) with { Tier = "unknown" }] },
            input with { Calls = [Call(1) with { ChargeLatest = At(3) }] },
            input with { Calls = [Call(1) with { ChargeLatest = null, PairedReset = null }] },
            input with { Calls = [Call(1) with { Account = "other" }] },
            input with { Calls = [Call(1) with { PairedReset = Reset.AddDays(-7) }] },
            input with { Readings = [.. input.Readings, Read(2, 20)] },
            input with { Readings = [.. input.Readings, Read(2, 20), Read(2, 60)] },
            input with { Unanchored = Read(2, 75) with { Reset = default } }
        })
            Require(Snapshot(broken).Capacity!.Models.All(m => m.FullTokens is null && m.RemainingTokens is null),
                "Invalid or conflicting meter evidence financed capacity.");
        var expired = QuotaForecastV2Service.CalculateCapacity(input, Reset);
        var conflict = Snapshot(input with { Readings = [.. input.Readings, Read(2, 29), Read(2, 100)] });
        Require(conflict.Window is { HasConflict: true, RemainingPercent: null, UsedPercent: null } &&
                conflict.Capacity!.Models.All(m => m.RemainingTokens is null),
            "Same-time conflicting readings were collapsed into exhaustion.");
        var rotated = QuotaForecastV2Service.CalculateCapacity(input with
        {
            Readings = [.. input.Readings, Read(0, 0) with { At = Reset, Fetched = Reset, Earliest = Reset,
                Latest = Reset, Reset = Reset.AddDays(7) }]
        }, Reset);
        static bool NoQuote(QuotaForecastV2 snapshot) => snapshot.Capacity!.Models.All(m =>
            m.FullTokens is null && m.RemainingTokens is null);
        Require(expired.Window.Phase == "reset_pending" && NoQuote(expired), "Expired quota was quoted.");
        Require(NoQuote(Snapshot(input, 17)), "A stale observation was quoted.");
        Require(rotated.Window.UsedPercent == 0 && NoQuote(rotated),
            "An isolated 40-60% fragment was carried through a reset as a completed calibration.");
        PriorCalibration();
        var tiny = Snapshot(input with { Readings = [Read(0, 40), Read(1, 41)] });
        Require(tiny.Capacity!.Models.All(m => m.FullTokens is { Low: > 0, High: null }),
            "A single quantized step was assigned a finite maximum.");
        var paired = Snapshot(input with { Calls = [Call(1) with { ChargeLatest = null }] });
        Require(paired.Capacity!.Models.Single(m => m.ModelId == Sol).FullTokens == sol.FullTokens &&
            paired.Capacity.BasisText.Contains("前提是"), "Native paired card scenario lost its conditions.");
        var mismatched = input with { Readings = [Read(0, 0), Read(1, 10), Read(2, 40)] };
        var same = Snapshot(mismatched with { Calls = [Call(1), Call(2)] });
        var different = Snapshot(mismatched with { Calls = [output, Call(2)] });
        Require(same.Capacity!.Models.All(m => m.FullTokens is null && m.RemainingTokens is null) &&
                CapacityJson(same) == CapacityJson(different),
            "A model-specific residual changed the response to inconsistent settlement amounts.");

        var capped = Snapshot(input with
        {
            Readings = [.. input.Readings, Read(2, 100)],
            Calls = [.. input.Calls, Call(2), Call(3)],
            Balances = [new(At(2), "50", true, false, "pro", "codex", Reset, Account, Used: 100),
                new(At(3), "49", true, false, "pro", "codex", Reset, Account, Used: 100)]
        }, 3);
        Require(capped.Capacity!.Models.All(m => m.RemainingTokens == new CodexTokenRange(0, 0)) &&
            capped.Capacity.Models.Single(m => m.ModelId == Astra).FullTokens == astra.FullTokens &&
            capped.Credits is ObservedCredits { State: "credits", Balance: "49",
                Burn: CreditBurn { Wall60m.HoursToExhaustion: Unavailable } } &&
            capped.Diagnostics.BalanceCheck?.NetDecrease == 1 && capped.Pace.Wall60m.PostLimitTokens == 1_000_000,
            "Paid balance or post-limit usage became plan capacity, or a paid ETA survived.");
        var multi = Snapshot(input with
        {
            Readings = [.. input.Readings, Read(1, 99) with { Window = "secondary", Minutes = 300, Reset = At(100) }]
        });
        Require(multi.Windows.Count == 2 && multi.Window.WindowName == "primary" &&
            multi.Windows.All(w => w.Capacity?.Version == 1) && CapacityJson(multi) == CapacityJson(first),
            "The rate of use selected a different pool or changed the report.");
        PriceCatalog(first, input);
        HistoricalMix(input);
        NativePollEvidence();
        SameWindowResolution();
        await OrdinaryReaderAsync();
    }

    private static void PriorCalibration()
    {
        var start = Read(-8, 0) with { Reset = Start };
        var last = Read(-4, 20) with { Reset = Start };
        var cap = Read(-1, 100) with { Reset = Start };
        var next = Read(0, 0);
        var charge = Call(-4) with { PairedReset = Start };
        QuotaForecastV2 Rolled(ForecastReading at, ForecastReading tail, ForecastReading end) =>
            Snapshot(new([start, at, tail, end], [charge], [], []));
        var full = Rolled(last, cap, next);
        Require(full.Window.UsedPercent == 0 && full.Capacity!.Models.Any(m => m.FullTokens is not null)
            && full.Capacity.BasisText.Contains("上一轮"),
            "A verified completed previous window should still supply a labelled estimate after reset.");
        // Six points at the same observed unit price as the previous 20
        // belong in the scale, never in this window's displayed usage.
        QuotaForecastV2 Combined(int points, long input) => Snapshot(new(
            [start, last, cap, next, Read(1, points)],
            [charge, Call(1) with { Input = input, Tokens = input }], [], []));
        var combined = Combined(6, 300_000);
        Require(combined.Window.UsedPercent == 6 && combined.Window.RemainingPercent == 94
            && combined.Ruler.UnitsPerPoint is Estimate { Value: 2.5 }
            && combined.Ruler.Basis == "combined_windows"
            && combined.Capacity!.BasisText.Contains("本轮 6 个百分点")
            && combined.Capacity.BasisText.Contains("上一轮 20 个百分点")
            && !combined.Capacity.BasisText.Contains("26 个百分点"),
            "The combined scale must identify both cycles without adding prior usage to this window.");
        Require(CodexCapacityMeter.Spent(0.00495m) == "0.00495" && CodexCapacityMeter.Spent(2.5m) == "2.5" && CodexCapacityMeter.Spent(13617.61499m) == "13,618",
            "A spent amount is rounded, and never to nothing.");
        Require(Combined(4, 200_000).Ruler.Basis == "historical_window"
            && Combined(10, 500_000).Ruler.Basis == "current_window"
            && Combined(6, 1_000_000).Ruler.Basis == "current_window",
            "A historical, current or incompatible scale was described as combined.");
        foreach (var broken in new[] {
            Rolled(last, cap with { HasNativeAccountId = false }, next),
            Rolled(last, cap, next with { HasNativeAccountId = false }),
            Rolled(last, cap, next with { Plan = "plus" }),
            Rolled(last, cap, next with { Account = "abcd1234ab" })
        })
            Require(broken.Capacity!.Models.All(m => m.FullTokens is null && m.RemainingTokens is null),
                "Cross-account, cross-plan or unverified history financed a new calibration.");
    }

    private static void HistoricalMix(ForecastInput current)
    {
        var start = Read(-6, 0) with { Reset = Start };
        var last = Read(-3, 75) with { Reset = Start };
        var cap = Read(-2, 100) with { Reset = Start };
        var first = Call(-5) with { PairedReset = Start, Input = 900_000, Cached = 800_000,
            Output = 100_000, Reasoning = 70_000 };
        var second = Call(-3) with { PairedReset = Start, Input = 3_000_000, Cached = 3_000_000,
            Tokens = 3_000_000, Tier = "fast" };
        var input = current with {
            Readings = [start, last, cap, .. current.Readings],
            Calls = [first, second, Call(-2) with { PairedReset = Start },
                Call(-1) with { PairedReset = Start }, .. current.Calls]
        };
        static CodexCapacityModel Row(QuotaForecastV2 result, string id = Sol) =>
            result.Capacity!.Models.Single(m => m.ModelId == id);
        var result = Snapshot(input);
        var mix = Row(result).HistoryMix;
        var written = Row(Snapshot(input with { Calls = [first with { CacheWrite = 100_000 }, .. input.Calls.Skip(1)] })).HistoryMix;
        // Standard Sol: 3.8M cached + 0.1M new + 0.1M output. Cache writes cost
        // more than ordinary input on the API card, not in the plan's token mix.
        Require(mix?.StandardApiUsdPerMillion == 0.395m && written?.StandardApiUsdPerMillion == 0.4075m
            && mix!.UnitsPerMillion == written!.UnitsPerMillion && mix.FullTokens == written.FullTokens,
            "The historical composition converted plan units into API dollars or counted written input twice.");
        Require(result.Capacity?.CompletedUsage is { Cycles: 1, MedianTokens: 5_000_000 },
            "Observed full cycles must stop at first 100% and exclude later paid usage.");
        var lead = new QuotaWindowStatus("primary", 60, 10080, Reset, "pro", "codex_jsonl",
            At(2), At(2), false, false, false, ProvenanceGrade.OfficialLive) { AccountKey = Account };
        var glance = LocalDashboardHost.MatchCapacityPreview(result, lead, At(3));
        var poll = lead with { Source = QuotaSources.CodexAppServerV2, AccountKey = null, VerifiedPeer = (Account, At(1)) };
        Require(LocalDashboardHost.MatchCapacityPreview(result, poll, At(3))?.VerifiedPeerAt == At(1) &&
            LocalDashboardHost.MatchCapacityPreview(result, poll with { VerifiedPeer = null }, At(3)) is null &&
            LocalDashboardHost.MatchCapacityPreview(result, poll with { VerifiedPeer = ("bbbbbbbbbb", At(1)) }, At(3)) is null &&
            LocalDashboardHost.MatchCapacityPreview(result, poll with { UsedPercent = 61 }, At(3)) is null &&
            poll.AccountKey is null, "Only a separate verified receipt may back a preview beside an anonymous poll.");
        var rollout = poll with { Source = QuotaSources.CodexLocalJsonl, VerifiedPeer = (Account, At(0)) };
        var priorReading = LocalDashboardHost.MatchCapacityPreview(result, rollout, At(3));
        Require(priorReading?.VerifiedPeerAt == At(0) && priorReading.Window.ObservedAt == At(1) &&
                LocalDashboardHost.MatchCapacityPreview(result, rollout with { VerifiedPeer = (Account, At(-14)) }, At(3)) is null &&
                LocalDashboardHost.MatchCapacityPreview(result, rollout with { VerifiedPeer = (Account, At(3)) }, At(3)) is null &&
                LocalDashboardHost.MatchCapacityPreview(result, rollout with { HasConflict = true }, At(3)) is null &&
                LocalDashboardHost.MatchCapacityPreview(result, rollout with { PlanType = "plus" }, At(3)) is null,
            "An anonymous rollout may not renew or change the independently verified account, time or plan.");
        Require(glance is not null && glance.GeneratedAt == result.GeneratedAt &&
            glance.Capacity == result.Capacity && glance.Window.ObservedAt == At(1) &&
            glance.Window.Unsettled is null && glance.Window.LocalReserve is null,
            "A preview must preserve its original timestamp and carry only matched capacity.");
        foreach (var other in new[] {lead with { AccountKey = null }, lead with { AccountKey = "bbbbbbbbbb" },
            lead with { UsedPercent = 61 }, lead with { HasConflict = true }, lead with { IsStale = true },
            lead with { IsLastGood = true }, lead with { PlanType = "plus" }, lead with { WindowName = "secondary" },
            lead with { ResetsAt = Reset.AddDays(7) }, lead with { WindowMinutes = 300 }})
            Require(LocalDashboardHost.MatchCapacityPreview(result, other, At(3)) is null,
                "A preview escaped its exact account, freshness, pool or balance.");
        Require(LocalDashboardHost.MatchCapacityPreview(result, lead, At(17)) is null &&
                LocalDashboardHost.MatchCapacityPreview(result, lead, Reset) is null &&
                LocalDashboardHost.MatchCapacityPreview(result, lead, At(1)) is null,
            "A preview was rendered after expiry, at reset or before it existed.");
        // A differing reset second needs the exact second in RawResetSeconds
        // plus the same native account, plan and window; keep the original window.
        var approvedReset = Reset.AddSeconds(30);
        var approving = result with { Diagnostics = result.Diagnostics with {
            RawResetSeconds = [.. result.Diagnostics.RawResetSeconds, approvedReset.ToUnixTimeSeconds()] } };
        var approvedLead = lead with { ResetsAt = approvedReset };
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var approvedPreview = LocalDashboardHost.MatchCapacityPreview(approving, approvedLead, At(3));
        Require(approvedPreview is not null, "An explicitly witnessed reset second did not produce a preview.");
        var matched = JsonSerializer.SerializeToElement(approvedPreview, web);
        Require(matched.TryGetProperty("matchedResetAt", out var matchedAt) &&
            matchedAt.ValueKind == JsonValueKind.String && matchedAt.GetDateTimeOffset() == approvedLead.ResetsAt &&
            matched.GetProperty("window").GetProperty("observedAt").GetDateTimeOffset() == At(1) &&
            matched.GetProperty("window").GetProperty("resetsAt").GetDateTimeOffset() == Reset,
            "A matched reset second must be reported without altering the window's observedAt or resetsAt.");
        var same = JsonSerializer.SerializeToElement(glance, web);
        Require(!same.TryGetProperty("matchedResetAt", out var sameReset) ||
            sameReset.ValueKind == JsonValueKind.Null,
            "An exactly equal reset second must not report a matched reset.");
        Require(LocalDashboardHost.MatchCapacityPreview(approving, approvedLead with { ResetsAt = approvedReset.AddSeconds(1) }, At(3)) is null &&
            LocalDashboardHost.MatchCapacityPreview(approving, approvedLead with { Source = QuotaSources.LegacyFlat }, At(3)) is null &&
            LocalDashboardHost.MatchCapacityPreview(approving, approvedLead with { ObservedAt = At(-12) }, At(3)) is null &&
            LocalDashboardHost.MatchCapacityPreview(approving, approvedLead with { ObservedAt = At(4) }, At(3)) is null &&
            LocalDashboardHost.MatchCapacityPreview(approving, approvedLead with { AccountKey = "bbbbbbbbbb" }, At(3)) is null &&
            LocalDashboardHost.MatchCapacityPreview(approving, poll with { ResetsAt = approvedReset }, At(3)) is null &&
            LocalDashboardHost.MatchCapacityPreview(approving, approvedLead with { ResetsAt = approvedReset.AddMilliseconds(500) }, At(3)) is null &&
            LocalDashboardHost.MatchCapacityPreview(approving, approvedLead, approvedReset) is null &&
            LocalDashboardHost.MatchCapacityPreview(approving, approvedLead, At(17)) is null,
            "An unapproved, cross-account, anonymous-peer, fractional-second or expired reset produced a preview.");
        // (0.1M × 50 + 3.8M × 2.5 + 0.1M × 250) / 4M, repriced at standard.
        Require(mix is { Calls: 2, TotalTokens: 4_000_000, UncachedInputTokens: 100_000,
                CachedInputTokens: 3_800_000, OutputTokens: 100_000, UnitsPerMillion: 9.875m } &&
                mix.From == At(-6) && mix.Through == At(-3) &&
                mix.FullTokens.Value == decimal.Floor(250_000_000m / 9.875m) &&
                mix.RemainingTokens.Value == decimal.Floor(100_000_000m / 9.875m) &&
                mix.FullTokens.Low < mix.FullTokens.Value && mix.FullTokens.Value < mix.FullTokens.High &&
                Row(result).ByPrice == Row(Snapshot(current)).ByPrice && Row(result, Astra).HistoryMix is null,
            "History must use per-model token counts, never average calls, double count cache/reasoning or add paid usage.");
        var split = Snapshot(input with { Calls = [first, second with { Model = Astra }, .. current.Calls] });
        Require(Row(split).HistoryMix is { Calls: 1, UnitsPerMillion: 32m } &&
                Row(split, Astra).HistoryMix is { Calls: 1, UnitsPerMillion: 10m } &&
                split.Ruler.UnitsPerPoint == result.Ruler.UnitsPerPoint && split.Window.RemainingPercent == 40,
            "Another model changed the pool rate or contributed to this model's composition.");
        foreach (var invalid in new[] {
            input with { Calls = [first with { Account = null }, second with { Account = "bbbbbbbbbb" }, .. current.Calls] },
            input with { Calls = [first with { PairedReset = null }, second with { PairedReset = Reset }, .. current.Calls] },
            input with { Calls = [first with { AvailableAt = At(4) }, .. current.Calls] },
            input with { Readings = [start with { Plan = "plus" }, last with { Plan = "plus" }, .. current.Readings] },
            input with { Readings = [start with { HasNativeAccountId = false }, last with { HasNativeAccountId = false }, .. current.Readings] },
            input with { Readings = [.. current.Readings] }
        })
            Require(Row(Snapshot(invalid)) is { HistoryMix: null, HistoryMixReason: not null },
                "History leaked through a missing owner, reset, unavailable row, wrong plan or missing window.");
        var stale = Snapshot(input, 18);
        Require(Row(stale).HistoryMix is null, "Stale basis still returned a current mixed forecast.");
        var revisedReset = Start.AddHours(12);
        var revised = input with {
            Readings = [start with { Reset = revisedReset }, last with { Reset = revisedReset }, .. current.Readings],
            Calls = [first with { PairedReset = revisedReset }, second with { PairedReset = revisedReset }, .. current.Calls]
        };
        Require(Row(Snapshot(revised)).HistoryMix is null,
            "A reset revision on its own manufactured a completed window.");
        var earlyCap = revised with {
            Readings = [start with { Reset = revisedReset }, last with { Reset = revisedReset },
                cap with { Reset = revisedReset }, .. current.Readings]
        };
        Require(Row(Snapshot(earlyCap)).HistoryMix == mix, "A verified early cap lost the previous sample.");
        var exhausted = Snapshot(input with { Readings = [.. input.Readings, Read(2, 100)] });
        Require(Row(exhausted).HistoryMix?.RemainingTokens is { Low: 0, Value: 0, High: 0 },
            "Paid usage or a zero balance became extra mixed capacity.");
        // Two non-adjacent measured spans: 100 units for 2 points, then 80
        // for 1. The common exchange rate must satisfy both [100/3,100]
        // and [40,+infinity), not merely the pooled [36,180] envelope.
        var disjoint = input with
        {
            Readings = [start, last, cap, Read(0, 0), Read(1, 2), Read(2, 3), Read(3, 4)],
            Calls = [first, second, Call(1) with { Input = 2_000_000, Tokens = 2_000_000, ChargeLatest = null },
                Call(2) with { Account = null, ChargeLatest = null },
                Call(3) with { Input = 1_600_000, Tokens = 1_600_000, ChargeLatest = null }]
        };
        var joined = Snapshot(disjoint, 3);
        Require(joined.Ruler.UnitsPerPoint is Estimate { Value: 60, Low: 40, High: 100 }
            && Row(joined).HistoryMix?.RemainingTokens is { } remaining &&
            remaining.Low == decimal.Floor(40m * 95_000_000m / 9.875m) &&
            remaining.Value == decimal.Floor(60m * 96_000_000m / 9.875m) &&
            remaining.High == decimal.Floor(100m * 97_000_000m / 9.875m),
            "Separated measured intervals were allowed to use contradictory scales.");
    }

    private static void PriceCatalog(QuotaForecastV2 priced, ForecastInput input)
    {
        // Published individual standard prices at the fixed date of this fixture.
        string[] catalog = [Astra, Sol, "gpt-6.2-astra", "gpt-6.1-sol", "gpt-6.1-terra",
            "gpt-6-astra", "gpt-6-sol", "gpt-6-luna", "gpt-5.6-sol", "gpt-5.6-terra", "gpt-5.6-luna"];
        var rows = priced.Capacity!.Models;
        var ids = rows.Select(m => m.ModelId).ToArray();
        Require(ids.Take(2).SequenceEqual([Astra, Sol]) && ids.Order().SequenceEqual(catalog.Order()),
            "A supported model disappeared or the two pinned models changed position.");
        foreach (var row in rows)
        {
            var card = CodexRateLedger.Quote(row.ModelId, At(2), "pro", "standard").Credits!;
            Require(row.ByPrice is { } parts && parts.Input.UnitsPerMillion == card.InputPerMillion &&
                parts.Cached.UnitsPerMillion == card.CachedInputPerMillion &&
                parts.Output.UnitsPerMillion == card.OutputPerMillion,
                "Reported component prices did not match the current plan for " + row.ModelId);
        }
        var unused = Snapshot(input with { Calls = [] });
        Require(unused.Capacity!.Models.Select(m => m.ModelId).SequenceEqual(ids) &&
                unused.Capacity.Models.All(m => m.FullTokens is null && m.RemainingTokens is null),
            "An empty ledger changed the price catalog or invented a scale.");
        foreach (var id in ids)
        {
            var history = Call(-5) with { Model = id, PairedReset = Start };
            var withHistory = Snapshot(input with { Calls = [history, .. input.Calls] });
            Require(CapacityJson(priced) == CapacityJson(withHistory),
                "Prior use changed the available catalog or a bound for " + id);
        }
    }

    private static void SameWindowResolution()
    {
        // One native session reports a different reset second inside this same
        // pool. Its original observation and the response both survive pairing.
        var other = Reset.AddSeconds(1);
        var one = Read(1, 0) with { Reset = other };
        var two = Read(2, 1) with { Source = "codex_app_server" };
        var three = Read(3, 1) with { Reset = other };
        var end = Read(4, 2);
        var x = Call(1) with { PairedReset = other, ChargeLatest = null };
        var y = Call(3) with { PairedReset = other, ChargeLatest = null };
        var z = Call(4) with { ChargeLatest = null };
        ForecastInput direct = new([Read(0, 0), one, end], [x, z], [], []);
        var exact = Snapshot(direct with { Calls = [x with { PairedReset = Reset }, z] }, 4);
        var witnessed = Snapshot(direct, 4);
        Require(exact.Capacity!.Models.All(m => m.RemainingTokens?.High > 0) &&
            CapacityJson(witnessed) == CapacityJson(exact) && x.PairedReset == other,
            "An observed reset in the same native pool discarded a valid charge span.");
        void NoScale(ForecastInput f, string message) =>
            Require(Snapshot(f, 4).Capacity!.Models.All(m => m.FullTokens is null && m.RemainingTokens is null), message);

        NoScale(direct with { Readings = [Read(0, 0), end] }, "Proximity alone trusted a different reset.");
        NoScale(direct with { Readings = [Read(0, 0), one with { Account = null, HasNativeAccountId = false }, end] },
            "An anonymous record witnessed a different reset.");
        NoScale(direct with { Readings = [Read(0, 0), one with { Window = "secondary", Minutes = 300 }, end] },
            "A different pool witnessed a reset.");
        NoScale(direct with { Calls = [x with { PairedReset = null }, z] }, "Missing reset was treated as rounding.");
        NoScale(direct with { Calls = [x with { Account = null }, z] }, "An unowned call acquired an account.");

        ForecastInput input = new([Read(0, 0), one, two, three, end], [x, y, z], [], []);
        var before = Snapshot(input, 3);
        Require(before.Ruler.PairedTokens == 1_000_000 && before.Capacity!.Models.All(m => m.FullTokens is null),
            "A poll became a terminal debit before a matching response arrived.");
        var combined = Snapshot(input, 4);
        var uninterrupted = Snapshot(input with { Readings = [Read(0, 0), one, three with { Used = 0 }, end] }, 4);
        Require(CapacityJson(combined) == CapacityJson(uninterrupted) &&
            combined.Capacity!.Models.Single(m => m.ModelId == Sol).ByPrice?.Input.FullTokens ==
                new CodexTokenRange(100_000_000, 300_000_000) &&
            combined.Ruler is { PairedPoints: 2, PairedTokens: 3_000_000, PairedUnits: 150 },
            "The intermediate poll split or duplicated a continuous, response-anchored charge.");
        NoScale(input with { Gaps = [At(3)] }, "A pending span crossed a source gap.");
        NoScale(input with { Calls = [x, y] }, "A later reading without a closing response was accepted.");
        NoScale(input with { Calls = [x, y, z with { Account = null }] }, "An unowned endpoint closed a pending span.");
        var bad = Call(5) with { Account = null, ChargeLatest = null, PairedReset = null };
        var later = Snapshot(input with { Readings = [.. input.Readings, Read(5, 3)], Calls = [x, y, z, bad] }, 5);
        var price = later.Capacity!.Models.Single(m => m.ModelId == Sol).ByPrice!.Input;
        Require(later.Window.RemainingPercent == 97 && later.Ruler.PairedTokens == 4_000_000 &&
            price.FullTokens == new CodexTokenRange(100_000_000, 300_000_000) &&
            price.RemainingTokens == new CodexTokenRange(96_000_000, 294_000_000),
            "A later unverified interval changed the prior scale, froze the official balance or erased ledger rows.");
    }

    private static void NativePollEvidence()
    {
        // Neutral reproduction of the S11 charge total, percentage and
        // unclosed suffix. No deployment data or synthetic service required.
        var native = new[] { Read(0, 0) with { Break = true }, Read(1, 88), Read(2, 88) };
        var billed = Call(1) with { ChargeLatest = null, Input = 59_883_314, Cached = 21_679_119,
            Output = 12, Tokens = 59_883_326 };
        var pending = Call(2) with { ChargeLatest = null, Input = 720_847, Cached = 31_956,
            Output = 17, Tokens = 720_864 };
        ForecastInput input = new(native, [billed, pending], [], []);
        static ForecastReading Poll(ForecastReading read) =>
            read with { Source = "codex_app_server", Account = null, HasNativeAccountId = false };
        var echo = native.Select(Poll).ToArray();
        var extra = Poll(Read(3, 88));
        var before = Snapshot(input, 3);
        Require(before.Ruler is { PairedPoints: 88, PairedUnits: 1964.4105475, OpenTailUnits: 34.52869 } &&
            before.Capacity!.Models[0].RemainingTokens == new CodexTokenRange(242792, 29353261) &&
            before.Capacity.Models[1].RemainingTokens == new CodexTokenRange(971169, 117413044),
            "The native meter did not reproduce the pricing and unclosed balance.");
        var trailing = extra with { Source = "codex_rollout", Session = "unverified-copy" };
        var repeated = Snapshot(input with { Readings = [.. native, trailing] }, 3);
        Require(CapacityJson(repeated) == CapacityJson(before) && repeated.Account == before.Account &&
                repeated.Window.ObservedAt == At(2) && repeated.Window.Freshness.AgeSeconds == 60 &&
                repeated.Window.Unsettled == before.Window.Unsettled &&
                repeated.Window.Freshness.Sources.Contains(new SourceAge("codex_rollout", At(3))) &&
                repeated.Diagnostics.SourceGaps.Any(x => x.Contains("账户未核实")),
            "An unassigned trailing rollout erased or refreshed a verified plateau.");
        foreach (var readings in new ForecastReading[][]
        {
            [.. native, extra], [.. echo, .. native, extra], [.. native, .. echo, extra]
        })
        {
            var result = Snapshot(input with { Readings = readings }, 3);
            Require(CapacityJson(result) == CapacityJson(before) && result.Account == before.Account &&
                result.Window.ObservedAt == At(2) &&
                result.Window.FetchedAt == At(2) && result.Window.Freshness.AgeSeconds == 60 &&
                result.Window.AccountKeySource == "codex_account_id" && result.Window.Unsettled == before.Window.Unsettled &&
                result.Window.Freshness.Sources.Contains(new SourceAge("codex_app_server", At(3))) &&
                result.Diagnostics.SourceGaps.Any(x => x.Contains("账户未核实")) &&
                result.CapacityEvidence?.Reading == before.CapacityEvidence?.Reading &&
                result.Pace.OfficialTrend24h.LastObservedAt == At(3) &&
                result.Evidence.Recent.Last == At(3) && result.Evidence.Intermittent.Last == At(3),
                "An anonymous poll erased, refreshed or impersonated the verified account reading.");
        }
        foreach (var poll in new[] { extra with { Used = 91 }, extra with { Reset = Reset.AddMinutes(1) },
            extra with { Plan = "plus" }, extra with { Break = true },
            trailing with { Used = 89 }, trailing with { Reset = Reset.AddSeconds(1) },
            trailing with { ConfirmedReset = true }, trailing with { ClockAmbiguous = true } })
        {
            var result = QuotaForecastV2Service.CalculateCapacity(input with { Readings = [.. native, poll] }, poll.At);
            Require(result.Window.AccountKeySource is null && result.Window.ObservedAt == poll.At &&
                result.Capacity!.Models.All(m => m.FullTokens is null && m.RemainingTokens is null),
                "A changed or unverified reading inherited another frame's account capacity.");
        }
        RepeatedReadingKeepsItsTime();
        var swapped = Snapshot(input with
        {
            Readings = [.. native, Read(3, 88) with { Account = "aaaabbbbcc" }]
        }, 3);
        Require(swapped.Window.AccountKey == "aaaabbbbcc" && swapped.Window.ObservedAt == At(3) &&
            swapped.Capacity!.Models.All(m => m.FullTokens is null && m.RemainingTokens is null),
            "Identical percentages hid an actual account switch.");
    }

    // A verified reading, and unassigned ones that repeat it. It becomes old before they do. Its time does not go forward and
    // back again, it is not called fresh because of them, and what is worked out from it is the same as without them.
    public static void RepeatedReadingKeepsItsTime()
    {
        var native = new[] { Read(0, 0) with { Break = true }, Read(1, 88), Read(2, 88) };
        var call = Call(1) with { ChargeLatest = null, Input = 59_883_314, Cached = 21_679_119, Output = 12, Tokens = 59_883_326 };
        var bad = new List<string>();
        foreach (var source in new[] { "codex_rollout", "codex_app_server" })
        {
            ForecastReading Repeat(int minute) => Read(minute, 88) with { Source = source, Account = null, HasNativeAccountId = false, Session = "copy" };
            foreach (var now in new[] { 13, 16, 18, 26, 28, 60 })
            {
                var shown = QuotaForecastV2Service.CalculateCapacity(new([.. native, Repeat(8), Repeat(12)], [call], [], []), At(now));
                var alone = QuotaForecastV2Service.CalculateCapacity(new(native, [call], [], []), At(now));
                if (shown.Window.ObservedAt != At(2) || shown.Window.AccountKeySource != "codex_account_id" || CapacityJson(shown) != CapacityJson(alone)
                    || shown.Capacity!.Models.All(m => m.RemainingTokens is null) != (now > 17) || (shown.Window.Freshness.State == "fresh") != (now <= 17))
                    bad.Add($"{source}, minute {now}: read at {shown.Window.ObservedAt - At(0)}, {shown.Window.Freshness.State}, account {shown.Window.AccountKeySource ?? "unknown"}, with Tokens: {shown.Capacity!.Models.Any(m => m.RemainingTokens is not null)}");
            }
        }
        Require(bad.Count == 0, string.Join(Environment.NewLine, bad));
    }

    private static async Task OrdinaryReaderAsync()
    {
        var folder = Directory.CreateTempSubdirectory("codex-capacity-v1-");
        var repo = new TelemetryRepository(Path.Combine(folder.FullName, "meter.db"));
        await repo.InitializeAsync();
        // An incompatible archive must not be opened, invalidated or replaced.
        await File.WriteAllTextAsync(repo.CalibrationFile, "synthetic legacy archive");
        var at = DateTimeOffset.UtcNow.AddDays(1);
        var source = Path.Combine(folder.FullName, "synthetic.jsonl");
        await repo.UpsertSessionAsync(new() { Provider = "codex", SessionId = "fixture", SourcePath = source,
            StartedAt = at, LastEventAt = at });
        await repo.RecordCodexServiceTiersAsync(source, 0, 1, [new("fixture", at, "standard", Sol)]);
        var end = at.AddMinutes(1);
        foreach (var t in new[] { at, end })
            await repo.InsertQuotaSampleAsync("reading-" + t.UtcTicks, "codex", "fixture", t,
                new("primary", t == at ? 0 : 20, 10080, at.AddDays(7), "pro", ProvenanceGrade.OfficialLive)
                { FetchedAt = t });
        TokenUsage usage = new(1_000_000, 0, 0, 0, 0, 1_000_000);
        await repo.InsertTokenSampleAsync(new("usage", "codex", "fixture", end, usage, usage,
            false, ProvenanceGrade.LocalExact)
        {
            LogicalEventKey = EventKeyFactory.CreateLogicalToken("codex", "fixture", 1),
            TokenOrdinal = 1, SemanticFingerprint = EventKeyFactory.CreateTokenSemanticFingerprint(end, usage, usage, null)
        });
        var report = await new QuotaForecastV2Service(repo).GetSnapshotAsync(end);
        Require(report is { Calibration: null, Capacity.Version: 1, Window.UsedPercent: 20,
                Diagnostics.ReadCalibrationMs: 0, Ruler.PairedTokens: 1_000_000 } &&
            report.Models.Single(m => m.ModelId == Sol).Recent.Tokens == 1_000_000 &&
            await File.ReadAllTextAsync(repo.CalibrationFile) == "synthetic legacy archive",
            "The normal reader opened a forecast archive or lost an official reading or booked occurrence.");
        var wire = JsonSerializer.SerializeToElement(report, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Require(wire.GetProperty("capacity").GetProperty("models").EnumerateArray().All(m =>
            m.GetProperty("fullTokens").ValueKind == JsonValueKind.Null &&
            m.GetProperty("remainingTokens").ValueKind == JsonValueKind.Null),
            "An anonymous count was taken for a settled allowance on the wire.");
        repo.ClearIdleConnectionPool();
    }
}
