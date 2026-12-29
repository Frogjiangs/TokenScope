using TokenScope.Core.Analytics;
using TokenScope.Core.Forecast;
using TokenScope.Core.Forecast.Adapters;
using TokenScope.Core.Hosting;
using TokenScope.Core.T3Code;

// Pure synthetic verification specs for PR-2 GoogleQuotaAdapter (REPORT.md sections 0, 3, 4.3: G1-G7 & U1).
// Covers SHA-256 directory attribution (rejecting plaintext folder comparison), same-account merging vs
// unconfirmed/different-account isolation, standalone ~/.gemini & duplicate-folder fallback, polling-gap
// non-flagging, non-Gemini third-party model filtering, total-only T3 turn proportional splitting,
// causal AvailableAt / GoogleCallsThrough / rename stitching, and end-to-end UnifiedForecastEngine evaluation.
internal static class GoogleQuotaAdapterSpecs
{
    private const string GeminiNeon = "gemini-4-neon-xhigh";
    private const decimal NeonMixUsdPerMillion = 1.92m; // 10% fresh ($3.00) + 80% cached ($0.15) + 10% out ($15.00)
    private static readonly DateTimeOffset Base = new(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);

    public static async Task RunAllAsync()
    {
        Sha256DirectoryAttributionAndMultiInstanceIsolation();
        SameAccountMergeAndUnconfirmedIsolation();
        NonTransitiveAccountMatchesStayIsolated();
        StandaloneGeminiAndDuplicateFolderFallback();
        PollingOutageNeverMarksGap();
        NonGeminiFilteringAndModelNormalization();
        TotalOnlyTurnsProportionalSplitAndEmptyFallback();
        CausalityCallsThroughRenameStitchingAndRawPassThrough();
        await EndToEndReadPoolsAsyncWithObservationStoreAsync();
    }

    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    private static AgPoint Observed(DateTimeOffset at, double used, DateTimeOffset? reset) =>
        new(at, reset, used, 100.0 - used, reset.HasValue ? "observed" : "no_reset");

    private static AgPool WeeklyPool(
        string key,
        AgPoint[] history,
        AgEdge[]? transitions = null,
        string poolName = "Weekly",
        string? groupName = "Gemini Models",
        string mappingSource = "t3_cache_window_id",
        bool includeCurrent = true,
        AgPoint? last = null) =>
        new(
            key,
            poolName,
            groupName,
            GoogleQuotaAdapter.WeeklyWindowSeconds,
            mappingSource,
            includeCurrent && history.Length > 0 ? history[^1] : null,
            history,
            transitions ?? [],
            [])
        {
            Last = last ?? (history.Length > 0 ? history[^1] : null)
        };

    private static AgPool FiveHourPool(
        string key,
        AgPoint[] history,
        string poolName = "Session",
        string? groupName = "Gemini Models",
        string mappingSource = "t3_cache_window_id") =>
        new(
            key,
            poolName,
            groupName,
            GoogleQuotaAdapter.FiveHourWindowSeconds,
            mappingSource,
            history.Length > 0 ? history[^1] : null,
            history,
            [],
            [])
        {
            Last = history.Length > 0 ? history[^1] : null
        };

    private static AntigravityStepUsage NeonStep(
        string conversationId,
        DateTimeOffset at,
        decimal apiUsd,
        string? model = GeminiNeon)
    {
        decimal millions = apiUsd / NeonMixUsdPerMillion;
        long fresh = (long)Math.Round(millions * 100_000m, MidpointRounding.AwayFromZero);
        long cached = (long)Math.Round(millions * 800_000m, MidpointRounding.AwayFromZero);
        long output = (long)Math.Round(millions * 100_000m, MidpointRounding.AwayFromZero);
        return new AntigravityStepUsage(conversationId, at, model, fresh, cached, output);
    }

    private static AntigravityLedgerSnapshot Ledger(params AntigravityStepUsage[] steps) =>
        AntigravityTranscriptLedger.Snapshot(steps, complete: true, fingerprint: 1);

    private static void WriteSyntheticTranscript(string brainDir, string conversationId)
    {
        var logsDir = Path.Combine(brainDir, conversationId, ".system_generated", "logs");
        Directory.CreateDirectory(logsDir);
        File.WriteAllText(Path.Combine(logsDir, "transcript.jsonl"), "{}\n");
    }

    // -------------------------------------------------------------------------
    // G1: SHA-256 directory mapping (never plaintext!) + multi-instance non-blanking & isolation
    // -------------------------------------------------------------------------
    private static void Sha256DirectoryAttributionAndMultiInstanceIsolation()
    {
        // Known SHA-256 vector for default T3 instance ID "antigravity".
        Require(GoogleQuotaAdapter.FolderOf("antigravity")
                == "ac0a3dfd6dddb20962cecff6ee5fe65e19d3923be20e52c5ab52ff877f7e4c32",
            "FolderOf(\"antigravity\") must match exact lowercase SHA-256 hex digest.");
        Require(!string.Equals(GoogleQuotaAdapter.FolderOf("ag-alpha"), "ag-alpha", StringComparison.OrdinalIgnoreCase),
            "FolderOf must hash instance IDs instead of returning plaintext.");

        var scratch = Directory.CreateTempSubdirectory("tokenscope-gg-sha256-");
        try
        {
            var t3Root = Path.Combine(scratch.FullName, "t3-home");
            var userdata = Path.Combine(t3Root, "userdata");
            Directory.CreateDirectory(userdata);
            File.WriteAllText(Path.Combine(userdata, "settings.json"), """
                {
                  "providerInstances": {
                    "ag-alpha": { "driver": "antigravity", "enabled": true },
                    "ag-beta":  { "driver": "antigravity", "enabled": true },
                    "codex-1":  { "driver": "codex",       "enabled": true }
                  }
                }
                """);

            var providersDir = Path.Combine(userdata, "providers", "antigravity");
            var alphaBrain = Path.Combine(providersDir, GoogleQuotaAdapter.FolderOf("ag-alpha"), "antigravity-acp", "brain");
            var betaBrain = Path.Combine(providersDir, GoogleQuotaAdapter.FolderOf("ag-beta"), "antigravity-acp", "brain");
            // Bogus plaintext directory name: must NEVER match ag-alpha's SHA-256 home!
            var plaintextBrain = Path.Combine(providersDir, "ag-alpha", "antigravity-acp", "brain");

            WriteSyntheticTranscript(alphaBrain, "conv-alpha");
            WriteSyntheticTranscript(betaBrain, "conv-beta");
            WriteSyntheticTranscript(plaintextBrain, "conv-plaintext-trap");

            var slot = AntigravityObservationStore.SourceSlot(t3Root);
            var ownerAlpha = GoogleQuotaAdapter.OwnerOf(slot, "ag-alpha");
            var ownerBeta = GoogleQuotaAdapter.OwnerOf(slot, "ag-beta");

            var instanceHomes = GoogleQuotaAdapter.DiscoverInstanceHomes([t3Root]);
            var conversationHomes = GoogleQuotaAdapter.DiscoverConversationHomes([t3Root]);

            Require(instanceHomes.Count == 2
                    && instanceHomes[ownerAlpha] == GoogleQuotaAdapter.HomeOf(slot, "ag-alpha")
                    && instanceHomes[ownerBeta] == GoogleQuotaAdapter.HomeOf(slot, "ag-beta"),
                "DiscoverInstanceHomes must map Owner digest -> (SourceSlot, SHA-256 Folder) for antigravity instances only.");
            Require(conversationHomes["conv-alpha"] == GoogleQuotaAdapter.HomeOf(slot, "ag-alpha")
                    && conversationHomes["conv-beta"] == GoogleQuotaAdapter.HomeOf(slot, "ag-beta")
                    && conversationHomes["conv-plaintext-trap"].Folder == "ag-alpha"
                    && conversationHomes["conv-plaintext-trap"] != GoogleQuotaAdapter.HomeOf(slot, "ag-alpha"),
                "DiscoverConversationHomes must preserve directory names so only SHA-256 folders match instance homes.");

            // Two distinct accounts (different weekly resets & different capacities: Alpha=$2,400, Beta=$800).
            var resetAlpha = Base.AddDays(7);
            var resetBeta = Base.AddDays(5);
            var ptsAlpha = new List<AgPoint> { Observed(Base, 0.0, resetAlpha) };
            var ptsBeta = new List<AgPoint> { Observed(Base, 0.0, resetBeta) };
            var steps = new List<AntigravityStepUsage>();

            for (int k = 1; k <= 10; k++)
            {
                var t = Base.AddMinutes(15 * k);
                // Alpha: +3% per step on $2,400 round = $72/step; Beta: +3% per step on $800 round = $24/step.
                steps.Add(NeonStep("conv-alpha", t.AddMinutes(-2), 72.00m));
                steps.Add(NeonStep("conv-beta", t.AddMinutes(-2), 24.00m));
                ptsAlpha.Add(Observed(t, 3.0 * k, resetAlpha));
                ptsBeta.Add(Observed(t, 3.0 * k, resetBeta));
            }

            var asOf = Base.AddMinutes(160);
            var view = new AgView(
                [
                    new AgInstance("ephemeral-boot-alpha", "ready", [], [WeeklyPool("pk-a", [.. ptsAlpha])]) { Owner = ownerAlpha },
                    new AgInstance("ephemeral-boot-beta", "ready", [], [WeeklyPool("pk-b", [.. ptsBeta])]) { Owner = ownerBeta }
                ],
                asOf.AddMinutes(17), "complete", []);

            var pools = GoogleQuotaAdapter.FromView(
                view, Ledger([.. steps]), OverviewT3.Missing, null, asOf, instanceHomes, conversationHomes);

            Require(pools.Count == 2, $"Expected 2 distinct weekly pools (zero multi-instance blanking), got {pools.Count}.");

            var poolAlpha = pools.Single(p => p.AccountId == ownerAlpha);
            var poolBeta = pools.Single(p => p.AccountId == ownerBeta);
            Require(poolAlpha.Calls.Count == 10 && poolBeta.Calls.Count == 10,
                $"Calls must partition 10/10 by SHA-256 directory home, got {poolAlpha.Calls.Count}/{poolBeta.Calls.Count}.");
            Require(poolAlpha.AccountId != "ephemeral-boot-alpha" && poolBeta.AccountId != "ephemeral-boot-beta",
                "AccountId must use stable Owner digest, never ephemeral InstanceKey.");

            var engine = new UnifiedForecastEngine();
            var evalAlpha = engine.EvaluatePool(poolAlpha, asOf).FindModel("gemini-4-neon");
            var evalBeta = engine.EvaluatePool(poolBeta, asOf).FindModel("gemini-4-neon");

            Require(evalAlpha is not null && evalAlpha.RoundUsd.Value is >= 2250m and <= 2550m,
                $"Alpha pool must calibrate near $2,400 without Beta bleed, got ${evalAlpha?.RoundUsd.Value}.");
            Require(evalBeta is not null && evalBeta.RoundUsd.Value is >= 740m and <= 860m,
                $"Beta pool must calibrate near $800 without Alpha bleed, got ${evalBeta?.RoundUsd.Value}.");

            // Plaintext-folder call must NOT falsely attribute to Alpha; instead it marks a gap on both pools.
            var withPlaintext = GoogleQuotaAdapter.FromView(
                view,
                Ledger([.. steps, NeonStep("conv-plaintext-trap", Base.AddMinutes(50), 20.00m)]),
                OverviewT3.Missing, null, asOf, instanceHomes, conversationHomes);
            var alphaTrap = withPlaintext.Single(p => p.AccountId == ownerAlpha);
            var betaTrap = withPlaintext.Single(p => p.AccountId == ownerBeta);
            Require(alphaTrap.Calls.Count == 10 && betaTrap.Calls.Count == 10,
                "A call stored under a plaintext instance folder must NOT match SHA-256 instance homes.");
            Require(alphaTrap.Readings.Any(r => r.At == Base.AddMinutes(60) && r.IsGapBefore)
                    && betaTrap.Readings.Any(r => r.At == Base.AddMinutes(60) && r.IsGapBefore),
                "Unmatched plaintext-folder call must mark IsGapBefore on the following reading of both pools.");
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // G2: Confirmed same-account instances merge into 1 shared pool; different or unconfirmed stay isolated
    // -------------------------------------------------------------------------
    private static void SameAccountMergeAndUnconfirmedIsolation()
    {
        var slot1 = "1111111111111111111111111111111111111111111111111111111111111111";
        var slot2 = "2222222222222222222222222222222222222222222222222222222222222222";
        var owner1 = GoogleQuotaAdapter.OwnerOf(slot1, "ag-main");
        var owner2 = GoogleQuotaAdapter.OwnerOf(slot2, "ag-school");
        var home1 = GoogleQuotaAdapter.HomeOf(slot1, "ag-main");
        var home2 = GoogleQuotaAdapter.HomeOf(slot2, "ag-school");
        var instanceHomes = new Dictionary<string, AgInstanceHome> { [owner1] = home1, [owner2] = home2 };
        var convHomes = new Dictionary<string, AgInstanceHome> { ["conv-1"] = home1, ["conv-2"] = home2 };

        // Subcase A: Confirmed same account (reset diff 90s <= 120s, last 3 adjacent readings within 1 step).
        // True shared weekly pool = $2,000; each instance burns half ($30/step each => $60/step = +3%).
        {
            var reset1 = Base.AddDays(7);
            var reset2 = reset1.AddSeconds(90);
            var pts1 = new List<AgPoint> { Observed(Base, 0.0, reset1) };
            var pts2 = new List<AgPoint> { Observed(Base.AddMinutes(1), 0.0, reset2) };
            var pts5h1 = new List<AgPoint> { Observed(Base, 0.0, Base.AddHours(5)) };
            var pts5h2 = new List<AgPoint> { Observed(Base.AddMinutes(1), 0.0, Base.AddHours(5).AddSeconds(60)) };
            var steps = new List<AntigravityStepUsage>();

            for (int k = 1; k <= 10; k++)
            {
                var t = Base.AddMinutes(15 * k);
                steps.Add(NeonStep("conv-1", t.AddMinutes(-4), 30.00m));
                steps.Add(NeonStep("conv-2", t.AddMinutes(-3), 30.00m));
                pts1.Add(Observed(t, 3.0 * k, reset1));
                pts2.Add(Observed(t.AddMinutes(1), 3.0 * k, reset2));
                pts5h1.Add(Observed(t, Math.Min(90.0, 6.0 * k), Base.AddHours(5)));
                pts5h2.Add(Observed(t.AddMinutes(1), Math.Min(90.0, 6.0 * k), Base.AddHours(5).AddSeconds(60)));
            }

            var asOf = Base.AddMinutes(170);
            var view = new AgView(
                [
                    new AgInstance("k1", "ready", [], [FiveHourPool("5h-1", [.. pts5h1]), WeeklyPool("7d-1", [.. pts1])]) { Owner = owner1 },
                    new AgInstance("k2", "ready", [], [FiveHourPool("5h-2", [.. pts5h2]), WeeklyPool("7d-2", [.. pts2])]) { Owner = owner2 }
                ],
                asOf.AddMinutes(17), "complete", []);

            var pools = GoogleQuotaAdapter.FromView(
                view, Ledger([.. steps]), OverviewT3.Missing, null, asOf, instanceHomes, convHomes);

            var expectedAccount = string.CompareOrdinal(owner1, owner2) <= 0 ? owner1 : owner2;
            Require(pools.Count == 2 && pools.All(p => p.AccountId == expectedAccount),
                $"Same-account instances must merge into 1 5h + 1 7d pool under smaller Owner, got count={pools.Count}.");

            var weekly = pools.Single(p => p.WindowMinutes == 10080);
            Require(weekly.Calls.Count == 20,
                $"Merged pool must take exact non-duplicated union of all 20 calls, got {weekly.Calls.Count}.");
            Require(weekly.Readings.All(r => r.AccountId == expectedAccount),
                "All readings in merged pool must carry the unified AccountId so CycleNormalizer does not split.");

            var eval = new UnifiedForecastEngine().EvaluatePool(weekly, asOf).FindModel("gemini-4-neon");
            Require(eval is not null && eval.RoundUsd.Value is >= 1860m and <= 2140m,
                $"Merged same-account pool must recover full ~$2,000/round (not halved ~$1,000), got ${eval?.RoundUsd.Value}.");
        }

        // Subcase B: Different reset timestamps (> 120s apart) -> MUST stay strictly isolated (2 pools).
        {
            var reset1 = Base.AddDays(7);
            var reset2 = reset1.AddSeconds(180);
            var pts1 = new[] { Observed(Base, 10, reset1), Observed(Base.AddMinutes(10), 20, reset1), Observed(Base.AddMinutes(20), 30, reset1) };
            var pts2 = new[] { Observed(Base, 10, reset2), Observed(Base.AddMinutes(10), 20, reset2), Observed(Base.AddMinutes(20), 30, reset2) };
            var view = new AgView(
                [
                    new AgInstance("k1", "ready", [], [WeeklyPool("7d-1", pts1)]) { Owner = owner1 },
                    new AgInstance("k2", "ready", [], [WeeklyPool("7d-2", pts2)]) { Owner = owner2 }
                ],
                Base.AddMinutes(30), "complete", []);

            var pools = GoogleQuotaAdapter.FromView(
                view, AntigravityLedgerSnapshot.Empty, OverviewT3.Missing, null, Base.AddMinutes(30), instanceHomes, convHomes);
            Require(pools.Count == 2, $"Reset diff 180s (>120s) must keep instances isolated (2 pools), got {pools.Count}.");
        }

        // Subcase C: Same reset, but latest reading diverges (> 1 step) -> MUST stay strictly isolated (2 pools).
        {
            var reset = Base.AddDays(7);
            var pts1 = new[] { Observed(Base, 10, reset), Observed(Base.AddMinutes(10), 20, reset), Observed(Base.AddMinutes(20), 30, reset) };
            var pts2 = new[] { Observed(Base, 10, reset), Observed(Base.AddMinutes(10), 20, reset), Observed(Base.AddMinutes(20), 35, reset) };
            var view = new AgView(
                [
                    new AgInstance("k1", "ready", [], [WeeklyPool("7d-1", pts1)]) { Owner = owner1 },
                    new AgInstance("k2", "ready", [], [WeeklyPool("7d-2", pts2)]) { Owner = owner2 }
                ],
                Base.AddMinutes(30), "complete", []);

            var pools = GoogleQuotaAdapter.FromView(
                view, AntigravityLedgerSnapshot.Empty, OverviewT3.Missing, null, Base.AddMinutes(30), instanceHomes, convHomes);
            Require(pools.Count == 2, $"Divergent latest reading (30% vs 35%) must keep instances isolated, got {pools.Count}.");
        }

        // Subcase D: Unconfirmed same account (only 2 matching readings < 3 required) -> MUST stay isolated.
        {
            var reset = Base.AddDays(7);
            var pts1 = new[] { Observed(Base, 10, reset), Observed(Base.AddMinutes(10), 20, reset) };
            var pts2 = new[] { Observed(Base, 10, reset), Observed(Base.AddMinutes(10), 20, reset) };
            var view = new AgView(
                [
                    new AgInstance("k1", "ready", [], [WeeklyPool("7d-1", pts1)]) { Owner = owner1 },
                    new AgInstance("k2", "ready", [], [WeeklyPool("7d-2", pts2)]) { Owner = owner2 }
                ],
                Base.AddMinutes(20), "complete", []);

            var pools = GoogleQuotaAdapter.FromView(
                view, AntigravityLedgerSnapshot.Empty, OverviewT3.Missing, null, Base.AddMinutes(20), instanceHomes, convHomes);
            Require(pools.Count == 2, $"Only 2 matching readings (<3) is unconfirmed and must stay isolated, got {pools.Count}.");
        }
    }

    private static void NonTransitiveAccountMatchesStayIsolated()
    {
        static AgInstance Instance(string owner, int offsetSeconds)
        {
            var reset = Base.AddDays(7).AddSeconds(offsetSeconds);
            var weekly = WeeklyPool(owner, [Observed(Base, 10, reset), Observed(Base.AddMinutes(10), 20, reset),
                Observed(Base.AddMinutes(20), 30, reset)]);
            return new AgInstance(owner, "ready", [], [weekly]) { Owner = owner };
        }

        // The bridge sorts first and matches both endpoints, which are 180 seconds apart.
        var left = Instance("left", 0);
        var bridge = Instance("bridge", 90);
        var right = Instance("right", 180);
        var asOf = Base.AddMinutes(30);
        var homes = new Dictionary<string, AgInstanceHome>
        {
            ["left"] = GoogleQuotaAdapter.HomeOf("slot", "left"),
            ["right"] = GoogleQuotaAdapter.HomeOf("slot", "right")
        };
        var ledger = Ledger(NeonStep("left", Base.AddMinutes(5), 24m), NeonStep("right", Base.AddMinutes(15), 72m));
        IReadOnlyList<UnifiedPoolInput> Pools(params AgInstance[] instances) => GoogleQuotaAdapter.FromView(
            new AgView(instances, asOf, "complete", []), ledger, OverviewT3.Missing, null, asOf, homes, homes);

        Require(Pools(left, bridge).Count == 1 && Pools(bridge, right).Count == 1 && Pools(left, right).Count == 2,
            "The fixture must match each adjacent pair and reject the two endpoints.");
        var pools = Pools(bridge, left, right);
        Require(pools.Count == 2 && pools.All(p => p.Calls.Count == 1)
            && pools.Single(p => p.AccountId == "bridge").Calls[0].At == Base.AddMinutes(5)
            && pools.Single(p => p.AccountId == "right").Calls[0].At == Base.AddMinutes(15),
            "Matching a shared representative merged calls from incompatible endpoint accounts.");
    }

    // -------------------------------------------------------------------------
    // G3 + G6 + Rule 2 cross-root ambiguity: ~/.gemini gap & duplicate folder fallback to T3 Turn Instance
    // -------------------------------------------------------------------------
    private static void StandaloneGeminiAndDuplicateFolderFallback()
    {
        var scratch = Directory.CreateTempSubdirectory("tokenscope-gg-fallback-");
        try
        {
            var root1 = Path.Combine(scratch.FullName, "t3-1");
            var root2 = Path.Combine(scratch.FullName, "t3-2");
            var standaloneGemini = Path.Combine(scratch.FullName, "dot-gemini-brain");
            var slot1 = AntigravityObservationStore.SourceSlot(root1);
            var slot2 = AntigravityObservationStore.SourceSlot(root2);

            // G6: conv-dup appears in BOTH ag-a and ag-b instance folders; conv-gemini lives ONLY in ~/.gemini.
            WriteSyntheticTranscript(
                Path.Combine(root1, "userdata", "providers", "antigravity", GoogleQuotaAdapter.FolderOf("ag-a"), "antigravity-acp", "brain"),
                "conv-dup");
            WriteSyntheticTranscript(
                Path.Combine(root1, "userdata", "providers", "antigravity", GoogleQuotaAdapter.FolderOf("ag-b"), "antigravity-acp", "brain"),
                "conv-dup");
            WriteSyntheticTranscript(
                Path.Combine(root1, "userdata", "providers", "antigravity", GoogleQuotaAdapter.FolderOf("ag-a"), "antigravity-acp", "brain"),
                "conv-also-in-gemini");
            WriteSyntheticTranscript(standaloneGemini, "conv-also-in-gemini");
            WriteSyntheticTranscript(standaloneGemini, "conv-gemini-only");

            var convHomes = GoogleQuotaAdapter.DiscoverConversationHomes([root1], standaloneGemini);
            Require(!convHomes.ContainsKey("conv-dup")
                    && !convHomes.ContainsKey("conv-also-in-gemini")
                    && !convHomes.ContainsKey("conv-gemini-only"),
                "Duplicate-directory conversations and ~/.gemini conversations must be omitted from conversationHomes.");

            var ownerA = GoogleQuotaAdapter.OwnerOf(slot1, "ag-a");
            var ownerB = GoogleQuotaAdapter.OwnerOf(slot1, "ag-b");
            var instanceHomes = new Dictionary<string, AgInstanceHome>
            {
                [ownerA] = GoogleQuotaAdapter.HomeOf(slot1, "ag-a"),
                [ownerB] = GoogleQuotaAdapter.HomeOf(slot1, "ag-b")
            };

            var resetA = Base.AddDays(7);
            var resetB = Base.AddDays(5);
            var ptsA = new[]
            {
                Observed(Base, 0, resetA),
                Observed(Base.AddMinutes(10), 5, resetA),
                Observed(Base.AddMinutes(20), 10, resetA),
                Observed(Base.AddMinutes(30), 15, resetA)
            };
            var ptsB = new[]
            {
                Observed(Base, 0, resetB),
                Observed(Base.AddMinutes(10), 4, resetB),
                Observed(Base.AddMinutes(20), 8, resetB),
                Observed(Base.AddMinutes(30), 12, resetB)
            };
            var view = new AgView(
                [
                    new AgInstance("ka", "ready", [], [WeeklyPool("pa", ptsA)]) { Owner = ownerA },
                    new AgInstance("kb", "ready", [], [WeeklyPool("pb", ptsB)]) { Owner = ownerB }
                ],
                Base.AddMinutes(35), "complete", []);

            // G6: conv-dup falls back to Rule 2 (T3 turn names Instance="ag-b" -> FolderOf("ag-b") -> ownerB).
            // G3: conv-gemini-only has no home & no T3 turn -> unattributable -> gap at Base+15m (marks Base+20m) on BOTH.
            var steps = Ledger(
                NeonStep("conv-dup", Base.AddMinutes(5), 24.00m),
                NeonStep("conv-gemini-only", Base.AddMinutes(15), 24.00m));
            var turns = new OverviewT3(
                [
                    new OverviewTurn("google", "ag-b", "conv-dup", "t1", "id-1", Base.AddMinutes(5), GeminiNeon, 12_500_000m, true)
                ],
                Complete: true);

            var pools = GoogleQuotaAdapter.FromView(view, steps, turns, null, Base.AddMinutes(35), instanceHomes, convHomes);
            var poolA = pools.Single(p => p.AccountId == ownerA);
            var poolB = pools.Single(p => p.AccountId == ownerB);

            Require(poolA.Calls.Count == 0 && poolB.Calls.Count == 1 && poolB.Calls[0].At == Base.AddMinutes(5),
                $"G6 Rule 2 must route conv-dup strictly to ag-b via FolderOf(\"ag-b\"), got A={poolA.Calls.Count}, B={poolB.Calls.Count}.");
            Require(!poolA.Readings.Single(r => r.At == Base.AddMinutes(10)).IsGapBefore
                    && !poolB.Readings.Single(r => r.At == Base.AddMinutes(10)).IsGapBefore,
                "Cleanly Rule-2-attributed call at Base+5m must NOT mark a gap on Base+10m.");
            Require(poolA.Readings.Single(r => r.At == Base.AddMinutes(20)).IsGapBefore
                    && poolB.Readings.Single(r => r.At == Base.AddMinutes(20)).IsGapBefore
                    && !poolA.Readings.Single(r => r.At == Base.AddMinutes(30)).IsGapBefore
                    && !poolB.Readings.Single(r => r.At == Base.AddMinutes(30)).IsGapBefore,
                "G3 ~/.gemini call at Base+15m must mark IsGapBefore ONLY on Base+20m of both pools.");

            // Rule 2 cross-root ambiguity: two T3 roots BOTH have instance ID "antigravity" on DIFFERENT accounts.
            var ownerR1 = GoogleQuotaAdapter.OwnerOf(slot1, "antigravity");
            var ownerR2 = GoogleQuotaAdapter.OwnerOf(slot2, "antigravity");
            var sameIdHomes = new Dictionary<string, AgInstanceHome>
            {
                [ownerR1] = GoogleQuotaAdapter.HomeOf(slot1, "antigravity"),
                [ownerR2] = GoogleQuotaAdapter.HomeOf(slot2, "antigravity")
            };
            var sameIdConvHomes = new Dictionary<string, AgInstanceHome>
            {
                ["conv-r1-exact"] = GoogleQuotaAdapter.HomeOf(slot1, "antigravity")
            };
            var sameIdView = new AgView(
                [
                    new AgInstance("kr1", "ready", [], [WeeklyPool("pr1", ptsA)]) { Owner = ownerR1 },
                    new AgInstance("kr2", "ready", [], [WeeklyPool("pr2", ptsB)]) { Owner = ownerR2 }
                ],
                Base.AddMinutes(35), "complete", []);
            var sameIdSteps = Ledger(
                NeonStep("conv-r1-exact", Base.AddMinutes(5), 24.00m),      // Rule 1 exact (slot1, folder) -> ownerR1
                NeonStep("conv-ambig-rule2", Base.AddMinutes(25), 24.00m)); // Rule 2 folder exists in BOTH roots -> gap!
            var sameIdTurns = new OverviewT3(
                [new OverviewTurn("google", "antigravity", "conv-ambig-rule2", "t2", "id-2", Base.AddMinutes(25), GeminiNeon, 12_500_000m, true)],
                Complete: true);

            var sameIdPools = GoogleQuotaAdapter.FromView(
                sameIdView, sameIdSteps, sameIdTurns, null, Base.AddMinutes(35), sameIdHomes, sameIdConvHomes);
            var pr1 = sameIdPools.Single(p => p.AccountId == ownerR1);
            var pr2 = sameIdPools.Single(p => p.AccountId == ownerR2);
            Require(pr1.Calls.Count == 1 && pr1.Calls[0].At == Base.AddMinutes(5) && pr2.Calls.Count == 0,
                "Rule 1 exact (Slot, Folder) must disambiguate identical instanceIds across two T3 roots, while Rule 2 must not guess.");
            Require(pr1.Readings.Single(r => r.At == Base.AddMinutes(30)).IsGapBefore
                    && pr2.Readings.Single(r => r.At == Base.AddMinutes(30)).IsGapBefore,
                "Cross-root ambiguous Rule 2 Instance must mark IsGapBefore on both pools.");
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // G4: Polling outage (40+ min, AgEdge.Kind == "gap", stale Current == null) MUST NOT mark IsGapBefore
    // -------------------------------------------------------------------------
    private static void PollingOutageNeverMarksGap()
    {
        var reset = Base.AddDays(7);
        var pts = new[]
        {
            Observed(Base, 0.0, reset),
            Observed(Base.AddMinutes(10), 4.0, reset),
            // 40-minute polling gap + conflict/missing polls in between; transcript calls kept running!
            new AgPoint(Base.AddMinutes(30), null, null, null, "conflict"),
            new AgPoint(Base.AddMinutes(35), null, null, null, "missing"),
            Observed(Base.AddMinutes(50), 12.0, reset),
            Observed(Base.AddMinutes(140), 20.0, reset), // 90-minute polling gap
            Observed(Base.AddMinutes(150), 24.0, reset)
        };
        var edges = new[]
        {
            new AgEdge(Base, Base.AddMinutes(10), "rise", 4.0),
            new AgEdge(Base.AddMinutes(10), Base.AddMinutes(50), "gap", null),
            new AgEdge(Base.AddMinutes(50), Base.AddMinutes(140), "gap", null),
            new AgEdge(Base.AddMinutes(140), Base.AddMinutes(150), "rise", 4.0)
        };

        // True weekly pool = $2,000 ($20/point). Calls continue uninterrupted across the 40m & 90m outages.
        var steps = Ledger(
            NeonStep("c1", Base.AddMinutes(5), 80.00m),
            NeonStep("c1", Base.AddMinutes(25), 80.00m),
            NeonStep("c1", Base.AddMinutes(45), 80.00m),
            NeonStep("c1", Base.AddMinutes(95), 160.00m),
            NeonStep("c1", Base.AddMinutes(145), 80.00m));

        // Simulate stale poll (> 17 min since Base+150m): Current is null, only History/Last exist.
        var asOf = Base.AddMinutes(180);
        var view = new AgView(
            [new AgInstance("k-single", "partial", ["stale"], [WeeklyPool("p-outage", pts, edges, includeCurrent: false)]) { Owner = "owner-outage" }],
            null, "partial", ["stale"]);

        var pools = GoogleQuotaAdapter.FromView(view, steps, OverviewT3.Missing, null, asOf);
        Require(pools.Count == 1, $"Pool with stale Current=null must still be emitted, got {pools.Count}.");

        var pool = pools[0];
        Require(pool.Readings.Count == 5, $"Conflict/missing points must be dropped leaving 5 readings, got {pool.Readings.Count}.");
        Require(pool.Readings.All(r => !r.IsGapBefore),
            "Polling outage (AgEdge.Kind == \"gap\") with intact transcript calls MUST NEVER mark IsGapBefore.");
        Require(pool.OverrideRemainingPercent is >= 75.99 and <= 76.01,
            $"Remaining percent must reflect last retained 24% reading (76%), got {pool.OverrideRemainingPercent}.");

        var eval = new UnifiedForecastEngine().EvaluatePool(pool, asOf).FindModel("gemini-4-neon");
        Require(eval is not null && eval.RoundUsd.Value is >= 1860m and <= 2140m,
            $"End-to-end forecast across 40m/90m polling gaps must recover ~$2,000/round, got ${eval?.RoundUsd.Value}.");
    }

    // -------------------------------------------------------------------------
    // G5: Model name normalization + strict exclusion of non-Gemini third-party models (Claude / GPT)
    // -------------------------------------------------------------------------
    private static void NonGeminiFilteringAndModelNormalization()
    {
        var reset = Base.AddDays(7);
        var pts = new List<AgPoint> { Observed(Base, 0.0, reset) };
        var steps = new List<AntigravityStepUsage>();

        // 5 Gemini model spellings from REPORT.md section 3.5 (all accepted & normalized).
        string?[] spellings =
        [
            "Gemini 4 Neon (High)",
            "models/gemini_4_flash_preview_2026-12-01",
            "gemini-3-pro-12-15-latest",
            "gemini-4-neon-minimal-exp",
            "",
            null
        ];

        for (int k = 0; k < spellings.Length; k++)
        {
            var t = Base.AddMinutes(10 * (k + 1));
            steps.Add(NeonStep("conv-g", t.AddMinutes(-2), 48.00m, spellings[k]));
            // Interleaved massive Claude & GPT calls through Antigravity must be completely excluded!
            steps.Add(new AntigravityStepUsage("conv-claude-only", t.AddMinutes(-1), "claude-opus-5-6", 50_000_000, 0, 50_000_000));
            steps.Add(new AntigravityStepUsage("conv-gpt", t.AddMinutes(-1), "gpt-6.3-astra", 50_000_000, 0, 50_000_000));
            pts.Add(Observed(t, 2.0 * (k + 1), reset));
        }

        // Also include an uncovered Claude T3 turn AND a covered conv-claude-only turn with null model
        // (native step already proved conv-claude-only is Claude -> coveredConversations must suppress null-model fallback!).
        var turns = new OverviewT3(
            [
                new OverviewTurn("google", "ag-1", "conv-claude-only", "t1", "id-c1", Base.AddMinutes(15), null, 99_000_000m, true,
                    FreshInput: 99_000_000m, CachedInput: 0m, OutputTokens: 0m),
                new OverviewTurn("google", "ag-1", "conv-t3-claude", "t2", "id-c2", Base.AddMinutes(25), "claude-sonnet-5-5", 88_000_000m, true,
                    FreshInput: 88_000_000m, CachedInput: 0m, OutputTokens: 0m),
                new OverviewTurn("google", "ag-1", "conv-t3-gpt", "t3", "id-g1", Base.AddMinutes(35), "gpt-6.2-sol", 77_000_000m, true,
                    FreshInput: 77_000_000m, CachedInput: 0m, OutputTokens: 0m)
            ],
            Complete: true);

        // Non-Gemini AgPool ("Claude Models") alongside Gemini pool must be excluded.
        var claudeAgPool = WeeklyPool("p-claude-ag", [.. pts], poolName: "Claude Models · Weekly", groupName: "Claude Models", mappingSource: "t3_cache_group_label");
        var geminiAgPool = WeeklyPool("p-gemini-ag", [.. pts]);

        var asOf = Base.AddMinutes(75);
        var view = new AgView(
            [new AgInstance("k1", "ready", [], [claudeAgPool, geminiAgPool]) { Owner = "owner-filter" }],
            asOf.AddMinutes(17), "complete", []);

        var pools = GoogleQuotaAdapter.FromView(view, Ledger([.. steps]), turns, null, asOf);
        Require(pools.Count == 1, $"Non-Gemini AgPool must be excluded leaving 1 Gemini pool, got {pools.Count}.");

        var calls = pools[0].Calls;
        Require(calls.Count == spellings.Length,
            $"Only the {spellings.Length} Gemini calls may enter the pool (zero Claude/GPT leakage), got {calls.Count}.");

        string[] expectedModels =
        [
            "gemini-4-neon",
            "gemini-4-flash",
            "gemini-3-pro",
            "gemini-4-neon",
            "gemini-4-neon",
            "gemini-4-neon"
        ];
        for (int i = 0; i < expectedModels.Length; i++)
        {
            Require(calls[i].ModelId == expectedModels[i],
                $"Spelling #{i} ('{spellings[i]}') expected '{expectedModels[i]}', got '{calls[i].ModelId}'.");
        }

        // Also verify unattributed non-Gemini calls in a multi-instance view NEVER trigger gaps on Gemini pools!
        var view2 = new AgView(
            [
                new AgInstance("k1", "ready", [], [WeeklyPool("p1", [.. pts])]) { Owner = "owner-1" },
                new AgInstance("k2", "ready", [], [WeeklyPool("p2", [Observed(Base, 0, Base.AddDays(4)), Observed(Base.AddMinutes(20), 5, Base.AddDays(4))])]) { Owner = "owner-2" }
            ],
            asOf.AddMinutes(17), "complete", []);
        var claudeOnlySteps = Ledger(
            new AntigravityStepUsage("conv-unknown-claude", Base.AddMinutes(15), "claude-opus-5-6", 10_000_000, 0, 5_000_000));
        var pools2 = GoogleQuotaAdapter.FromView(view2, claudeOnlySteps, OverviewT3.Missing, null, asOf);
        Require(pools2.All(p => p.Readings.All(r => !r.IsGapBefore) && p.Calls.Count == 0),
            "Unattributed non-Gemini (Claude) call must neither enter Gemini pools nor mark IsGapBefore.");
    }

    // -------------------------------------------------------------------------
    // G7: Total-only T3 turns split proportionally by recent 30-day mix (exact sum conservation);
    //     zero reference calls -> mark IsGapBefore instead of guessing
    // -------------------------------------------------------------------------
    private static void TotalOnlyTurnsProportionalSplitAndEmptyFallback()
    {
        var reset = Base.AddDays(7);
        var pts = new[]
        {
            Observed(Base, 0.0, reset),
            Observed(Base.AddMinutes(20), 5.0, reset),
            Observed(Base.AddMinutes(40), 10.0, reset)
        };
        var asOf = Base.AddMinutes(50);
        var view = new AgView(
            [new AgInstance("k1", "ready", [], [WeeklyPool("p1", pts)]) { Owner = "owner-g7" }],
            asOf.AddMinutes(17), "complete", []);

        // Subcase A: 30-day reference call is 10% fresh / 80% cached / 10% output;
        // older (> 30d) call has 100% output and must NOT override the recent 30-day mix.
        {
            var refSteps = Ledger(
                new AntigravityStepUsage("old-conv", asOf.AddDays(-45), GeminiNeon, 0, 0, 50_000_000),
                new AntigravityStepUsage("recent-conv", Base.AddMinutes(5), GeminiNeon, 1_000_000, 8_000_000, 1_000_000));
            var totalOnlyTurns = new OverviewT3(
                [
                    new OverviewTurn("google", "ag-1", "uncovered-conv", "t1", "id-1", Base.AddMinutes(30), GeminiNeon,
                        Known: 1_000_003m, Complete: false, FreshInput: null, CachedInput: null, OutputTokens: null)
                ],
                Complete: true);

            var pool = GoogleQuotaAdapter.FromView(view, refSteps, totalOnlyTurns, null, asOf).Single();
            var splitCall = pool.Calls.Single(c => c.At == Base.AddMinutes(30));
            Require(splitCall.TotalTokens == 1_000_003L
                    && splitCall.FreshInput + splitCall.CachedInput + splitCall.OutputTokens == 1_000_003L,
                $"G7 split must conserve exact total 1,000,003 tokens, got {splitCall.TotalTokens}.");
            Require(Math.Abs(splitCall.FreshInput - 100_000L) <= 1
                    && Math.Abs(splitCall.CachedInput - 800_002L) <= 1
                    && Math.Abs(splitCall.OutputTokens - 100_000L) <= 1,
                $"G7 split must follow recent 30-day 10%/80%/10% mix, got ({splitCall.FreshInput}, {splitCall.CachedInput}, {splitCall.OutputTokens}).");
            Require(splitCall.AvailableAt == Base.AddMinutes(30),
                "Split T3 turn must populate AvailableAt == At.");
            Require(pool.Readings.All(r => !r.IsGapBefore),
                "Successfully split total-only turn must NOT mark IsGapBefore.");
        }

        // Subcase B: ZERO complete-breakdown reference calls -> mark gap on the following reading.
        {
            var totalOnlyTurns = new OverviewT3(
                [
                    new OverviewTurn("google", "ag-1", "uncovered-conv", "t1", "id-1", Base.AddMinutes(30), GeminiNeon,
                        Known: 5_000_000m, Complete: false, FreshInput: null, CachedInput: null, OutputTokens: null)
                ],
                Complete: true);

            var pool = GoogleQuotaAdapter.FromView(view, AntigravityLedgerSnapshot.Empty, totalOnlyTurns, null, asOf).Single();
            Require(pool.Calls.Count == 0,
                $"Total-only turn with zero reference calls must not emit a guessed call, got {pool.Calls.Count}.");
            Require(!pool.Readings.Single(r => r.At == Base.AddMinutes(20)).IsGapBefore
                    && pool.Readings.Single(r => r.At == Base.AddMinutes(40)).IsGapBefore,
                "Total-only turn without reference mix must mark IsGapBefore on the following reading (Base+40m).");
        }
    }

    // -------------------------------------------------------------------------
    // U1 (strict causality at asOf) + GoogleCallsThrough + renamed pool stitching + raw spike/rollback pass-through
    // -------------------------------------------------------------------------
    private static void CausalityCallsThroughRenameStitchingAndRawPassThrough()
    {
        var reset = Base.AddDays(7);
        var asOf = Base.AddMinutes(60);

        // U1: Future readings (including 0.1% step!), future steps (including covering a prior T3 turn's session!),
        // and future T3 turns must produce BIT-FOR-BIT identical output at asOf.
        {
            var basePts = new[]
            {
                Observed(Base, 0.0, reset),
                Observed(Base.AddMinutes(20), 5.0, reset),
                Observed(Base.AddMinutes(40), 10.0, reset),
                Observed(asOf, 15.0, reset)
            };
            var futurePts = basePts.Concat([Observed(asOf.AddMinutes(10), 18.7, reset)]).ToArray();

            var baseSteps = new[] { NeonStep("c-native", Base.AddMinutes(10), 50.00m) };
            var futureSteps = baseSteps.Concat([
                NeonStep("c-t3-only-before-asof", asOf.AddMinutes(5), 50.00m),
                NeonStep("c-native", asOf.AddMinutes(8), 50.00m)
            ]).ToArray();

            var baseTurns = new[]
            {
                new OverviewTurn("google", "ag-1", "c-t3-only-before-asof", "t1", "id-1", Base.AddMinutes(30), GeminiNeon,
                    26_041_667m, true, FreshInput: 2_604_167m, CachedInput: 20_833_333m, OutputTokens: 2_604_167m)
            };
            var futureTurns = baseTurns.Concat([
                new OverviewTurn("google", "ag-1", "c-future", "t2", "id-2", asOf.AddMinutes(15), GeminiNeon,
                    10_000_000m, true, FreshInput: 1_000_000m, CachedInput: 8_000_000m, OutputTokens: 1_000_000m)
            ]).ToArray();

            var baseView = new AgView([new AgInstance("k1", "ready", [], [WeeklyPool("p1", basePts)]) { Owner = "owner-u1" }], null, "complete", []);
            var futureView = new AgView([new AgInstance("k1", "ready", [], [WeeklyPool("p1", futurePts)]) { Owner = "owner-u1" }], null, "complete", []);

            var outBase = GoogleQuotaAdapter.FromView(baseView, Ledger(baseSteps), new OverviewT3(baseTurns, true), null, asOf).Single();
            var outFuture = GoogleQuotaAdapter.FromView(futureView, Ledger(futureSteps), new OverviewT3(futureTurns, true), null, asOf).Single();

            Require(outBase.Readings.SequenceEqual(outFuture.Readings)
                    && outBase.Calls.SequenceEqual(outFuture.Calls)
                    && outBase.OverrideRemainingPercent == outFuture.OverrideRemainingPercent,
                "U1 violated: adding future readings/steps/turns after asOf changed output at asOf.");
            Require(outBase.Readings.All(r => r.AvailableAt == r.At && r.AvailableAt <= asOf && r.Step == 1.0)
                    && outBase.Calls.All(c => c.AvailableAt == c.At && c.AvailableAt <= asOf),
                "Every reading and call must carry causal AvailableAt == At <= asOf without future step leakage.");
        }

        // GoogleCallsThrough: readings strictly after callsThrough must be excluded.
        {
            var callsThrough = Base.AddMinutes(40);
            var pts = new[]
            {
                Observed(Base, 0.0, reset),
                Observed(Base.AddMinutes(20), 2.5, reset),
                Observed(callsThrough, 5.0, reset),
                Observed(Base.AddMinutes(55), 45.0, reset) // after GoogleCallsThrough -> excluded!
            };
            var steps = Ledger(
                NeonStep("c1", Base.AddMinutes(10), 50.00m),
                NeonStep("c1", Base.AddMinutes(30), 50.00m));
            var view = new AgView([new AgInstance("k1", "ready", [], [WeeklyPool("p1", pts)]) { Owner = "owner-ct" }], null, "complete", []);

            var pool = GoogleQuotaAdapter.FromView(view, steps, OverviewT3.Missing, callsThrough, asOf).Single();
            Require(pool.Readings.Count == 3 && pool.Readings[^1].At == callsThrough && pool.Readings[^1].UsedPercent == 5.0,
                $"Readings after GoogleCallsThrough must be dropped, got count={pool.Readings.Count}, last={pool.Readings[^1].UsedPercent}%.");
            var eval = new UnifiedForecastEngine().EvaluatePool(pool, asOf).FindModel("gemini-4-neon");
            Require(eval is not null && eval.RoundUsd.Value is >= 1800m and <= 2200m,
                $"Excluding readings > GoogleCallsThrough must keep ~$2,000 calibration intact, got ${eval?.RoundUsd.Value}.");
        }

        // Renamed pool history stitching ("Gemini Models · Weekly" -> "Weekly" t3_cache_window_id)
        // + raw +0.9% spike & mid-cycle rollback pass-through to CycleNormalizer.
        {
            var oldPts = new[]
            {
                Observed(Base, 0.0, reset),
                Observed(Base.AddMinutes(10), 10.9, reset), // +0.9% transient reservation spike (kept raw for CycleNormalizer)
                Observed(Base.AddMinutes(20), 10.0, reset), // settles back to 10.0%
                Observed(Base.AddMinutes(30), 20.0, reset)
            };
            var newPts = new[]
            {
                Observed(Base.AddMinutes(40), 0.0, reset), // mid-cycle rollback with unchanged ResetAt
                Observed(Base.AddMinutes(50), 10.0, reset),
                Observed(Base.AddMinutes(60), 20.0, reset),
                Observed(Base.AddMinutes(70), 30.0, reset)
            };
            var oldPool = WeeklyPool("p-old", oldPts, poolName: "Gemini Models · Weekly", groupName: "Gemini Models", mappingSource: "t3_cache_group_label", includeCurrent: false);
            var newPool = WeeklyPool("p-new", newPts, poolName: "Weekly", groupName: "Gemini Models", mappingSource: "t3_cache_window_id");

            var steps = Ledger(
                NeonStep("c1", Base.AddMinutes(5), 240.00m),
                NeonStep("c1", Base.AddMinutes(25), 240.00m),
                NeonStep("c1", Base.AddMinutes(45), 240.00m),
                NeonStep("c1", Base.AddMinutes(55), 240.00m),
                NeonStep("c1", Base.AddMinutes(65), 240.00m));
            var evalAsOf = Base.AddMinutes(75);
            var view = new AgView([new AgInstance("k1", "ready", [], [oldPool, newPool]) { Owner = "owner-stitch" }], null, "complete", []);

            var pools = GoogleQuotaAdapter.FromView(view, steps, OverviewT3.Missing, null, evalAsOf);
            Require(pools.Count == 1 && pools[0].Readings.Count == 8,
                $"Renamed weekly pool must stitch into 1 pool with 8 raw readings, got pools={pools.Count}, readings={pools[0].Readings.Count}.");
            Require(pools[0].Readings.Any(r => Math.Abs(r.UsedPercent - 10.9) <= 1e-6),
                "Adapter must NOT pre-despike readings (raw +0.9% spike must pass through to CycleNormalizer).");

            var eval = new UnifiedForecastEngine().EvaluatePool(pools[0], evalAsOf).FindModel("gemini-4-neon");
            Require(eval is not null && eval.RoundUsd.Value is >= 2250m and <= 2550m,
                $"Stitched pool with raw spike + mid-cycle rollback must evaluate cleanly near $2,400, got ${eval?.RoundUsd.Value}.");
        }
    }

    // -------------------------------------------------------------------------
    // End-to-end IQuotaProviderAdapter.ReadPoolsAsync + UnifiedForecastEngine.EvaluateProviderAsync
    // -------------------------------------------------------------------------
    private static async Task EndToEndReadPoolsAsyncWithObservationStoreAsync()
    {
        var scratch = Directory.CreateTempSubdirectory("tokenscope-gg-e2e-");
        try
        {
            var t3Root = Path.Combine(scratch.FullName, "t3");
            var userdata = Path.Combine(t3Root, "userdata");
            Directory.CreateDirectory(userdata);
            File.WriteAllText(Path.Combine(userdata, "settings.json"), """
                {
                  "providerInstances": {
                    "inst-one": { "driver": "antigravity", "enabled": true },
                    "inst-two": { "driver": "antigravity", "enabled": true }
                  }
                }
                """);

            var slot = AntigravityObservationStore.SourceSlot(t3Root);
            var revisions = new SnapshotRevisionTracker("gg-e2e");
            var store = new AntigravityObservationStore(Path.Combine(scratch.FullName, "ag-obs"), revisions);
            var t3 = new T3CodeAnalyticsService([t3Root]);

            var asOf = Base.AddHours(3);
            var resetOne = asOf.AddDays(6);
            var resetTwo = asOf.AddDays(4);

            for (int k = 0; k <= 3; k++)
            {
                var at = asOf.AddMinutes(-30 + 10 * k);
                store.Apply(
                    new AgCachePoll(
                        [
                            new AgCacheSource(
                                slot,
                                null,
                                [
                                    new AgCacheInstance("inst-one", at,
                                        [new AgCacheWindow(new AgPoolIdentity("Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds), 5.0 * k, resetOne) { GeminiById = true }],
                                        []),
                                    new AgCacheInstance("inst-two", at,
                                        [new AgCacheWindow(new AgPoolIdentity("Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds), 10.0 * k, resetTwo) { GeminiById = true }],
                                        [])
                                ])
                        ],
                        []),
                    default);
            }

            IQuotaProviderAdapter adapter = new GoogleQuotaAdapter(store, revisions, t3, [t3Root]);
            Require(adapter.ProviderId == "google", $"ProviderId must be 'google', got '{adapter.ProviderId}'.");

            var pools = await adapter.ReadPoolsAsync(asOf, live: true);
            var ownerOne = GoogleQuotaAdapter.OwnerOf(slot, "inst-one");
            var ownerTwo = GoogleQuotaAdapter.OwnerOf(slot, "inst-two");

            Require(pools.Count == 2
                    && pools.Any(p => p.AccountId == ownerOne && p.Readings.Count == 4)
                    && pools.Any(p => p.AccountId == ownerTwo && p.Readings.Count == 4),
                $"ReadPoolsAsync must include both instances' readings up to and including asOf, got {pools.Count} pools.");

            var engine = new UnifiedForecastEngine();
            var snapshot = await engine.EvaluateProviderAsync(adapter, asOf, live: true);
            Require(snapshot.Provider == "google"
                    && snapshot.SchemaVersion == UnifiedForecastContract.SchemaVersion
                    && snapshot.Pools.Count == 2
                    && snapshot.Pools.Single(p => p.AccountId == ownerOne).RemainingPercent == 85.0
                    && snapshot.Pools.Single(p => p.AccountId == ownerTwo).RemainingPercent == 70.0,
                "EvaluateProviderAsync must evaluate both distinct Google pools cleanly end-to-end.");
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }
}
