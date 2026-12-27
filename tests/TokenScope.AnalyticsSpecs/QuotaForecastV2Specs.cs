using System.Globalization;
using System.Text.Json;
using TokenScope.Core.Accounting;
using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

internal static class QuotaForecastV2Specs
{
    private static readonly DateTimeOffset Start = new(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Reset = Start.AddDays(7);
    private const string Astra = "gpt-6.2-astra";
    private const string Sol = "gpt-6.2-sol";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static ForecastReading Read(int minute, int y, string source = "codex_rollout") =>
        new(Start.AddMinutes(minute), Start.AddMinutes(minute), Reset, y, source,
            Earliest: Start.AddMinutes(minute), Latest: Start.AddMinutes(minute));
    private static ForecastCall Call(int minute, long tokens = 1_000_000, string model = Astra,
        string tier = "standard") =>
        new(Start.AddMinutes(minute), model, tier, tokens, 0, 0, 0, tokens, ChargeLatest: Start.AddMinutes(minute));
    private static QuotaForecastV2 Run(ForecastInput data, int minute, string mode = "round", int jitter = 180) =>
        QuotaForecastV2Service.Calculate(data, Start.AddMinutes(minute), new(jitter, mode));

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
    private static void Near(double? actual, double expected)
    {
        Check(actual.HasValue && Math.Abs(actual.Value - expected) <= 1e-8 * Math.Max(1, Math.Abs(expected)),
            $"Expected {expected}, saw {actual}.");
    }

    public static Task LocalReserve()
    {
        const string owner = "abcdef0123";
        ForecastReading Point(int minute, int y) =>
            Read(minute, y) with { Account = owner, HasNativeAccountId = true, Earliest = null, Latest = null };
        ForecastCall Debit(int minute, long tokens) =>
            Call(minute, tokens) with { Account = owner, PairedReset = Reset, ChargeLatest = null };
        // 200 plan units/point. The first 88% report already includes its own call.
        // Two further calls use 300 units, but each repeats that same snapshot.
        var reads = Enumerable.Range(0, 9).Select(i => Point(i, 80 + i)).ToArray();
        var prefix = Enumerable.Range(1, 8).Select(i => Debit(i, 1_000_000)).ToArray();
        var calls = prefix.Append(Debit(9, 500_000)).ToArray();
        ForecastInput before = new([.. reads, Point(9, 88)], calls, [], []);
        ForecastInput after = before with
        {
            Readings = [.. before.Readings, Point(10, 88)],
            Calls = [.. calls, Debit(10, 1_000_000)]
        };
        var first = Run(before, 9);
        var second = Run(after, 10);
        Near(((Estimate)first.Models.Single().RemainingTokens).Value, 12_000_000);
        Near(((Estimate)second.Models.Single().RemainingTokens).Value, 10_500_000);
        Near(QuotaCompatibility.ModelForecast(second).Models.Single().RemainingTokens, 10_500_000);
        Near(second.Window.UsedPercent, 88);
        Near(second.Window.RemainingPercent, 12);
        Check(first.Window.RemainingPoints == second.Window.RemainingPoints &&
              first.Ruler.PairedTokens == second.Ruler.PairedTokens &&
              first.Ruler.UnitsPerPoint == second.Ruler.UnitsPerPoint,
              "A planning reserve changed observed facts or the fitted scale.");
        Near(second.Ruler.OpenTailUnits, 300);
        var plan = second.Window.LocalReserve!;
        Near(plan.Points.Value, 1.5);
        Near(plan.RemainingPoints.Value, 10.5);
        Near(plan.RemainingPoints.High, 12.5);
        Near(((Estimate)plan.Hours60m).Value, 10.5 / 9.5);
        Near(((Estimate)plan.Hours24h).Value, 24 * 10.5 / 9.5);
        Near(((Estimate)second.Models.Single().Scenarios.Single(s => s.Id == "reported_balance").RemainingTokens).Value, 12_000_000);
        var polled = Run(after with { Readings = [.. after.Readings, Point(11, 88) with { Source = "codex_app_server", Account = null, HasNativeAccountId = false }] }, 11);
        Near(((Estimate)polled.Models.Single().RemainingTokens).Value, 10_500_000);
        Check(polled.Window.AccountKeySource is null && polled.Window.LocalReserve == plan,
            "An anonymous repeat must not certify identity or change the local plan.");
        var caught = Run(after with { Readings = [.. after.Readings, Point(11, 90)] }, 11);
        Near(caught.Ruler.OpenTailUnits, 0);
        Near(((Estimate)caught.Models.Single().RemainingTokens).Value,
            10 * ((Estimate)caught.Models.Single().TokensPerPoint).Value);
        Check(caught.Window.LocalReserve is null && first.Window.LocalReserve is null,
            "An already absorbed tail or normal rounding cell must not be reserved.");
        foreach (var call in new[] {
            Debit(10, 1_000_000) with { Account = null },
            Debit(10, 1_000_000) with { PairedReset = Reset.AddDays(7) },
            Debit(10, 1_000_000) with { ChargeLatest = Start.AddMinutes(11) },
            Debit(10, 1_000_000) with { Model = "unpriced" },
            Debit(10, 1_000_000) with { Tier = "unknown" },
            Debit(10, 1_000_000) with { AvailableAt = Start.AddMinutes(11) }
        })
            Check(Run(after with { Calls = [.. calls, call] }, 10).Window.LocalReserve is null,
                "Unverified tail amount contributed to the reserve.");
        Check(Run(after with { Gaps = [Start.AddMinutes(9)] }, 10).Window.LocalReserve is null &&
            Run(after with { Readings = after.Readings.Select(r => r with { HasNativeAccountId = false }).ToArray() }, 10).Window.LocalReserve is null &&
            Run(after, 10 + 1440).Window.LocalReserve is null &&
            Run(after with { Readings = [.. after.Readings, Point(11, 100)] }, 11).Window.LocalReserve is null,
            "Invalid reserve with a source gap, expired reading or exhausted plan.");
        var large = Run(after with { Calls = [.. calls, Debit(10, 15_000_000)] }, 10);
        Check(large.Window.Phase == "active" && large.Window.LocalReserve?.RemainingPoints is { Value: 0, High: > 0 } &&
            large.Models.Single().RemainingTokens is Estimate { Value: 0, High: > 0 },
            "Zero conditional availability is not reported exhaustion.");
        var floor = Run(after, 10, "floor").Window.LocalReserve!;
        Near(floor.RemainingPoints.High, 12);
        Near(floor.RemainingPoints.Low, 11 - floor.Points.High!.Value);
        var alternate = Run(after with
        {
            Calls = [.. calls, Debit(10, 4_000_000) with { Model = "gpt-6.3-astra" }]
        }, 10);
        var branches = alternate.Models.Single(m => m.ModelId == "gpt-6.3-astra").Scenarios;
        var alt = branches.Single(x => x.Id == "included_3x");
        var reserve = alternate.Window.LocalReserve!;
        Near(reserve.TripleRemainingPoints!.Value, 12 - (.5 + (reserve.Points.Value - .5) / 3));
        Near(((Estimate)alt.RemainingTokens).Value,
            ((Estimate)alt.TokensPerPoint).Value * reserve.TripleRemainingPoints.Value);
        return Task.CompletedTask;
    }

    public static Task Integral()
    {
        ForecastInput data = new(
            [Read(0, 12), Read(4, 15), Read(1, 13, "codex_app_server"), Read(2, 12), Read(3, 13), Read(5, 15)],
            [Call(0), Call(1), Call(2), Call(4, 2_000_000), Call(5), Call(7)], [], []);
        var s = Run(data, 5);
        Near(s.Ruler.PairedPoints, 3);
        Near(s.Ruler.PairedUnits, 800);
        Near(((Estimate)s.Ruler.UnitsPerPoint).Value, 800d / 3);
        Check(s.Ruler.PairedTokens == 4_000_000 &&
            s.Ruler.PairedTokensByModel.Single() == new PairedTokens(Astra, "standard", 4_000_000),
            "The paired raw total must exclude both the first offset and unclosed tail.");
        Near(s.Ruler.OpeningOffsetUnits, 200);
        Near(s.Ruler.OpenTailUnits, 200);
        Near(s.Diagnostics.ResponsesInWindow, 5);
        Near(((Estimate)s.Window.RemainingPoints).Low, 84.5);
        Near(((Estimate)s.Window.RemainingPoints).High, 85.5);
        var f = Run(data, 5, "floor");
        Near(((Estimate)f.Window.RemainingPoints).Low, 84);
        Near(((Estimate)f.Window.RemainingPoints).High, 85);
        Near(((Estimate)f.Ruler.UnitsPerPoint).Value, 800d / 3);
        var one = Run(data, 1);
        Near(one.Ruler.PairedPoints, 1);
        Near(((Estimate)one.Models.Single().TokensPerPoint).Value, 1_000_000);
        Check(one.Window.Freshness.Sources.Count == 2, "Both meters must be used.");
        Check(((Estimate)one.Ruler.UnitsPerPoint) is { Low: 100, High: null, OneSided: "lower" },
            "A one-point observation cannot imply a finite upper bound.");
        return Task.CompletedTask;
    }

    public static Task LegacyDuplicates()
    {
        var a = Read(1, 1) with { Session = "owner", Account = "A" };
        var duplicate = a with { At = a.At.AddTicks(1), Break = true };
        var app = a with { Source = "codex_app_server" };
        var anonymous = a with { Session = null };
        List<ForecastReading> rows = [a, duplicate, a with { Used = 2 }, a with { Account = "B" },
            a with { Session = "other" }, a with { Window = "secondary" }, a with { Plan = "plus" },
            a with { Minutes = 300 }, a with { Reset = Reset.AddSeconds(1) },
            a with { At = a.At.AddMilliseconds(1) }, app, app, anonymous, anonymous];
        TelemetryRepository.DeduplicateLegacyRollout(rows);
        Check(rows.Count == 13 && rows[0].Break && rows[0].At == a.At &&
            rows.Count(x => x == app) == 2 && rows.Count(x => x == anonymous) == 2,
            "A legacy copy changed another source or dropped a break.");
        var meter = Enumerable.Range(0, 41).Select(i => Read(i, i) with { Session = "a" }).ToArray();
        var calls = Enumerable.Range(1, 40).Select(i => Call(i)).ToArray();
        var unique = Run(new(meter, calls, [], []), 40);
        var doubled = Run(new(meter.SelectMany(r => new[] { r, r }).ToArray(), calls, [], []), 40);
        Check(unique.Ruler.UnitsPerPoint == doubled.Ruler.UnitsPerPoint &&
            unique.Ruler.PairedTokens == doubled.Ruler.PairedTokens && unique.Validation == doubled.Validation,
            "Repeated plateaus created quota consumption or altered a forward origin.");
        return Task.CompletedTask;
    }

    public static Task Exclusions()
    {
        var s = Run(new([Read(0, 0), Read(1, 1), Read(10, 5), Read(11, 6), Read(12, 7), Read(13, 8)],
            [Call(1, 100), Call(11, 200, Sol, "unknown"), Call(12, 300, "gpt-unlisted"), Call(13)],
            [Start.AddMinutes(13)], []), 13);
        Near(s.Ruler.ExternalPoints, 4);
        Near(s.Ruler.PairedPoints, 1);
        Near(s.Ruler.PairedUnits, .02);
        Check(s.Ruler.PairedTokens == 100 && s.Ruler.PairedTokensByModel.Single().Tokens == 100,
            "Contaminated calls entered the paired count.");
        Near(s.Diagnostics.UnknownTierTokens, 200);
        Near(s.Diagnostics.UnpricedTokens, 300);
        Check(s.Ruler.ExcludedSpans.Select(e => e.Reason).SequenceEqual(
            ["no_local_usage", "unknown_tier", "unpriced_model", "source_gap"]), "Wrong gap breakdown.");
        var unknown = s.Models.Single(x => x.ModelId == "gpt-unlisted");
        Check(unknown.Price.Source == "unpriced" && unknown.UnitsPerMillionTokens is Unavailable,
            "Missing price guessed.");
        Check(unknown.TokensPerPoint is Unavailable { ReasonCode: "unpriced" } && unknown.Recent.Tokens == 300,
            "An unpriced call must retain its count without fabricating a cost.");
        var mixed = Run(new([Read(0, 0), Read(2, 1)], [Call(1, 10, "gpt-?"), Call(2)], [], []), 2);
        Check(mixed.Models.Count == 2 && mixed.Models.Single(x => x.ModelId == "gpt-?").TokensPerPoint
            is Unavailable, "A mixed span is not an independent price.");
        return Task.CompletedTask;
    }

    public static async Task AccountKeySource()
    {
        const string a = "123456789a", b = "123456789b";
        var email = Read(0, 17) with { Account = a };
        var old = Run(new([email], [], [], []), 1);
        Check(old.Window.AccountKey == a && old.Window.AccountKeySource is null &&
            old.Windows.Single().AccountKeySource is null, "A same-shaped email hash acquired native provenance.");

        var root = Directory.CreateTempSubdirectory("quota-identity-");
        var repository = new TelemetryRepository(Path.Combine(root.FullName, "usage.db"));
        try
        {
            await repository.InitializeAsync();
            var now = Start;
            foreach (var hash in new[] { a, b })
            {
                now = now.AddMinutes(1);
                var row = new CodexRateLimitObservation
                {
                    SourceEventKey = new string(hash == a ? '1' : 'B', 32), EquivalenceKey = new string('E', 32),
                    Source = CodexRateLimitObservationSources.CodexAppServer, LimitId = "codex", PlanType = "pro",
                    ObservedAt = now, ObservedAtRaw = now.UtcDateTime.ToString("O"), IngestedAt = now,
                    PrimaryUsedPercent = 17, PrimaryWindowMinutes = 10080, PrimaryResetsAtUnix = Reset.ToUnixTimeSeconds(),
                    SecondaryUsedPercent = 17, SecondaryWindowMinutes = 300, SecondaryResetsAtUnix = Start.AddHours(5).ToUnixTimeSeconds(),
                    CreditsBalanceText = "0", CreditsHasCredits = false, CreditsUnlimited = false
                };
                // One duplicate straddles the two source-key ranges. Its
                // primary/secondary balances must follow the same winner.
                CodexRateLimitObservation[] observations = hash == a
                    ? [row with { SourceEventKey = new string('F', 32) }, row] : [row];
                await repository.InsertCodexRateLimitObservationsAsync(observations);
                await repository.InsertCodexRateLimitAccountLinksAsync(observations.Select(x =>
                    CodexRateLimitObservationExtractor.CreateAccountLink("observation", x.SourceEventKey, null,
                        hash, CodexRateLimitAccountEvidence.AppServerAccountHash, null, now, now)).ToArray());
                var input = await repository.ReadQuotaForecastAsync(now, default);
                Check(input.Readings.Count == (hash == a ? 2 : 4) && input.Balances.Count == input.Readings.Count,
                    "An equivalent observation was counted twice or two different accounts collapsed.");
                var s = QuotaForecastV2Service.Calculate(input, now);
                Check(s.Window.AccountKey == hash && s.Window.AccountKeySource == "codex_account_id" &&
                    s.Windows.Count == 2 && s.Windows.All(w => w.AccountKey == hash &&
                        w.AccountKeySource == "codex_account_id" && w.UsedPercent == 17),
                    "Identical quota values masked a native identity change.");
                if (hash != a) continue;
                var later = Read(2, 17);
                var anonymous = Run(input with { Readings = [.. input.Readings, later] }, 2);
                Check(anonymous.Windows.Single(w => w.WindowName == "primary").AccountKeySource is null,
                    "An anonymous update inherited native identity.");
                var missing = Run(input with { Unanchored = later }, 2);
                Check(missing.Window.Phase == "no_window" && missing.Window.AccountKeySource is null,
                    "An unanchored update retained the previous identity.");
            }

            // A canonical key must not absorb a literal which only differs in
            // case. The earlier arrival wins across the two source-key ranges
            // and retains both of its balances at the original output slot.
            var more = new[] { ('2', 'A', "1.20", 3), ('C', 'a', "1.200", 2), ('D', 'A', "1.2", 1) }
                .Select(x => new CodexRateLimitObservation
                {
                    SourceEventKey = new string(x.Item1, 32), EquivalenceKey = new string(x.Item2, 32),
                    Source = CodexRateLimitObservationSources.CodexAppServer, LimitId = "codex", PlanType = "pro",
                    ObservedAt = now.AddSeconds(x.Item4), ObservedAtRaw = now.AddSeconds(x.Item4).UtcDateTime.ToString("O"),
                    IngestedAt = now.AddSeconds(x.Item4),
                    PrimaryUsedPercent = 21, PrimaryWindowMinutes = 10080, PrimaryResetsAtUnix = Reset.ToUnixTimeSeconds(),
                    SecondaryUsedPercent = 21, SecondaryWindowMinutes = 300, SecondaryResetsAtUnix = Start.AddHours(5).ToUnixTimeSeconds(),
                    CreditsBalanceText = x.Item3, CreditsHasCredits = true, CreditsUnlimited = false
                }).ToArray();
            await repository.InsertCodexRateLimitObservationsAsync(more);
            await repository.InsertCodexRateLimitAccountLinksAsync(more.Select(x =>
                CodexRateLimitObservationExtractor.CreateAccountLink("observation", x.SourceEventKey, null, a,
                    CodexRateLimitAccountEvidence.AppServerAccountHash, null, now, now)).ToArray());
            var laterInput = await repository.ReadQuotaForecastAsync(now.AddMinutes(1), default);
            Check(laterInput.Readings.Count == 8 && laterInput.Balances.Where(x => x.Used == 21)
                    .Select(x => x.Balance).SequenceEqual(["1.2", "1.2", "1.200", "1.200"]),
                "The cross-range winner, literal key case or exact balance text changed.");
        }
        finally
        {
            repository.ClearIdleConnectionPool();
            root.Delete(recursive: true);
        }
    }

    public static Task Windows()
    {
        var prior = Read(-1, 1) with { Reset = Start };
        // Original counterexample: the inherited singleton bracket is
        // later than the event. The invalid clock cannot move that event.
        ForecastInput input = new([prior with { At = Start.AddMinutes(-2), Used = 0 }, prior, Read(0, 0)],
            [Call(-1), Call(0, model: Sol)], [], []);
        var next = Run(input, 1);
        Check(next.Ruler.Basis == "previous_window" &&
            next.Ruler.PairedTokensByModel.Single() == new PairedTokens(Astra, "standard", 1_000_000),
            "The carried scale and its paired evidence must come from the same previous window.");
        Near(((Estimate)next.Models.Single(m => m.ModelId == Sol).TokensPerPoint).Value, 4e6);
        var opening = Read(-2, 0) with { Reset = Start, Fetched = prior.Fetched };
        var consistent = Run(input with { Readings = [opening, prior, Read(0, 0)] }, 1);
        Check(consistent.Ruler.Basis == next.Ruler.Basis &&
            consistent.Ruler.PairedTokensByModel.SequenceEqual(next.Ruler.PairedTokensByModel),
            "A valid earlier bracket and an ambiguous one must both preserve prior usage.");
        var other = Run(input with { Readings = [.. input.Readings, Read(1, 0) with { Plan = "plus" }] }, 1);
        Check(other.Ruler.Basis == "rate_card_only", "Plan changed.");
        var multi = Run(new([Read(0, 0) with { Account = "A" }, Read(1, 1) with { Account = "A" },
            Read(2, 8) with { Account = "B" }, Read(3, 9) with { Account = "B" }],
            [Call(1, 100) with { Account = "A" }, Call(3, 50) with { Account = "B" }, Call(1)], [], []), 3);
        Near(multi.Ruler.PairedUnits, .01);
        Near(multi.Diagnostics.ResponsesInWindow, 1);
        var conflict = Run(new([Read(0, 0) with { Account = "A" }, Read(1, 1) with { Account = "B" },
            Read(3, 3) with { Account = "B" }], [Call(2)], [], []), 3);
        Near(conflict.Ruler.ExternalPoints, 0);
        Check(conflict.Ruler.ExcludedSpans.Single().Reason == "source_gap", "Ambiguous activity attributed.");
        var fractional = Run(new([Read(0, 1), Read(1, 1) with { Used = 1.25 }, Read(2, 2)],
            [Call(1), Call(2)], [], []), 2);
        Near(fractional.Ruler.PairedPoints, 1);
        Near(fractional.Ruler.PairedUnits, 400);
        ForecastInput jitter = new([Read(0, 0), Read(1, 1) with { Reset = Reset.AddSeconds(60) }],
            [Call(1)], [], []);
        Check(Run(jitter, 1).Diagnostics.RawResetSeconds.Count == 2 &&
            Run(jitter, 1, jitter: 30).RulerHistory.Count == 2, "Reset clustering lost evidence.");
        var boundaries = QuotaRuler.Split([
            Read(3, 3) with { Reset = Reset.AddSeconds(181) },
            Read(1, 1) with { Reset = Reset.AddSeconds(180) },
            Read(0, 0),
            Read(2, 2) with { Reset = Reset.AddSeconds(180) }
        ], TimeSpan.FromSeconds(180));
        Check(boundaries.Count == 2 && boundaries[0].Readings.Length == 3
            && boundaries[0].Reset == Reset.AddSeconds(180) && boundaries[1].Readings.Length == 1,
            "The reset at the tolerance edge must stay; one second beyond must not chain to it.");
        var partial = Run(jitter with { Readings = [Read(0, 0), Read(1, 1) with
            { Reset = Reset.AddSeconds(60), Plan = "unknown" }] }, 1);
        Check(partial.RulerHistory.Count == 1 && partial.Ruler.PairedPoints == 1 &&
            partial.Ruler.Change.Level == "L0", "Missing plan metadata caused a false regime transition.");
        var polls = new[] {40,34,41,30,31,31}.Select((y, i) => Read(i, y, "codex_app_server")).ToArray();
        var rebased = Run(new(polls, [Call(2), Call(4, 2_000_000)], [], []), 5);
        Check(rebased.RulerHistory.Count == 2, "Transient lower sample must not start a new ruler.");
        Near(((Estimate)rebased.Ruler.UnitsPerPoint).Value, 400);
        return Task.CompletedTask;
    }

    public static Task Change()
    {
        int detected = 0, retracted = 0;
        foreach (var ratio in new[] { .5, .7, 1.3, 2d })
        {
            var history = Enumerable.Range(0, 41).Select(i => Read(i - 1440, i) with { Reset = Start });
            var meter = history.Concat(Enumerable.Range(0, 41).Select(i => Read(i, i))).ToArray();
            var old = Enumerable.Range(1, 40).Select(i => Call(i - 1440));
            var stream = Enumerable.Range(1, 40).Select(i => Call(i, (long)((i <= 20 ? 1 : ratio) * 1_000_000)));
            ForecastInput actual = new(meter, old.Concat(stream).ToArray(), [], []);
            Check(Run(actual, 29).Ruler.ChangeCandidate is null, "Detected before two complete blocks.");
            var flagged = Run(actual, 30);
            var rapid = ratio is .5 or 2;
            Check(flagged.Ruler.Change.State == (rapid ? "confirmed" : "candidate"), "Wrong confirmation channel.");
            Near(((Estimate)flagged.Ruler.Change.To!).Value, 200 * ratio);
            var confirmed = Run(actual, rapid ? 30 : 35);
            Check(confirmed.Ruler.Change.State == "confirmed", "Did not confirm at the specified block.");
            detected++;
            var returned = actual with { Calls = actual.Calls.Select(c =>
                c.At > Start.AddMinutes(rapid ? 30 : 35) ? c with { Input = 1_000_000, Tokens = 1_000_000 } : c).ToArray() };
            var undone = Run(returned, 40);
            Check(undone.Ruler.Change.State == "revoked" && undone.Reversals.Count == 1, "Switch not reversible.");
            retracted++;
            Near(flagged.Diagnostics.ChangeP05, 1);
            Near(flagged.Diagnostics.ChangeP95, 1);
            var complete = Run(actual, 40);
            Near(((Estimate)complete.Ruler.UnitsPerPoint).Value, 200 * ratio);
            Check(complete.Models.Single().Scenarios.Any(x => x.Id == "unchanged"), "Lost the counterfactual.");
            Near(complete.Diagnostics.RangeLow, 1);
            Near(complete.Diagnostics.RangeHigh, 1);
            Check(complete.Validation.Next10.N == 30 && complete.Validation.Next10.Source == "previous_regime",
                "Current window must stay held out.");
            // Perturb one historical block, not enough to force a
            // historical regime break and intentionally reset training.
            var changed = actual with { Calls = actual.Calls.Select(c =>
                c.At > Start.AddMinutes(-1405) && c.At < Start
                ? c with { Input = c.Input / 2, Tokens = c.Tokens / 2 } : c).ToArray() };
            var retrained = Run(changed, 40);
            Check(retrained.Diagnostics.RangeLow < 1 && retrained.Diagnostics.ChangeP05 < 1,
                $"Bounds must respond to historical data: {retrained.Diagnostics.RangeLow}, {retrained.Diagnostics.ChangeP05}, n={retrained.Validation.Next10.N}.");
        }
        // First shift holds. Only the second confirmation is retracted by the next block.
        var cycle = QuotaRuler.Split(Enumerable.Range(0, 71).Select(i => Read(i, i)), TimeSpan.Zero);
        var steps = Enumerable.Range(1, 70).Select(i => Call(i, i switch
        {
            <= 20 => 1_000_000,
            > 55 and <= 65 => 4_000_000,
            _ => 2_000_000
        })).ToArray();
        QuotaForecastV2Service.PriceWindows(cycle, steps, "round", TimeSpan.Zero, []);
        var decisions = new QuotaChanges(cycle.Single(), new(1, 1), "round", null);
        Check(decisions.Reversals().Single().ConfirmedAt == Start.AddMinutes(65) &&
            QuotaBacktest.RegimeSwitches(decisions).Single().Change.At == Start.AddMinutes(30),
            "Revoking one confirmation cancelled an independent switch in the same window.");
        Console.WriteLine($"Clean shifts detected={detected}/4; injected reversals retracted={retracted}/4.");
        return Task.CompletedTask;
    }

    public static async Task HardChanges()
    {
        var readings = Enumerable.Range(0, 21).Select(i => Read(i, i) with { Session = "first" }).ToArray();
        var calls = Enumerable.Range(1, 20).Select(i => Call(i)).ToArray();
        var drop = Read(21, 10) with { Session = "first" };
        var second = drop with { At = Start.AddSeconds(21 * 60 + 59) };
        var sustained = Read(22, 10) with { Session = "first" };
        var rebased = new ForecastInput([.. readings, drop, second, sustained], calls, [], []);
        var hard = Run(rebased, 22);
        Check(hard.Ruler.Change is { State: "confirmed", Basis: "H2" }, "Missed a persistent same-session drop.");
        Near(((Estimate)hard.Ruler.UnitsPerPoint).Value, 400);
        var stale = rebased with { Readings = [.. readings, drop with { Session = "other" },
            second with { Session = "other" }, sustained with { Session = "other" }] };
        Check(Run(stale, 22).Ruler.Change.State == "none", "Another session impersonated a true drop.");
        var early = Run(rebased with { Readings = [.. readings, drop, second] }, 22);
        Check(early.Ruler.Change.State == "none", "The trigger source had not held for a minute.");
        var distinct = second with { Fetched = second.At, Earliest = second.At, Latest = second.At };
        Check(Run(rebased with { Readings = [.. readings, drop, distinct] }, 22).Ruler.Change.State == "none",
            "Even a distinct second reading at 59 seconds is too early.");
        var plan = Run(new([.. readings, Read(21, 10) with { Plan = "plus" }], calls, [], []), 21);
        Check(plan.Ruler.Change.Basis == "H1", "A plan transition did not rebase.");
        Near(((Estimate)plan.Ruler.UnitsPerPoint).Value, 400);
        var limit = Run(new([.. readings, Read(21, 10) with { Limit = "replacement", Session = "first" }],
            calls, [], []), 21);
        Check(limit.Ruler.Change.Basis == "H1" && limit.Windows.Count == 1, "Limit identity did not change.");
        Near(((Estimate)limit.Ruler.UnitsPerPoint).Value, 400);
        var retract = Run(rebased with { Readings = [.. rebased.Readings, Read(23, 20) with { Session = "first" }],
            Calls = [.. calls, Call(23)] }, 23);
        Check(retract.Reversals.Count == 1 && retract.Ruler.Change.State == "revoked",
            "A conflicting rapid recovery must cancel the change.");
        Near(((Estimate)retract.Ruler.UnitsPerPoint).Value, 200);
        var folder = Directory.CreateTempSubdirectory("quota-events");
        try
        {
            var repository = new TelemetryRepository(Path.Combine(folder.FullName, "unused.db"));
            await repository.RecordForecastReversalsAsync(retract.Reversals, default);
            await repository.RecordForecastReversalsAsync(retract.Reversals, default);
            using var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(folder.FullName, "quota-forecast-events.db"),
                Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadWrite, Pooling = false
            }.ToString());
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM quota_forecast_change_events WHERE observed_at>confirmed_at AND predicted_low>observed_high";
            Check((long)cmd.ExecuteScalar()! == 1, "Duplicate or incomplete reversal evidence.");
            // A8-APPEND-ONLY-NEGATIVE-TEST: table=quota_forecast_change_events; writable temp_db=true
            QuotaCalibrationSpecs.AssertAppendOnly(cmd,
                "SELECT * FROM quota_forecast_change_events ORDER BY window_key,observed_at,rule,outcome",
                ("quota_forecast_change_events", "DELETE FROM quota_forecast_change_events"),
                ("quota_forecast_change_events", "UPDATE quota_forecast_change_events SET point=-1"));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
        // Three calls since the previous crossing, but only the final
        // call follows the latest plateau observation.
        var afterPause = new ForecastInput([.. readings, Read(21, 20), Read(22, 20), Read(31, 40)],
            [.. calls, Call(21, 50000), Call(22, 50000), Call(31, 100000)], [], []);
        Check(Run(afterPause, 31).Ruler.Change.State == "undetermined",
            "The preceding plateau calls masked a large unexplained jump.");
        var fractional = Run(afterPause with { Readings = [.. readings, Read(21, 20),
            Read(22, 20), Read(31, 22)] }, 31);
        Check(fractional.Ruler.Change.State == "none" && fractional.Ruler.BasisText.Contains("未满一整点"),
            "A sub-point residual must be visible, but must not switch the ruler.");
        var leap = new ForecastInput([.. readings, Read(21, 40)], calls, [], []);
        var undecided = Run(leap, 21);
        Check(undecided.Ruler.Change.State == "undetermined" &&
            undecided.Models.Single().Scenarios.Count(x => x.Id is "external" or "capacity_drop") == 2,
            "Unresolved external use and capacity drop must be shown separately.");
        var lower = leap with { Readings = [.. leap.Readings, Read(22, 41), Read(23, 42), Read(24, 43)],
            Calls = [.. calls, Call(22, 500000), Call(23, 500000), Call(24, 500000)] };
        Check(Run(lower, 24).Ruler.Change is { Basis: "H3", State: "confirmed" }, "H3 failed to resolve.");
        Near(((Estimate)Run(lower, 24).Ruler.UnitsPerPoint).Value, 100);
        var uncheckedClock = lower with { Calls = lower.Calls.Select(c => c with { ChargeLatest = null }).ToArray() };
        Check(Run(uncheckedClock, 24).Ruler.Change.State == "undetermined",
            "An unverified settlement clock certified a change.");
        var capped = lower with
        {
            Readings = lower.Readings.Select(r => r.Used < 40 ? r : r with { Used = r.Used + 57 }).ToArray()
        };
        Check(Run(capped, 24).Ruler.Change.State != "confirmed",
            "The first clipped 100 percent reading caused a false scale change.");
        var extra = Run(rebased with { Calls = [.. calls, Call(21)] }, 22);
        Check(extra.Ruler.Change.To is Estimate { Value: > 418 and < 422 },
            "A known settled response between the two H2 readings was dropped.");
    }

    public static Task Intervals()
    {
        var bands = PredictionBand.Fit(Enumerable.Range(1, 19).Select(i => i / 10d));
        Check(bands.Count == 19 && bands.Rank == 2 && bands.Ratio is { Low: .2, High: 1.8 },
            "Incorrect one-based order statistics.");
        Near(bands.Describe(new(0, 0)).ExpectedCoverage, .8);
        Check(bands.Apply(new(3, 1, null)).High is null, "Empirical data closed an open physical bound.");
        var old = Enumerable.Range(0, 10).ToArray();
        var meters = old.Append(10).SelectMany(n => Enumerable.Range(0, 41)
            .Select(i => Read(7 * n * 1440 + i, i) with { Reset = Reset.AddDays(n * 7) })).ToArray();
        var calls = old.Append(10).SelectMany(n => Enumerable.Range(1, 40)
            .Select(i => Call(7 * n * 1440 + i, i > 30 && n == 10 ? 2_000_000 : 1_000_000))).ToArray();
        var windows = QuotaRuler.Split(meters, TimeSpan.FromSeconds(180));
        QuotaForecastV2Service.PriceWindows(windows, calls, "round", TimeSpan.FromSeconds(180), []);
        var now = new QuotaBacktest(windows);
        var prefix = new QuotaBacktest(windows.SkipLast(1).ToArray());
        Check(prefix.Origins.All(o => now.Origins.Contains(o)),
            "Appending a future window changed an earlier origin.");
        Check(now.Next.Count == 30 && now.Remaining.Count == 30, "Historical calibration clipped to a fixed horizon.");
        var first = now.Origins.First(x => x.At >= Start.AddDays(70));
        Check(first.TrainingCount == 30 && first.Shown.High > first.Shown.Value &&
            first.Shown.Low < first.Shown.Value, "Current window trained itself or omitted endpoint uncertainty.");
        Check(now.Validation.Next10.Tests == 33 && now.Validation.ToWindowEnd.Tests == 30,
            "Coverage must count each actual origin, not in-sample fitted bands.");
        var unchanged = now.Tracks.SkipLast(1).Count(t => t.Decisions.Events.Any(e => e.Change.State == "confirmed"));
        Check(unchanged == 0, "Stationary stream produced a false confirmation.");
        Console.WriteLine("Constant controls: false confirmations 0/10; all-window order statistics and held-out coverage checked.");
        return Task.CompletedTask;
    }

    public static Task CompatibilityPace()
    {
        // A genuine 24h trend with a 12h rise, but only one observation
        // and no calls in the last hour. No time scale may fill another.
        var target = Start.AddDays(6);
        ForecastReading R(int minute, int y) => Read(minute, y) with { Reset = target };
        var timeline = new[] { R(-1380, 10), R(-660, 14), R(-120, 16) };
        var usage = new[] { Call(-120), Call(-100, 4_000_000) };
        var s = Run(new([.. timeline, R(0, 30)], usage, [], []), 0);
        var q = QuotaCompatibility.Runway(s);
        var recent = q.Modes.Single(m => m.Mode == "recent");
        var intermittent = q.Modes.Single(m => m.Mode == "intermittent");
        Check(recent is { State: "unavailable", Reason: "no_closed_span", SampleCount: 1,
            BurnPercentPerHour: null, EstimatedMinutesRemaining: null, HorizonMinutes: 60,
            SourceMetric: "officialTrend60m" }, "A longer trend leaked into the recent mode.");
        Check(intermittent is { SampleCount: 3, CoverageMinutes: 660, ActiveIntervalCount: 2,
            HorizonMinutes: 720, SourceMetric: "officialTrend12h" }, "Wrong observation count or 12h endpoint.");
        Near(intermittent.BurnPercentPerHour, 16d / 11);
        // A-41/A-42 retired personal ETAs: the measured slope stays, but no
        // duration, deadline or reset order is derived from it at any scale.
        Check(intermittent is { State: "observed", Reason: null, EstimatedMinutesRemaining: null,
                EstimatedExhaustedAt: null, LastsUntilReset: null } &&
            q.Modes.All(m => m.EstimatedMinutesRemaining is null && m.EstimatedExhaustedAt is null &&
                m.LastsUntilReset is null) &&
            q is { State: "observed", Reason: null, EstimatedMinutesRemaining: null, EstimatedExhaustedAt: null,
                LastsUntilReset: null },
            "A measured quota slope was converted into a personal exhaustion time.");
        Near(q.BurnPercentPerHour, 20d / 23);
        // The adapter names the official 24h slope it reports. The offline
        // engine's own wall-pace scenarios stay independent of that label.
        Check(q.Pace == s.Pace && q.SourceMetric == "officialTrend24h" &&
            q.Pace!.Wall60m.HoursToExhaustion is Unavailable { ReasonCode: "idle" } &&
            q.Pace.Wall24h.HoursToExhaustion is Estimate, "The independent 24h scenario was lost or relabeled.");
        Near(q.Pace!.OfficialTrend24h.PointsPerHour, 20d / 23);
        var trend = q.Pace.OfficialTrend24h;
        Near(trend.CoverageHours, 23);
        Check(trend.FirstObservedAt == timeline[0].At && trend.LastObservedAt == Start,
            "The official trend must expose its own measured endpoints, not a fixed horizon.");
        var single = Run(new([R(-51, 9)], [], [], []), 0).Pace.OfficialTrend24h;
        Check(single.FirstObservedAt == Start.AddMinutes(-51) && single.LastObservedAt == single.FirstObservedAt &&
            single.CoverageHours is null && single.PointsPerHour is null, "One observation is not a span.");
        var hourly = s.Models.Single().Recent;
        Near(hourly.Wall60m.TokensPerHour, 0);
        Near(hourly.Wall24h.TokensPerHour, 5_000_000d / 24);
        Check(hourly.Wall60m.EstimatedPointsPerHour is Unavailable { ReasonCode: "idle" },
            "An idle model cannot borrow the day's pace.");
        Near(q.Pace.Wall24h.TokensPerHour, 5_000_000d / 24);
        var flat = QuotaCompatibility.Runway(Run(new([.. timeline, R(-55, 30), R(0, 30)], usage, [], []), 0));
        Check(flat.Modes.Single(m => m.Mode == "recent") is { State: "stable", BurnPercentPerHour: 0,
            SampleCount: 2, CoverageMinutes: 55, EstimatedMinutesRemaining: null },
            "A 24h rise overrode a flat current hour.");
        var observed = QuotaCompatibility.Runway(Run(new([.. timeline, R(-55, 29), R(0, 30)], usage, [], []), 0));
        Near(observed.Modes.Single(m => m.Mode == "recent").BurnPercentPerHour, 60d / 55);
        Near(observed.Modes.Single(m => m.Mode == "intermittent").BurnPercentPerHour, 16d / 11);
        Check(observed.Pace!.Wall60m.HoursToExhaustion is Unavailable,
            "The meter trend became a local token-speed forecast.");

        var early = Run(new([Read(-45, 0) with { Reset = Start.AddHours(1) },
            Read(0, 2) with { Reset = Start.AddHours(1) }], [Call(-15)], [], []), 0);
        var earlyRunway = QuotaCompatibility.Runway(early);
        var earlyMix = QuotaCompatibility.ModelForecast(early).Mix;
        Check(early.Binding.Metric == "reset" && earlyRunway.SourceMetric == "officialTrend24h" &&
            earlyRunway is { EstimatedMinutesRemaining: null, EstimatedExhaustedAt: null, LastsUntilReset: null } &&
            earlyMix is { Basis: "observed", RecentHours: 24, PredictedPercentPerHour: null, HoursToExhaustion: null,
                EstimatedExhaustedAt: null, LastsUntilReset: null },
            "The legacy adapters turned an offline reset-first binding into a one-hour projection.");
        Near(earlyRunway.BurnPercentPerHour, 2 / .75);
        Near(earlyMix!.ObservedPercentPerHour, 2 / .75);

        // Live v1 (capacity-only) path, same timeline: identical measured
        // slopes, and no projection on any wall or official scale.
        var live = QuotaForecastV2Service.CalculateCapacity(new([.. timeline, R(0, 30)], usage, [], []), Start);
        var v1 = QuotaCompatibility.Runway(live);
        var v1Recent = v1.Modes.Single(m => m.Mode == "recent");
        var v1Intermittent = v1.Modes.Single(m => m.Mode == "intermittent");
        Check(v1 is { State: "observed", Reason: null, SourceMetric: "officialTrend24h", SampleCount: 4,
                EstimatedMinutesRemaining: null, EstimatedExhaustedAt: null, LastsUntilReset: null } &&
            v1.Pace == live.Pace && live.Binding.Metric == "latest" &&
            live.Pace.Wall60m.HoursToExhaustion is Unavailable { ReasonCode: "capacity_only" } &&
            live.Pace.Wall24h.HoursToExhaustion is Unavailable { ReasonCode: "capacity_only" } &&
            live.Pace.OfficialTrend24h.HoursToExhaustion is Unavailable { ReasonCode: "capacity_only" } &&
            v1Recent is { State: "unavailable", Reason: "no_closed_span", SampleCount: 1, BurnPercentPerHour: null,
                HorizonMinutes: 60, SourceMetric: "officialTrend60m" } &&
            v1Intermittent is { State: "observed", Reason: null, SampleCount: 3, CoverageMinutes: 660,
                ActiveIntervalCount: 2, HorizonMinutes: 720, SourceMetric: "officialTrend12h",
                EstimatedMinutesRemaining: null, EstimatedExhaustedAt: null, LastsUntilReset: null },
            "The live meter lost a measured slope or projected a personal exhaustion time.");
        Near(v1.BurnPercentPerHour, 20d / 23);
        Near(v1Intermittent.BurnPercentPerHour, 16d / 11);
        Near(live.Pace.Wall60m.TokensPerHour, 0);
        Near(live.Pace.Wall24h.TokensPerHour, 5_000_000d / 24);
        CompatibilityPaceConflict();
        return Task.CompletedTask;
    }

    // Product counterexample, live v1: two different official readings at the
    // same instant. Before the guard, Runway sorted the higher one last and
    // published 60/11 (recent), 20/11 (12h) and 24/23 (24h) points per hour
    // through it, and the meter evidence called the conflict "fresh". Both
    // readings, their counts and the stale 24h history must remain visible.
    private static void CompatibilityPaceConflict()
    {
        var target = Start.AddDays(6);
        ForecastReading R(int minute, int y) => Read(minute, y) with { Reset = target };
        var timeline = new[] { R(-1380, 10), R(-660, 14), R(-120, 16), R(-55, 29), R(0, 30) };
        var usage = new[] { Call(-120), Call(-100, 4_000_000) };
        QuotaForecastV2 Live(ForecastReading[] rows, int minute = 0) =>
            QuotaForecastV2Service.CalculateCapacity(new(rows, usage, [], []), Start.AddMinutes(minute));

        // Control: without the conflict every slope and the zero-idle wall stay.
        var clean = Live(timeline);
        var c = QuotaCompatibility.Runway(clean);
        Check(clean.Window is { HasConflict: false, Phase: "active", UsedPercent: 30 } &&
            clean.Evidence.Reading is { State: "fresh" } &&
            c is { State: "observed", Reason: null, UsedPercent: 30 } &&
            c.Modes.Single(m => m.Mode == "recent") is { State: "observed", Reason: null, SampleCount: 2 } &&
            QuotaCompatibility.ModelForecast(clean) is { State: "reported", Mix.ObservedPercentPerHour: not null },
            "The conflict guard removed a valid measured slope.");
        Near(c.BurnPercentPerHour, 20d / 23);
        Near(c.Modes.Single(m => m.Mode == "recent").BurnPercentPerHour, 60d / 55);
        Near(c.Modes.Single(m => m.Mode == "intermittent").BurnPercentPerHour, 16d / 11);
        Near(QuotaCompatibility.ModelForecast(clean).Mix!.ObservedPercentPerHour, 20d / 23);

        // Input order must not select a winner either.
        foreach (var rows in new ForecastReading[][] { [.. timeline, R(0, 34)], [R(0, 34), .. timeline] })
        {
            var tied = Live(rows);
            var q = QuotaCompatibility.Runway(tied);
            var recent = q.Modes.Single(m => m.Mode == "recent");
            var intermittent = q.Modes.Single(m => m.Mode == "intermittent");
            Check(tied.Window is { HasConflict: true, Phase: "conflict", UsedPercent: null, RemainingPercent: null } &&
                tied.Diagnostics.SourceGaps.Contains("同刻官方读数冲突：30%、34%。") &&
                tied.Evidence is { Readings: 6, Levels: 6 } &&
                tied.Evidence.Reading is { State: "conflict" } reading && reading.ObservedAt == Start,
                "Conflicting readings were hidden, collapsed into one value or labeled fresh.");
            Check(q is { State: "unknown", Reason: "quota_reading_conflict", UsedPercent: null,
                    BurnPercentPerHour: null, SampleCount: 6, DistinctValueCount: 6 } &&
                q.ObservationEndedAt == Start &&
                recent is { State: "unavailable", Reason: "quota_reading_conflict", BurnPercentPerHour: null,
                    SampleCount: 3, CoverageMinutes: 55, ActiveIntervalCount: 1 } &&
                intermittent is { State: "unavailable", Reason: "quota_reading_conflict", BurnPercentPerHour: null,
                    SampleCount: 5, CoverageMinutes: 660, ActiveIntervalCount: 3 } &&
                q.Modes.All(m => m.BurnPercentPerHour is null),
                "A same-instant conflict produced a measured slope at some scale.");
            Check(QuotaCompatibility.ModelForecast(tied) is { State: "unknown", Window: null,
                    Mix.ObservedPercentPerHour: null },
                "The model adapter derived a slope through conflicting readings.");
            Check(tied.Pace.OfficialTrend24h.PointsPerHour is null && tied.Evidence.Recent.PointsPerHour is null &&
                tied.Evidence.Intermittent.PointsPerHour is null,
                "The capacity payload still published a slope through conflicting endpoints.");
        }

        // No slope can start at two different values either. A later clean endpoint restores
        // the original first-to-last measurement once the conflict is inside the span.
        var firstTie = Live([R(-55, 16), R(-55, 18), R(0, 30)]);
        Check(firstTie.Window.UsedPercent == 30 && firstTie.Pace.OfficialTrend24h.PointsPerHour is null &&
            firstTie.Evidence.Recent is { Count: 3, PointsPerHour: null },
            "The first value of a tied opening was arbitrarily chosen for the slope.");
        var recovered = Live([R(-55, 16), R(-20, 17), R(-20, 18), R(0, 30)]);
        Near(recovered.Pace.OfficialTrend24h.PointsPerHour, 14d * 60 / 55);
        Near(recovered.Evidence.Recent.PointsPerHour, 14d * 60 / 55);

        // Stale: the top-level rate follows the same guard as every mode,
        // while the measured 24h history remains in the attached pace.
        var stale = Live(timeline, 16);
        var old = QuotaCompatibility.Runway(stale);
        Check(stale.Window is { Phase: "stale", UsedPercent: 30 } &&
            old is { State: "unknown", Reason: "latest_quota_sample_is_stale", UsedPercent: 30,
                BurnPercentPerHour: null } &&
            old.Modes.All(m => m.BurnPercentPerHour is null) && old.Pace == stale.Pace,
            "A stale window published a current top-level rate.");
        Near(old.Pace!.OfficialTrend24h.PointsPerHour, 20d / 23);
    }

    public static Task IndependentSlots()
    {
        ForecastReading Meter(int m, int percent, bool secondary) => Read(m, percent) with
        {
            Window = secondary ? "secondary" : "primary", Minutes = secondary ? 10080 : 300,
            Reset = Start.AddHours(secondary ? 6 : 2), Account = "account-a"
        };
        var shortGap = Meter(-1, 31, false) with { Reset = default };
        var input = new ForecastInput(
            [Meter(-13, 20, false), Meter(-4, 30, false), Meter(-13, 9, true), Meter(-3, 11, true)],
            [Call(-12), Call(-5, 2_000_000)], [], []);
        var baseline = Run(input, -2);
        var delta = input with { UnanchoredReadings = [shortGap] };
        var change = Run(delta, 0);
        QuotaForecastV2 Live(ForecastInput data, int minute) =>
            QuotaForecastV2Service.CalculateCapacity(data, Start.AddMinutes(minute));
        var live = Live(delta, 0);
        Check(change.Windows is [{ WindowName: "secondary", WindowMinutes: 10080 }] &&
            change.UnanchoredWindows is [{ WindowName: "primary", UsedPercent: 31 }] &&
            live.Windows is [{ WindowName: "secondary", WindowMinutes: 10080, Capacity.Version: 1 }] &&
            live.UnanchoredWindows is [{ WindowName: "primary", UsedPercent: 31 }],
            "One missing short reset masked or changed the active long cycle.");
        foreach (var value in new[] { change, live })
        {
            var cap = TelemetryRepository.GetUsageCapacityEstimate(value);
            Check(cap.CurrentCycleReading == baseline.CapacityEvidence?.Reading &&
                cap.CurrentCycleReading?.ObservedAt == Start.AddMinutes(-3) &&
                cap is { State: "reported", QuotaWindowName: "secondary", CurrentCycleUsedPercent: 11,
                    CurrentCycleExactTokens: 3_000_000, AlignedExact.ReportedTotalTokens: 3_000_000,
                    QuotaPercentDelta: 2, QuotaSampleCount: 2, EstimatedCapacityTokens: null, PreviousCycle: null },
                "The long cycle lost its actual spending or projected a single full-window token budget.");
        }
        var update = Run(delta with { Readings = [.. input.Readings, Meter(1, 12, true)] }, 1);
        Check(update.CapacityEvidence?.Last?.Used == 12 && update.Window.WindowName == "secondary",
            "The long cycle cannot update independently.");
        var both = Run(delta with { UnanchoredReadings = [shortGap, Meter(0, 12, true) with { Reset = default }] }, 0);
        Check(both.Windows.Count == 0 && both.UnanchoredWindows.Count == 2 &&
            both.CapacityEvidence is null && both.PreviousCapacity?.Last?.Minutes == 10080,
            "Independently missing reset slots collapsed or became current.");
        foreach (var (expired, why) in new[] { (input, "reset_pending"), (delta, "missing_reset_boundary") })
        foreach (var snapshot in new[] { Run(expired, 361), Live(expired, 361) })
        {
            var old = TelemetryRepository.GetUsageCapacityEstimate(snapshot);
            Check(old.Reason == why && old is { State: "unavailable", CurrentCycleUsedPercent: null,
                CurrentCycleReading: null, CurrentCycleExactTokens: null, CurrentCycleAnchorAt: null,
                EstimatedCapacityTokens: null, PreviousCycle: { UsedPercent: 11, WindowMinutes: 10080,
                    EstimatedCapacityTokens: null, Reason: "reset_pending" } } &&
                old.PreviousCycle.ResetsAt == Start.AddHours(6),
                "An expired observation must be historical, not lost or billed to the current cycle.");
        }
        foreach (var y in new[] { 34, 100 })
        {
            var tie = Live(input with { Readings = [Meter(-4, 20, true), Meter(0, 29, true), Meter(0, y, true)] }, 0);
            var report = TelemetryRepository.GetUsageCapacityEstimate(tie);
            Check(report is { State: "unavailable", Reason: "conflict", CurrentCycleUsedPercent: null,
                    CurrentCycleReading.State: "conflict", QuotaSampleCount: 3, CurrentCycleAnchorUsedPercent: null }
                && report.CurrentCycleReading.ObservedAt == Start,
                "Conflicting readings were classified as missing, fresh or a confirmed percentage anchor.");
        }
        var other = Run(input with { UnanchoredReadings = [shortGap with { Account = "account-b" }] }, 0);
        Check(other.Windows.Count == 0 && other.CapacityEvidence is null && other.PreviousCapacity is null &&
            other.Window.AccountKey != change.Window.AccountKey && other.Window.UsedPercent == 31,
            "A newly selected account inherited the old account's window.");
        var second = shortGap with { Used = 37, Account = "account-b" };
        var one = second with { Used = 31 };
        foreach (var ties in new[] { new[] { one, second }, new[] { second, one } })
        {
            var conflict = Run(input with { UnanchoredReadings = ties }, 0);
            Check(conflict.Window.UsedPercent is null && conflict.Window.RemainingPercent is null &&
                conflict.UnanchoredWindows.Select(x => x.UsedPercent).SequenceEqual(new[] { 31d, 37d }),
                "Input order selected a winner from conflicting reports.");
        }
        var later = Run(input with { UnanchoredReadings = [shortGap with { AvailableAt = Start.AddMinutes(1) }] }, 0);
        Check(later.Windows.Count == 2 && later.UnanchoredWindows.Count == 0,
            "A late report overrode a slot before it was available.");
        IndependentSlotsModelCapacity();
        return Task.CompletedTask;
    }

    // Per-model v1 replaces the retired single 150M figure. Same slots, but the
    // calls carry the readings' account, so the long cycle is financed: 600
    // plan units (200 + 400 at 200/M input) over a 9 -> 11 jump whose 1-point
    // cells allow 1..3 points, i.e. 200..600 units per point. GPT-6.2 Sol's
    // standard card spans 2.5..250 units per million tokens, so the whole pool
    // is 80M..24B tokens and the 88..90 points left are 70.4M..21.6B tokens.
    private static void IndependentSlotsModelCapacity()
    {
        ForecastReading Meter(int m, int percent, bool secondary) => Read(m, percent) with
        {
            Window = secondary ? "secondary" : "primary", Minutes = secondary ? 10080 : 300,
            Reset = Start.AddHours(secondary ? 6 : 2), Account = "account-a"
        };
        var shortGap = Meter(-1, 31, false) with { Reset = default };
        var owned = new ForecastInput(
            [Meter(-13, 20, false), Meter(-4, 30, false), Meter(-13, 9, true), Meter(-3, 11, true)],
            [Call(-12) with { Account = "account-a" }, Call(-5, 2_000_000) with { Account = "account-a" }], [], []);
        var gap = owned with { UnanchoredReadings = [shortGap] };
        QuotaForecastV2 Live(ForecastInput data, int minute) =>
            QuotaForecastV2Service.CalculateCapacity(data, Start.AddMinutes(minute));
        static string Json(CodexCapacity? value) => JsonSerializer.Serialize(value, Web);
        static bool NoQuote(UsageCapacityEstimateSnapshot value) => value.Capacity is { Version: 1 } capacity &&
            capacity.Models.Count > 0 && capacity.Models.All(m => m.FullTokens is null && m.RemainingTokens is null);

        // Positive: the long cycle keeps its own per-model ranges, unchanged by
        // the short slot's missing reset.
        var before = Live(owned, -2);
        var cap = TelemetryRepository.GetUsageCapacityEstimate(Live(gap, 0));
        Check(cap is { State: "reported", QuotaWindowName: "secondary", CurrentCycleUsedPercent: 11,
                EstimatedCapacityTokens: null, Capacity: { } longCycle } &&
            Json(longCycle) == Json(before.Windows.Single(w => w.WindowName == "secondary").Capacity) &&
            longCycle.Models.SingleOrDefault(m => m.ModelId == "gpt-6.2-sol") is { } sol &&
            sol.FullTokens == new CodexTokenRange(80_000_000, 24_000_000_000) &&
            sol.RemainingTokens == new CodexTokenRange(70_400_000, 21_600_000_000),
            "A missing short reset changed the long cycle's per-model capacity, or a valid cycle lost it.");

        // Stale: the old reading stays on the overview, but no model is quoted.
        var stale = TelemetryRepository.GetUsageCapacityEstimate(Live(owned, 13));
        Check(stale is { State: "reported", Reason: "stale", CurrentCycleUsedPercent: 11,
                CurrentCycleReading.State: "stale" } && NoQuote(stale),
            "A stale long cycle lost its last reading or still quoted per-model capacity.");

        // Negative: both slots unanchored, an expired cycle, or a newly
        // selected account never carry a per-model quote. History stays.
        var neither = TelemetryRepository.GetUsageCapacityEstimate(Live(gap with
            { UnanchoredReadings = [shortGap, Meter(0, 12, true) with { Reset = default }] }, 0));
        Check(neither is { State: "unavailable", CurrentCycleReading: null, CurrentCycleUsedPercent: null,
                PreviousCycle: { WindowMinutes: 10080, UsedPercent: 11, EstimatedCapacityTokens: null } } &&
            NoQuote(neither), "Missing reset slots financed a per-model quote or lost the long cycle's history.");
        foreach (var expired in new[] { owned, gap })
        {
            var old = TelemetryRepository.GetUsageCapacityEstimate(Live(expired, 361));
            Check(old is { State: "unavailable", CurrentCycleReading: null,
                    PreviousCycle: { WindowMinutes: 10080, UsedPercent: 11, Reason: "reset_pending" } } &&
                NoQuote(old), "An expired long cycle still quoted per-model capacity.");
        }
        var switched = TelemetryRepository.GetUsageCapacityEstimate(Live(owned with
            { UnanchoredReadings = [shortGap with { Account = "account-b" }] }, 0));
        Check(switched is { CurrentCycleReading: null, CurrentCycleUsedPercent: null, PreviousCycle: null } &&
            NoQuote(switched), "A newly selected account inherited the old account's per-model capacity.");
    }

    public static Task SparsePlanClock()
    {
        var late = Start.AddMinutes(7);
        var unknown = Read(2, 20) with { Plan = "unknown" };
        var first = Read(0, 10) with { Fetched = Start.AddMinutes(4), AvailableAt = late };
        var input = new ForecastInput([first, unknown], [Call(2)], [], []);
        var before = Run(input, 6);
        Check(before.Window.Plan == "unknown", "A plan was filled from a witness that had not arrived.");
        var after = Run(input, 8);
        Check(after.Evidence.Last is { Plan: "pro" } resolved && resolved.AvailableAt == late,
            "A later plan must carry the availability of its first valid witness.");
        var other = Read(1, 14) with { Account = "other", AvailableAt = late };
        var masked = Run(input with { Readings = [unknown, other],
            Calls = [Call(3) with { AvailableAt = late }] }, 6);
        Check(masked.Window.AccountKey == "local" && masked.Models.Count == 0,
            "A late attribution changed account selection or exposed an unavailable response.");
        return Task.CompletedTask;
    }

    public static Task PaidAcrossReset()
    {
        ForecastReading R(int m, int used, int reset) =>
            Read(m, used) with { Minutes = 300, Reset = Start.AddMinutes(reset) };
        var origin = new ForecastInput(
            [R(-50, 99, -30), R(-45, 100, -30), R(-31, 100, -30),
             R(-29, 0, 270), R(-15, 1, 270), R(-5, 2, 270)],
            [Call(-45, 100_000), Call(-40, 10_000_000), Call(-20, 100_000), Call(-10, 100_000)], [], []);
        var s = Run(origin, 0);
        var baseline = Run(origin with { Calls = origin.Calls.Where(c => c.At != Start.AddMinutes(-40)).ToArray() }, 0);
        var hour = s.Pace.Wall60m;
        Near(hour.TokensPerHour, 10_300_000);
        Near(hour.UnitsPerHour, 60);
        Near(s.Pace.Wall24h.UnitsPerHour, 2.5);
        Near(((Estimate)hour.HoursToExhaustion).Value, 98d / 3);
        Near(((Estimate)s.Pace.Wall24h.HoursToExhaustion).Value, 784);
        Near(s.Models.Single().Recent.Wall60m.UnitsPerHour as double?, hour.UnitsPerHour!.Value);
        Check(hour.PostLimitTokens == 10_000_000 && hour.ResetOrder == "reset_first" &&
            s.Binding.Metric == "reset" && QuotaCompatibility.Runway(s).Pace == s.Pace,
            "Last cycle's post-limit activity cannot reverse the binding decision.");
        Near(QuotaCompatibility.ModelForecast(s).Models.Single().RecentPercentPerHour, .125);
        Near(hour.AllAtPlanRate?.UnitsPerHour, 2060);
        Near((hour.AllAtPlanRate?.HoursToExhaustion as Estimate)?.Value, 98d / 103);
        Check(baseline.Pace.Wall60m.AllAtPlanRate is null, "Do not duplicate an unchanged scenario.");
        var joint = s.Ruler.Joint!;
        var control = baseline.Ruler.Joint!;
        foreach (var (actual, expected) in new[] { (joint.Targets, control.Targets), (joint.Card, control.Card) })
        {
            Near((actual.Hours60m as JointValue)?.High, ((JointValue)expected.Hours60m).High!.Value);
            Near((actual.Hours24h as JointValue)?.High, ((JointValue)expected.Hours24h).High!.Value);
        }
        return Task.CompletedTask;
    }

    public static Task ModelPace()
    {
        var input = new ForecastInput([Read(0, 10), Read(30, 12), Read(60, 14)],
            [Call(-1380), Call(0), Call(30, 2_000_000), Call(60, 4_000_000),
             Call(61, 9_000_000), Call(0, model: Sol), Call(60, 250, Sol, "unknown")], [], []);
        var snap = Run(input, 60);
        var a = snap.Models.Single(m => m.ModelId == Astra).Recent;
        Check(a.Wall60m.From == Start && a.Wall60m.To == Start.AddHours(1) &&
            a.Wall24h.From == Start.AddHours(-23) && a.Wall24h.To == a.Wall60m.To,
            "The two windows must share the origin, not the start.");
        Near(a.Wall60m.TokensPerHour, 6_000_000);
        Near(a.Wall60m.UnitsPerHour as double?, 1200);
        Near(a.Wall24h.TokensPerHour, 7_000_000d / 24);
        Near(a.Wall24h.UnitsPerHour as double?, 1400d / 24);
        Check(a.Wall24h.UnpricedTokens == 0 && a.Wall24h.PostLimitTokens == 0,
            "A different model's missing price must not erase this model.");
        var sol = snap.Models.Single(m => m.ModelId == Sol).Recent;
        Check(sol.Wall24h is { UnpricedTokens: 250, UnitsPerHour: Unavailable,
            EstimatedPointsPerHour: Unavailable { ReasonCode: "unknown_tier" } } &&
            sol.Wall60m.UnpricedTokens == 250, "Count only the unpriced calls, never the entire row.");
        Near(sol.Wall24h.TokensPerHour, 1_000_250d / 24);
        var priced = Run(input with { Calls = input.Calls.Where(c => c.Model == Astra).ToArray() }, 60);
        var s = (Estimate)priced.Ruler.UnitsPerPoint;
        var points = (Estimate)priced.Models.Single().Recent.Wall60m.EstimatedPointsPerHour;
        Near(points.Value, 1200 / s.Value);
        Near(points.Low, 1200 / s.High!.Value);
        Near(points.High, 1200 / s.Low);
        var one = Run(new([Read(0, 10), Read(1, 11)], [Call(1)], [], []), 1);
        var single = (Estimate)one.Models.Single().Recent.Wall60m.EstimatedPointsPerHour;
        Near(single.Low, 0);
        Near(single.High, 2);
        var late = Run(new([Read(0, 99), Read(1, 100)], [Call(1), Call(64)], [], []), 65);
        var postLimit = late.Models.Single().Recent.Wall60m;
        Check(postLimit.PostLimitTokens == 1_000_000 && postLimit.TokensPerHour == 1_000_000 &&
            postLimit.EstimatedPointsPerHour is Unavailable { ReasonCode: "no_closed_span" } post &&
            post.Detail.Contains("均在触顶后"), "Keep the reason code closed and identify the excluded calls.");
        var unscaled = Run(new([Read(0, 3)], [Call(0)], [], []), 1);
        Check(unscaled.Models.Single().Recent.Wall60m.EstimatedPointsPerHour is
            Unavailable { ReasonCode: "no_closed_span" } missing && !missing.Detail.Contains("触顶后"),
            "A missing scale must not be confused with a post-limit call.");
        return Task.CompletedTask;
    }

    public static Task MultiWindow()
    {
        var primary = new[] { Read(0, 0), Read(1, 1), Read(2, 2) };
        var secondary = primary.Select((r, i) => r with
        {
            Window = "secondary", Used = 90 + i, Minutes = 300, Reset = Start.AddHours(4.5)
        });
        var merged = primary.Concat(secondary).ToArray();
        var snapshot = Run(new(merged, [Call(1), Call(2)], [], []), 2);
        Check(snapshot.Windows.Count == 2 && snapshot.Binding.WindowKey == snapshot.Window.WindowKey &&
            snapshot.Window.WindowName == "secondary", "Wrong binding window.");
        Near(snapshot.Models.Single().Recent.UnitShare as double?, 1);
        Check(snapshot.Pace.Wall60m.ResetOrder == "cross_reset" &&
            snapshot.Pace.Wall24h.ResetOrder == "reset_first", "Reset order must be pace-specific.");
        var meter = snapshot.CapacityEvidence?.Reading;
        Check(meter is { State: "fresh" } && meter.ObservedAt == primary[^1].At
            && meter.ResetsAt == primary[^1].Reset && meter.ResetsAt != snapshot.Window.ResetsAt,
            "Capacity adopted the shorter binding clock instead of the observed long window.");
        var idle = Run(new(merged, [Call(1), Call(2)], [], []), 65);
        Check(idle.CapacityEvidence?.Reading is { State: "stale" } old && old.ObservedAt == meter!.ObservedAt
            && old.FreshUntil == meter.FreshUntil && old.FreshUntil < idle.GeneratedAt,
            "A new snapshot turned an unrefreshed meter into current usage.");
        Check(idle.Pace.Idle is { LastActiveRate: 2_000_000, HoursToExhaustion: Estimate },
            "Idle projection did not use the last active hour.");
        var mixed = new[] { Read(0, 1), Read(1, 3), Read(2, 4) };
        var s = Run(new(mixed, [Call(1), Call(2)], [], []), 2);
        Check(s.Ruler.PairedPoints == 3 && s.Models.Single().CompositionRange is CompositionRange { Hours: 1 },
            "A multi-point jump was split into fictitious crossings.");
        var active = new ForecastInput(primary, [Call(1), Call(2, model: Sol, tier: "unknown")], [], []);
        var redacted = Run(active, 2);
        Check(redacted.Models.All(m => m.Recent.UnitShare is Unavailable) &&
            redacted.Models.Single(m => m.ModelId == Sol).Recent.Units is Unavailable,
            "Unknown tiers were incorrectly converted to estimated unit shares.");
        return Task.CompletedTask;
    }

    public static Task Pricing()
    {
        static CodexQuote Price(string m, string tier) => CodexRateLedger.Quote(m, Start, "pro", tier);
        Check(Price(Astra, "default").Included(44855, 41216, 266) == 1.40596m, "Balance mismatch example.");
        Check(Price(Sol, "priority") is { IncludedMultiplier: 2, PaidMultiplier: 2, ApiMultiplier: 2 },
            "6.2 Fast.");
        Check(Price("gpt-6.1-sol", "fast") is { IncludedMultiplier: 2.5m, PaidMultiplier: 2, ApiMultiplier: 2 },
            "6.1 Fast.");
        Check(Price(Astra, "ultrafast") is { IncludedMultiplier: 6, PaidMultiplier: 3, ApiMultiplier: 3 }
            && Price("gpt-6-astra", "ultrafast") is { IncludedMultiplier: 8, PaidMultiplier: 6 },
            "Ultrafast for different models.");
        var end = new DateTimeOffset(2027, 3, 1, 8, 0, 0, TimeSpan.Zero);
        Check(CodexRateLedger.Quote(Sol, end.AddTicks(-1), "pro", "ultrafast").PaidMultiplier == 3 &&
            CodexRateLedger.Quote(Sol, end, "pro", "ultrafast").PaidMultiplier == 6 &&
            CodexRateLedger.Quote(Sol, Start, "pro", "ultrafast", false).PaidMultiplier == 6,
            "Pacific cutoff or eligibility.");
        Check(Price(CodexRateLedger.Astra63, "ultrafast").IncludedMultiplier is null
            && Price("gpt-5.2", "standard").Credits is null && Price("gpt-new", "standard").Credits is null
            && CodexRateLedger.Quote(Sol, Start, "unknown", "standard").Credits is null,
            "Unpriced combinations must not inherit a multiplier.");
        Check(Price(CodexRateLedger.Astra63, "standard").ApiEquivalent(1_000_000, 0, 0, 0) == 8 &&
            CodexCreditRateCard.Estimate("gpt-5.6-sol", 1_000_000, 0, 0, 0, Start) == 125 &&
            OpenAiApiStandardRateCard.Estimate(Sol, 1_000_000, 0, 0, 0, 0, Start) == 2,
            "Credit and API prices are distinct.");
        return Task.CompletedTask;
    }

    public static Task Scenarios()
    {
        var s = Run(new([Read(0, 0), Read(1, 1), Read(2, 2)],
            [Call(1, model: CodexRateLedger.Astra63), Call(2, model: Sol, tier: "fast") with { Subagent = true }],
            [], []), 2);
        var model = s.Models.Single(m => m.ModelId == CodexRateLedger.Astra63);
        Near(((Estimate)model.Scenarios[0].TokensPerPoint).Value, 750000);
        Near(((Estimate)model.Scenarios[1].TokensPerPoint).Value, 1250000);
        Near(((Estimate)model.Scenarios[1].Hours).Value, 1250000d * 98 / 2000000);
        var sol = s.Models.Single(m => m.ModelId == Sol);
        Near(sol.Recent.SubagentTokens, 1_000_000);
        Check(s.Ruler.PairedTokens == 2_000_000 &&
            s.Ruler.PairedTokensByModel.Sum(p => p.Tokens) == s.Ruler.PairedTokens &&
            s.Ruler.PairedTokensByModel.Contains(new PairedTokens(Sol, "fast", 1_000_000)),
            "A paid multiplier or other model changed the raw counter.");
        Near(((Estimate)sol.StandardOnly.TokensPerPoint).Value, 3_000_000);
        Near(((Estimate)sol.FastOnly.TokensPerPoint).Value, 1_500_000);
        var composed = Run(new([Read(0, 0), Read(1, 1)],
            [Call(1) with { Input = 900000, Cached = 800000, Output = 100000, Reasoning = 99999 }], [], []), 1);
        Near(composed.Ruler.PairedUnits, 128);
        return Task.CompletedTask;
    }

    public static Task States()
    {
        ForecastBalance Balance(int m, string amount) => new(Start.AddMinutes(m), amount, true, false, "pro", "codex", Reset);
        ForecastInput data = new([Read(0, 98), Read(1, 99), Read(2, 100), Read(3, 100), Read(4, 100)],
            [Call(0), Call(1), Call(2), Call(3, 10_000_000), Call(4, 9_500_000)],
            [], [Balance(2, "10000.0000000000"), Balance(3, "9995.7586000000"), Balance(4, "9997.0000000000")]);
        var paid = Run(data, 4);
        Near(paid.Ruler.PairedPoints, 2);
        Near(paid.Ruler.PairedUnits, 400);
        Near(paid.Ruler.OpenTailUnits, 0);
        Near(paid.Models.Single().Recent.Units as double?, 600);
        var recent = paid.Models.Single().Recent;
        Near(recent.Wall60m.UnitsPerHour as double?, 600);
        Near(recent.Wall24h.UnitsPerHour as double?, 25);
        Check(recent.Wall60m is { PostLimitTokens: 19_500_000, UnpricedTokens: 0, TokensPerHour: 22_500_000 },
            "Calls after saturation are excluded from plan units but stay in measured throughput.");
        Near(((Estimate)paid.Models[0].RemainingTokens).Value, 0);
        Check(paid.Window.Phase == "credits" && paid.Credits is ObservedCredits { Balance: "9997.0000000000" } &&
            paid.Diagnostics.BalanceCheck is { NetDecrease: 3m, Increases: 1, Decreases: 1 },
            "Balance should be a distinct net observation.");
        var filtered = Run(data with { Balances = [.. data.Balances,
            Balance(4, "1") with { Limit = "premium" }, Balance(4, "1") with { Plan = "plus" },
            Balance(4, "1") with { Reset = Reset.AddDays(-7) }, Balance(4, "1") with { Account = "other" },
            Balance(5, "1")] }, 4);
        Check(JsonSerializer.Serialize(filtered.Credits, Web) == JsonSerializer.Serialize(paid.Credits, Web), "Cross-account, plan, reset or future balance leaked in.");
        var tiny = Run(data with { Balances = [
            Balance(2, "27233.7413390000") with { BalanceE10 = 272337413390000 },
            Balance(3, "27233.7413389999") with { BalanceE10 = 272337413389999 }] }, 4);
        Check(tiny.Diagnostics.BalanceCheck?.NetDecrease == .0000000001m, "Lost fixed point credit precision.");
        var sol = Run(data with { Calls = [Call(1), Call(2), Call(3, model: "gpt-6.1-sol", tier: "fast")] }, 4);
        Check(sol.Credits.Burn is CreditBurn burn && burn.Scenarios.Count == 3 &&
            (double)burn.Wall60m.CreditsPerHour == 3000, "Paid Fast must use 2x with 1x separately available.");
        var idle = Run(data with { Balances = [] }, 65);
        Check(idle.Credits is MissingCredits { State: "unknown", ReasonCode: "observations_missing" } && idle.Window.Phase == "exhausted" && idle.Pace.Idle is not null,
            "No sidecar / plateau.");
        var old = Run(data, 10081);
        Check(old.Window.Phase == "reset_pending" && old.Window.RemainingPoints is Unavailable,
            "Expired reading presented as current.");
        var none = Run(new([], [Call(1)], [], []), 2);
        Check(none.Window.Phase == "no_window" && none.Models.Count == 1, "No window hid calls.");
        foreach (var scenario in new[] { paid, idle, old, none })
        {
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(scenario, Web));
            var cell = json.RootElement.GetProperty("window").GetProperty("remainingPoints");
            Check(cell.TryGetProperty("low", out _) || cell.GetProperty("unavailable").GetBoolean(),
                "Contract lost the numeric/unavailable union.");
        }
        return Task.CompletedTask;
    }

    // Explicit local replay entry point. No database initialization or writes.
    internal static async Task ReplayAsync(string database, string utc, string output, bool journal = false)
    {
        var at = DateTimeOffset.Parse(utc, CultureInfo.InvariantCulture);
        var repository = new TelemetryRepository(database);
        var input = await repository.ReadQuotaForecastAsync(at, default);
        var archive = await repository.ReadCalibrationAsync(at, default, live: false);
        var result = QuotaForecastV2Service.Calculate(input, at, QuotaForecastV2Service.Options.FromEnvironment(), archive);
        if (journal) await repository.SaveCalibrationAsync(result.Calibration!, default);
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(result, Web));
        Console.WriteLine($"Replay: {result.Window.UsedPercent}% / {result.Ruler.PairedPoints} paired points; " +
            $"{result.Diagnostics.ResponsesInWindow} calls; {result.Diagnostics.ComputeMs:F1} ms");
    }
}
