using Microsoft.Data.Sqlite;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.ClaudeCode.Forecast;
using TokenScope.Core.Forecast;
using TokenScope.Core.Forecast.Adapters;

internal static class ClaudeQuotaAdapterSpecs
{
    private const string Opus = ClaudeModelPricing.CurrentOpus, Fable = "claude-fable-5-2";
    private const string Five = ClaudeQuotaScopes.FiveHour, Week = ClaudeQuotaScopes.WeeklyAll;
    private const string Scoped = ClaudeQuotaScopes.WeeklyScoped, Session = "session";
    private static readonly DateTimeOffset Epoch = new(2026, 12, 24, 16, 42, 0, TimeSpan.Zero);
    private static DateTimeOffset At(int seconds) => Epoch.AddSeconds(seconds);

    public static async Task RunAllAsync()
    {
        ZeroSideAndExactRecovery();
        ZeroTokenSearchCallsReachPoolCalls();
        PartialSideAllocationLeavesResidualGap();
        UncoveredAndRestartedCalls();
        AccountsAndScopes();
        UnattributedCallsRespectModelScope();
        OwnershipAndPayment();
        SettlementGapsAreClippedAtPlanStart();
        await ReadSyntheticLedgerAsync();
    }

    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    private static ClaudeUsageFact Call(string key, int at, long fresh, string model = Opus, string account = "A") =>
        new(key, At(at), At(at), model, "standard", new(fresh, 0, 0, 0, 0))
        {
            Instance = "dir-" + account, AccountKey = account, OrgKey = "org-" + account
        };

    private static ClaudeReadingFact Reading(int at, double? used, string kind = Five, string account = "A") =>
        new($"{account}-{kind}-{at}", $"{account}-{at}", "S2", "dir-" + account,
            At(at), At(at), kind, kind == Five ? Epoch.AddHours(5) : Epoch.AddDays(7), used)
        {
            AccountKey = account, OrgKey = "org-" + account, IsActive = true,
            Scope = kind == Scoped ? "model:Fable" : null, LimitIndex = kind == Scoped ? 2 : null
        };

    private static ClaudeSideFact Side(int at, string kind = "WebSearch", string model = Opus, string account = "A") =>
        new($"side-{account}-{at}", At(at), At(at), account, "org-" + account, kind, model);

    private static ClaudeCostSnapshot State(int at, decimal total, int? received = null) =>
        new(At(at), At(received ?? at), total);

    private static ClaudeForecastInput Input(ClaudeUsageFact[] calls, ClaudeReadingFact[] readings,
        params ClaudeSideFact[] side) => new(At(1200), At(1200))
    {
        Bridges = [new("school", "dir-A", "A", "org-A", "school-id"),
            new("personal", "dir-B", "B", "org-B", "personal-id")],
        Links = [new("la", "dir-A", "A", "org-A", "open", At(-600), At(-600), "fixture"),
            new("lb", "dir-B", "B", "org-B", "open", At(-600), At(-600), "fixture")],
        Profiles = [new("pa", "dir-A", "A", "org-A", "enterprise", "school", At(-500), At(-500)),
            new("pb", "dir-B", "B", "org-B", "max", "personal", At(-500), At(-500))],
        Calls = calls, Readings = readings, SideCalls = side,
        Decisions = calls.Select(c => new ClaudeDecisionFact(c.Key, 1, c.AccountKey, "owner", "test", c.At, c.At))
            .Distinct().ToArray()
    };

    private static ClaudeQuotaEvidence Evidence(ClaudeForecastInput input, ClaudeCostSnapshot[] states,
        params ClaudeLedgerEntry[] ledger) => new(input)
    {
        Messages = input.Calls.ToDictionary(c => c.Key, c => new ClaudeMessageInfo(Session, 0, c.At)),
        SideSessions = input.SideCalls.ToDictionary(s => s.Key, _ => Session),
        CostSessions = [new(Session, true, states, ledger)]
    };

    private static UnifiedPoolInput Pool(ClaudeQuotaEvidence evidence, int asOf = 1200) =>
        ClaudeQuotaAdapter.FromInput(evidence, At(asOf), default).Single();

    private static void ZeroSideAndExactRecovery()
    {
        // The 12-22 reference totals, in a single synthetic 45.3 point transition.
        var input = Input([Call("main", 45, 12_282_500)], [Reading(0, 0), Reading(300, 45.3)]);
        var baseline = ClaudeQuotaAdapter.FromInput(input, At(1200), default).Single();
        var zero = Evidence(input, [State(0, 0), State(20, 0.30m), State(240, 49.13m)],
            new ClaudeLedgerEntry(At(45), At(45), 49.13m));
        var clean = Pool(zero);
        Require(clean.Calls.SequenceEqual(baseline.Calls) && clean.Readings.SequenceEqual(baseline.Readings)
            && clean.Calls.Single().AvailableAt == At(45) && clean.Readings.All(r => r.AvailableAt == r.At),
            "A zero-side session changed the baseline calls, clocks or precision.");
        var unexplained = Pool(Evidence(input, [State(0, 0), State(240, 49.15m)],
            new ClaudeLedgerEntry(At(45), At(45), 49.13m)));
        Require(unexplained.Readings[^1].IsGapBefore && unexplained.Calls.SequenceEqual(clean.Calls),
            "A residual without a side record must be excluded, never billed.");

        var searches = input with { SideCalls = [Side(90), Side(120), Side(150)] };
        var evidence = Evidence(searches, [State(0, 0), State(240, 73.96m, 450)],
            new ClaudeLedgerEntry(At(45), At(45), 49.13m));
        var settled = Pool(evidence);
        var adjustments = settled.Calls.Where(c => c.SideChargeUsd.HasValue).ToArray();
        Require(adjustments.Length == 3 && adjustments.Sum(c => c.SideChargeUsd) == 24.83m
            && adjustments.All(c => c.TotalTokens == 0 && c.AvailableAt == At(450) && c.SideChargeUsd > 0)
            && settled.Readings.All(r => !r.IsGapBefore), "Search reconciliation lost money or also marked a gap.");
        var early = Pool(evidence, 400);
        var missing = Pool(evidence with { CostSessions = [] }, 400);
        Require(early.Calls.SequenceEqual(missing.Calls) && early.Readings.SequenceEqual(missing.Readings)
            && early.Readings[^1].IsGapBefore && early.Calls.All(x => x.SideChargeUsd is null),
            "A future receipt repaired a gap before it was visible.");
        var engine = new UnifiedForecastEngine();
        var forecast = engine.EvaluatePool(settled, At(1200));
        Require(engine.EvaluatePool(clean, At(1200)).PoolRoundUsd?.Value == 108.45m
            && forecast.PoolRoundUsd?.Value == 163.27m && forecast.Regime.ActiveSteps == 1
            && forecast.FindModel(Opus)?.UsdPerMillion == 4m
            && engine.EvaluatePool(early, At(400)).PoolRoundUsd is null,
            "Expected $73.96 / 45.3% without changing the token workload or training on the gap.");
    }

    private static void ZeroTokenSearchCallsReachPoolCalls()
    {
        var input = Input(
            [Call("main", 45, 1_000_000), Call("search", 90, 0)],
            [Reading(0, 0), Reading(300, 10)]);
        var evidence = new ClaudeQuotaEvidence(input)
        {
            Messages = new Dictionary<string, ClaudeMessageInfo>
            {
                ["main"] = new(Session, 0, At(45)),
                ["search"] = new(Session, 7, At(90)),
            }
        };
        var pool = Pool(evidence);
        var main = pool.Calls.Single(c => c.FreshInput == 1_000_000);
        var search = pool.Calls.Single(c => c.FreshInput == 0);
        Require(pool.Calls.Count == 2
                && main.WebSearchRequests == 0 && main.SideChargeUsd is null
                && search.TotalTokens == 0 && search.WebSearchRequests == 7
                && search.SideChargeUsd is null && search.Provider == "claude"
                && search.ModelId == Opus && search.AvailableAt == At(90)
                && pool.Readings.All(r => !r.IsGapBefore),
            "A zero-token Claude WebSearch call without SideChargeUsd must survive BuildCalls for engine pricing.");
    }

    private static void PartialSideAllocationLeavesResidualGap()
    {
        var input = Input([Call("main", 45, 1_000_000)],
            [Reading(0, 0), Reading(300, 10), Reading(600, 20), Reading(900, 30)], Side(100), Side(180));
        UnifiedPoolInput Reconcile(ClaudeForecastInput source, decimal closing) => Pool(Evidence(source,
            [State(0, 0), State(120, 4.30m), State(240, 4.50m), State(480, closing)],
            new ClaudeLedgerEntry(At(45), At(45), 4m)));

        var partial = Reconcile(input, 4.52m);
        Require(partial.Calls.Count == 3 && partial.Calls.Sum(c => c.SideChargeUsd) == 0.50m
            && partial.Readings.Single(r => r.At == At(600)).IsGapBefore && !partial.Readings[^1].IsGapBefore,
            "A later unbracketed increase was billed or hidden by two settled side calls.");
        var withinTolerance = Reconcile(input, 4.505m);
        Require(withinTolerance.Readings.All(r => !r.IsGapBefore),
            "The tolerance must apply after summing all successful allocations.");

        // The quarantined call's own 120-second gap ends at 300. Only the residual can flag 600.
        var rejected = Reconcile(input with
        {
            SideCalls = [Side(100), Side(180) with { AccountKey = null, OrgKey = null }]
        }, 4.504m);
        Require(rejected.Calls.Sum(c => c.SideChargeUsd) == 0.30m
            && rejected.Readings.Single(r => r.At == At(600)).IsGapBefore,
            "An allocation rejected for missing ownership consumed the remaining balance.");
    }

    private static void UncoveredAndRestartedCalls()
    {
        ClaudeReadingFact[] readings = [Reading(0, 0), Reading(300, 10), Reading(600, 20), Reading(900, 30)];
        var input = Input([], readings, Side(120), Side(350, "compact"), Side(650, "new-tool"));
        var evidence = Evidence(input, [State(0, 0), State(200, 5), State(400, 1), State(700, 3.25m)],
            new(At(100), At(100), 4), new(At(310), At(310), 1), new(At(550), At(800), 2));
        var pool = Pool(evidence);
        Require(pool.Calls.Count == 2 && pool.Calls[0].SideChargeUsd == 1m
            && pool.Calls[1] is { SideChargeUsd: 0.25m } && pool.Calls[1].AvailableAt == At(800)
            && pool.Readings.Where(x => x.IsGapBefore).Single().At == At(600),
            "A restart must exclude only the crossing call and reset the cumulative ledger baseline.");
        var mixed = Pool(evidence with { CostSessions = [evidence.CostSessions.Single() with { Settleable = false }] });
        Require(mixed.Calls.Count == 0 && mixed.Readings.Count(r => r.IsGapBefore) == 3,
            "Unpriced sessions or unknown side-call kinds bypassed the gap rule.");
        var fetch = Input([], readings, Side(210, "WebFetch"));
        var before = Pool(new ClaudeQuotaEvidence(fetch));
        var after = Pool(Evidence(fetch, [State(0, 0), State(250, 0.003m)]));
        Require(before.Calls.Count == 0 && before.Readings.Count(x => x.IsGapBefore) == 2
            && after.Calls.Single().SideChargeUsd == 0.003m && after.Readings.All(r => !r.IsGapBefore),
            "A WebFetch must either exclude every intersecting interval or settle once.");
        var weighted = Pool(Evidence(Input([], readings, Side(100), Side(110, "compact"), Side(120, "WebFetch")),
            [State(0, 0), State(250, 1.017m)]));
        Require(weighted.Calls.Select(c => c.SideChargeUsd).SequenceEqual(new decimal?[] { 0.113m, 0.9m, 0.004m }),
            "Distribution across kinds changed the bracket total.");
        var unpaired = Pool(Evidence(Input([], readings, Side(100), Side(420), Side(650)),
            [State(200, 2), State(550, 2)]));
        Require(unpaired.Calls.Count == 0 && unpaired.Readings.Count(r => r.IsGapBefore) == 3,
            "Missing opening, zero delta and missing closing snapshots each require a gap.");
    }

    private static void AccountsAndScopes()
    {
        var input = Input([Call("opus", 45, 1_000_000), Call("fable", 70, 250_000, Fable),
                Call("private", 50, 3_000_000, account: "B")],
            [Reading(0, 0), Reading(300, 10), Reading(0, 0, Week), Reading(300, 2, Week),
                Reading(0, 0, Scoped), Reading(300, null, Scoped) with { UsedWeekly = 3, AllowanceWeekly = 25 },
                Reading(0, 0, Five, "B"), Reading(300, 42, Five, "B")],
            Side(110, "compact", Fable), Side(125, account: "B"));
        var evidence = Evidence(input, [State(0, 0), State(200, 7)], new(At(45), At(45), 4), new(At(70), At(70), 2))
            with
            {
                SideSessions = new Dictionary<string, string>
                {
                    [input.SideCalls[0].Key] = Session, [input.SideCalls[1].Key] = "other"
                }
            };
        var pools = ClaudeQuotaAdapter.FromInput(evidence, At(1200), default);
        var personal = pools.Single(p => p.AccountId == "B");
        var school = pools.Single(p => p.AccountId == "A" && p.WindowMinutes == 300);
        var week = pools.Single(p => p.AccountId == "A" && p.PoolKey == Week);
        var scoped = pools.Single(p => p.PoolKey == "weekly_scoped:model:Fable");
        Require(pools.Count == 4 && personal.Readings[^1].IsGapBefore && personal.Readings[^1].UsedPercent == 42
            && personal.Calls.Single().FreshInput == 3_000_000 && school.PlanId != personal.PlanId
            && school.Readings.All(r => r.AccountId == "A" && !r.IsGapBefore) && school.Calls.Count == 3
            && school.Calls.SequenceEqual(week.Calls) && week.WindowMinutes == 10080,
            "Personal and organization readings, charges or gaps crossed pools.");
        Require(scoped.Readings[^1].UsedPercent == 12 && scoped.OverrideRemainingPercent == 88
            && scoped.Calls.Count == 2 && scoped.Calls.All(c => c.ModelId == Fable)
            && scoped.Calls.Sum(c => c.SideChargeUsd) == 1m,
            "Fable did not retain its own quota fraction and model-specific charges.");
    }

    private static void UnattributedCallsRespectModelScope()
    {
        var input = Input([Call("opus", 45, 100), Call("fable", 450, 200, Fable)],
            [Reading(0, 0, Week), Reading(300, 1, Week), Reading(600, 2, Week),
                Reading(0, 0, Scoped), Reading(300, 1, Scoped), Reading(600, 2, Scoped)]) with { Decisions = [] };
        var pools = ClaudeQuotaAdapter.FromInput(input, At(1200), default);
        var week = pools.Single(p => p.PoolKey == Week);
        var scoped = pools.Single(p => p.PoolKey == "weekly_scoped:model:Fable");
        Require(week.Calls.Count == 0 && scoped.Calls.Count == 0 && week.Readings.Count(r => r.IsGapBefore) == 2
            && scoped.Readings.Where(r => r.IsGapBefore).Single().At == At(600),
            "The weekly pool must flag both unowned calls, but only Fable can interrupt its scoped pool.");
    }

    private static void OwnershipAndPayment()
    {
        var desktop = Call("desktop", 50, 100) with { OrgKey = null, Instance = null };
        var input = Input([desktop, Call("paid", 80, 200) with { Billing = "credits" },
                Call("wrap", 90, 300) with { Route = "wrap_up", BilledLimits = [Week] }],
            [Reading(0, 0), Reading(300, 10), Reading(0, 0, Week), Reading(300, 1, Week)]);
        var pools = ClaudeQuotaAdapter.FromInput(input, At(1200), default);
        Require(pools.Single(p => p.PoolKey == Five).Calls.Single().FreshInput == 100
            && pools.Single(p => p.PoolKey == Week).Calls.Sum(c => c.FreshInput) == 400,
            "Unknown route, credits or wrap-up applied to the wrong pool.");

        var one = Input([desktop], [Reading(0, 0), Reading(300, 10)]);
        var two = one with { Links = [.. one.Links, new("other", "old", "A", "elsewhere", "open", At(-50), At(-50), "test")] };
        var ambiguous = Pool(new ClaudeQuotaEvidence(two));
        Require(ambiguous.Calls.Count == 0 && ambiguous.Readings[^1].IsGapBefore,
            "Desktop charge with two possible organizations was guessed.");
        var pending = one with { Decisions = [one.Decisions.Single() with { RecordedAt = At(500) }] };
        var early = Pool(new ClaudeQuotaEvidence(pending), 400);
        var late = Pool(new ClaudeQuotaEvidence(pending));
        Require(early.Calls.Count == 0 && early.Readings[^1].IsGapBefore && late.Calls.Single().AvailableAt == At(500)
            && !late.Readings[^1].IsGapBefore, "Attribution was applied before its decision arrived.");
        var copy = one with { SideCalls = [Side(100) with { AccountKey = null, OrgKey = null }] };
        Require(Pool(Evidence(copy, [])).Readings[^1].IsGapBefore
            && !Pool(new ClaudeQuotaEvidence(copy)).Readings[^1].IsGapBefore,
            "A quarantined side call must have a matching message owner before it can exclude a span.");
        var switchTier = Input([desktop, Call("new", 260, 250)], [Reading(0, 0), Reading(200, 1), Reading(300, 3)],
            Side(60)) with
        {
            Profiles = [.. one.Profiles, new("new-tier", "dir-A", "A", "org-A", "enterprise", "new", At(180), At(180))]
        };
        var current = Pool(new ClaudeQuotaEvidence(switchTier));
        Require(current.PlanId == "enterprise:new" && current.Readings.Count == 2 && current.Calls.Single().FreshInput == 250
            && current.Readings.All(r => !r.IsGapBefore), "A previous tier supplied calls, readings or gaps to the new one.");
        var conflict = Input([Call("same", 50, 10), Call("same", 50, 20)],
            [Reading(0, 0), Reading(300, 5), Reading(600, 10)]);
        var disputed = ClaudeQuotaAdapter.FromInput(conflict, At(1200), default).Single();
        Require(disputed.Calls.Count == 0 && disputed.Readings.Where(r => r.IsGapBefore).Single().At == At(300),
            "A disputed token tuple was either counted or allowed to poison the next clean interval.");
    }

    private static void SettlementGapsAreClippedAtPlanStart()
    {
        var input = Input([], [Reading(0, 0), Reading(200, 1), Reading(300, 3), Reading(400, 5)], Side(150));
        var switched = input with
        {
            Profiles = [.. input.Profiles, new("new-tier", "dir-A", "A", "org-A", "enterprise", "new", At(180), At(180))]
        };
        var missing = Pool(new ClaudeQuotaEvidence(switched));
        Require(missing.Readings.Count == 3 && missing.Readings.Where(r => r.IsGapBefore).Single().At == At(300),
            "The gap from 150 to 270 must still exclude the new tier's interval from 200 to 300.");
        var settled = Pool(Evidence(switched, [State(0, 0), State(170, 0.30m)]));
        Require(settled.Calls.Count == 0 && settled.Readings.All(r => !r.IsGapBefore),
            "A settled charge before the plan switch must stay with the previous tier.");
    }

    private static async Task ReadSyntheticLedgerAsync()
    {
        await using var db = new SqliteConnection("Data Source=:memory:");
        await db.OpenAsync();
        await using var tx = db.BeginTransaction();
        await using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            CREATE TABLE cc_messages(message_key,session_id,observed_at,model,speed,source_path,
                input_tokens,output_tokens,cache_write_5m_tokens,cache_write_1h_tokens,cache_read_tokens,web_search_requests);
            CREATE TABLE cc_message_observations(message_key,first_seen_at,accepted,source_path,origin,
                input_tokens,output_tokens,cache_write_5m_tokens,cache_write_1h_tokens,cache_read_tokens,web_search_requests);
            INSERT INTO cc_messages VALUES
                ('old','s',$old,$model,'standard','a',500000,0,0,0,0,0),
                ('main','s',$now,$model,'standard','a',1000000,0,0,0,0,2),
                ('child','s',$now,$model,'standard','b',250000,0,0,0,0,0),
                ('other','mixed',$now,'deepseek-v4','standard','c',42,0,0,0,0,0);
            INSERT INTO cc_message_observations SELECT message_key,observed_at,1,source_path,'test',
                input_tokens,output_tokens,0,0,0,web_search_requests FROM cc_messages;
            INSERT INTO cc_message_observations VALUES ('main',$later,1,'a','test',1200000,0,0,0,0,8);
            """;
        command.Parameters.AddWithValue("$old", ClaudeQuotaSignalKeys.Format(Epoch.AddDays(-40)));
        command.Parameters.AddWithValue("$now", ClaudeQuotaSignalKeys.Format(At(30)));
        command.Parameters.AddWithValue("$later", ClaudeQuotaSignalKeys.Format(At(1500)));
        command.Parameters.AddWithValue("$model", Opus);
        await command.ExecuteNonQueryAsync();
        var keys = new Dictionary<long, string> { [2] = "main", [3] = "child" };
        var legacy = await ClaudeQuotaSignalStore.ReadUnifiedCostsAsync(db, tx, At(1200), Epoch.AddDays(-35), keys, default);
        Require(legacy.Sessions.Count == 0 && legacy.Messages["main"].WebSearches == 2,
            "A future accepted revision replaced the visible search count or legacy balance.");
        command.Parameters.Clear();
        command.CommandText = """
            CREATE TABLE cc_cost_state_snapshots(id INTEGER PRIMARY KEY,session_id,observed_at,total_cost_usd,recorded_at);
            INSERT INTO cc_cost_state_snapshots VALUES
                (1,'s',$start,2,$start),(2,'s',$end,7.32,$end),(3,'mixed',$end,1,$end);
            """;
        command.Parameters.AddWithValue("$start", ClaudeQuotaSignalKeys.Format(Epoch));
        command.Parameters.AddWithValue("$end", ClaudeQuotaSignalKeys.Format(At(220)));
        await command.ExecuteNonQueryAsync();
        var costs = await ClaudeQuotaSignalStore.ReadUnifiedCostsAsync(db, tx, At(1200), Epoch.AddDays(-35), keys, default);
        var session = costs.Sessions.Single(s => s.Settleable);
        Require(costs.Sessions.Count == 2 && session.Ledger.Sum(x => x.Usd) == 7.02m
            && session.SessionKey == costs.Messages["child"].SessionKey && session.SessionKey == ClaudeQuotaSignalKeys.ShortHash("s"),
            "Full-session ledger omitted old messages, subagents, searches or mixed-provider detection.");
        var input = Input([Call("main", 30, 1_000_000), Call("child", 30, 250_000) with { Subagent = true }],
            [Reading(0, 0), Reading(300, 10)], Side(100));
        var pool = Pool(new ClaudeQuotaEvidence(input)
        {
            Messages = costs.Messages, CostSessions = costs.Sessions,
            SideSessions = new Dictionary<string, string> { [input.SideCalls.Single().Key] = session.SessionKey }
        });
        Require(pool.Calls.Sum(c => c.WebSearchRequests) == 2 && pool.Calls.Sum(c => c.SideChargeUsd) == 0.30m,
            "The main search fee was counted again as a side charge.");
        var longRunning = Pool(new ClaudeQuotaEvidence(input with { SideCalls = [] })
        {
            Messages = costs.Messages,
            CostSessions = [session with { Snapshots = [State(0, 2), State(220, 7.02m)] }]
        });
        Require(longRunning.Readings.All(r => !r.IsGapBefore) && longRunning.Calls.All(c => c.SideChargeUsd is null),
            "A session started before the 35-day cutoff generated a phantom balance.");
    }
}
