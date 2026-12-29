using TokenScope.Core.Accounting;
using TokenScope.Core.Domain;
using TokenScope.Core.Forecast;
using TokenScope.Core.Forecast.Adapters;

internal static class OpenAiQuotaAdapterSpecs
{
    private const string Astra = CodexRateLedger.Astra63; // "gpt-6.3-astra"
    private const string Sol = "gpt-6.2-sol";
    private const string UnlistedModel = "gpt-7-nova";
    private static readonly DateTimeOffset Base = new(2026, 12, 24, 0, 0, 0, TimeSpan.Zero);

    public static Task RunAllAsync()
    {
        UnifiedPoolBuilderSanitizationDedupAndGapCarryForward();
        UnifiedPoolBuilderResetConflictSymmetry();
        OpenAiDualClockNoFutureLeakage();
        OpenAiPassThroughPreservesSeen();
        OpenAiPrimarySecondarySwapAndMultiPoolSeparation();
        OpenAiSameInstantFinerStepConflictAndOverage();
        OpenAiAccountSwitchUnattributedCallRollbackAndLag();
        OpenAiEndToEndUnifiedForecastEvaluation();
        return Task.CompletedTask;
    }

    private static void Require(bool condition, string reason)
    {
        if (!condition)
            throw new InvalidOperationException(reason);
    }

    private static void RequireClose(double actual, double expected, double tol, string what) =>
        Require(Math.Abs(actual - expected) <= tol,
            $"{what}: expected {expected:G} (+/-{tol:G}), got {actual:G}.");

    private static ForecastReading Reading(
        DateTimeOffset at,
        double used,
        DateTimeOffset reset,
        string account = "acct-a",
        string plan = "pro",
        int minutes = 10080,
        string window = "primary",
        string source = "codex_app_server",
        string? session = null,
        DateTimeOffset? fetched = null,
        DateTimeOffset? availableAt = null,
        bool hasNative = true,
        bool isBreak = false,
        double? step = null,
        string limit = "codex") =>
        new(
            At: at,
            Fetched: fetched ?? at,
            Reset: reset,
            Used: used,
            Source: source,
            Account: account,
            Plan: plan,
            Limit: limit,
            Minutes: minutes,
            Window: window,
            Break: isBreak,
            Session: session,
            Step: step,
            HasNativeAccountId: hasNative,
            AvailableAt: availableAt);

    // Exact $20.00 API call for gpt-6.3-astra (Input $8/M, Cached $0.40/M, CacheWrite $10/M, Output $40/M):
    // Fresh 500k ($4) + Cached 5M ($2) + CacheWrite 200k ($2) + Output 300k ($12; includes 100k reasoning) = $20.00.
    private static ForecastCall AstraCall20Usd(
        DateTimeOffset at,
        DateTimeOffset? pairedReset,
        string account = "acct-a",
        bool hasNative = true,
        DateTimeOffset? availableAt = null,
        int scale = 1) =>
        new(
            At: at,
            Model: Astra,
            Tier: "standard",
            Input: 5_700_000L * scale,
            Cached: 5_000_000L * scale,
            Output: 300_000L * scale,
            Reasoning: 100_000L * scale,
            Tokens: 6_000_000L * scale,
            CacheWrite: 200_000L * scale,
            Account: hasNative ? account : null,
            PairedReset: pairedReset,
            Limit: "codex",
            AvailableAt: availableAt)
        {
            HasNativeAccountId = hasNative
        };

    // Exact $10.00 API call for gpt-6.2-sol (Input $2/M, Cached $0.10/M, CacheWrite $2.50/M, Output $10/M):
    // Fresh 1M ($2) + Cached 10M ($1) + CacheWrite 400k ($1) + Output 600k ($6; includes 200k reasoning) = $10.00.
    private static ForecastCall SolCall10Usd(
        DateTimeOffset at,
        DateTimeOffset? pairedReset,
        string account = "acct-a",
        bool hasNative = true,
        DateTimeOffset? availableAt = null) =>
        new(
            At: at,
            Model: Sol,
            Tier: "standard",
            Input: 11_400_000L,
            Cached: 10_000_000L,
            Output: 600_000L,
            Reasoning: 200_000L,
            Tokens: 12_000_000L,
            CacheWrite: 400_000L,
            Account: hasNative ? account : null,
            PairedReset: pairedReset,
            Limit: "codex",
            AvailableAt: availableAt)
        {
            HasNativeAccountId = hasNative
        };

    // -------------------------------------------------------------------------
    // 1. UnifiedPoolBuilder direct contract tests (Section 0.5)
    // -------------------------------------------------------------------------
    private static void UnifiedPoolBuilderSanitizationDedupAndGapCarryForward()
    {
        var reset1 = Base.AddDays(7);
        var reset2 = Base.AddDays(14);
        var asOf = Base.AddHours(4);
        var key = new UnifiedPoolKey("openai", "acct-u", "pro", "codex:7d", "7 天窗口", 10080);

        var t0 = Base.AddMinutes(0);
        var t1 = Base.AddMinutes(10); // same-instant finer-step resolution: 42 (step 1) vs 42.3 (step 0.1)
        var t2 = Base.AddMinutes(20); // integer 45 after 42.3 in same cycle -> must inherit step 0.1
        var t3 = Base.AddMinutes(30); // same-instant conflict: 50 (step 1) vs 54 (step 1) -> discard instant
        var t4 = Base.AddMinutes(40); // retained after discarded t3 -> must inherit gap span crossing (t2, t3]
        var t5 = Base.AddMinutes(50); // NaN / Inf / negative discarded; >100 clamped to 100 (preserving step 0.1)
        var t6 = Base.AddMinutes(60); // late AvailableAt > asOf -> excluded
        var t7 = asOf.AddMinutes(5);  // At > asOf -> excluded

        var readings = new[]
        {
            new UnifiedReading(t0, 10.0, reset1, 1.0, "round", "pro", "acct-u", AvailableAt: t0),
            new UnifiedReading(t1, 42.0, reset1, 1.0, "round", "pro", "acct-u", AvailableAt: t1),
            new UnifiedReading(t1, 42.3, reset1, 0.1, "round", "pro", "acct-u", AvailableAt: t1.AddSeconds(2)),
            new UnifiedReading(t1, 42.3, reset1, 0.1, "round", "pro", "acct-u", AvailableAt: t1.AddSeconds(1)),
            new UnifiedReading(t2, 45.0, reset1, 1.0, "round", "pro", "acct-u", AvailableAt: t2),
            new UnifiedReading(t3, 50.0, reset1, 1.0, "round", "pro", "acct-u", AvailableAt: t3),
            new UnifiedReading(t3, 54.0, reset1, 1.0, "round", "pro", "acct-u", AvailableAt: t3),
            new UnifiedReading(t4, 60.0, reset1, 1.0, "round", "pro", "acct-u", AvailableAt: t4),
            new UnifiedReading(t5, double.NaN, reset1, 1.0, "round", "pro", "acct-u", AvailableAt: t5),
            new UnifiedReading(t5, double.PositiveInfinity, reset1, 1.0, "round", "pro", "acct-u", AvailableAt: t5),
            new UnifiedReading(t5, -3.5, reset1, 1.0, "round", "pro", "acct-u", AvailableAt: t5),
            new UnifiedReading(t5, 101.5, reset1, 1.0, "round", "pro", "acct-u", AvailableAt: t5),
            new UnifiedReading(t6, 15.0, reset2, 1.0, "round", "pro", "acct-u", AvailableAt: asOf.AddSeconds(1)),
            new UnifiedReading(t7, 25.0, reset2, 1.0, "round", "pro", "acct-u", AvailableAt: t7),
        };

        var calls = new[]
        {
            new UnifiedCall(t1.AddMinutes(-2), "openai", Astra, "standard", 1000, 0, 0, 0, 500, AvailableAt: t1),
            new UnifiedCall(t2.AddMinutes(-2), "openai", Astra, "standard", 1000, 0, 0, 0, 500, AvailableAt: asOf.AddSeconds(5)),
            new UnifiedCall(asOf.AddMinutes(1), "openai", Astra, "standard", 1000, 0, 0, 0, 500, AvailableAt: asOf.AddMinutes(1)),
        };

        // Gap span falls inside (t2, t3] — t3 is discarded by conflict, so gap MUST carry forward to t4!
        var spans = new (DateTimeOffset From, DateTimeOffset To)[]
        {
            (t2.AddMinutes(2), t3.AddSeconds(-10))
        };

        var pool = UnifiedPoolBuilder.Build(key, readings, calls, spans, [Astra, Sol, Astra], asOf);

        Require(pool.Readings.Count == 5, $"Expected 5 retained readings (t0,t1,t2,t4,t5), got {pool.Readings.Count}.");
        Require(pool.Readings[0].At == t0 && pool.Readings[0].Step == 0.1 && !pool.Readings[0].IsGapBefore,
            "t0 must inherit cycle finest step 0.1 and have no gap.");
        Require(pool.Readings[1].At == t1 && Math.Abs(pool.Readings[1].UsedPercent - 42.3) < 1e-6
            && pool.Readings[1].Step == 0.1 && pool.Readings[1].AvailableAt == t1.AddSeconds(1),
            "t1 must resolve 42 vs 42.3 to 42.3 (step 0.1) with earliest AvailableAt among agreeing finest duplicates.");
        Require(pool.Readings[2].At == t2 && pool.Readings[2].UsedPercent == 45.0 && pool.Readings[2].Step == 0.1,
            "t2 (integer 45 in a 0.1 cycle) must retain step 0.1.");
        Require(pool.Readings[3].At == t4 && pool.Readings[3].UsedPercent == 60.0 && pool.Readings[3].IsGapBefore,
            "t3 conflict must be discarded and gap span crossing (t2, t3] must carry forward onto t4.");
        Require(pool.Readings[4].At == t5 && pool.Readings[4].UsedPercent == 100.0 && pool.Readings[4].Step == 0.1
            && !pool.Readings[4].IsGapBefore,
            "t5 must drop NaN/Inf/negative, clamp 101.5 -> 100.0 (step 0.1), and carry no spurious gap.");
        Require(pool.Readings.All(r => !r.HasConflict),
            "Value-conflict instants must be discarded instead of emitted as HasConflict readings.");
        Require(pool.OverrideRemainingPercent == 0.0,
            $"OverrideRemainingPercent must be 0 after 101.5 -> 100 clamp, got {pool.OverrideRemainingPercent}.");
        Require(pool.Calls.Count == 1 && pool.Calls[0].At == t1.AddMinutes(-2),
            $"Only 1 causal call may survive dual-clock filtering, got {pool.Calls.Count}.");
        Require(pool.HighlightModelIds.Count == 2,
            $"HighlightModelIds must deduplicate cleanly, got {pool.HighlightModelIds.Count}.");

        // Verify next cycle (reset2) starts with fresh integer step 1.0, and conflict WITHOUT gap span
        // does not fabricate IsGapBefore on the following retained reading.
        var c2t0 = Base.AddDays(8);
        var c2t1 = Base.AddDays(8).AddMinutes(10); // conflict with no gap span
        var c2t2 = Base.AddDays(8).AddMinutes(20);
        var twoCycle = UnifiedPoolBuilder.Build(
            key,
            [
                new UnifiedReading(t0, 38.8, reset1, 1.0, "round", "pro", "acct-u", AvailableAt: t0),
                new UnifiedReading(t1, 42.0, reset1, 1.0, "round", "pro", "acct-u", AvailableAt: t1),
                new UnifiedReading(c2t0, 10.0, reset2, 1.0, "round", "pro", "acct-u", AvailableAt: c2t0),
                new UnifiedReading(c2t1, 15.0, reset2, 1.0, "round", "pro", "acct-u", AvailableAt: c2t1),
                new UnifiedReading(c2t1, 18.0, reset2, 1.0, "round", "pro", "acct-u", AvailableAt: c2t1),
                new UnifiedReading(c2t2, 20.0, reset2, 1.0, "round", "pro", "acct-u", AvailableAt: c2t2),
            ],
            [],
            [],
            [Astra],
            Base.AddDays(9));

        Require(twoCycle.Readings.Count == 4, $"Expected 4 readings across two cycles, got {twoCycle.Readings.Count}.");
        Require(twoCycle.Readings[0].Step == 0.1 && twoCycle.Readings[1].Step == 0.1,
            "Cycle 1 must unify to step 0.1.");
        Require(twoCycle.Readings[2].Step == 1.0 && twoCycle.Readings[3].Step == 1.0,
            "Cycle 2 (integer-only) must stay step 1.0 without inheriting Cycle 1's 0.1.");
        Require(!twoCycle.Readings[3].IsGapBefore,
            "A conflict instant without a gap span or explicit IsGapBefore must not mark the next reading as a gap.");
        RequireClose(twoCycle.OverrideRemainingPercent ?? -1, 80.0, 1e-6, "Cycle 2 remaining percent");
    }

    private static void UnifiedPoolBuilderResetConflictSymmetry()
    {
        var key = new UnifiedPoolKey("openai", "acct-r", "pro", "codex:7d", "7 天窗口", 10080);
        var reset = Base.AddDays(7);
        var resetNext = reset.AddDays(7);
        var t0 = Base;
        var t1 = Base.AddMinutes(10);
        var asOf = Base.AddMinutes(30);
        var prefix = new UnifiedReading(t0, 10.0, reset, 1.0, "round", "pro", "acct-r", AvailableAt: t0);

        UnifiedPoolInput Build(UnifiedReading[] readings) =>
            UnifiedPoolBuilder.Build(key, readings, [], [], [Astra], asOf);

        // Same-instant, same-precision readings with identical usage but ResetAt 7 days apart.
        var first = new UnifiedReading(t1, 40.0, reset, 1.0, "round", "pro", "acct-r", AvailableAt: t1);
        var second = new UnifiedReading(t1, 40.0, resetNext, 1.0, "round", "pro", "acct-r", AvailableAt: t1);
        var forward = Build([prefix, first, second]);
        var swapped = Build([prefix, second, first]);
        var reversed = Build([second, first, prefix]);

        Require(forward.Readings.Count == 2 && swapped.Readings.Count == 2 && reversed.Readings.Count == 2,
            $"ResetAt conflict must keep the prefix plus one deterministic marker, got {forward.Readings.Count}/{swapped.Readings.Count}/{reversed.Readings.Count}.");
        Require(forward.Readings.SequenceEqual(swapped.Readings)
                && forward.Readings.SequenceEqual(reversed.Readings)
                && forward.OverrideRemainingPercent == swapped.OverrideRemainingPercent
                && forward.OverrideRemainingPercent == reversed.OverrideRemainingPercent,
            "ResetAt-conflicted instants must resolve symmetrically regardless of input order.");
        var marker = forward.Readings[1];
        Require(marker.At == t1 && marker.HasConflict && !marker.IsGapBefore
                && marker.UsedPercent == 40.0 && marker.ResetAt == reset.ToUniversalTime()
                && forward.OverrideRemainingPercent == 90.0,
            $"ResetAt conflict must emit a deterministic HasConflict marker and keep OverrideRemainingPercent at 90%, got {marker} / override {forward.OverrideRemainingPercent}.");

        var engine = new UnifiedForecastEngine();
        var forecast = engine.EvaluatePool(forward, asOf);
        Require(forecast.RemainingPercent == 90.0,
            $"Engine must ignore the conflicted marker and keep remaining 90%, got {forecast.RemainingPercent}.");

        // Within the 15-minute tolerance, equal-offset jitter keeps the instant and canonicalizes to earliest UTC reset.
        var jitterEarly = new UnifiedReading(t1, 40.0, reset.ToOffset(TimeSpan.FromHours(8)), 1.0, "round", "pro", "acct-r", AvailableAt: t1);
        var jitterLate = new UnifiedReading(t1, 40.0, reset.AddMinutes(5), 1.0, "round", "pro", "acct-r", AvailableAt: t1);
        var jitterForward = Build([prefix, jitterEarly, jitterLate]);
        var jitterReversed = Build([prefix, jitterLate, jitterEarly]);
        var jitterMarker = jitterForward.Readings[1];
        Require(jitterForward.Readings.Count == 2
                && jitterForward.Readings.SequenceEqual(jitterReversed.Readings)
                && !jitterMarker.HasConflict
                && jitterMarker.ResetAt == reset.ToUniversalTime()
                && jitterMarker.ResetAt?.Offset == TimeSpan.Zero
                && jitterForward.OverrideRemainingPercent == 60.0,
            "Within-tolerance ResetAt jitter must stay valid, order-invariant and use the earliest canonical UTC reset.");

        // A null reset loses deterministically to the valid reset without fabricating a conflict.
        var nullReset = new UnifiedReading(t1, 40.0, null, 1.0, "round", "pro", "acct-r", AvailableAt: t1);
        var nullThenValid = Build([prefix, nullReset, first]);
        var validThenNull = Build([prefix, first, nullReset]);
        Require(nullThenValid.Readings.Count == 2
                && nullThenValid.Readings.SequenceEqual(validThenNull.Readings)
                && !nullThenValid.Readings[1].HasConflict
                && nullThenValid.Readings[1].ResetAt == reset.ToUniversalTime()
                && nullThenValid.OverrideRemainingPercent == 60.0,
            "A valid ResetAt must beat null deterministically without creating a conflict.");

        // Three-way 20-minute spread conflicts in all six permutations.
        var r0 = new UnifiedReading(t1, 40.0, reset, 1.0, "round", "pro", "acct-r", AvailableAt: t1);
        var r10 = new UnifiedReading(t1, 40.0, reset.AddMinutes(10), 1.0, "round", "pro", "acct-r", AvailableAt: t1);
        var r20 = new UnifiedReading(t1, 40.0, reset.AddMinutes(20), 1.0, "round", "pro", "acct-r", AvailableAt: t1);
        UnifiedReading[][] permutations =
        [
            [r0, r10, r20], [r0, r20, r10], [r10, r0, r20],
            [r10, r20, r0], [r20, r0, r10], [r20, r10, r0]
        ];
        UnifiedPoolInput? baseline = null;
        foreach (var permutation in permutations)
        {
            var built = Build([prefix, .. permutation]);
            Require(built.Readings.Count == 2 && built.Readings[1].HasConflict
                    && built.OverrideRemainingPercent == 90.0,
                "3-way 20-minute ResetAt spread must be a conflict in every permutation.");
            if (baseline is null)
            {
                baseline = built;
            }
            else if (baseline is { } expected)
            {
                Require(built.Readings.SequenceEqual(expected.Readings)
                        && built.OverrideRemainingPercent == expected.OverrideRemainingPercent,
                    "3-way ResetAt-conflict permutations must emit identical pools.");
            }
        }
    }

    // -------------------------------------------------------------------------
    // 2. U1: Dual-clock zero future leakage (At > asOf, AvailableAt > asOf, Fetched > asOf)
    // -------------------------------------------------------------------------
    private static void OpenAiDualClockNoFutureLeakage()
    {
        var reset = Base.AddDays(7);
        var t0 = Base;
        var t1 = Base.AddMinutes(10);
        var t2 = Base.AddMinutes(20);
        var asOf = Base.AddMinutes(25);

        var pastReadings = new List<ForecastReading>
        {
            Reading(t0, 0, reset),
            Reading(t1, 2, reset),
            Reading(t2, 4, reset),
        };
        var pastCalls = new List<ForecastCall>
        {
            AstraCall20Usd(t0.AddMinutes(3), reset, scale: 2),
            AstraCall20Usd(t1.AddMinutes(3), reset, scale: 2),
        };

        var futureReadings = new List<ForecastReading>(pastReadings)
        {
            // Future event time with finer precision (must not change past readings' step!)
            Reading(asOf.AddMinutes(5), 6.3, reset),
            // Past event time, but Fetched > asOf (must not leak!)
            Reading(t1.AddMinutes(5), 3.4, reset, fetched: asOf.AddMinutes(1)),
            // Past event time, but AvailableAt > asOf (must not leak!)
            Reading(t2.AddMinutes(1), 5.0, reset, availableAt: asOf.AddSeconds(1)),
            // Future foreign account switch (must not create a pool or gap at asOf!)
            Reading(asOf.AddMinutes(2), 10.0, reset, account: "acct-future"),
        };
        var futureCalls = new List<ForecastCall>(pastCalls)
        {
            // Future event time
            AstraCall20Usd(asOf.AddMinutes(2), reset),
            // Past event time, but AvailableAt > asOf
            AstraCall20Usd(t1.AddMinutes(6), reset, availableAt: asOf.AddSeconds(10)),
            // Future unattributed call (must not create a gap at asOf!)
            AstraCall20Usd(asOf.AddMinutes(1), null, hasNative: false),
        };
        var futureGaps = new[] { asOf.AddSeconds(1) };

        var cleanPools = OpenAiQuotaAdapter.FromInput(new ForecastInput(pastReadings, pastCalls, [], []), asOf);
        var pollutedPools = OpenAiQuotaAdapter.FromInput(new ForecastInput(futureReadings, futureCalls, futureGaps, []), asOf);

        Require(cleanPools.Count == 1 && pollutedPools.Count == 1,
            $"Expected 1 pool in both runs, got {cleanPools.Count} vs {pollutedPools.Count}.");
        AssertPoolInputsIdentical(cleanPools[0], pollutedPools[0], "U1 dual-clock invariance");
        Require(cleanPools[0].Readings.All(r => r.Step == 1.0),
            "Future 6.3 reading after asOf must not downgrade past integer readings to step 0.1.");

        var engine = new UnifiedForecastEngine();
        var fClean = engine.EvaluatePool(cleanPools[0], asOf);
        var fPolluted = engine.EvaluatePool(pollutedPools[0], asOf);
        Require(fClean.RemainingPercent == fPolluted.RemainingPercent
            && fClean.PoolRoundUsd == fPolluted.PoolRoundUsd,
            "EvaluatePool output must be bit-identical regardless of future/late-arriving rows.");
    }

    private static void OpenAiPassThroughPreservesSeen()
    {
        var reset = Base.AddDays(7);
        var mixed = Base.AddMinutes(10);
        var interrupted = Base.AddMinutes(20);
        var next = Base.AddMinutes(30);
        var rows = new List<ForecastReading>
        {
            Reading(Base, 0, reset),
            Reading(mixed, 10, reset, plan: "plus"),
            Reading(mixed, 10, reset, fetched: mixed.AddSeconds(20), availableAt: mixed.AddSeconds(5)),
            Reading(interrupted, 20, reset, isBreak: true),
            Reading(interrupted, 20, reset, fetched: interrupted.AddSeconds(5), availableAt: interrupted.AddSeconds(35)),
            Reading(next, 30, reset, fetched: next.AddSeconds(10))
        };

        // OpenAiCycles drops both ambiguous instants, so check the receipt before that decision.
        var prepared = OpenAiQuotaAdapter.PrepareForOpenAiCycles(rows, "pro");
        Require(prepared.MetaByAt[mixed].AvailableAt == mixed.AddSeconds(20)
            && prepared.MetaByAt[interrupted].AvailableAt == interrupted.AddSeconds(35),
            "A foreign plan or break row replaced the actual fetch or availability time of a pass-through reading.");
        var pool = OpenAiQuotaAdapter.FromInput(new ForecastInput(rows, [], [], []), next.AddMinutes(1)).Single();
        Require(pool.Readings.Count == 2 && pool.Readings[^1].IsGapBefore
            && pool.Readings[^1].At == next && pool.Readings[^1].AvailableAt == next.AddSeconds(10),
            "Pass-through metadata changed cycle gaps or the next reading's receipt.");
    }

    // -------------------------------------------------------------------------
    // 3. O1: primary/secondary mid-stream swap + multi-pool / multi-account isolation
    // -------------------------------------------------------------------------
    private static void OpenAiPrimarySecondarySwapAndMultiPoolSeparation()
    {
        var reset7d = Base.AddDays(7);
        var reset5h = Base.AddHours(5);
        var resetB = Base.AddDays(6);

        var readings = new List<ForecastReading>
        {
            // First half: primary = 10080 (7d), secondary = 300 (5h)
            Reading(Base.AddMinutes(0),  0, reset7d, "acct-a", "pro", 10080, "primary"),
            Reading(Base.AddMinutes(0),  0, reset5h, "acct-a", "pro", 300,   "secondary"),
            Reading(Base.AddMinutes(10), 2, reset7d, "acct-a", "pro", 10080, "primary"),
            Reading(Base.AddMinutes(10), 8, reset5h, "acct-a", "pro", 300,   "secondary"),

            // Second half: primary and secondary SWAP slots!
            Reading(Base.AddMinutes(20), 4,  reset7d, "acct-a", "pro", 10080, "secondary"),
            Reading(Base.AddMinutes(20), 16, reset5h, "acct-a", "pro", 300,   "primary"),
            Reading(Base.AddMinutes(30), 6,  reset7d, "acct-a", "pro", 10080, "secondary"),
            Reading(Base.AddMinutes(30), 24, reset5h, "acct-a", "pro", 300,   "primary"),

            // Concurrent distinct account B (plus, 7d) at identical instants -> isolated pool, no A->B->A false gap
            Reading(Base.AddMinutes(0),  0,  resetB, "acct-b", "plus", 10080, "primary"),
            Reading(Base.AddMinutes(10), 10, resetB, "acct-b", "plus", 10080, "primary"),
            Reading(Base.AddMinutes(20), 20, resetB, "acct-b", "plus", 10080, "primary"),
            Reading(Base.AddMinutes(30), 30, resetB, "acct-b", "plus", 10080, "primary"),

            // Excluded rows: unsupported window (60m), unknown plan, non-native account, non-codex limit
            Reading(Base.AddMinutes(15), 5, Base.AddHours(1), "acct-a", "pro", 60, "primary"),
            Reading(Base.AddMinutes(15), 5, reset7d, "acct-c", "unknown", 10080, "primary"),
            Reading(Base.AddMinutes(15), 5, reset7d, "acct-d", "pro", 10080, "primary", hasNative: false),
            Reading(Base.AddMinutes(15), 5, reset7d, "acct-e", "pro", 10080, "primary", limit: "other_limit"),
        };

        var calls = new List<ForecastCall>
        {
            // Before swap: PairedReset comes from primary (7d)
            AstraCall20Usd(Base.AddMinutes(5),  reset7d, "acct-a", scale: 2),
            // After swap: PairedReset comes from primary (5h)
            AstraCall20Usd(Base.AddMinutes(15), reset5h, "acct-a", scale: 2),
            AstraCall20Usd(Base.AddMinutes(25), reset5h, "acct-a", scale: 2),
            // Account B's own calls
            SolCall10Usd(Base.AddMinutes(5),  resetB, "acct-b"),
            SolCall10Usd(Base.AddMinutes(15), resetB, "acct-b"),
            SolCall10Usd(Base.AddMinutes(25), resetB, "acct-b"),
        };

        var asOf = Base.AddMinutes(35);
        var pools = OpenAiQuotaAdapter.FromInput(new ForecastInput(readings, calls, [], []), asOf);

        Require(pools.Count == 3, $"Expected exactly 3 pools (acct-a 5h, acct-a 7d, acct-b 7d), got {pools.Count}.");

        var a5h = pools.Single(p => p.AccountId == "acct-a" && p.PlanId == "pro" && p.WindowMinutes == 300);
        var a7d = pools.Single(p => p.AccountId == "acct-a" && p.PlanId == "pro" && p.WindowMinutes == 10080);
        var b7d = pools.Single(p => p.AccountId == "acct-b" && p.PlanId == "plus" && p.WindowMinutes == 10080);

        // PoolKey / PoolLabel must NEVER leak AccountId.
        foreach (var p in pools)
        {
            Require(!p.PoolKey.Contains(p.AccountId, StringComparison.Ordinal)
                && !p.PoolLabel.Contains(p.AccountId, StringComparison.Ordinal),
                $"PoolKey/PoolLabel must not contain AccountId: {p.PoolKey} / {p.PoolLabel}.");
        }

        Require(a5h.PoolKey == "codex:5h" && a7d.PoolKey == "codex:7d",
            $"Unexpected pool keys: {a5h.PoolKey}, {a7d.PoolKey}.");
        Require(a5h.Readings.Count == 4 && a5h.Readings.All(r => !r.IsGapBefore),
            $"5h pool must remain continuous across primary/secondary swap (got {a5h.Readings.Count} readings, gaps={a5h.Readings.Count(r => r.IsGapBefore)}).");
        Require(a7d.Readings.Count == 4 && a7d.Readings.All(r => !r.IsGapBefore),
            $"7d pool must remain continuous across primary/secondary swap (got {a7d.Readings.Count} readings, gaps={a7d.Readings.Count(r => r.IsGapBefore)}).");
        Require(a5h.Calls.Count == 3 && a7d.Calls.Count == 3,
            $"All 3 acct-a calls must count into both 5h and 7d pools (got {a5h.Calls.Count} and {a7d.Calls.Count}).");
        Require(b7d.Calls.Count == 3 && b7d.Calls.All(c => c.ModelId == Sol),
            "Account B pool must contain only Account B's calls.");

        // Verify token decomposition on AstraCall20Usd(scale: 2):
        // Input=11.4M, Cached=10M, CacheWrite=400k -> Fresh=1M; Output=600k (Reasoning=200k NOT added).
        var sampleCall = a7d.Calls[0];
        Require(sampleCall.FreshInput == 1_000_000L
            && sampleCall.CachedInput == 10_000_000L
            && sampleCall.CacheWrite5m == 400_000L
            && sampleCall.CacheWrite1h == 0L
            && sampleCall.OutputTokens == 600_000L,
            $"Token decomposition mismatch: Fresh={sampleCall.FreshInput}, Cached={sampleCall.CachedInput}, CW5={sampleCall.CacheWrite5m}, CW1={sampleCall.CacheWrite1h}, Out={sampleCall.OutputTokens}.");
    }

    // -------------------------------------------------------------------------
    // 4. O2 (42 vs 42.3) + same-step conflict discard & gap carry-forward + O6 (>100% clamp)
    // -------------------------------------------------------------------------
    private static void OpenAiSameInstantFinerStepConflictAndOverage()
    {
        var reset = Base.AddDays(7);
        var t0 = Base.AddMinutes(0);
        var t1 = Base.AddMinutes(10); // O2: rollout 42 + app_server 42.3
        var t2 = Base.AddMinutes(20); // Conflict: two rollout readings 50 vs 54 (same step 1.0)
        var t3 = Base.AddMinutes(30); // Retained after conflict -> must carry IsGapBefore = true
        var t4 = Base.AddMinutes(40); // Normal step -> IsGapBefore = false
        var t5 = Base.AddMinutes(50); // O6: 101.5% overage -> clamped to 100%, RemainingPercent = 0

        var readings = new List<ForecastReading>
        {
            Reading(t0, 0, reset, source: "codex_rollout", session: "s1"),
            Reading(t1, 42, reset, source: "codex_rollout", session: "s1"),
            Reading(t1, 42.3, reset, source: "codex_app_server"),
            Reading(t2, 50, reset, source: "codex_rollout", session: "s1"),
            Reading(t2, 54, reset, source: "codex_rollout", session: "s2"),
            Reading(t3, 60, reset, source: "codex_app_server"),
            Reading(t4, 70, reset, source: "codex_app_server"),
            Reading(t5, 101.5, reset, source: "codex_app_server"),
        };

        var calls = new List<ForecastCall>
        {
            AstraCall20Usd(t0.AddMinutes(5), reset, scale: 42),
            AstraCall20Usd(t3.AddMinutes(5), reset, scale: 10),
        };

        var asOf = Base.AddMinutes(60);
        var pools = OpenAiQuotaAdapter.FromInput(new ForecastInput(readings, calls, [], []), asOf);
        Require(pools.Count == 1, $"Expected 1 pool, got {pools.Count}.");

        var pool = pools[0];
        Require(pool.Readings.Count == 5,
            $"Expected 5 retained readings (t0, t1, t3, t4, t5; t2 discarded), got {pool.Readings.Count}.");

        // O2 check
        var r1 = pool.Readings[1];
        Require(r1.At == t1 && Math.Abs(r1.UsedPercent - 42.3) < 1e-6 && r1.Step == 0.1 && !r1.IsGapBefore,
            $"O2 failed: expected (t1, 42.3, step 0.1, no gap), got ({r1.At}, {r1.UsedPercent}, step {r1.Step}, gap={r1.IsGapBefore}).");

        // Same-step conflict discard + gap carry-forward check
        Require(pool.Readings.All(r => r.At != t2), "Conflicting instant t2 must be discarded completely.");
        var r3 = pool.Readings[2];
        var r4 = pool.Readings[3];
        Require(r3.At == t3 && r3.UsedPercent == 60.0 && r3.IsGapBefore,
            "Gap from discarded conflict at t2 must carry forward onto next retained reading t3.");
        Require(r4.At == t4 && r4.UsedPercent == 70.0 && !r4.IsGapBefore,
            "Normal reading t4 after t3 must not carry a spurious gap.");

        // O6 >100% clamp check + end-to-end engine exhaustion check
        var r5 = pool.Readings[4];
        Require(r5.At == t5 && r5.UsedPercent == 100.0 && r5.Step == 0.1,
            $"O6 failed: expected (t5, 100.0, step 0.1), got ({r5.At}, {r5.UsedPercent}, step {r5.Step}).");
        Require(pool.OverrideRemainingPercent == 0.0,
            $"O6 failed: OverrideRemainingPercent must be 0.0, got {pool.OverrideRemainingPercent}.");

        var forecast = new UnifiedForecastEngine().EvaluatePool(pool, asOf);
        Require(forecast.RemainingPercent == 0.0,
            $"O6 engine RemainingPercent must be 0.0, got {forecast.RemainingPercent}.");
        Require(forecast.PoolRoundUsd is { Value: > 0m },
            "Pre-100% clean steps must still calibrate PoolRoundUsd even after hitting 101.5% overage.");
        var astraModel = forecast.FindModel(Astra);
        Require(astraModel is not null && astraModel.LeftUsd == 0m && astraModel.LeftTokens == 0L,
            "Exhausted overage pool must report 0 LeftUsd and 0 LeftTokens.");
    }

    // -------------------------------------------------------------------------
    // 5. O3 (A->B->A), O4 (unattributed call), O5 (42% -> 30% rollback), stale session, PairedReset mismatch
    // -------------------------------------------------------------------------
    private static void OpenAiAccountSwitchUnattributedCallRollbackAndLag()
    {
        var resetA = Base.AddDays(7);
        var resetB = Base.AddDays(6);

        // O3: A -> B -> A
        var aOnlyReadings = new List<ForecastReading>
        {
            Reading(Base.AddMinutes(0),  10, resetA, "acct-a"),
            Reading(Base.AddMinutes(10), 20, resetA, "acct-a"),
            Reading(Base.AddMinutes(40), 35, resetA, "acct-a"),
            Reading(Base.AddMinutes(50), 45, resetA, "acct-a"),
        };
        var aOnlyCalls = new List<ForecastCall>
        {
            AstraCall20Usd(Base.AddMinutes(5),  resetA, "acct-a"),
            AstraCall20Usd(Base.AddMinutes(45), resetA, "acct-a"),
        };
        var abaReadings = new List<ForecastReading>(aOnlyReadings)
        {
            Reading(Base.AddMinutes(20), 5,  resetB, "acct-b"),
            Reading(Base.AddMinutes(30), 15, resetB, "acct-b"),
        };
        var abaCalls = new List<ForecastCall>(aOnlyCalls)
        {
            SolCall10Usd(Base.AddMinutes(25), resetB, "acct-b"),
        };

        var asOf = Base.AddMinutes(60);
        var poolWithoutB = OpenAiQuotaAdapter.FromInput(new ForecastInput(aOnlyReadings, aOnlyCalls, [], []), asOf)
            .Single(p => p.AccountId == "acct-a");
        var poolsWithB = OpenAiQuotaAdapter.FromInput(new ForecastInput(abaReadings, abaCalls, [], []), asOf);
        var poolAWithB = poolsWithB.Single(p => p.AccountId == "acct-a");
        var poolB = poolsWithB.Single(p => p.AccountId == "acct-b");

        Require(poolAWithB.Readings.Count == poolWithoutB.Readings.Count
            && poolAWithB.Calls.SequenceEqual(poolWithoutB.Calls)
            && poolAWithB.OverrideRemainingPercent == poolWithoutB.OverrideRemainingPercent,
            "O3 failed: A pool readings count, calls, and remaining% must match the no-B baseline.");
        for (int i = 0; i < poolAWithB.Readings.Count; i++)
        {
            var expected = i == 2 ? poolWithoutB.Readings[i] with { IsGapBefore = true } : poolWithoutB.Readings[i];
            Require(poolAWithB.Readings[i] == expected,
                $"O3 failed at reading {i}: expected {expected}, got {poolAWithB.Readings[i]}.");
        }
        Require(poolB.Readings.Count == 2 && poolB.Readings.All(r => !r.IsGapBefore),
            "O3 failed: B pool must stay clean with no spurious gaps.");

        // O4: Unattributed call between t1 and t2 marks ONLY t2 as gap and is excluded from calls.
        var o4Readings = new List<ForecastReading>
        {
            Reading(Base.AddMinutes(0),  0,  resetA),
            Reading(Base.AddMinutes(10), 10, resetA),
            Reading(Base.AddMinutes(20), 20, resetA),
            Reading(Base.AddMinutes(30), 30, resetA),
        };
        var o4Calls = new List<ForecastCall>
        {
            AstraCall20Usd(Base.AddMinutes(5),  resetA),
            AstraCall20Usd(Base.AddMinutes(15), null, hasNative: false), // unattributed!
            AstraCall20Usd(Base.AddMinutes(25), resetA),
        };
        var o4Pool = OpenAiQuotaAdapter.FromInput(new ForecastInput(o4Readings, o4Calls, [], []), asOf).Single();
        Require(o4Pool.Calls.Count == 2,
            $"O4 failed: unattributed call must not enter pool.Calls (got {o4Pool.Calls.Count}).");
        Require(!o4Pool.Readings[0].IsGapBefore
            && !o4Pool.Readings[1].IsGapBefore
            && o4Pool.Readings[2].IsGapBefore
            && !o4Pool.Readings[3].IsGapBefore,
            "O4 failed: ONLY the reading immediately after the unattributed call may have IsGapBefore = true.");

        // O5: Corroborated partial rollback 42% -> 30% marks 30% with IsGapBefore = true.
        var o5Readings = new List<ForecastReading>
        {
            Reading(Base.AddMinutes(0),  0,  resetA, source: "codex_app_server"),
            Reading(Base.AddMinutes(10), 42, resetA, source: "codex_app_server"),
            Reading(Base.AddMinutes(20), 30, resetA, source: "codex_app_server"), // trigger
            Reading(Base.AddMinutes(25), 30, resetA, source: "codex_app_server"), // corroborator
            Reading(Base.AddMinutes(35), 36, resetA, source: "codex_app_server"),
        };
        var o5Pool = OpenAiQuotaAdapter.FromInput(new ForecastInput(o5Readings, [], [], []), asOf).Single();
        var rollbackReading = o5Pool.Readings.Single(r => r.UsedPercent == 30.0);
        var postRollback = o5Pool.Readings.Single(r => r.UsedPercent == 36.0);
        Require(rollbackReading.IsGapBefore,
            "O5 failed: corroborated partial rollback reading (30%) must carry IsGapBefore = true.");
        Require(!postRollback.IsGapBefore,
            "O5 failed: normal reading after rollback (36%) must have IsGapBefore = false.");
        RequireClose(o5Pool.OverrideRemainingPercent ?? -1, 64.0, 1e-6, "O5 remaining percent");

        // Stale session lag (ResumesPlateau): session s2 reports stale 35% within 1 min while s1 resumes 42%.
        var staleReadings = new List<ForecastReading>
        {
            Reading(Base.AddMinutes(0),  0,  resetA, source: "codex_rollout", session: "s1"),
            Reading(Base.AddMinutes(10), 42, resetA, source: "codex_rollout", session: "s1"),
            Reading(Base.AddMinutes(10).AddSeconds(20), 35, resetA, source: "codex_rollout", session: "s2"),
            Reading(Base.AddMinutes(10).AddSeconds(40), 42, resetA, source: "codex_rollout", session: "s1"),
            Reading(Base.AddMinutes(20), 48, resetA, source: "codex_rollout", session: "s1"),
        };
        var stalePool = OpenAiQuotaAdapter.FromInput(new ForecastInput(staleReadings, [], [], []), asOf).Single();
        Require(stalePool.Readings.Count == 3
            && stalePool.Readings.All(r => r.UsedPercent != 35.0)
            && stalePool.Readings.All(r => !r.IsGapBefore),
            "Stale rollout report from a foreign session must be skipped cleanly without creating a gap.");

        // PairedReset mismatch on primary-matching pool (7d) creates gap & drops call, while secondary (5h) keeps by time.
        var reset5h = Base.AddHours(5);
        var mismatchReadings = new List<ForecastReading>
        {
            Reading(Base.AddMinutes(0),  0,  resetA,  "acct-a", "pro", 10080, "primary"),
            Reading(Base.AddMinutes(0),  0,  reset5h, "acct-a", "pro", 300,   "secondary"),
            Reading(Base.AddMinutes(10), 10, resetA,  "acct-a", "pro", 10080, "primary"),
            Reading(Base.AddMinutes(10), 20, reset5h, "acct-a", "pro", 300,   "secondary"),
            Reading(Base.AddMinutes(20), 20, resetA,  "acct-a", "pro", 10080, "primary"),
            Reading(Base.AddMinutes(20), 40, reset5h, "acct-a", "pro", 300,   "secondary"),
        };
        var mismatchCalls = new List<ForecastCall>
        {
            AstraCall20Usd(Base.AddMinutes(5),  resetA.AddDays(-7), "acct-a"), // stale/wrong PairedReset!
            AstraCall20Usd(Base.AddMinutes(15), resetA,             "acct-a"),
        };
        var mismatchPools = OpenAiQuotaAdapter.FromInput(new ForecastInput(mismatchReadings, mismatchCalls, [], []), asOf);
        var m7d = mismatchPools.Single(p => p.WindowMinutes == 10080);
        var m5h = mismatchPools.Single(p => p.WindowMinutes == 300);
        Require(m7d.Calls.Count == 1 && m7d.Readings[1].IsGapBefore && !m7d.Readings[2].IsGapBefore,
            "Mismatched PairedReset on primary-matching pool must drop call and mark gap on the next reading.");
        Require(m5h.Calls.Count == 2 && m5h.Readings.All(r => !r.IsGapBefore),
            "Non-primary window pool must assign calls by time without failing on primary's PairedReset.");
    }

    // -------------------------------------------------------------------------
    // 6. End-to-end OpenAiQuotaAdapter -> UnifiedForecastEngine.EvaluatePool
    // -------------------------------------------------------------------------
    private static void OpenAiEndToEndUnifiedForecastEvaluation()
    {
        // True full-round capacity = $2,000 -> 2.0% per $40.00 API spend across 10 steps (0% -> 20%).
        // Includes mixed Astra + Sol calls, an unlisted new model (gpt-7-nova), and a reset drift inside the same Round.
        var reset0 = Base.AddDays(7);
        var readings = new List<ForecastReading>
        {
            Reading(Base, 0.0, reset0, "acct-e2e", "pro", 10080, "primary"),
        };
        var calls = new List<ForecastCall>();

        var t = Base;
        for (int step = 1; step <= 10; step++)
        {
            t = t.AddMinutes(15);
            // Introduce a gentle 10-minute reset drift on step 6 (within the same round).
            var stepReset = step >= 6 ? reset0.AddMinutes(10) : reset0;
            readings.Add(Reading(t, step * 2.0, stepReset, "acct-e2e", "pro", 10080, "primary"));

            if (step == 5)
            {
                // Include an unlisted new model (~$1.90 under GenericPrior) alongside $40 of Astra + Sol.
                // Section 1.4: adapter must pass unlisted models to the engine rather than aborting the span.
                calls.Add(new ForecastCall(
                    At: t.AddMinutes(-8),
                    Model: UnlistedModel,
                    Tier: "standard",
                    Input: 1_200_000L,
                    Cached: 1_000_000L,
                    Output: 100_000L,
                    Reasoning: 0L,
                    Tokens: 1_300_000L,
                    CacheWrite: 0L,
                    Account: "acct-e2e",
                    PairedReset: stepReset,
                    Limit: "codex")
                {
                    HasNativeAccountId = true
                });
                calls.Add(AstraCall20Usd(t.AddMinutes(-5), stepReset, "acct-e2e", scale: 1));
                calls.Add(SolCall10Usd(t.AddMinutes(-3), stepReset, "acct-e2e"));
                calls.Add(SolCall10Usd(t.AddMinutes(-2), stepReset, "acct-e2e"));
            }
            else if (step % 2 == 0)
            {
                // $20 Astra + 2 x $10 Sol = $40
                calls.Add(AstraCall20Usd(t.AddMinutes(-8), stepReset, "acct-e2e", scale: 1));
                calls.Add(SolCall10Usd(t.AddMinutes(-5), stepReset, "acct-e2e"));
                calls.Add(SolCall10Usd(t.AddMinutes(-2), stepReset, "acct-e2e"));
            }
            else
            {
                // $40 Astra
                calls.Add(AstraCall20Usd(t.AddMinutes(-5), stepReset, "acct-e2e", scale: 2));
            }
        }

        var asOf = t.AddMinutes(5);
        var pools = OpenAiQuotaAdapter.FromInput(new ForecastInput(readings, calls, [], []), asOf);
        Require(pools.Count == 1, $"Expected 1 E2E pool, got {pools.Count}.");

        var pool = pools[0];
        // All readings in the same round must carry the unified MaxReset (reset0 + 10m).
        Require(pool.Readings.All(r => r.ResetAt == reset0.AddMinutes(10)),
            "All readings in the same OpenAI Round must share the round's unified MaxReset.");

        var engine = new UnifiedForecastEngine();
        var forecast = engine.EvaluatePool(pool, asOf);

        Require(forecast.Provider == "openai" && forecast.PoolKey == "codex:7d",
            $"Unexpected provider/poolKey: {forecast.Provider} / {forecast.PoolKey}.");
        RequireClose(forecast.RemainingPercent, 80.0, 1e-6, "E2E RemainingPercent");
        Require(forecast.PoolRoundUsd is { Value: >= 1750m and <= 2250m },
            $"E2E PoolRoundUsd expected in [$1750, $2250], got {forecast.PoolRoundUsd?.Value}.");

        var astra = forecast.FindModel(Astra);
        var sol = forecast.FindModel(Sol);
        var nova = forecast.FindModel(UnlistedModel);

        Require(astra is not null && astra.RoundUsd.Value is >= 1750m and <= 2250m
            && astra.RoundTokens > 0 && astra.LeftTokens > 0,
            $"E2E Astra forecast out of bounds: {astra?.RoundUsd.Value}.");
        Require(sol is not null && sol.RoundUsd.Value is >= 1600m and <= 2400m
            && sol.RoundTokens > 0 && sol.LeftTokens > 0,
            $"E2E Sol forecast out of bounds: {sol?.RoundUsd.Value}.");
        Require(nova is not null && nova.PriceTier == ForecastPriceTier.UnlistedPrior && nova.RoundUsd.Value > 0m,
            $"E2E unlisted model {UnlistedModel} must be retained with UnlistedPrior instead of dropped.");
    }

    private static void AssertPoolInputsIdentical(UnifiedPoolInput expected, UnifiedPoolInput actual, string context)
    {
        Require(expected.ProviderId == actual.ProviderId
            && expected.AccountId == actual.AccountId
            && expected.PlanId == actual.PlanId
            && expected.PoolKey == actual.PoolKey
            && expected.PoolLabel == actual.PoolLabel
            && expected.WindowMinutes == actual.WindowMinutes
            && expected.OverrideRemainingPercent == actual.OverrideRemainingPercent,
            $"{context}: pool header/remaining mismatch.");
        Require(expected.HighlightModelIds.SequenceEqual(actual.HighlightModelIds),
            $"{context}: HighlightModelIds mismatch.");
        Require(expected.Readings.SequenceEqual(actual.Readings),
            $"{context}: Readings mismatch ({expected.Readings.Count} vs {actual.Readings.Count}).");
        Require(expected.Calls.SequenceEqual(actual.Calls),
            $"{context}: Calls mismatch ({expected.Calls.Count} vs {actual.Calls.Count}).");
    }
}
