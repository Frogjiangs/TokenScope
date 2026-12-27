using System.Text.Json;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.ClaudeCode.Forecast;
using TokenScope.Core.Domain;

internal static class ClaudeQuotaForecastSpecs
{
    private const string Five = "five_hour", Week = "weekly_all", Scoped = "weekly_scoped";
    private const string Opus = "claude-opus-5-5", Fable = "claude-fable-5-2", Sonnet = "claude-sonnet-5-5";
    private static readonly DateTimeOffset Epoch = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
    private static DateTimeOffset At(double seconds) => Epoch.AddSeconds(seconds);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static void Require(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
    }

    private static void Equal(double x, double y, string label)
    {
        if (Math.Abs(x - y) > 1e-9 * Math.Max(1, Math.Abs(y))) throw new InvalidOperationException($"{label}: {x:R} != {y:R}");
    }

    private static ClaudeForecastInput Input(ClaudeUsageFact[] calls, ClaudeReadingFact[] frames,
        ClaudeMeterEvidence[]? proofs = null, double t = 13, double? k = null)
    {
        return new(At(t), At(k ?? t))
        {
            Bridges = [new("school", "first", "A", "a", "opaque-only")],
            Links = [new("initial", "first", "A", "a", "open", At(-20), At(-20), "epoch")],
            Profiles = [new("profile", "first", "A", "a", "subscription", "regular", At(-10), At(-10))],
            Readings = frames, Calls = calls,
            Decisions = calls.Select(x => new ClaudeDecisionFact(x.Key, x.ChargeRevision ?? 1, x.AccountKey, "owner",
                    "test", x.At, x.RecordedAt)).Distinct().ToArray(),
            Evidence = proofs ?? [],
            Prices = new[] { Opus, Fable, Sonnet }.SelectMany(m => new[] {
                new ClaudeRateFact("neutral", m, "standard", At(-30), At(-30), 100000, 0, 0, 0, 0),
                new ClaudeRateFact("neutral", m, "fast", At(-30), At(-30), 50000, 0, 0, 0, 0)
            }).ToArray(),
            Members = new Dictionary<string, string[]> { ["model:Fable"] = [Fable], ["model:Sonnet"] = [Sonnet] }
        };
    }

    private static ClaudeUsageFact Call(string key, double when, long n, string model = Opus) =>
        new(key, At(when), At(when), model, "standard", new(n, 0, 0, 0, 0))
        {
            Instance = "first", AccountKey = "A", OrgKey = "a", Billing = "subscription",
            OwnerRecordedAt = At(when), SettledAt = At(when)
        };

    private static ClaudeReadingFact Point(string name, double t, double y, string kind = Five, int index = 0,
        string? scope = null, double? capacity = null, double reset = 9000) =>
        new(name + "-" + index, name, "S2", "first", At(t), At(t), kind, At(reset), y)
        {
            AccountKey = "A", OrgKey = "a", LimitIndex = index, Scope = scope, IsActive = true,
            AllowanceWeekly = capacity, UsedWeekly = y * capacity / 100, Earliest = At(t), Latest = At(t), Step = 0.1
        };

    private static ClaudeMeterEvidence Proof(string kind, string target, double t, double? points = null) =>
        new(kind + "-" + target, kind, target, "first", "A", "a", At(t), At(t))
        { Source = "independent-meter", Points = points };

    private static ClaudeForecastRun Run(ClaudeForecastInput f, bool outer = false) => new ClaudeForecastEngine(outer).Evaluate(f);
    private static JsonElement Public(ClaudeForecastRun r) => JsonSerializer.SerializeToElement(r.Envelope, Json);
    private static JsonElement Model(ClaudeForecastRun r, string model) => Public(r).GetProperty("accounts")[0]
        .GetProperty("models").EnumerateArray().Single(x => x.GetProperty("modelId").GetString() == model);

    public static Task EvidenceAsync()
    {
        var levels = new[] { Point("open", 0, 0), Point("a", 10, 10), Point("b", 20, 20) };
        var proof = levels.Select(x => Proof("measurement", x.Key, (x.At - Epoch).TotalSeconds, x.Percent)).Append(
            Proof("watermark", "a-0", 10) with { Through = At(8) }).Append(
            Proof("watermark", "b-0", 20) with { Through = At(18) }).ToArray();
        ClaudeUsageFact[] certain = [Call("prefix", 2, 200), Call("pending", 9, 100) with
            { SettledAt = null, Earliest = At(11), Latest = At(12) }, Call("edge", 20, 100)];
        var baseline = Input(certain, levels, proof, 20);
        var positive = Run(baseline).Pools.Single();
        var target = positive.Settlement(At(10), At(20));
        Require(target.Scorable && target.Necessary.SequenceEqual(["pending", "edge"]), "right closed settlement");
        Equal(target.Vector[Opus], 20, "settlement vector");
        Equal((double)positive.Pairs.Single().Units, 40, "R01 amount");
        Equal(positive.Display!.TokensPerHour!.Value, 300, "right open measured throughput");
        var issued = Run(baseline with { GeneratedAt = At(10), RecordedThrough = At(10) }).Pools.Single();
        var prefix = issued.Prefix(At(10), issued.Current!.ReadingKeys)!;
        Require(prefix.SettledKeys.SequenceEqual(["prefix"]) && positive.Prefix(At(10), prefix.ReadingKeys)!.Basis == prefix.Basis,
            "in-flight row is not an ambiguous prefix");
        Equal(issued.Fit!.Project(target.Vector).Value!.Value, 10, "frozen projection");
        CheckMeterCopies(baseline);

        var current = Call("two-claims", 9.5, 100) with
        {
            ChargeRevision = 2, SettledAt = null, Earliest = At(13), Latest = At(24),
            BilledLimits = [Five], RecordedAt = At(19), OwnerRecordedAt = At(19)
        };
        var other = current with { BilledLimits = [Week], Earliest = At(21) };
        var old = current with { Billing = "usage_credits", RecordedAt = At(18.5), OwnerRecordedAt = At(18.5), ChargeRevision = 1 };
        ClaudeForecastRun Mixed(params ClaudeUsageFact[] peers) => Run(Input([.. certain, .. peers], levels, proof, 20));
        var mixed = Mixed(old, current, other);
        var member = mixed.Pools.Single();
        var x = member.Calls.Single(d => d.Key == current.Key);
        Require(!x.Required && x.Branches.Length == 2 && x.Branches.Single(b => b.Applies).FromAt == At(13)
            && x.Branches.Single(b => b.Applies).To == At(20), "joint scope/clock claims and local watermark");
        var unresolved = member.Settlement(At(10), At(20));
        Require(!unresolved.Scorable && unresolved.Pending.SequenceEqual([current.Key]) &&
            unresolved.Necessary.SequenceEqual(target.Necessary), "possible is not necessary");
        Require(Public(mixed).GetRawText() == Public(Mixed(other, current, current)).GetRawText(),
            "version, order and compatible duplicate materialization");
        Require(Mixed(old, other).Pools.Single().Settlement(At(10), At(20)).Scorable, "other pool must not block");
        var refinement = current with { Earliest = At(16), Latest = At(18) };
        foreach (var run in new[] { Mixed(current, refinement), Mixed(refinement, current, refinement) })
        {
            var pool = run.Pools.Single();
            var narrowed = pool.Calls.Single(c => c.Key == current.Key).Branches.Single();
            Require(narrowed.FromAt == At(16) && narrowed.To == At(18) &&
                pool.Settlement(At(10), At(20)).Necessary.Count(k => k == current.Key) == 1,
                "compatible clocks intersect within a single charge path");
        }
        Require(Mixed(other, current, refinement).Pools.Single().Settlement(At(10), At(20)).Pending
            .SequenceEqual([current.Key]), "a compatible refinement cannot eliminate an alternative pool");
        var early = Run(Input([.. certain, old, current, other], levels, proof, 20, 18.999));
        Require(early.Pools.Single().Calls.All(z => z.Key != current.Key), "late revision leaked before K");
        var w = Input([.. certain, old, current, other], levels.Select(l => l with { Kind = Week }).ToArray(), proof, 20);
        var week = Run(w).Pools.Single();
        Require(week.Settlement(At(10), At(20)).Scorable && week.Calls.Single(z => z.Key == current.Key)
            .Branches.Single(b => b.Applies).FromAt == At(21), "no cross-pool contamination");
        return Task.CompletedTask;
    }

    private static void CheckMeterCopies(ClaudeForecastInput baseline)
    {
        var truth = Proof("independent_debit", "b-0", 20, 10) with
        {
            Start = At(10), End = At(20), LimitId = Five, Model = Opus, Tier = "standard",
            UsageKeys = ["pending", "edge"], Revision = 1
        };
        var copy = truth with { UsageKeys = ["edge", "pending", "edge"] };
        ClaudeMeterEvidence[] Read(params ClaudeMeterEvidence[] extra) =>
            Run(baseline with { Evidence = [.. baseline.Evidence, .. extra] }).Pools.Single()
                .Evidence.Where(x => x.Key == truth.Key).ToArray();
        foreach (var set in new[] { Read(truth), Read(truth, copy), Read(copy, truth) })
            Require(set.Single().UsageKeys.SequenceEqual(["edge", "pending"]), "one witness for the same usage set");
        Require(truth.UsageKeys.SequenceEqual(["pending", "edge"]), "input evidence remains immutable");
        Require(Read(truth, copy with { Points = 9 }).Length == 0 &&
            Read(copy with { UsageKeys = ["edge"] }, truth).Length == 0,
            "different point totals or different usage sets cannot certify a vote");
        var correction = truth with { Revision = 2, Points = 9, RecordedAt = At(21) };
        Require(Read(truth, correction).Single().Points == 10 && Read().Length == 0, "only receipts visible at K");
        var after = Run(baseline with { RecordedThrough = At(21), Evidence = [.. baseline.Evidence, correction, truth] });
        Require(after.Pools.Single().Evidence.Single(x => x.Key == truth.Key).Points == 9, "new visible witness");
    }

    public static Task ModelRoutingAsync()
    {
        ClaudeReadingFact[] frames = [
            Point("zero", 0, 0, Week), Point("zero", 0, 0, Scoped, 2, "model:Fable", 50),
            Point("zero", 0, 0, Scoped, 17, "model:Sonnet", 25), Point("last", 12, 15, Week),
            Point("last", 12, 20, Scoped, 2, "model:Fable", 50), Point("last", 12, 20, Scoped, 17, "model:Sonnet", 25)];
        ClaudeUsageFact[] known = [Call("F", 2, 100, Fable), Call("S", 2, 50, Sonnet), Call("O", 3, 25),
            Call("fixed", 12.25, 5, Fable) with { Parts = new(5, 0, 0, 0, 45) }];
        var high = Call("high", 12.5, 50, Fable) with { Billing = null };
        var low = Call("low", 12.6, 1, Fable) with { Billing = null, Parts = new(1, 0, 0, 0, 49) };
        var f = Input([.. known, high, low], frames);
        var r = Run(f);
        var m = Model(r, Fable);
        var bound = m.GetProperty("joint").GetProperty("targets").GetProperty("hoursAtCurrentThroughput");
        Equal(bound.GetProperty("low").GetDouble(), 1.870982368126604, "high-cost membership");
        Equal(bound.GetProperty("high").GetDouble(), 2.7599403535688736, "opposite membership");
        Require(m.GetProperty("bindingLimit").ValueKind == JsonValueKind.Null, "unknown Fable binding");
        var denominator = m.GetProperty("joint").GetProperty("targets").GetProperty("tokensPerPoint").GetProperty("sourceKeys");
        var clocks = m.GetProperty("perPool")[1].GetProperty("hours").GetProperty("sourceKeys");
        Require(denominator.GetArrayLength() == 1 && clocks.GetArrayLength() == 2 &&
            clocks[1].GetString() == denominator[0].GetString(), "shared denominator and scoped hours have different sources");
        var split = new[] { 8, 8, 8, 8, 8, 10 }.Select((n,i) =>
            Call("split-" + i, 12.5 + i / 100d, n, Fable) with { Billing = null });
        foreach (var candidate in new[] { r, Run(f, true), Run(Input([.. known, .. split, low], frames)) })
        {
            var binding = candidate.Envelope.Accounts.Single().Binding;
            Require(binding.ByMetric!.Values.All(x => x.State == "reset_first" && x.CandidateWindowKeys.Length == 0),
                "actual 60m/24h plan lower bounds are later than reset");
            Require(binding.ByModel![Sonnet]?.Contains("model%3ASonnet", StringComparison.Ordinal) == true &&
                binding.ByModel[Fable] is null, "shared positive denominator");
        }
        var unknown = Run(f with { Members = new Dictionary<string,string[]>() });
        Require(Model(unknown, Fable).GetProperty("scenarios").GetArrayLength() >= 2 &&
            unknown.Pools.Where(x => x.Id.Scope is not null).All(x => x.Calls.Length == 0),
            "a display name cannot establish membership");
        var full = frames.Select(z => z.Key == "last-2" ? z with { Percent = 100, UsedWeekly = 50 } : z).ToArray();
        var fresh = Run(Input(known, full));
        Require(fresh.Pools.Single(p => p.Id.Scope == "model:Fable").Phase == "active",
            "rounded 100 is not an independent rejection");
        var empty = Run(Input(known, full, [Proof("exhaustion", "last-2", 12)]));
        Equal(Model(empty, Fable).GetProperty("remainingTokens").GetProperty("value").GetDouble(), 0, "spent");
        Require(empty.Envelope.Accounts.Single().Binding.ByModel![Fable] is not null, "independent spent wins");
        return Task.CompletedTask;
    }

    public static Task VisibilityAsync()
    {
        var f = Input([Call("paid", 3, 100, Fable) with { Billing = null, Route = "usage_credits" }, Call("local", 4, 50)],
            [Point("baseline", 10, 0, Week) with { Earliest = At(2), Latest = At(2), Channels = new Dictionary<string,double> { ["chat"] = 0 } },
             Point("last", 12, 10, Week) with { Earliest = At(6), Latest = At(6), Channels = new Dictionary<string,double> { ["chat"] = 5 } }],
            [Proof("measurement","baseline-0",10,0),Proof("measurement","last-0",12,10)]);
        var before = Run(f);
        var key = before.Pools.Single().Gaps.Single(x => x.Kind == "unverified_external").Key;
        var validation = Proof("channel", key, 13) with { State = "external" };
        var confirmed = Run(f with { Evidence = [.. f.Evidence, validation, validation with { Key = "again" }] });
        var pool = confirmed.Pools.Single();
        Require(pool.Current!.Window.GapEvidence!.Count == 1 && pool.Calls.Length == 1 && pool.Calls[0].Key == "local",
            "one external jump and one in-plan charge");
        Equal(pool.Fit!.Models[Opus].CoefficientTarget.Value!.Value, 1, "effective snapshot clock");
        Equal(pool.Pairs.Single().Points, 5, "external not charged twice");
        Require(Model(confirmed,Fable).GetProperty("unitsPerMillionTokens").GetProperty("unavailable").GetBoolean(),
            "credits did not enter a history fallback");
        var delayed = f with { Links = [f.Links[0] with { RecordedAt = At(15) }] };
        Require(Run(delayed).Pools.Count == 0 && Run(delayed with { RecordedThrough = At(15) }).Pools.Count == 1,
            "login activation must respect receipt time");
        var denied = Run(f with { Bridges = [f.Bridges[0] with { Verified = false }] });
        Require(denied.Envelope.Accounts.Count == 0, "unverified alias");
        Require(!Public(confirmed).GetRawText().Contains("opaque-only",StringComparison.Ordinal), "native handle escaped");
        var clash = f with { Links = [.. f.Links, f.Links[0] with { Key = "new", AccountKey = "B", At = At(3) }] };
        Require(Run(clash).Envelope.Accounts.Count == 0, "one instance with two live owners must isolate");
        var quality = confirmed.Envelope.Accounts.Single().Quality with { Next10 = new(1, 2) };
        var joined = confirmed.WithQuality(new Dictionary<string, ClaudeQualityUpdate> { [pool.WindowKey] = new(quality) });
        Require(joined.Envelope.Accounts.Single().Ruler.RangeCoverage.Tests == 2 &&
            !Public(joined).GetRawText().Contains("scoringClock", StringComparison.Ordinal), "supplier quality round trip");
        CheckPrices();
        CheckQuoteVersions();
        CheckQuantizers();
        CheckChanges();
        return Task.CompletedTask;
    }

    private static void CheckPrices()
    {
        const string current = "claude-opus-5-6";
        Require(ClaudePools.Reference([Opus, current]) == current && ClaudePools.Reference([Opus]) == Opus,
            "The current Opus takes precedence only when it was observed.");
        var launch = (new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero) - Epoch).TotalSeconds;
        var seen = launch + 23 * 3600 + 25 * 60;
        ClaudeForecastInput CurrentCall(double callAt, double knownAt) => Input([Call("today", callAt, 100, current)],
            [Point("current", callAt + 1, 1, reset: callAt + 300)], t: callAt + 1, k: knownAt) with { Prices = [] };
        Require(Run(CurrentCall(launch - 1, seen)).Pools.Single().Calls.Single().Units is null
            && Run(CurrentCall(launch + 2, launch + 3)).Pools.Single().Calls.Single().Units is null
            && Run(CurrentCall(seen - 1, seen)).Pools.Single().Calls.Single().Units == 0.0004m,
            "Opus 5.6 was backdated, used before its price was known, or not priced after publication.");
        var recorded = (ClaudeModelPricing.ReferenceRecordedAt - Epoch).TotalSeconds;
        var t = recorded - 1;
        ClaudeForecastInput Historical(double at) => Input([Call("long", at - 1, 100001, "claude-haiku-5-5")],
            [Point("meter", at, 1, reset: at + 300)], t: at, k: recorded) with { Prices = [] };
        var history = Historical(t);
        Require(Run(history with { Live = true }).Pools.Single().Calls.Single().Units is null &&
            Run(Historical(13)).Pools.Single().Calls.Single().Units is null, "no early price knowledge or application");
        var debit = Run(history).Pools.Single().Calls.Single();
        Require(debit.Price?.Fresh == 0.5m && debit.Units == 0.0500005m &&
            debit.VisibleAt == ClaudeModelPricing.ReferenceRecordedAt, "Haiku long-context reference and actual receipt");

        var partial = Run(Input([Call("priced", 1, 100), Call("missing", 2, 200, "native-other")],
            [Point("base", 0, 0), Point("meter", 10, 10)]));
        var a = Public(partial).GetProperty("accounts")[0];
        var velocity = a.GetProperty("pace").GetProperty("wall60m");
        Require(velocity.GetProperty("tokensPerHour").GetDouble() == 300 &&
            velocity.GetProperty("knownUnitsPerHour").GetDouble() == 10 &&
            velocity.GetProperty("unitsPerHour").GetProperty("reasonCode").GetString() == "unpriced" &&
            a.GetProperty("ruler").GetProperty("joint").GetProperty("cardStatus").GetString() == "unresolved",
            "unknown model cannot erase tokens or turn a subtotal into a rate");
        var late = Run(Input([Call("withheld", 2, 25) with { OwnerKey = "receipt", OwnerRecordedAt = null }],
            [Point("end", 10, 1)]));
        Require(late.Pools.Single().Calls.Length == 0 && late.Pools.Single().Gaps.Length == 1, "owner receipt missing");
        var expired = Run(Input([Call("old", 3, 30)], [Point("old", 5, 1)], t: 9000));
        Require(expired.Envelope.Accounts.Single().Binding.State == "no_window" &&
            Model(expired, Opus).GetProperty("recent").GetProperty("tokens").GetInt64() == 30,
            "reset removes only the current meter, not observed usage");
    }

    private static void CheckQuoteVersions()
    {
        var f = Input([Call("old", 3, 100, Fable), Call("new", 6, 100, Fable),
            Call("other-tier", 7, 100, Fable) with { Tier = "fast" }, Call("other-model", 8, 100)],
            [Point("base", 0, 0), Point("end", 10, 10)]);
        var start = f.Prices.Single(x => x.Model == Fable && x.Tier == "standard");
        var update = start with { Version = "next", EffectiveAt = At(5), RecordedAt = At(13), Fresh = 200000m };
        var conflict = update with { Fresh = 300000m };
        var later = update with { RecordedAt = At(14), Fresh = 220000m };
        var future = update with { EffectiveAt = At(15), Fresh = 500000m };
        var input = f with { Prices = [.. f.Prices, update, conflict, later, future] };
        var run = Run(input);
        var pool = run.Pools.Single();
        Require(Public(run).GetRawText() == Public(Run(input with { Prices = input.Prices.Reverse().ToArray() })).GetRawText(),
            "price order cannot choose a different result");
        Require(pool.Calls.Select(x => x.Units).SequenceEqual(new decimal?[] { 10m, null, 5m, 10m }) &&
            pool.Calls[1].VisibleAt == At(13) && !pool.Settlement(At(5), At(6)).Scorable,
            "disputed price neither falls back nor erases other periods, tiers or models");
        var m = Model(run, Fable);
        Require(m.GetProperty("price").GetProperty("reasonCode").GetString() == "unpriced" &&
            m.GetProperty("recent").GetProperty("tokens").GetInt64() == 300 &&
            m.GetProperty("recent").GetProperty("knownUnits").GetDecimal() == 15,
            "the same materialized rate drives the model display and the settlement");
        Equal((double)Run(input with { RecordedThrough = At(12) }).Pools.Single().Calls[1].Units!.Value, 10, "before K");
        Equal((double)Run(input with { RecordedThrough = At(14) }).Pools.Single().Calls[1].Units!.Value, 22, "corrected at K");
        var clean = Run(f with { Prices = [.. f.Prices, update, update with { }] }).Pools.Single();
        Require(clean.Settlement(At(5), At(6)).Scorable && clean.Calls[1].Units == 20, "identical price copy");
    }

    private static void CheckQuantizers()
    {
        var a = Point("a", 0, 10);
        var b = Point("b", 4, 20);
        var c = Point("c", 8, 30) with { Step = 1, Rounding = "unknown" };
        var d = Point("d", 12, 40) with { Step = 1, Rounding = "unknown" };
        var rows = new[] { Call("a-b", 2, 100), Call("b-c", 6, 100), Call("c-d", 10, 100) };
        var split = Run(Input(rows, [a, b, c, d])).Pools.Single();
        Require(split.Current!.ReadingKeys.Length == 4 && split.Calls.Length == 3 &&
            split.Pairs.SelectMany(g => g.UsageKeys).SequenceEqual(["a-b", "c-d"]),
            "only the transition is unpaired; retain both valid runs and all physical readings");
        Equal(split.ReportRuler!.High!.Value, 20 / (20 - 0.1 - 1), "each run uses its actual step");
        var integer = b with { Step = 1, Rounding = "unknown" };
        foreach (var other in new[] { b, b with { Step = 0.2, Rounding = "unknown" },
            b with { Step = 1, Rounding = "ceil" }, integer with { Family = "other-field" } })
        {
            var result = Run(Input(rows, [c, other]));
            var p = result.Pools.Single();
            Require(p.ReportRuler is null && p.Readings.Length == 2 && p.Current!.ReadingKeys.Length == 2 &&
                result.Envelope.Accounts.Single().Ruler.ExcludedSpans.Length == 1, "no cross-quantizer pair");
        }
        var s1 = a with { Source = "S1", Step = 1 };
        var interrupted = Run(Input(rows, [s1, integer, c with { Source = "S1" }])).Pools.Single();
        Require(interrupted.Pairs.Length == 0 && interrupted.Current!.ReadingKeys.Length == 3,
            "an intervening source switch is a reporting boundary, not an LP deletion");
        var scoped = Run(Input([Call("own", 2, 100, Fable)],
            [Point("l", 0, 10, Scoped, 3, "model:Fable", 50), Point("r", 4, 20, Scoped, 3, "model:Fable", 50)]));
        Equal(scoped.Pools.Single().Pairs.Single().Error, 0.05, "native step converted to the scoped weekly allocation");
    }

    private static void CheckChanges()
    {
        static ClaudeMeterEvidence[] Witness(ClaudeReadingFact[] f) => f.SelectMany(x =>
        {
            var t = (x.At - Epoch).TotalSeconds;
            return new[] { Proof("measurement", x.Key, t, x.Percent), Proof("watermark", x.Key, t) with { Through = x.At } };
        }).ToArray();
        static JsonElement Change(ClaudeForecastRun r) => Public(r).GetProperty("accounts")[0].GetProperty("ruler")
            .GetProperty("change");
        ClaudeReadingFact[] drop = [Point("z", 0, 0), Point("peak", 4, 80), Point("fall", 8, 40), Point("confirm", 12, 40)];
        var d = Input([Call("before", 2, 800), Call("after", 6, 200)], drop,
            [.. Witness(drop), Proof("alternatives_excluded", "fall-0", 8)]);
        var signal = Change(Run(d));
        Require(signal.GetProperty("basis").GetString() == "H2", "fresh same-pool reversal");
        Equal(signal.GetProperty("alpha").GetProperty("low").GetDouble(), 0.4, "H2 includes new usage at the old scale");
        var bounce = Run(Input([Call("opening", 0.05, 800)], [Point("peak", 0.1, 80), Point("fall", 0.2, 77),
            Point("p", 0.3, 79), Point("q", 0.4, 79), Point("r", 0.5, 80)]));
        Require(!Change(bounce).GetProperty("candidate").GetBoolean(), "a stale bounce is not a change");
        var metadata = Run(Input([Call("fable", 2, 100, Fable)],
            [Point("open", 1, 0, Scoped, 1, "model:Fable", 50), Point("cut", 10, 20, Scoped, 1, "model:Fable", 30)],
            [Proof("metadata", "cut-1", 10) with { State = "subscription" }]));
        Require(Change(metadata).GetProperty("basis").GetString() == "H1", "independent capacity allocation metadata");

        ClaudeReadingFact[] jump = [Point("base", 0, 0, Week), Point("before", 4, 10, Week), Point("jump", 8, 30, Week)];
        ClaudeUsageFact[] rows = [Call("first", 1, 100), Call("second", 6, 50)];
        var unexplained = Run(Input(rows, jump, Witness(jump)));
        Require(Change(unexplained).GetProperty("basis").GetString() == "H3", "old LP cannot pay for jump");
        var channels = jump.Select((x,i) => x with { Channels = new Dictionary<string,double> { ["chat"] = i == 2 ? 5 : 0 } })
            .Append(Point("missing", 12, 30, Week)).ToArray();
        var verified = Proof("independent_debit", "jump-0", 8, 5) with
        { UsageKeys = ["second"], Start = At(4), End = At(8), LimitId = Week, Model = Opus, Tier = "standard" };
        var pending = Input(rows, channels, Witness(channels));
        static JsonElement Reduced(ClaudeForecastRun run) => Model(run, Opus).GetProperty("scenarios")
            .EnumerateArray().Single(x => x.GetProperty("id").GetString() == "capacity_drop").GetProperty("remainingTokens");
        var uncertain = Run(pending);
        var account = Public(uncertain).GetProperty("accounts")[0];
        Require(account.GetProperty("externalUsage").GetProperty("pendingPoints").GetDouble() == 5 &&
            account.GetProperty("ruler").GetProperty("externalPoints").GetProperty("unavailable").GetBoolean() &&
            Reduced(uncertain).GetProperty("unavailable").GetBoolean(), "channel gap retains unresolved counterfactual");
        var trial = Run(pending with { Evidence = [.. pending.Evidence, verified] });
        Equal(Reduced(trial).GetProperty("value").GetDouble(), 350, "H3 uses independent charge keys and old scale");
        Equal(Model(trial, Opus).GetProperty("remainingTokens").GetProperty("value").GetDouble(), 700,
            "capacity scenario cannot rewrite the main estimate");
    }
}
