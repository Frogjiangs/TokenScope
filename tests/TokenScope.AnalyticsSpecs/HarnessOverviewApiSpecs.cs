using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Collectors;
using TokenScope.Core.Configuration;
using TokenScope.Core.Harnesses;
using TokenScope.Core.Hosting;
using TokenScope.Core.Ingestion;
using TokenScope.Core.Monitoring;
using TokenScope.Core.OpenTelemetry;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

public static class HarnessOverviewApiSpecs
{
    private static readonly string[] ExpectedDefaultBootstrapKeys =
    [
        "schemaVersion",
        "bootId",
        "scopeEpoch",
        "snapshotSeq",
        "inputRevisions",
        "asOf",
        "validUntil",
        "coverage",
        "refreshState",
        "refreshPending",
        "reasons",
        "tz",
        "scope",
        "recordedThroughBySource",
        "defaultView",
        "views"
    ];

    private static readonly string[] ExpectedInputRevisionKeys =
    [
        "codex",
        "claude",
        "t3",
        "ag",
        "backfill"
    ];

    private static readonly string[] ExpectedSourceKeys =
    [
        "harnessId",
        "displayName",
        "platformEnv",
        "wslDistro",
        "sourceTier",
        "installState",
        "dedupRole",
        "lastActivityAt",
        "errorCode"
    ];

    public static async Task RunAllAsync()
    {
        await BootstrapZeroBreakageAndOptInHeaderAsync();
        await BootstrapSummaryVisibilityAndSnapshotAsOfAlignmentAsync();
        await HarnessOverviewConservationAndTier4IsolationAsync();
        await HarnessOverviewVisibleSetAndAllRangesActiveCountAsync();
        await HarnessOverviewRangeBoundariesTimezoneAndDstAsync();
        await HarnessOverviewBigIntPrecisionAndMismatchDetectionAsync();
        await HarnessOverviewMixedSourceTierHonestyAsync();
        await HarnessSourcesFilterNotInstalledAndRedactPathsAsync();
        await HarnessSourcesMergeLatestProbeAndHarnessDisabledOverrideAsync();
        await HarnessRescanUnattachedAndRateLimitedAsync();
        await HarnessUnattachedFallbackStoreConcurrentColdReadAndShutdownAsync();
        await HarnessDiscoveryLifecycleAndHostRestartIsolationAsync();
        await OtelSnippetsRedactedWithoutSecretLeakAsync();
        await Auth401AndInvalidQuery400Async();
    }

    private static async Task BootstrapZeroBreakageAndOptInHeaderAsync()
    {
        var fixedNow = new DateTimeOffset(2026, 12, 27, 13, 30, 0, TimeSpan.Zero);
        await using var harness = await ApiWorld.CreateAsync(fixedNow);
        var countingStore = new CountingHarnessUsageStore(harness.HarnessStore);
        await SeedConservationFixturesAsync(harness.HarnessStore, fixedNow);
        harness.Host.AttachHarnessServices(countingStore);
        await harness.StartAsync();

        // 1) Default bootstrap without X-TokenScope-Harnesses header: zero extra fields, zero extra queries, exact 5 inputRevisions.
        var defaultDoc = await harness.GetJsonAsync("overview/bootstrap?tz=UTC");
        AssertExactKeys(defaultDoc, ExpectedDefaultBootstrapKeys, "Default bootstrap keys");
        AssertExactKeys(defaultDoc.GetProperty("inputRevisions"), ExpectedInputRevisionKeys, "Default inputRevisions keys");
        Check(!defaultDoc.TryGetProperty("harnessSummary", out _), "Default bootstrap must not include harnessSummary.");
        Check(countingStore.ReadCallCount == 0, $"Default bootstrap must issue 0 harness store queries, saw {countingStore.ReadCallCount}.");

        // Invalid/non-"1" header values (0, true, duplicate "1", mixed values, comma-joined) must stay strictly zero-impact.
        (string Label, (string Name, string Value)[] Headers)[] rejectedHeaderCases =
        [
            ("X-TokenScope-Harnesses: 0", [("X-TokenScope-Harnesses", "0")]),
            ("X-TokenScope-Harnesses: true", [("X-TokenScope-Harnesses", "true")]),
            ("Duplicate X-TokenScope-Harnesses: 1 + 1", [("X-TokenScope-Harnesses", "1"), ("X-TokenScope-Harnesses", "1")]),
            ("Mixed X-TokenScope-Harnesses: 1 + 0", [("X-TokenScope-Harnesses", "1"), ("X-TokenScope-Harnesses", "0")]),
            ("Comma-joined X-TokenScope-Harnesses: 1,1", [("X-TokenScope-Harnesses", "1,1")])
        ];

        foreach (var (label, headers) in rejectedHeaderCases)
        {
            var rejectedDoc = await harness.GetJsonAsync("overview/bootstrap?tz=UTC", headers);
            AssertExactKeys(rejectedDoc, ExpectedDefaultBootstrapKeys, $"{label} bootstrap keys");
            AssertExactKeys(rejectedDoc.GetProperty("inputRevisions"), ExpectedInputRevisionKeys, $"{label} inputRevisions keys");
            Check(!rejectedDoc.TryGetProperty("harnessSummary", out _), $"{label} must not attach harnessSummary.");
            Check(countingStore.ReadCallCount == 0, $"{label} must issue 0 harness store queries, saw {countingStore.ReadCallCount}.");
        }

        // Snapshot route ignores X-TokenScope-Harnesses: 1 to preserve its exact key contract.
        var snapshotDoc = await harness.GetJsonAsync("overview/snapshot?tz=UTC&view=overview", ("X-TokenScope-Harnesses", "1"));
        Check(!snapshotDoc.TryGetProperty("harnessSummary", out _), "Overview snapshot route must not attach harnessSummary.");
        Check(countingStore.ReadCallCount == 0, "Snapshot route must not query harness store.");

        // 2) Opt-in X-TokenScope-Harnesses: 1 attaches conserved lightweight harnessSummary without changing inputRevisions.
        var optInDoc = await harness.GetJsonAsync("overview/bootstrap?tz=UTC", ("X-TokenScope-Harnesses", "1"));
        AssertExactKeys(
            optInDoc,
            [.. ExpectedDefaultBootstrapKeys, "harnessSummary"],
            "Opt-in bootstrap keys");
        AssertExactKeys(optInDoc.GetProperty("inputRevisions"), ExpectedInputRevisionKeys, "Opt-in inputRevisions keys");
        Check(countingStore.ReadCallCount > 0, "Opt-in bootstrap must query IHarnessUsageStore.");

        var summary = optInDoc.GetProperty("harnessSummary");
        Check(summary.GetProperty("activeHarnessCount").GetInt32() == 3,
            $"Expected 3 active distinct harnesses (t3_code, cursor, aider), got {summary.GetProperty("activeHarnessCount").GetInt32()}.");
        Check(summary.GetProperty("isExactConserved").GetBoolean(), "Opt-in harnessSummary must report isExactConserved=true.");
        Check(ReadTokenBigInt(summary.GetProperty("todayExactTokens")) == 1_000_000,
            "Opt-in todayExactTokens must equal conserved exact total (1,000,000), excluding T4 Aider.");

        var todayByHarness = summary.GetProperty("todayByHarness");
        Check(ReadTokenBigInt(todayByHarness.GetProperty("t3_code")) == 600_000, "todayByHarness.t3_code mismatch.");
        Check(ReadTokenBigInt(todayByHarness.GetProperty("cursor")) == 400_000, "todayByHarness.cursor mismatch.");
        Check(!todayByHarness.TryGetProperty("aider", out _), "Tier 4 Aider estimate must not appear in todayByHarness.");

        // 3) Default request AFTER an opt-in request must have zero pollution and zero extra harness store reads.
        var readsAfterOptIn = countingStore.ReadCallCount;
        var defaultAfterOptIn = await harness.GetJsonAsync("overview/bootstrap?tz=UTC");
        AssertExactKeys(defaultAfterOptIn, ExpectedDefaultBootstrapKeys, "Post-opt-in default bootstrap keys");
        AssertExactKeys(defaultAfterOptIn.GetProperty("inputRevisions"), ExpectedInputRevisionKeys, "Post-opt-in default inputRevisions keys");
        Check(!defaultAfterOptIn.TryGetProperty("harnessSummary", out _),
            "Default bootstrap after an opt-in call must never be polluted with harnessSummary.");
        Check(countingStore.ReadCallCount == readsAfterOptIn,
            $"Default bootstrap after opt-in must issue 0 additional harness store queries, saw {countingStore.ReadCallCount - readsAfterOptIn}.");
    }

    private static async Task BootstrapSummaryVisibilityAndSnapshotAsOfAlignmentAsync()
    {
        // Case A: Single-slot hidden harness (Cursor NotInstalled) must be excluded consistently from
        // todayByHarness, todayExactTokens, and activeHarnessCount while staying conserved.
        {
            var fixedNow = new DateTimeOffset(2026, 12, 27, 13, 30, 0, TimeSpan.Zero);
            await using var harness = await ApiWorld.CreateAsync(fixedNow);
            await harness.HarnessStore.UpsertRegistryEntriesAsync(
            [
                new HarnessRegistryEntry(
                    HarnessIds.T3Code, "windows", "T3 Code",
                    HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.Builtin, HarnessInstallState.Active,
                    HarnessPlatformEnvs.Windows, null, null, fixedNow, fixedNow),
                new HarnessRegistryEntry(
                    HarnessIds.Cursor, "windows", "Cursor",
                    HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.LocalProbe, HarnessInstallState.NotInstalled,
                    HarnessPlatformEnvs.Windows, null, null, fixedNow)
            ]);
            await harness.HarnessStore.UpsertUsageEventsAsync(
            [
                CreateExactEvent("ev-vis-a-t3", HarnessIds.T3Code, BillingProviderIds.OpenAi, fixedNow.AddMinutes(-20), 60_000),
                CreateExactEvent("ev-vis-a-cursor", HarnessIds.Cursor, BillingProviderIds.Anthropic, fixedNow.AddMinutes(-10), 40_000)
            ]);
            harness.Host.AttachHarnessServices(harness.HarnessStore);
            await harness.StartAsync();

            var doc = await harness.GetJsonAsync("overview/bootstrap?tz=UTC", ("X-TokenScope-Harnesses", "1"));
            var summary = doc.GetProperty("harnessSummary");
            var todayByHarness = summary.GetProperty("todayByHarness");
            Check(summary.GetProperty("activeHarnessCount").GetInt32() == 1,
                "Single-slot hidden Cursor must be excluded from activeHarnessCount.");
            Check(ReadTokenBigInt(todayByHarness.GetProperty("t3_code")) == 60_000,
                "Visible t3_code must retain 60,000 exact tokens.");
            Check(!todayByHarness.TryGetProperty("cursor", out _),
                "Single-slot hidden Cursor must be excluded from todayByHarness.");
            Check(ReadTokenBigInt(summary.GetProperty("todayExactTokens")) == 60_000,
                "todayExactTokens must strictly equal Sum(todayByHarness) over the same visible harness set (60,000).");
            Check(summary.GetProperty("isExactConserved").GetBoolean(),
                "Visible-subset summary must report isExactConserved=true when Sum(todayByHarness) == todayExactTokens.");
        }

        // Case B: Windows slot hidden (NotInstalled) + WSL slot still Active -> harness stays visible and conserved.
        {
            var fixedNow = new DateTimeOffset(2026, 12, 27, 13, 30, 0, TimeSpan.Zero);
            await using var harness = await ApiWorld.CreateAsync(fixedNow);
            await harness.HarnessStore.UpsertRegistryEntriesAsync(
            [
                new HarnessRegistryEntry(
                    HarnessIds.T3Code, "windows", "T3 Code",
                    HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.Builtin, HarnessInstallState.Active,
                    HarnessPlatformEnvs.Windows, null, null, fixedNow, fixedNow),
                new HarnessRegistryEntry(
                    HarnessIds.Cursor, "windows", "Cursor",
                    HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.LocalProbe, HarnessInstallState.NotInstalled,
                    HarnessPlatformEnvs.Windows, null, null, fixedNow),
                new HarnessRegistryEntry(
                    HarnessIds.Cursor, "wsl:Ubuntu-24.04", "Cursor",
                    HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.WslProbe, HarnessInstallState.Active,
                    HarnessPlatformEnvs.Wsl, "Ubuntu-24.04", null, fixedNow, fixedNow)
            ]);
            await harness.HarnessStore.UpsertUsageEventsAsync(
            [
                CreateExactEvent("ev-vis-b-t3", HarnessIds.T3Code, BillingProviderIds.OpenAi, fixedNow.AddMinutes(-20), 60_000),
                CreateExactEvent("ev-vis-b-cursor", HarnessIds.Cursor, BillingProviderIds.Anthropic, fixedNow.AddMinutes(-10), 40_000, HarnessPlatformEnvs.Wsl)
            ]);
            harness.Host.AttachHarnessServices(harness.HarnessStore);
            await harness.StartAsync();

            var doc = await harness.GetJsonAsync("overview/bootstrap?tz=UTC", ("X-TokenScope-Harnesses", "1"));
            var summary = doc.GetProperty("harnessSummary");
            var todayByHarness = summary.GetProperty("todayByHarness");
            Check(summary.GetProperty("activeHarnessCount").GetInt32() == 2,
                "Cursor with hidden Windows slot + active WSL slot must remain counted in activeHarnessCount.");
            Check(ReadTokenBigInt(todayByHarness.GetProperty("t3_code")) == 60_000, "t3_code mismatch.");
            Check(ReadTokenBigInt(todayByHarness.GetProperty("cursor")) == 40_000,
                "Cursor with active WSL slot must remain in todayByHarness.");
            Check(ReadTokenBigInt(summary.GetProperty("todayExactTokens")) == 100_000,
                "todayExactTokens must equal 100,000 when both t3_code and WSL Cursor are visible.");
            Check(summary.GetProperty("isExactConserved").GetBoolean(),
                "Multi-platform visible summary must report isExactConserved=true.");
        }

        // Case C: Cached bootstrap snapshot created before UTC midnight and requested after midnight must anchor
        // harnessSummary to snapshot.AsOf (zero midnight tear) and honor exclusive [from, asOf) right endpoint.
        {
            var preMidnight = new DateTimeOffset(2026, 12, 26, 23, 59, 55, TimeSpan.Zero);
            var postMidnight = new DateTimeOffset(2026, 12, 27, 0, 0, 10, TimeSpan.Zero);
            await using var harness = await ApiWorld.CreateAsync(preMidnight);
            await harness.HarnessStore.UpsertRegistryEntriesAsync(
            [
                new HarnessRegistryEntry(
                    HarnessIds.T3Code, "windows", "T3 Code",
                    HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.Builtin, HarnessInstallState.Active,
                    HarnessPlatformEnvs.Windows, null, null, preMidnight, preMidnight),
                new HarnessRegistryEntry(
                    HarnessIds.Cursor, "windows", "Cursor",
                    HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.LocalProbe, HarnessInstallState.Active,
                    HarnessPlatformEnvs.Windows, null, null, preMidnight, preMidnight)
            ]);
            await harness.HarnessStore.UpsertUsageEventsAsync(
            [
                // Dec 26 daytime: included in Dec 26 summary.
                CreateExactEvent("ev-asof-dec26", HarnessIds.T3Code, BillingProviderIds.OpenAi, new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero), 123_000),
                // 1 tick before preMidnight AsOf: included in [from, asOf).
                CreateExactEvent("ev-asof-before-tick", HarnessIds.T3Code, BillingProviderIds.OpenAi, preMidnight.AddTicks(-1), 1_000),
                // Exactly at preMidnight AsOf: MUST be excluded from [from, asOf).
                CreateExactEvent("ev-asof-exact", HarnessIds.Cursor, BillingProviderIds.Anthropic, preMidnight, 50_000),
                // Dec 27 after midnight: MUST be excluded while cached snapshot is still anchored to Dec 26 AsOf.
                CreateExactEvent("ev-asof-dec27", HarnessIds.Cursor, BillingProviderIds.Anthropic, new DateTimeOffset(2026, 12, 27, 0, 0, 1, TimeSpan.Zero), 77_000)
            ]);
            harness.Host.AttachHarnessServices(harness.HarnessStore);
            await harness.StartAsync();

            // Settle cached bootstrap snapshot at preMidnight (2026-12-26T23:59:55Z).
            var settled = await WaitForReadyBootstrapAsync(harness, "overview/bootstrap?tz=UTC");
            Check(settled.GetProperty("asOf").GetDateTimeOffset().ToUniversalTime() == preMidnight,
                "Settled bootstrap snapshot must carry pre-midnight AsOf.");

            // Advance wall clock 15 seconds across UTC midnight (within cached snapshot TTL & viewer window).
            harness.Clock.UtcNow = postMidnight;

            var postDoc = await harness.GetJsonAsync("overview/bootstrap?tz=UTC", ("X-TokenScope-Harnesses", "1"));
            Check(postDoc.GetProperty("asOf").GetDateTimeOffset().ToUniversalTime() == preMidnight,
                "Cached bootstrap served 15s later must still report its original pre-midnight AsOf.");

            var summary = postDoc.GetProperty("harnessSummary");
            Check(summary.GetProperty("activeHarnessCount").GetInt32() == 1,
                "allOverview aligned to pre-midnight AsOf must exclude events at or after AsOf.");
            Check(ReadTokenBigInt(summary.GetProperty("todayExactTokens")) == 124_000,
                "harnessSummary must align to snapshot.AsOf (Dec 26 = 123,000 + 1,000), not post-midnight wall clock.");
            var todayByHarness = summary.GetProperty("todayByHarness");
            Check(ReadTokenBigInt(todayByHarness.GetProperty("t3_code")) == 124_000,
                "todayByHarness.t3_code must equal 124,000 for Dec 26.");
            Check(!todayByHarness.TryGetProperty("cursor", out _),
                "Events at exact AsOf or on Dec 27 must not tear into Dec 26 bootstrap.harnessSummary.");
            Check(summary.GetProperty("isExactConserved").GetBoolean(),
                "AsOf-aligned harnessSummary must remain conserved.");
        }
    }

    private static async Task HarnessOverviewConservationAndTier4IsolationAsync()
    {
        var fixedNow = new DateTimeOffset(2026, 12, 27, 13, 30, 0, TimeSpan.Zero);
        await using var harness = await ApiWorld.CreateAsync(fixedNow);
        await SeedConservationFixturesAsync(harness.HarnessStore, fixedNow);
        harness.Host.AttachHarnessServices(harness.HarnessStore);
        await harness.StartAsync();

        // Today window [2026-12-27T00:00:00Z, 2026-12-27T13:30:00Z)
        var todayDoc = await harness.GetJsonAsync("harnesses/overview?range=today&tz=UTC");
        Check(todayDoc.GetProperty("range").GetString() == "today", "Expected range=today.");
        Check(todayDoc.GetProperty("isExactConserved").GetBoolean(), "Expected isExactConserved=true for today.");

        var globalExact = ReadTokenBigInt(todayDoc.GetProperty("globalExactTokens").GetProperty("totalTokens"));
        var globalEstimated = ReadTokenBigInt(todayDoc.GetProperty("globalEstimatedTokens").GetProperty("totalTokens"));
        Check(globalExact == 1_000_000, $"Expected today globalExactTokens=1000000, got {globalExact}.");
        Check(globalEstimated == 1_545, $"Expected today globalEstimatedTokens=1545, got {globalEstimated}.");

        Int128 sumByHarness = 0;
        var sawAider = false;
        foreach (var row in todayDoc.GetProperty("byHarness").EnumerateArray())
        {
            var id = row.GetProperty("harnessId").GetString();
            var exact = ReadTokenBigInt(row.GetProperty("exactTokens").GetProperty("totalTokens"));
            var est = ReadTokenBigInt(row.GetProperty("estimatedTokens").GetProperty("totalTokens"));
            sumByHarness += exact;
            if (id == "aider")
            {
                sawAider = true;
                Check(exact == 0 && est == 1_545 && row.GetProperty("sourceTier").GetInt32() == 40
                      && row.GetProperty("catalogSourceTier").GetInt32() == 40,
                    "Tier 4 Aider row must keep exactTokens=0, estimatedTokens=1545, sourceTier=40.");
            }
        }
        Check(sawAider, "Expected Aider estimated row in byHarness.");
        Check(sumByHarness == globalExact, "Sum(byHarness.exactTokens) must strictly conserve globalExactTokens.");

        Int128 sumByProvider = 0;
        foreach (var row in todayDoc.GetProperty("byBillingProvider").EnumerateArray())
        {
            sumByProvider += ReadTokenBigInt(row.GetProperty("exactTokens").GetProperty("totalTokens"));
        }
        Check(sumByProvider == globalExact, "Sum(byBillingProvider.exactTokens) must strictly conserve globalExactTokens.");

        var todayNode = todayDoc.GetProperty("today");
        Check(todayNode.GetProperty("isExactConserved").GetBoolean(), "today.isExactConserved must be true.");
        Check(ReadTokenBigInt(todayNode.GetProperty("globalExactTokens").GetProperty("totalTokens")) == 1_000_000,
            "today.globalExactTokens must equal 1000000.");

        var last7d = todayDoc.GetProperty("last7dByHarness");
        Check(ReadTokenBigInt(last7d.GetProperty("t3_code")) == 800_000,
            "last7dByHarness.t3_code must include today (600k) + yesterday (150k) + 5d ago (50k) = 800k.");
        Check(ReadTokenBigInt(last7d.GetProperty("cursor")) == 400_000, "last7dByHarness.cursor must equal 400k.");
        Check(!last7d.TryGetProperty("aider", out _), "last7dByHarness must exclude T4 Aider estimate.");

        // Yesterday window [2026-12-26T00:00:00Z, 2026-12-27T00:00:00Z) must exclude exact midnight event at Day(0).
        var yesterdayDoc = await harness.GetJsonAsync("harnesses/overview?range=yesterday&tz=UTC");
        Check(yesterdayDoc.GetProperty("range").GetString() == "yesterday", "Expected range=yesterday.");
        Check(yesterdayDoc.GetProperty("isExactConserved").GetBoolean(), "Expected isExactConserved=true for yesterday.");
        Check(ReadTokenBigInt(yesterdayDoc.GetProperty("globalExactTokens").GetProperty("totalTokens")) == 150_000,
            "Yesterday window must capture only [Day(-1), Day(0)) = 150,000 without midnight leakage.");
        Check(ReadTokenBigInt(yesterdayDoc.GetProperty("today").GetProperty("globalExactTokens").GetProperty("totalTokens")) == 1_000_000,
            "Independent today snapshot on yesterday query must still equal 1,000,000.");
        Check(ReadTokenBigInt(yesterdayDoc.GetProperty("last7dByHarness").GetProperty("t3_code")) == 800_000,
            "Independent last7dByHarness on yesterday query must still equal 800,000.");

        foreach (var range in new[] { "7d", "30d", "90d", "all" })
        {
            var doc = await harness.GetJsonAsync($"harnesses/overview?range={range}&tz=Asia%2FShanghai");
            Check(doc.GetProperty("range").GetString() == range, $"Expected range={range}.");
            Check(doc.GetProperty("isExactConserved").GetBoolean(), $"Expected isExactConserved=true for {range}.");
            var raw = doc.GetRawText();
            Check(!raw.Contains(harness.RootPath, StringComparison.OrdinalIgnoreCase),
                "Overview payload must never leak local filesystem paths.");
        }
    }

    private static async Task HarnessOverviewVisibleSetAndAllRangesActiveCountAsync()
    {
        var fixedNow = new DateTimeOffset(2026, 12, 27, 13, 30, 0, TimeSpan.Zero);

        // 1) P1-2(a): GET /api/v1/harnesses/overview filters byHarness, today.byHarness, last7dByHarness, and
        //    activeHarnessCount over the exact same visible harness set (excluding pure not_installed and pure
        //    disabled harnesses while preserving pure historical rows with no registry entry and multi-slot WSL
        //    harnesses), preserves raw globalExactTokens alongside visibleExactTokens, and never marks a visible
        //    strict subset as exact-conserved against raw globalExactTokens.
        {
            await using var harness = await ApiWorld.CreateAsync(fixedNow);
            await harness.HarnessStore.UpsertRegistryEntriesAsync(
            [
                new HarnessRegistryEntry(
                    HarnessIds.Cursor, "windows", "Cursor",
                    HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.LocalProbe, HarnessInstallState.NotInstalled,
                    HarnessPlatformEnvs.Windows, null, null, fixedNow),
                new HarnessRegistryEntry(
                    HarnessIds.Cursor, "wsl:Ubuntu-24.04", "Cursor",
                    HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.WslProbe, HarnessInstallState.Active,
                    HarnessPlatformEnvs.Wsl, "Ubuntu-24.04", null, fixedNow, fixedNow),
                new HarnessRegistryEntry(
                    HarnessIds.OpenCode, "windows", "OpenCode",
                    HarnessSourceTier.NativeResponseLedger, HarnessDiscoveryKind.LocalProbe, HarnessInstallState.Active,
                    HarnessPlatformEnvs.Windows, null, null, fixedNow, fixedNow),
                new HarnessRegistryEntry(
                    HarnessIds.Cline, "windows", "Cline",
                    HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.LocalProbe, HarnessInstallState.NotInstalled,
                    HarnessPlatformEnvs.Windows, null, null, fixedNow),
                new HarnessRegistryEntry(
                    HarnessIds.RooCode, "windows", "Roo Code",
                    HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.LocalProbe, HarnessInstallState.Disabled,
                    HarnessPlatformEnvs.Windows, null, null, fixedNow)
                // Note: t3_code intentionally has NO registry row to verify pure historical usage is preserved.
            ]);

            await harness.HarnessStore.UpsertUsageEventsAsync(
            [
                CreateExactEvent("ev-vis-set-cursor", HarnessIds.Cursor, BillingProviderIds.Anthropic, fixedNow.AddMinutes(-25), 17, HarnessPlatformEnvs.Wsl),
                CreateExactEvent("ev-vis-set-opencode", HarnessIds.OpenCode, BillingProviderIds.OpenAi, fixedNow.AddMinutes(-20), 17),
                CreateExactEvent("ev-vis-set-t3-hist", HarnessIds.T3Code, BillingProviderIds.OpenAi, fixedNow.AddMinutes(-15), 17),
                CreateExactEvent("ev-vis-set-cline-retired", HarnessIds.Cline, BillingProviderIds.Anthropic, fixedNow.AddMinutes(-10), 17),
                CreateExactEvent("ev-vis-set-roo-disabled", HarnessIds.RooCode, BillingProviderIds.OpenAi, fixedNow.AddMinutes(-5), 17)
            ]);

            harness.Host.AttachHarnessServices(harness.HarnessStore);
            await harness.StartAsync();

            var doc = await harness.GetJsonAsync("harnesses/overview?range=today&tz=UTC");
            Check(doc.GetProperty("activeHarnessCount").GetInt32() == 3,
                $"Expected activeHarnessCount=3 (WSL cursor + opencode + pure-history t3_code; excluding retired cline and disabled roo_code), got {doc.GetProperty("activeHarnessCount").GetInt32()}.");

            string[] expectedVisibleIds = ["cursor", "opencode", "t3_code"];

            var rowIds = doc.GetProperty("byHarness").EnumerateArray()
                .Select(static r => r.GetProperty("harnessId").GetString()!)
                .OrderBy(static id => id, StringComparer.Ordinal)
                .ToArray();
            Check(rowIds.SequenceEqual(expectedVisibleIds),
                $"Expected visible byHarness=[cursor, opencode, t3_code], got [{string.Join(", ", rowIds)}].");

            var todayRowIds = doc.GetProperty("today").GetProperty("byHarness").EnumerateArray()
                .Select(static r => r.GetProperty("harnessId").GetString()!)
                .OrderBy(static id => id, StringComparer.Ordinal)
                .ToArray();
            Check(todayRowIds.SequenceEqual(expectedVisibleIds),
                $"Expected visible today.byHarness=[cursor, opencode, t3_code], got [{string.Join(", ", todayRowIds)}].");

            var last7dIds = doc.GetProperty("last7dByHarness").EnumerateObject()
                .Select(static p => p.Name)
                .OrderBy(static id => id, StringComparer.Ordinal)
                .ToArray();
            Check(last7dIds.SequenceEqual(expectedVisibleIds),
                $"Expected visible last7dByHarness=[cursor, opencode, t3_code], got [{string.Join(", ", last7dIds)}].");

            Check(ReadTokenBigInt(doc.GetProperty("globalExactTokens").GetProperty("totalTokens")) == 85,
                "Raw API globalExactTokens must preserve full 85 exact tokens.");
            Check(ReadTokenBigInt(doc.GetProperty("visibleExactTokens").GetProperty("totalTokens")) == 51,
                "visibleExactTokens must report visible subtotal (51) separately from raw globalExactTokens (85).");
            Check(!doc.GetProperty("isExactConserved").GetBoolean(),
                "Strict visible subset (51 vs raw 85) must NEVER mark isExactConserved=true.");
            Check(ReadTokenBigInt(doc.GetProperty("today").GetProperty("visibleExactTokens").GetProperty("totalTokens")) == 51
                  && ReadTokenBigInt(doc.GetProperty("today").GetProperty("globalExactTokens").GetProperty("totalTokens")) == 85
                  && !doc.GetProperty("today").GetProperty("isExactConserved").GetBoolean(),
                "today snapshot must likewise separate visibleExactTokens (51) from raw globalExactTokens (85) and report isExactConserved=false.");
        }

        // 2) P1-2(b): All 6 ranges (today, yesterday, 7d, 30d, 90d, all) at the same instant must return
        //    the identical all-history activeHarnessCount even when one tool was first used today and another
        //    only yesterday (yesterday's midnight bound must only scope range明细, never truncate allSnapshot).
        {
            await using var harness = await ApiWorld.CreateAsync(fixedNow);
            await harness.HarnessStore.UpsertRegistryEntriesAsync(
            [
                new HarnessRegistryEntry(
                    HarnessIds.Cursor, "windows", "Cursor",
                    HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.LocalProbe, HarnessInstallState.Active,
                    HarnessPlatformEnvs.Windows, null, null, fixedNow, fixedNow)
                // Aider has no registry row (pure historical usage yesterday).
            ]);
            await harness.HarnessStore.UpsertUsageEventsAsync(
            [
                CreateExactEvent("ev-6range-cursor-today", HarnessIds.Cursor, BillingProviderIds.Anthropic, fixedNow.AddMinutes(-10), 17),
                new HarnessUsageEvent
                {
                    EventKey = "ev-6range-aider-yesterday",
                    HarnessId = HarnessIds.Aider,
                    HarnessSourceTier = HarnessSourceTier.FallbackEstimate,
                    BillingProviderId = BillingProviderIds.OpenAi,
                    BillingMode = BillingMode.ApiMetered,
                    SessionId = "sess-6range-aider",
                    ObservedAt = fixedNow.AddDays(-1),
                    ModelRaw = "gpt-4.1",
                    FreshInputTokens = 120,
                    OutputTokens = 80,
                    Exactness = HarnessExactness.Estimated,
                    PlatformEnv = HarnessPlatformEnvs.Windows,
                    SourcePosition = "1"
                }
            ]);

            harness.Host.AttachHarnessServices(harness.HarnessStore);
            await harness.StartAsync();

            foreach (var range in new[] { "today", "yesterday", "7d", "30d", "90d", "all" })
            {
                var doc = await harness.GetJsonAsync($"harnesses/overview?range={range}&tz=UTC");
                Check(doc.GetProperty("activeHarnessCount").GetInt32() == 2,
                    $"Range '{range}' must report consistent all-history activeHarnessCount=2 (today Cursor + yesterday Aider), got {doc.GetProperty("activeHarnessCount").GetInt32()}.");
                Check(doc.GetProperty("isExactConserved").GetBoolean(),
                    $"Range '{range}' with no excluded exact usage must remain exact-conserved.");
                if (range == "yesterday")
                {
                    var yestRows = doc.GetProperty("byHarness").EnumerateArray().ToArray();
                    Check(yestRows.Length == 1
                          && yestRows[0].GetProperty("harnessId").GetString() == HarnessIds.Aider
                          && ReadTokenBigInt(yestRows[0].GetProperty("estimatedTokens").GetProperty("totalTokens")) == 200,
                        "Yesterday range rows must stay scoped to yesterday (Aider 200 est) while activeHarnessCount stays 2.");
                }
            }
        }
    }

    private static async Task HarnessOverviewRangeBoundariesTimezoneAndDstAsync()
    {
        // 1) Exclusive right endpoint [from, toUtc) across all 5 non-yesterday ranges (today, 7d, 30d, 90d, all).
        {
            var fixedNow = new DateTimeOffset(2026, 12, 27, 13, 30, 0, TimeSpan.Zero);
            await using var harness = await ApiWorld.CreateAsync(fixedNow);
            await harness.HarnessStore.UpsertUsageEventsAsync(
            [
                // 1 tick before toUtc -> MUST be included.
                CreateExactEvent("ev-edge-minus-1tick", HarnessIds.T3Code, BillingProviderIds.OpenAi, fixedNow.AddTicks(-1), 10_000),
                // Exactly at toUtc -> MUST be excluded while JSON still reports toUtc = fixedNow.
                CreateExactEvent("ev-edge-exact-to", HarnessIds.Cursor, BillingProviderIds.Anthropic, fixedNow, 99_000)
            ]);
            harness.Host.AttachHarnessServices(harness.HarnessStore);
            await harness.StartAsync();

            foreach (var range in new[] { "today", "7d", "30d", "90d", "all" })
            {
                var doc = await harness.GetJsonAsync($"harnesses/overview?range={range}&tz=UTC");
                Check(doc.GetProperty("toUtc").GetDateTimeOffset().ToUniversalTime() == fixedNow,
                    $"Range {range} JSON toUtc must preserve original exclusive upper bound.");
                Check(ReadTokenBigInt(doc.GetProperty("globalExactTokens").GetProperty("totalTokens")) == 10_000,
                    $"Range {range} must include toUtc - 1 tick (10,000) and exclude event at exact toUtc (99,000).");
                Check(ReadTokenBigInt(doc.GetProperty("today").GetProperty("globalExactTokens").GetProperty("totalTokens")) == 10_000,
                    $"Range {range} today snapshot must also exclude exact toUtc.");
                Check(doc.GetProperty("today").GetProperty("toUtc").GetDateTimeOffset().ToUniversalTime() == fixedNow,
                    $"Range {range} today.toUtc must preserve original exclusive upper bound.");
                var last7d = doc.GetProperty("last7dByHarness");
                Check(ReadTokenBigInt(last7d.GetProperty("t3_code")) == 10_000
                      && !last7d.TryGetProperty("cursor", out _),
                    $"Range {range} last7dByHarness must include toUtc - 1 tick and exclude exact toUtc.");
            }
        }

        // 2) Non-UTC timezone boundary (Asia/Shanghai = UTC+8).
        {
            // 2026-12-27T01:00:00Z = 2026-12-27 09:00:00+08:00; Shanghai local midnight is 2026-12-26T16:00:00Z.
            var fixedNow = new DateTimeOffset(2026, 12, 27, 1, 0, 0, TimeSpan.Zero);
            var shanghaiTodayStart = new DateTimeOffset(2026, 12, 26, 16, 0, 0, TimeSpan.Zero);
            var shanghaiYesterdayStart = new DateTimeOffset(2026, 12, 25, 16, 0, 0, TimeSpan.Zero);
            await using var harness = await ApiWorld.CreateAsync(fixedNow);
            await harness.HarnessStore.UpsertUsageEventsAsync(
            [
                // 23:59:59.9999999+08:00 on Dec 26 -> yesterday in Asia/Shanghai.
                CreateExactEvent("ev-sh-yest", HarnessIds.Cursor, BillingProviderIds.Anthropic, shanghaiTodayStart.AddTicks(-1), 25_000),
                // 00:00:00+08:00 on Dec 27 -> today in Asia/Shanghai.
                CreateExactEvent("ev-sh-today", HarnessIds.T3Code, BillingProviderIds.OpenAi, shanghaiTodayStart, 40_000)
            ]);
            harness.Host.AttachHarnessServices(harness.HarnessStore);
            await harness.StartAsync();

            var shToday = await harness.GetJsonAsync("harnesses/overview?range=today&tz=Asia%2FShanghai");
            Check(shToday.GetProperty("fromUtc").GetDateTimeOffset().ToUniversalTime() == shanghaiTodayStart,
                "Asia/Shanghai today fromUtc must equal 2026-12-26T16:00:00Z.");
            Check(shToday.GetProperty("toUtc").GetDateTimeOffset().ToUniversalTime() == fixedNow,
                "Asia/Shanghai today toUtc must equal fixedNow.");
            Check(ReadTokenBigInt(shToday.GetProperty("globalExactTokens").GetProperty("totalTokens")) == 40_000,
                "Asia/Shanghai today must include 00:00+08:00 (40,000) and exclude 23:59:59.9999999+08:00.");

            var shYesterday = await harness.GetJsonAsync("harnesses/overview?range=yesterday&tz=Asia%2FShanghai");
            Check(shYesterday.GetProperty("fromUtc").GetDateTimeOffset().ToUniversalTime() == shanghaiYesterdayStart,
                "Asia/Shanghai yesterday fromUtc must equal 2026-12-25T16:00:00Z.");
            Check(shYesterday.GetProperty("toUtc").GetDateTimeOffset().ToUniversalTime() == shanghaiTodayStart,
                "Asia/Shanghai yesterday toUtc must equal 2026-12-26T16:00:00Z.");
            Check(ReadTokenBigInt(shYesterday.GetProperty("globalExactTokens").GetProperty("totalTokens")) == 25_000,
                "Asia/Shanghai yesterday must capture exactly 25,000 without midnight leakage.");
        }

        // 3) DST 23-hour spring-forward day (America/New_York: 2026-03-08 is [05:00Z, 04:00Z next day) = 23h).
        {
            var fixedNow = new DateTimeOffset(2026, 3, 9, 12, 0, 0, TimeSpan.Zero);
            var springStart = new DateTimeOffset(2026, 3, 8, 5, 0, 0, TimeSpan.Zero);
            var springEnd = new DateTimeOffset(2026, 3, 9, 4, 0, 0, TimeSpan.Zero);
            await using var harness = await ApiWorld.CreateAsync(fixedNow);
            await harness.HarnessStore.UpsertUsageEventsAsync(
            [
                CreateExactEvent("ev-dst23-before", HarnessIds.Cursor, BillingProviderIds.Anthropic, springStart.AddTicks(-1), 111),
                CreateExactEvent("ev-dst23-start", HarnessIds.T3Code, BillingProviderIds.OpenAi, springStart, 2_000),
                CreateExactEvent("ev-dst23-end-minus-1", HarnessIds.T3Code, BillingProviderIds.OpenAi, springEnd.AddTicks(-1), 3_000),
                CreateExactEvent("ev-dst23-today", HarnessIds.Cursor, BillingProviderIds.Anthropic, springEnd, 4_000)
            ]);
            harness.Host.AttachHarnessServices(harness.HarnessStore);
            await harness.StartAsync();

            var doc = await harness.GetJsonAsync("harnesses/overview?range=yesterday&tz=America%2FNew_York");
            var fromUtc = doc.GetProperty("fromUtc").GetDateTimeOffset().ToUniversalTime();
            var toUtc = doc.GetProperty("toUtc").GetDateTimeOffset().ToUniversalTime();
            Check(fromUtc == springStart && toUtc == springEnd && toUtc - fromUtc == TimeSpan.FromHours(23),
                $"Spring-forward DST yesterday in America/New_York must be 23 hours [{springStart:O}, {springEnd:O}), got [{fromUtc:O}, {toUtc:O}).");
            Check(ReadTokenBigInt(doc.GetProperty("globalExactTokens").GetProperty("totalTokens")) == 5_000,
                "Spring-forward DST yesterday must include only [05:00Z, 04:00Z) = 5,000.");
            Check(ReadTokenBigInt(doc.GetProperty("today").GetProperty("globalExactTokens").GetProperty("totalTokens")) == 4_000,
                "Post-spring-forward today must include exact local midnight 04:00Z = 4,000.");
        }

        // 4) DST 25-hour fall-back day (America/New_York: 2026-11-01 is [04:00Z, 05:00Z next day) = 25h).
        {
            var fixedNow = new DateTimeOffset(2026, 11, 2, 12, 0, 0, TimeSpan.Zero);
            var fallStart = new DateTimeOffset(2026, 11, 1, 4, 0, 0, TimeSpan.Zero);
            var fallEnd = new DateTimeOffset(2026, 11, 2, 5, 0, 0, TimeSpan.Zero);
            await using var harness = await ApiWorld.CreateAsync(fixedNow);
            await harness.HarnessStore.UpsertUsageEventsAsync(
            [
                CreateExactEvent("ev-dst25-before", HarnessIds.Cursor, BillingProviderIds.Anthropic, fallStart.AddTicks(-1), 222),
                CreateExactEvent("ev-dst25-start", HarnessIds.T3Code, BillingProviderIds.OpenAi, fallStart, 6_000),
                CreateExactEvent("ev-dst25-end-minus-1", HarnessIds.T3Code, BillingProviderIds.OpenAi, fallEnd.AddTicks(-1), 7_000),
                CreateExactEvent("ev-dst25-today", HarnessIds.Cursor, BillingProviderIds.Anthropic, fallEnd, 8_000)
            ]);
            harness.Host.AttachHarnessServices(harness.HarnessStore);
            await harness.StartAsync();

            var doc = await harness.GetJsonAsync("harnesses/overview?range=yesterday&tz=America%2FNew_York");
            var fromUtc = doc.GetProperty("fromUtc").GetDateTimeOffset().ToUniversalTime();
            var toUtc = doc.GetProperty("toUtc").GetDateTimeOffset().ToUniversalTime();
            Check(fromUtc == fallStart && toUtc == fallEnd && toUtc - fromUtc == TimeSpan.FromHours(25),
                $"Fall-back DST yesterday in America/New_York must be 25 hours [{fallStart:O}, {fallEnd:O}), got [{fromUtc:O}, {toUtc:O}).");
            Check(ReadTokenBigInt(doc.GetProperty("globalExactTokens").GetProperty("totalTokens")) == 13_000,
                "Fall-back DST yesterday must include only [04:00Z, 05:00Z) = 13,000.");
            Check(ReadTokenBigInt(doc.GetProperty("today").GetProperty("globalExactTokens").GetProperty("totalTokens")) == 8_000,
                "Post-fall-back today must include exact local midnight 05:00Z = 8,000.");
        }
    }

    private static async Task HarnessOverviewBigIntPrecisionAndMismatchDetectionAsync()
    {
        var fixedNow = new DateTimeOffset(2026, 12, 27, 13, 30, 0, TimeSpan.Zero);
        await using var harness = await ApiWorld.CreateAsync(fixedNow);

        const long maxSafe = 9_007_199_254_740_991L;
        const long aboveSafe = maxSafe + 2;
        var t3Exact = new HarnessTokenBreakdown(maxSafe, 0, 0, 0, 0);
        var cursorExact = new HarnessTokenBreakdown(2, 0, 0, 0, 0);
        var globalExact = new HarnessTokenBreakdown(aboveSafe, 0, 0, 0, 0);

        var bigSnapshot = new HarnessUsageOverviewSnapshot(
            FromUtc: new DateTimeOffset(fixedNow.UtcDateTime.Date, TimeSpan.Zero),
            ToUtc: fixedNow,
            ActiveEventCount: aboveSafe,
            ActiveSessionCount: aboveSafe,
            GlobalExactTokens: globalExact,
            GlobalPartialTokens: HarnessTokenBreakdown.Empty,
            GlobalEstimatedTokens: HarnessTokenBreakdown.Empty,
            GlobalExactCostUsd: 0m,
            GlobalEstimatedCostUsd: 0m,
            ByHarness:
            [
                new HarnessUsageBreakdownRow("t3_code", ["codex_cli"], aboveSafe, maxSafe, t3Exact, default, default, 0m, 0m, fixedNow, fixedNow),
                new HarnessUsageBreakdownRow("cursor", [], 1, 1, cursorExact, default, default, 0m, 0m, fixedNow, fixedNow)
            ],
            ByBillingProvider:
            [
                new BillingProviderUsageBreakdownRow("openai", aboveSafe, maxSafe, t3Exact, default, default, 0m, 0m, fixedNow, fixedNow),
                new BillingProviderUsageBreakdownRow("anthropic", 1, 1, cursorExact, default, default, 0m, 0m, fixedNow, fixedNow)
            ],
            IsExactConserved: true);

        var stubStore = new StubHarnessUsageStore(bigSnapshot);
        harness.Host.AttachHarnessServices(stubStore);
        await harness.StartAsync();

        var doc = await harness.GetJsonAsync("harnesses/overview?range=today&tz=UTC");
        Check(doc.GetProperty("isExactConserved").GetBoolean(), "BigInt conserved snapshot must stay conserved.");
        var globalTotalElem = doc.GetProperty("globalExactTokens").GetProperty("totalTokens");
        Check(globalTotalElem.ValueKind == JsonValueKind.String && globalTotalElem.GetString() == "9007199254740993",
            $"Counts above JS MAX_SAFE_INTEGER must serialize as lossless decimal string, got {globalTotalElem.ValueKind}:{globalTotalElem}.");

        var activeEventsElem = doc.GetProperty("activeEventCount");
        var activeSessionsElem = doc.GetProperty("activeSessionCount");
        Check(activeEventsElem.ValueKind == JsonValueKind.String && activeEventsElem.GetString() == "9007199254740993",
            "activeEventCount above JS MAX_SAFE_INTEGER must serialize losslessly as decimal string.");
        Check(activeSessionsElem.ValueKind == JsonValueKind.String && activeSessionsElem.GetString() == "9007199254740993",
            "activeSessionCount above JS MAX_SAFE_INTEGER must serialize losslessly as decimal string.");

        var t3Row = doc.GetProperty("byHarness").EnumerateArray()
            .Single(static row => row.GetProperty("harnessId").GetString() == "t3_code");
        var t3TotalElem = t3Row.GetProperty("exactTokens").GetProperty("totalTokens");
        Check(t3TotalElem.ValueKind == JsonValueKind.Number && t3TotalElem.GetInt64() == maxSafe,
            "Safe integer token counts should serialize losslessly as JSON numbers.");
        Check(t3Row.GetProperty("eventCount").ValueKind == JsonValueKind.String
              && t3Row.GetProperty("eventCount").GetString() == "9007199254740993",
            "byHarness.eventCount above JS MAX_SAFE_INTEGER must serialize losslessly as decimal string.");
        Check(t3Row.GetProperty("sessionCount").ValueKind == JsonValueKind.Number
              && t3Row.GetProperty("sessionCount").GetInt64() == maxSafe,
            "Safe integer sessionCount should serialize losslessly as JSON number.");

        var openAiRow = doc.GetProperty("byBillingProvider").EnumerateArray()
            .Single(static row => row.GetProperty("billingProviderId").GetString() == "openai");
        Check(openAiRow.GetProperty("eventCount").ValueKind == JsonValueKind.String
              && openAiRow.GetProperty("eventCount").GetString() == "9007199254740993",
            "byBillingProvider.eventCount above JS MAX_SAFE_INTEGER must serialize losslessly as decimal string.");

        var todayT3Row = doc.GetProperty("today").GetProperty("byHarness").EnumerateArray()
            .Single(static row => row.GetProperty("harnessId").GetString() == "t3_code");
        Check(todayT3Row.GetProperty("eventCount").ValueKind == JsonValueKind.String
              && todayT3Row.GetProperty("eventCount").GetString() == "9007199254740993",
            "today.byHarness.eventCount above JS MAX_SAFE_INTEGER must serialize losslessly as decimal string.");

        // Mismatched global vs byHarness must flip isExactConserved to false even if the store claimed true.
        stubStore.Snapshot = bigSnapshot with
        {
            GlobalExactTokens = new HarnessTokenBreakdown(maxSafe + 3, 0, 0, 0, 0),
            IsExactConserved = true
        };
        var mismatchDoc = await harness.GetJsonAsync("harnesses/overview?range=today&tz=UTC");
        Check(!mismatchDoc.GetProperty("isExactConserved").GetBoolean(),
            "API must veto conservation when Sum(byHarness) != globalExactTokens.");
    }

    private static async Task HarnessOverviewMixedSourceTierHonestyAsync()
    {
        var fixedNow = new DateTimeOffset(2026, 12, 27, 13, 30, 0, TimeSpan.Zero);
        var yesterdayTime = fixedNow.AddDays(-1);
        await using var harness = await ApiWorld.CreateAsync(fixedNow);

        await harness.HarnessStore.UpsertRegistryEntriesAsync(
        [
            // Active T1 OpenCode wrapped by T3 Code.
            new HarnessRegistryEntry(
                HarnessIds.OpenCode, "windows", "OpenCode",
                HarnessSourceTier.NativeResponseLedger, HarnessDiscoveryKind.LocalProbe, HarnessInstallState.Active,
                HarnessPlatformEnvs.Windows, null, null, fixedNow, fixedNow),
            new HarnessRegistryEntry(
                HarnessIds.T3Code, "windows", "T3 Code",
                HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.Builtin, HarnessInstallState.Active,
                HarnessPlatformEnvs.Windows, null, null, fixedNow, fixedNow),
            // Dual-source Aider: T4 local history + T2 OTLP exact source.
            new HarnessRegistryEntry(
                HarnessIds.Aider, "windows", "Aider",
                HarnessSourceTier.FallbackEstimate, HarnessDiscoveryKind.LocalProbe, HarnessInstallState.Active,
                HarnessPlatformEnvs.Windows, null, null, fixedNow, fixedNow),
            new HarnessRegistryEntry(
                HarnessIds.Aider, "otlp", "Aider",
                HarnessSourceTier.VerifiedOtlpGenAi, HarnessDiscoveryKind.OtlpAuto, HarnessInstallState.Active,
                HarnessPlatformEnvs.OtlpLoopback, null, null, fixedNow, fixedNow),
            // Cursor has an active T2 slot, but only its T3 collector contributed today.
            new HarnessRegistryEntry(
                HarnessIds.Cursor, "windows", "Cursor",
                HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.LocalProbe, HarnessInstallState.Active,
                HarnessPlatformEnvs.Windows, null, null, fixedNow, fixedNow),
            new HarnessRegistryEntry(
                HarnessIds.Cursor, "otlp", "Cursor",
                HarnessSourceTier.VerifiedOtlpGenAi, HarnessDiscoveryKind.OtlpAuto, HarnessInstallState.Active,
                HarnessPlatformEnvs.OtlpLoopback, null, null, fixedNow, fixedNow)
        ]);

        var written = await harness.HarnessStore.UpsertUsageEventsAsync(
        [
            // Today: T3 wrapping active T1 OpenCode (500 exact).
            new HarnessUsageEvent
            {
                EventKey = "ev-mixed-t3-opencode",
                HarnessId = HarnessIds.T3Code,
                InnerHarnessId = HarnessIds.OpenCode,
                HarnessSourceTier = HarnessSourceTier.NativeResponseLedger,
                BillingProviderId = BillingProviderIds.DeepSeek,
                BillingMode = BillingMode.ApiMetered,
                SessionId = "sess-mixed-t3",
                ResponseId = "resp_mixed_t3",
                ObservedAt = fixedNow.AddMinutes(-30),
                ModelRaw = "deepseek-chat",
                FreshInputTokens = 300,
                OutputTokens = 200,
                Exactness = HarnessExactness.Exact,
                PlatformEnv = HarnessPlatformEnvs.Windows,
                SourcePosition = "1"
            },
            // Today: Aider T2 OTLP exact (100 exact) + T4 local estimate (400 estimated).
            new HarnessUsageEvent
            {
                EventKey = "ev-mixed-aider-otlp",
                HarnessId = HarnessIds.Aider,
                HarnessSourceTier = HarnessSourceTier.VerifiedOtlpGenAi,
                BillingProviderId = BillingProviderIds.OpenAi,
                BillingMode = BillingMode.ApiMetered,
                SessionId = "sess-mixed-aider-otlp",
                ResponseId = "resp_mixed_aider_otlp",
                ObservedAt = fixedNow.AddMinutes(-20),
                ModelRaw = "gpt-5",
                FreshInputTokens = 60,
                OutputTokens = 40,
                Exactness = HarnessExactness.Exact,
                PlatformEnv = HarnessPlatformEnvs.OtlpLoopback,
                SourcePosition = "2"
            },
            new HarnessUsageEvent
            {
                EventKey = "ev-mixed-aider-t4",
                HarnessId = HarnessIds.Aider,
                HarnessSourceTier = HarnessSourceTier.FallbackEstimate,
                BillingProviderId = BillingProviderIds.OpenAi,
                BillingMode = BillingMode.Unknown,
                SessionId = "sess-mixed-aider-local",
                ObservedAt = fixedNow.AddMinutes(-15),
                ModelRaw = "gpt-4.1",
                FreshInputTokens = 250,
                OutputTokens = 150,
                Exactness = HarnessExactness.Estimated,
                PlatformEnv = HarnessPlatformEnvs.Windows,
                SourcePosition = "3"
            },
            // Today: Cursor T3 exact (300 exact).
            CreateExactEvent("ev-mixed-cursor", HarnessIds.Cursor, BillingProviderIds.Anthropic, fixedNow.AddMinutes(-10), 300),
            // Yesterday: only the wrapper contributed, despite an active inner T1 slot and a corroborating T2 event.
            CreateExactEvent("ev-yest-wrapper", HarnessIds.T3Code, BillingProviderIds.DeepSeek, yesterdayTime, 70) with
            {
                InnerHarnessId = HarnessIds.OpenCode
            },
            CreateExactEvent("ev-yest-corroboration", HarnessIds.T3Code, BillingProviderIds.DeepSeek, yesterdayTime.AddMinutes(1), 80,
                HarnessPlatformEnvs.OtlpLoopback) with
            {
                InnerHarnessId = HarnessIds.OpenCode,
                HarnessSourceTier = HarnessSourceTier.VerifiedOtlpGenAi,
                SupersedeState = HarnessSupersedeState.CorroborationOnly
            },
            // Cline has no registry entry. Its later partial T2 event outranks its earlier exact T3 event.
            CreateExactEvent("ev-yest-cline", HarnessIds.Cline, BillingProviderIds.OpenAi, yesterdayTime, 50),
            CreateExactEvent("ev-yest-cline-otlp", HarnessIds.Cline, BillingProviderIds.OpenAi, yesterdayTime.AddMinutes(1), 60,
                HarnessPlatformEnvs.OtlpLoopback) with
            {
                HarnessSourceTier = HarnessSourceTier.VerifiedOtlpGenAi,
                Exactness = HarnessExactness.Partial
            },
            // Yesterday: Aider ONLY has T4 estimate (400 estimated, 0 exact) -> must stay sourceTier=40 in yesterday view.
            new HarnessUsageEvent
            {
                EventKey = "ev-mixed-aider-yest-t4",
                HarnessId = HarnessIds.Aider,
                HarnessSourceTier = HarnessSourceTier.FallbackEstimate,
                BillingProviderId = BillingProviderIds.OpenAi,
                BillingMode = BillingMode.Unknown,
                SessionId = "sess-mixed-aider-yest",
                ObservedAt = yesterdayTime,
                ModelRaw = "gpt-4.1",
                FreshInputTokens = 200,
                OutputTokens = 200,
                Exactness = HarnessExactness.Estimated,
                PlatformEnv = HarnessPlatformEnvs.Windows,
                SourcePosition = "4"
            }
        ]);
        Check(written.CorroborationOnlyCount == 1, "The wrapped OTLP event must be corroboration-only.");

        harness.Host.AttachHarnessServices(harness.HarnessStore);
        await harness.StartAsync();

        var todayDoc = await harness.GetJsonAsync("harnesses/overview?range=today&tz=UTC");
        Check(todayDoc.GetProperty("isExactConserved").GetBoolean(), "Mixed-source overview must be exact-conserved.");
        Check(ReadTokenBigInt(todayDoc.GetProperty("globalExactTokens").GetProperty("totalTokens")) == 900,
            "Mixed-source globalExactTokens must equal 500 + 100 + 300 = 900.");
        Check(ReadTokenBigInt(todayDoc.GetProperty("globalEstimatedTokens").GetProperty("totalTokens")) == 400,
            "Mixed-source globalEstimatedTokens must remain isolated at 400.");

        void AssertMixedRows(JsonElement rows, string scope)
        {
            var byId = rows.EnumerateArray().ToDictionary(static r => r.GetProperty("harnessId").GetString()!, StringComparer.Ordinal);
            var t3 = byId["t3_code"];
            Check(t3.GetProperty("sourceTier").GetInt32() == 10 && t3.GetProperty("catalogSourceTier").GetInt32() == 30,
                $"{scope}: T3 wrapping active T1 OpenCode must report sourceTier=10 and catalogSourceTier=30.");
            var aider = byId["aider"];
            Check(aider.GetProperty("sourceTier").GetInt32() == 20 && aider.GetProperty("catalogSourceTier").GetInt32() == 40,
                $"{scope}: Dual-source Aider with T2 exact + T4 estimate must report sourceTier=20 and catalogSourceTier=40.");
            Check(ReadTokenBigInt(aider.GetProperty("exactTokens").GetProperty("totalTokens")) == 100
                  && ReadTokenBigInt(aider.GetProperty("estimatedTokens").GetProperty("totalTokens")) == 400,
                $"{scope}: Aider must keep exactTokens=100 and estimatedTokens=400 separate.");
            var cursor = byId["cursor"];
            Check(cursor.GetProperty("sourceTier").GetInt32() == 30 && cursor.GetProperty("catalogSourceTier").GetInt32() == 30,
                $"{scope}: The active T2 slot must not promote Cursor's T3-only usage.");
        }

        AssertMixedRows(todayDoc.GetProperty("byHarness"), "byHarness");
        AssertMixedRows(todayDoc.GetProperty("today").GetProperty("byHarness"), "today.byHarness");
        Check(ReadTokenBigInt(todayDoc.GetProperty("last7dByHarness").GetProperty("aider")) == 100,
            "last7dByHarness.aider must carry only the 100 T2 exact tokens, never the 400 T4 estimate.");

        var yesterdayDoc = await harness.GetJsonAsync("harnesses/overview?range=yesterday&tz=UTC");
        AssertMixedRows(yesterdayDoc.GetProperty("today").GetProperty("byHarness"), "yesterday response's today.byHarness");
        var yesterdayRows = yesterdayDoc.GetProperty("byHarness").EnumerateArray()
            .ToDictionary(static r => r.GetProperty("harnessId").GetString()!, StringComparer.Ordinal);
        var yesterdayWrapper = yesterdayRows["t3_code"];
        Check(yesterdayWrapper.GetProperty("sourceTier").GetInt32() == 30
              && yesterdayWrapper.GetProperty("innerHarnessIds").EnumerateArray().Single().GetString() == "opencode"
              && ReadTokenBigInt(yesterdayWrapper.GetProperty("exactTokens").GetProperty("totalTokens")) == 70
              && !yesterdayRows.ContainsKey("opencode"),
            "Only the T3 wrapper event counts yesterday. Today's T1 and corroboration-only T2 must not promote it.");
        var yesterdayCline = yesterdayRows["cline"];
        Check(yesterdayCline.GetProperty("sourceTier").GetInt32() == 20
              && yesterdayCline.GetProperty("catalogSourceTier").GetInt32() == 30
              && ReadTokenBigInt(yesterdayCline.GetProperty("exactTokens").GetProperty("totalTokens")) == 50
              && ReadTokenBigInt(yesterdayCline.GetProperty("partialTokens").GetProperty("totalTokens")) == 60,
            "Cline's T2 partial event must establish the strongest tier without changing exact usage.");
        var yesterdayAider = yesterdayRows["aider"];
        Check(yesterdayAider.GetProperty("sourceTier").GetInt32() == 40
              && yesterdayAider.GetProperty("catalogSourceTier").GetInt32() == 40,
            "Estimate-only Aider row in yesterday window must report sourceTier=40, not T2.");

        // Snapshots supplied by older stores have token totals and inner IDs but no event tiers.
        var snapshot = await harness.HarnessStore.GetUsageOverviewAsync(
            new DateTimeOffset(fixedNow.UtcDateTime.Date, TimeSpan.Zero), fixedNow.AddTicks(-1));
        harness.Host.AttachHarnessServices(new StubHarnessUsageStore(snapshot with
        {
            ByHarness = snapshot.ByHarness.Select(static row => row with { StrongestSourceTier = null }).ToArray()
        }));
        var legacy = await harness.GetJsonAsync("harnesses/overview?range=today&tz=UTC");
        var legacyRows = legacy.GetProperty("byHarness").EnumerateArray()
            .ToDictionary(static r => r.GetProperty("harnessId").GetString()!, StringComparer.Ordinal);
        Check(legacyRows["t3_code"].GetProperty("sourceTier").GetInt32() == 30
              && legacyRows["aider"].GetProperty("sourceTier").GetInt32() == 20,
            "Without event tiers, use the wrapper default and the T2 fallback for exact usage on a T4 catalog entry.");

        // Unavailable and idle slots neither supply new evidence nor invalidate a counted event.
        {
            await using var nonActiveWorld = await ApiWorld.CreateAsync(fixedNow);
            await nonActiveWorld.HarnessStore.UpsertRegistryEntriesAsync(
            [
                // Cursor has an Active T3 Windows slot plus an Unavailable T2 OTLP slot.
                new HarnessRegistryEntry(
                    HarnessIds.Cursor, "windows", "Cursor",
                    HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.LocalProbe, HarnessInstallState.Active,
                    HarnessPlatformEnvs.Windows, null, null, fixedNow, fixedNow),
                new HarnessRegistryEntry(
                    HarnessIds.Cursor, "otlp", "Cursor",
                    HarnessSourceTier.VerifiedOtlpGenAi, HarnessDiscoveryKind.OtlpAuto, HarnessInstallState.Unavailable,
                    HarnessPlatformEnvs.OtlpLoopback, null, null, fixedNow, null, "timeout"),
                // Cline has an Active T3 Windows slot plus an InstalledIdle T2 OTLP slot.
                new HarnessRegistryEntry(
                    HarnessIds.Cline, "windows", "Cline",
                    HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.LocalProbe, HarnessInstallState.Active,
                    HarnessPlatformEnvs.Windows, null, null, fixedNow, fixedNow),
                new HarnessRegistryEntry(
                    HarnessIds.Cline, "otlp", "Cline",
                    HarnessSourceTier.VerifiedOtlpGenAi, HarnessDiscoveryKind.OtlpAuto, HarnessInstallState.InstalledIdle,
                    HarnessPlatformEnvs.OtlpLoopback, null, null, fixedNow, fixedNow.AddHours(-2)),
                // Wrapper T3 Code has an Active T3 slot, while inner Codex CLI only has Unavailable and InstalledIdle T1 slots.
                new HarnessRegistryEntry(
                    HarnessIds.T3Code, "windows", "T3 Code",
                    HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.Builtin, HarnessInstallState.Active,
                    HarnessPlatformEnvs.Windows, null, null, fixedNow, fixedNow),
                new HarnessRegistryEntry(
                    HarnessIds.CodexCli, "windows", "Codex CLI",
                    HarnessSourceTier.NativeResponseLedger, HarnessDiscoveryKind.Builtin, HarnessInstallState.Unavailable,
                    HarnessPlatformEnvs.Windows, null, null, fixedNow, null, "io_error"),
                new HarnessRegistryEntry(
                    HarnessIds.CodexCli, "wsl:Ubuntu-24.04", "Codex CLI",
                    HarnessSourceTier.NativeResponseLedger, HarnessDiscoveryKind.WslProbe, HarnessInstallState.InstalledIdle,
                    HarnessPlatformEnvs.Wsl, "Ubuntu-24.04", null, fixedNow, fixedNow.AddHours(-3))
            ]);
            await nonActiveWorld.HarnessStore.UpsertUsageEventsAsync(
            [
                CreateExactEvent("ev-nonactive-cursor", HarnessIds.Cursor, BillingProviderIds.Anthropic, fixedNow.AddMinutes(-20), 200),
                CreateExactEvent("ev-nonactive-cline", HarnessIds.Cline, BillingProviderIds.OpenAi, fixedNow.AddMinutes(-15), 300),
                new HarnessUsageEvent
                {
                    EventKey = "ev-nonactive-t3-codex",
                    HarnessId = HarnessIds.T3Code,
                    InnerHarnessId = HarnessIds.CodexCli,
                    HarnessSourceTier = HarnessSourceTier.NativeResponseLedger,
                    BillingProviderId = BillingProviderIds.OpenAi,
                    BillingMode = BillingMode.SubscriptionPool,
                    SessionId = "sess-nonactive-t3",
                    ResponseId = "resp_nonactive_t3",
                    ObservedAt = fixedNow.AddMinutes(-10),
                    ModelRaw = "gpt-5",
                    FreshInputTokens = 250,
                    OutputTokens = 150,
                    Exactness = HarnessExactness.Exact,
                    PlatformEnv = HarnessPlatformEnvs.Windows,
                    SourcePosition = "10"
                }
            ]);
            nonActiveWorld.Host.AttachHarnessServices(nonActiveWorld.HarnessStore);
            await nonActiveWorld.StartAsync();

            var doc = await nonActiveWorld.GetJsonAsync("harnesses/overview?range=today&tz=UTC");
            void AssertEventTiers(JsonElement rows, string scope)
            {
                var map = rows.EnumerateArray().ToDictionary(static r => r.GetProperty("harnessId").GetString()!, StringComparer.Ordinal);
                Check(map["cursor"].GetProperty("sourceTier").GetInt32() == 30
                      && map["cursor"].GetProperty("catalogSourceTier").GetInt32() == 30,
                    $"{scope}: Unavailable T2 OTLP slot must not promote Cursor sourceTier above 30.");
                Check(map["cline"].GetProperty("sourceTier").GetInt32() == 30
                      && map["cline"].GetProperty("catalogSourceTier").GetInt32() == 30,
                    $"{scope}: InstalledIdle T2 OTLP slot must not promote Cline sourceTier above 30.");
                Check(map["t3_code"].GetProperty("sourceTier").GetInt32() == 10
                      && map["t3_code"].GetProperty("catalogSourceTier").GetInt32() == 30,
                    $"{scope}: T3 Code's counted T1 Codex event retains tier 10 even when Codex slots are unavailable or idle.");
            }

            AssertEventTiers(doc.GetProperty("byHarness"), "non-active byHarness");
            AssertEventTiers(doc.GetProperty("today").GetProperty("byHarness"), "non-active today.byHarness");
        }
    }

    private static async Task HarnessSourcesFilterNotInstalledAndRedactPathsAsync()
    {
        var fixedNow = new DateTimeOffset(2026, 12, 27, 13, 30, 0, TimeSpan.Zero);
        await using var harness = await ApiWorld.CreateAsync(fixedNow);
        const string secretUser = "secret_alice_user";
        const string pathBobUser = "path_bob_user";
        var windowsUnderscoreOtlpId = $"otlp:c_users_{pathBobUser}_agent";
        var windowsSlashDroppedOtlpId = HarnessIds.FromOtlpService($@"C:\Users\{pathBobUser}\agent");
        var linuxHomeOtlpId = HarnessIds.FromOtlpService($"/home/{pathBobUser}/agent");
        Check(windowsSlashDroppedOtlpId == $"otlp:cusers{pathBobUser}agent",
            $"Expected PR-1 Windows slash-dropped OTLP id, got '{windowsSlashDroppedOtlpId}'.");
        Check(linuxHomeOtlpId == $"otlp:home{pathBobUser}agent",
            $"Expected PR-1 Linux /home slash-dropped OTLP id, got '{linuxHomeOtlpId}'.");

        await harness.HarnessStore.UpsertRegistryEntriesAsync(
        [
            new HarnessRegistryEntry(
                HarnessIds.CodexCli, "windows", "Codex CLI",
                HarnessSourceTier.NativeResponseLedger, HarnessDiscoveryKind.Builtin, HarnessInstallState.Active,
                HarnessPlatformEnvs.Windows, null, HarnessFingerprints.HashLocator($@"C:\Users\{secretUser}\.codex"),
                fixedNow, fixedNow.AddMinutes(-2), null, $"{{\"path\":\"C:/Users/{secretUser}/.codex\"}}"),
            new HarnessRegistryEntry(
                HarnessIds.CodexCli, "otlp", "Codex CLI",
                HarnessSourceTier.VerifiedOtlpGenAi, HarnessDiscoveryKind.OtlpAuto, HarnessInstallState.Active,
                HarnessPlatformEnvs.OtlpLoopback, null, HarnessFingerprints.HashLocator("otlp:codex_cli"),
                fixedNow, fixedNow.AddMinutes(-1)),
            new HarnessRegistryEntry(
                HarnessIds.T3Code, "windows", "T3 Code",
                HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.Builtin, HarnessInstallState.Active,
                HarnessPlatformEnvs.Windows, null, null, fixedNow, fixedNow.AddMinutes(-3)),
            new HarnessRegistryEntry(
                HarnessIds.Cursor, "windows", "HiddenCursor",
                HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.LocalProbe, HarnessInstallState.NotInstalled,
                HarnessPlatformEnvs.Windows, null, null, fixedNow),
            // Builtin with free-text username in displayName AND bare username in lastErrorCode.
            new HarnessRegistryEntry(
                HarnessIds.Cline, "wsl:Ubuntu-24.04", $"Cline ({secretUser})",
                HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.WslProbe, HarnessInstallState.Unavailable,
                HarnessPlatformEnvs.Wsl, "Ubuntu-24.04", null, fixedNow, null,
                secretUser),
            // Builtin with path-like displayName AND allowlisted machine errorCode.
            new HarnessRegistryEntry(
                HarnessIds.RooCode, "windows", $@"C:\Users\{secretUser}\Roo",
                HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.LocalProbe, HarnessInstallState.Unavailable,
                HarnessPlatformEnvs.Windows, null, null, fixedNow, null,
                "unsupported_schema"),
            new HarnessRegistryEntry(
                HarnessIds.Aider, "windows", "Aider",
                HarnessSourceTier.FallbackEstimate, HarnessDiscoveryKind.LocalProbe, HarnessInstallState.InstalledIdle,
                HarnessPlatformEnvs.Windows, null, null, fixedNow, null,
                $@"Failed reading C:\Users\{secretUser}\.aider.chat.history.md"),
            // Dynamic OTLP with safe slug and username-polluted displayName.
            new HarnessRegistryEntry(
                "otlp:my_agent", "otlp", $"OTLP ({secretUser})",
                HarnessSourceTier.VerifiedOtlpGenAi, HarnessDiscoveryKind.OtlpAuto, HarnessInstallState.Active,
                HarnessPlatformEnvs.OtlpLoopback, null, null, fixedNow, fixedNow),
            // Dynamic OTLP whose slug embeds a Windows user-home path (underscore form).
            new HarnessRegistryEntry(
                windowsUnderscoreOtlpId, "otlp", $@"C:\Users\{pathBobUser}\agent",
                HarnessSourceTier.VerifiedOtlpGenAi, HarnessDiscoveryKind.OtlpAuto, HarnessInstallState.Active,
                HarnessPlatformEnvs.OtlpLoopback, null, null, fixedNow, fixedNow),
            // Dynamic OTLP produced by HarnessIds.FromOtlpService on a Windows path (slashes dropped).
            new HarnessRegistryEntry(
                windowsSlashDroppedOtlpId, "otlp", $@"C:\Users\{pathBobUser}\agent",
                HarnessSourceTier.VerifiedOtlpGenAi, HarnessDiscoveryKind.OtlpAuto, HarnessInstallState.Active,
                HarnessPlatformEnvs.OtlpLoopback, null, null, fixedNow, fixedNow),
            // Dynamic OTLP produced by HarnessIds.FromOtlpService on a Linux /home/... path (slashes dropped).
            new HarnessRegistryEntry(
                linuxHomeOtlpId, "otlp", $"/home/{pathBobUser}/agent",
                HarnessSourceTier.VerifiedOtlpGenAi, HarnessDiscoveryKind.OtlpAuto, HarnessInstallState.Active,
                HarnessPlatformEnvs.OtlpLoopback, null, null, fixedNow, fixedNow),
            // Non-builtin custom harness with username appended in displayName.
            new HarnessRegistryEntry(
                "custom_bot", "windows", $"Custom Bot ({secretUser})",
                HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.Manual, HarnessInstallState.InstalledIdle,
                HarnessPlatformEnvs.Windows, null, null, fixedNow)
        ]);
        await harness.HarnessStore.UpsertUsageEventsAsync(
        [
            new HarnessUsageEvent
            {
                EventKey = "ev-redact-safe-otlp",
                HarnessId = "otlp:my_agent",
                HarnessSourceTier = HarnessSourceTier.VerifiedOtlpGenAi,
                BillingProviderId = BillingProviderIds.OpenAi,
                BillingMode = BillingMode.ApiMetered,
                SessionId = "sess-redact-safe",
                ResponseId = "resp_redact_safe",
                ObservedAt = fixedNow.AddMinutes(-25),
                ModelRaw = "gpt-5",
                FreshInputTokens = 10_000,
                Exactness = HarnessExactness.Exact,
                PlatformEnv = HarnessPlatformEnvs.OtlpLoopback,
                SourcePosition = "1"
            },
            new HarnessUsageEvent
            {
                EventKey = "ev-redact-win-underscore",
                HarnessId = windowsUnderscoreOtlpId,
                HarnessSourceTier = HarnessSourceTier.VerifiedOtlpGenAi,
                BillingProviderId = BillingProviderIds.OpenAi,
                BillingMode = BillingMode.ApiMetered,
                SessionId = "sess-redact-win-under",
                ResponseId = "resp_redact_win_under",
                ObservedAt = fixedNow.AddMinutes(-20),
                ModelRaw = "gpt-5",
                FreshInputTokens = 20_000,
                Exactness = HarnessExactness.Exact,
                PlatformEnv = HarnessPlatformEnvs.OtlpLoopback,
                SourcePosition = "2"
            },
            new HarnessUsageEvent
            {
                EventKey = "ev-redact-linux-home",
                HarnessId = linuxHomeOtlpId,
                HarnessSourceTier = HarnessSourceTier.VerifiedOtlpGenAi,
                BillingProviderId = BillingProviderIds.Anthropic,
                BillingMode = BillingMode.ApiMetered,
                SessionId = "sess-redact-linux",
                ResponseId = "resp_redact_linux",
                ObservedAt = fixedNow.AddMinutes(-15),
                ModelRaw = "claude-sonnet-4",
                FreshInputTokens = 30_000,
                Exactness = HarnessExactness.Exact,
                PlatformEnv = HarnessPlatformEnvs.OtlpLoopback,
                SourcePosition = "3"
            },
            new HarnessUsageEvent
            {
                EventKey = "ev-redact-win-dropped",
                HarnessId = windowsSlashDroppedOtlpId,
                HarnessSourceTier = HarnessSourceTier.VerifiedOtlpGenAi,
                BillingProviderId = BillingProviderIds.Google,
                BillingMode = BillingMode.ApiMetered,
                SessionId = "sess-redact-win-drop",
                ResponseId = "resp_redact_win_drop",
                ObservedAt = fixedNow.AddMinutes(-12),
                ModelRaw = "gemini-2.5-pro",
                FreshInputTokens = 40_000,
                Exactness = HarnessExactness.Exact,
                PlatformEnv = HarnessPlatformEnvs.OtlpLoopback,
                SourcePosition = "4"
            },
            new HarnessUsageEvent
            {
                EventKey = "ev-redact-t3-inner-linux",
                HarnessId = HarnessIds.T3Code,
                InnerHarnessId = linuxHomeOtlpId,
                HarnessSourceTier = HarnessSourceTier.WrapperHarnessTurn,
                BillingProviderId = BillingProviderIds.OpenAi,
                BillingMode = BillingMode.ApiMetered,
                SessionId = "sess-redact-t3",
                ResponseId = "resp_redact_t3_inner",
                ObservedAt = fixedNow.AddMinutes(-10),
                ModelRaw = "gpt-5",
                FreshInputTokens = 50_000,
                Exactness = HarnessExactness.Exact,
                PlatformEnv = HarnessPlatformEnvs.Windows,
                SourcePosition = "5"
            }
        ]);
        harness.Host.AttachHarnessServices(harness.HarnessStore);
        await harness.StartAsync();

        static bool IsRedactedOtlpPublicId(string? id)
        {
            const string prefix = "otlp:redacted-";
            if (id is null || id.Length != prefix.Length + 8 || !id.StartsWith(prefix, StringComparison.Ordinal))
            {
                return false;
            }

            for (var i = prefix.Length; i < id.Length; i++)
            {
                var ch = id[i];
                if (!((ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f')))
                {
                    return false;
                }
            }

            return true;
        }

        void AssertNoSentinelLeak(JsonElement responseDoc, string endpointLabel)
        {
            var raw = responseDoc.GetRawText();
            Check(!raw.Contains("HiddenCursor", StringComparison.Ordinal),
                $"{endpointLabel}: NotInstalled harness must be filtered by default.");
            Check(!raw.Contains(secretUser, StringComparison.OrdinalIgnoreCase),
                $"{endpointLabel}: Sentinel username '{secretUser}' must NEVER appear anywhere in JSON response.");
            Check(!raw.Contains(pathBobUser, StringComparison.OrdinalIgnoreCase),
                $"{endpointLabel}: Sentinel path username '{pathBobUser}' must NEVER appear anywhere in JSON response.");
            Check(!raw.Contains(@"C:\", StringComparison.OrdinalIgnoreCase) && !raw.Contains("C:/", StringComparison.OrdinalIgnoreCase),
                $"{endpointLabel}: Absolute Windows paths must never leak.");
            Check(!raw.Contains("/home/", StringComparison.OrdinalIgnoreCase),
                $"{endpointLabel}: Unix /home/ paths must never leak.");
            Check(!raw.Contains("rootLocatorHash", StringComparison.OrdinalIgnoreCase)
                  && !raw.Contains("metadataJson", StringComparison.OrdinalIgnoreCase),
                $"{endpointLabel}: Internal locator hashes and raw metadataJson must not be exposed.");
        }

        string[] AssertSourcesRedacted(JsonElement responseDoc, string endpointLabel)
        {
            AssertNoSentinelLeak(responseDoc, endpointLabel);

            var sources = responseDoc.GetProperty("sources").EnumerateArray().ToArray();
            Check(sources.Length == 11, $"{endpointLabel}: Expected 11 visible sources (excluding NotInstalled cursor), got {sources.Length}.");
            foreach (var item in sources)
            {
                AssertExactKeys(item, ExpectedSourceKeys, $"{endpointLabel} source DTO keys");
            }

            var codexOtlp = sources.Single(static s =>
                s.GetProperty("harnessId").GetString() == "codex_cli"
                && s.GetProperty("platformEnv").GetString() == "otlp_loopback");
            Check(codexOtlp.GetProperty("dedupRole").GetString() == "corroborating_native",
                $"{endpointLabel}: OTLP slot for active T1 codex_cli must report dedupRole=corroborating_native.");

            var t3Source = sources.Single(static s => s.GetProperty("harnessId").GetString() == "t3_code");
            Check(t3Source.GetProperty("dedupRole").GetString() == "outer_attributed",
                $"{endpointLabel}: Wrapper shell t3_code must report dedupRole=outer_attributed.");

            var aiderSource = sources.Single(static s => s.GetProperty("harnessId").GetString() == "aider");
            Check(aiderSource.GetProperty("dedupRole").GetString() == "estimated_fallback",
                $"{endpointLabel}: Tier 4 Aider must report dedupRole=estimated_fallback.");
            Check(aiderSource.GetProperty("errorCode").GetString() == "unavailable",
                $"{endpointLabel}: Path-bearing raw error text must collapse to unavailable.");

            var clineSource = sources.Single(static s => s.GetProperty("harnessId").GetString() == "cline");
            Check(clineSource.GetProperty("displayName").GetString() == "Cline",
                $"{endpointLabel}: Built-in Cline must force catalog DisplayName even when DB holds 'Cline (secret_alice_user)'.");
            Check(clineSource.GetProperty("wslDistro").GetString() == "Ubuntu-24.04",
                $"{endpointLabel}: Valid WSL distro name should be preserved.");
            Check(clineSource.GetProperty("errorCode").GetString() == "unavailable",
                $"{endpointLabel}: Non-allowlisted free-text errorCode 'secret_alice_user' must collapse to 'unavailable'.");

            var rooSource = sources.Single(static s => s.GetProperty("harnessId").GetString() == "roo_code");
            Check(rooSource.GetProperty("displayName").GetString() == "Roo Code",
                $"{endpointLabel}: Built-in Roo Code must force catalog DisplayName.");
            Check(rooSource.GetProperty("errorCode").GetString() == "unsupported_schema",
                $"{endpointLabel}: Allowlisted machine errorCode 'unsupported_schema' must pass through unchanged.");

            var customOtlp = sources.Single(static s => s.GetProperty("harnessId").GetString() == "otlp:my_agent");
            Check(customOtlp.GetProperty("displayName").GetString() == "OTLP (my_agent)",
                $"{endpointLabel}: Dynamic OTLP displayName must use sanitized slug, never dirty raw displayName.");
            Check(customOtlp.GetProperty("dedupRole").GetString() == "primary",
                $"{endpointLabel}: Standalone OTLP harness without active T1 must report dedupRole=primary.");

            var redactedSources = sources
                .Where(static s => IsRedactedOtlpPublicId(s.GetProperty("harnessId").GetString()))
                .ToArray();
            Check(redactedSources.Length == 3,
                $"{endpointLabel}: All 3 path-bearing dynamic OTLP sources (Windows underscore, Windows slash-dropped, Linux /home) must project to 'otlp:redacted-<8hex>', got {redactedSources.Length}.");
            var redactedIds = redactedSources
                .Select(static s => s.GetProperty("harnessId").GetString()!)
                .OrderBy(static id => id, StringComparer.Ordinal)
                .ToArray();
            Check(redactedIds.Distinct(StringComparer.Ordinal).Count() == 3,
                $"{endpointLabel}: Distinct path-bearing dynamic OTLP sources must map to distinct stable anonymous IDs.");
            foreach (var item in redactedSources)
            {
                Check(item.GetProperty("displayName").GetString() == "OTLP (custom)",
                    $"{endpointLabel}: Redacted OTLP source displayName must be 'OTLP (custom)'.");
                Check(item.GetProperty("dedupRole").GetString() == "primary",
                    $"{endpointLabel}: Redacted OTLP source dedupRole must remain 'primary'.");
            }

            var customBot = sources.Single(static s => s.GetProperty("harnessId").GetString() == "custom_bot");
            Check(customBot.GetProperty("displayName").GetString() == "custom_bot",
                $"{endpointLabel}: Non-builtin custom harness with polluted displayName must fall back to sanitized id.");

            return redactedIds;
        }

        // Shared redaction assertions across GET /api/v1/harnesses/sources, POST /api/v1/harnesses/rescan
        // (unattached and attached), GET /api/v1/harnesses/overview, and GET /api/v1/overview/bootstrap.
        var sourcesDoc = await harness.GetJsonAsync("harnesses/sources");
        var expectedRedactedIds = AssertSourcesRedacted(sourcesDoc, "GET /api/v1/harnesses/sources");

        var unattachedRescanDoc = await harness.PostJsonAsync("harnesses/rescan");
        var unattachedRedactedIds = AssertSourcesRedacted(unattachedRescanDoc, "POST /api/v1/harnesses/rescan (unattached)");
        Check(unattachedRedactedIds.SequenceEqual(expectedRedactedIds),
            "Redacted OTLP public IDs must stay stable between GET /sources and unattached POST /rescan.");

        var overviewDoc = await harness.GetJsonAsync("harnesses/overview?range=today&tz=UTC");
        AssertNoSentinelLeak(overviewDoc, "GET /api/v1/harnesses/overview");
        Check(overviewDoc.GetProperty("isExactConserved").GetBoolean(), "Redacted overview must remain exact-conserved.");

        var overviewRows = overviewDoc.GetProperty("byHarness").EnumerateArray().ToArray();
        Check(overviewRows.Any(static r => r.GetProperty("harnessId").GetString() == "otlp:my_agent"
                                           && r.GetProperty("displayName").GetString() == "OTLP (my_agent)"),
            "GET /overview must preserve safe slug 'otlp:my_agent'.");
        var overviewRedactedRows = overviewRows
            .Where(static r => IsRedactedOtlpPublicId(r.GetProperty("harnessId").GetString()))
            .ToArray();
        Check(overviewRedactedRows.Select(static r => r.GetProperty("harnessId").GetString()!)
                .OrderBy(static id => id, StringComparer.Ordinal)
                .SequenceEqual(expectedRedactedIds),
            "GET /overview byHarness must project the exact same 3 stable redacted OTLP public IDs as /sources.");
        foreach (var row in overviewRedactedRows)
        {
            Check(row.GetProperty("displayName").GetString() == "OTLP (custom)",
                "GET /overview redacted OTLP row must report displayName='OTLP (custom)'.");
        }

        var linuxRedactedId = overviewRedactedRows
            .Single(static r => ReadTokenBigInt(r.GetProperty("exactTokens").GetProperty("totalTokens")) == 30_000)
            .GetProperty("harnessId").GetString()!;
        var t3OverviewRow = overviewRows.Single(static r => r.GetProperty("harnessId").GetString() == "t3_code");
        var t3InnerIds = t3OverviewRow.GetProperty("innerHarnessIds").EnumerateArray()
            .Select(static e => e.GetString()!)
            .ToArray();
        Check(t3InnerIds.Length == 1 && t3InnerIds[0] == linuxRedactedId,
            $"GET /overview innerHarnessIds must project path-bearing inner OTLP ID to '{linuxRedactedId}', got [{string.Join(", ", t3InnerIds)}].");

        var todayRows = overviewDoc.GetProperty("today").GetProperty("byHarness").EnumerateArray().ToArray();
        Check(todayRows.Where(static r => IsRedactedOtlpPublicId(r.GetProperty("harnessId").GetString()))
                .Select(static r => r.GetProperty("harnessId").GetString()!)
                .OrderBy(static id => id, StringComparer.Ordinal)
                .SequenceEqual(expectedRedactedIds),
            "GET /overview today.byHarness must project the exact same 3 stable redacted OTLP public IDs.");

        var last7dMap = overviewDoc.GetProperty("last7dByHarness");
        Check(ReadTokenBigInt(last7dMap.GetProperty("otlp:my_agent")) == 10_000,
            "GET /overview last7dByHarness must preserve safe slug 'otlp:my_agent'.");
        Check(last7dMap.EnumerateObject()
                .Select(static p => p.Name)
                .Where(IsRedactedOtlpPublicId)
                .OrderBy(static id => id, StringComparer.Ordinal)
                .SequenceEqual(expectedRedactedIds),
            "GET /overview last7dByHarness keys must match the exact same 3 stable redacted OTLP public IDs.");

        var bootstrapDoc = await harness.GetJsonAsync("overview/bootstrap?tz=UTC", ("X-TokenScope-Harnesses", "1"));
        AssertNoSentinelLeak(bootstrapDoc, "GET /api/v1/overview/bootstrap (opt-in)");
        var summary = bootstrapDoc.GetProperty("harnessSummary");
        var bootTodayMap = summary.GetProperty("todayByHarness");
        Check(ReadTokenBigInt(bootTodayMap.GetProperty("otlp:my_agent")) == 10_000,
            "bootstrap.harnessSummary.todayByHarness must preserve safe slug 'otlp:my_agent'.");
        Check(bootTodayMap.EnumerateObject()
                .Select(static p => p.Name)
                .Where(IsRedactedOtlpPublicId)
                .OrderBy(static id => id, StringComparer.Ordinal)
                .SequenceEqual(expectedRedactedIds),
            "bootstrap.harnessSummary.todayByHarness keys must match the exact same 3 stable redacted OTLP public IDs.");
        Check(ReadTokenBigInt(summary.GetProperty("todayExactTokens")) == 150_000
              && summary.GetProperty("isExactConserved").GetBoolean(),
            "bootstrap.harnessSummary must remain exact-conserved at 150,000 after public ID redaction.");

        await using var dirtyClineCollector = new StaticProbeHarnessCollector(
            HarnessIds.Cline,
            $"Cline ({secretUser})",
            HarnessSourceTier.WrapperHarnessTurn,
            new HarnessProbeResult(
                HarnessId: HarnessIds.Cline,
                InstanceSlot: "wsl:Ubuntu-24.04",
                InstallState: HarnessInstallState.Unavailable,
                DiscoveryKind: HarnessDiscoveryKind.WslProbe,
                PlatformEnv: HarnessPlatformEnvs.Wsl,
                WslDistro: "Ubuntu-24.04",
                RootLocatorHash: null,
                ProbedAtUtc: fixedNow,
                LastActivityAtUtc: null,
                ErrorCode: secretUser));
        await using var discovery = new HarnessDiscoveryService(
            harness.HarnessStore,
            [dirtyClineCollector],
            new HarnessDiscoveryOptions
            {
                WslDiscoveryEnabled = false,
                UtcNow = () => fixedNow
            });
        harness.Host.AttachHarnessServices(harness.HarnessStore, discovery);

        var attachedRescanDoc = await harness.PostJsonAsync("harnesses/rescan");
        Check(attachedRescanDoc.GetProperty("attached").GetBoolean(), "Attached rescan must report attached=true.");
        var attachedRedactedIds = AssertSourcesRedacted(attachedRescanDoc, "POST /api/v1/harnesses/rescan (attached)");
        Check(attachedRedactedIds.SequenceEqual(expectedRedactedIds),
            "Redacted OTLP public IDs must stay stable on attached POST /rescan.");
    }

    private static async Task HarnessSourcesMergeLatestProbeAndHarnessDisabledOverrideAsync()
    {
        // Scenario A (Pure API Merge): Generate an in-memory NotInstalled probe on an empty store first
        // (zero DB writes, CurrentStatuses empty), then seed an older persisted Active row into the store
        // so the test proves MergeHarnessSlots genuinely merges CurrentProbes over stale DB rows.
        {
            var latestTime = new DateTimeOffset(2026, 12, 27, 13, 30, 0, TimeSpan.Zero);
            var staleTime = latestTime.AddMinutes(-10);
            await using var harness = await ApiWorld.CreateAsync(latestTime);

            await using var uninstalledCursorCollector = new StaticProbeHarnessCollector(
                HarnessIds.Cursor,
                "Cursor",
                HarnessSourceTier.WrapperHarnessTurn,
                new HarnessProbeResult(
                    HarnessId: HarnessIds.Cursor,
                    InstanceSlot: "windows",
                    InstallState: HarnessInstallState.NotInstalled,
                    DiscoveryKind: HarnessDiscoveryKind.LocalProbe,
                    PlatformEnv: HarnessPlatformEnvs.Windows,
                    WslDistro: null,
                    RootLocatorHash: null,
                    ProbedAtUtc: latestTime));
            await using var discovery = new HarnessDiscoveryService(
                harness.HarnessStore,
                [uninstalledCursorCollector],
                new HarnessDiscoveryOptions
                {
                    WslDiscoveryEnabled = false,
                    UtcNow = () => latestTime
                });
            var probeCycle = await discovery.RefreshAsync(forceProbe: true);
            Check(probeCycle.RegistryWrites == 0,
                $"Pure-merge discovery on empty DB must perform 0 registry writes, saw {probeCycle.RegistryWrites}.");

            await harness.HarnessStore.UpsertRegistryEntriesAsync(
            [
                new HarnessRegistryEntry(
                    HarnessIds.T3Code, "windows", "T3 Code",
                    HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.Builtin, HarnessInstallState.Active,
                    HarnessPlatformEnvs.Windows, null, null, staleTime, staleTime),
                new HarnessRegistryEntry(
                    HarnessIds.Cursor, "windows", "Cursor",
                    HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.LocalProbe, HarnessInstallState.Active,
                    HarnessPlatformEnvs.Windows, null, null, staleTime, staleTime)
            ]);
            await harness.HarnessStore.UpsertUsageEventsAsync(
            [
                CreateExactEvent("ev-merge-a-t3", HarnessIds.T3Code, BillingProviderIds.OpenAi, latestTime.AddMinutes(-10), 60_000),
                CreateExactEvent("ev-merge-a-cursor", HarnessIds.Cursor, BillingProviderIds.Anthropic, latestTime.AddMinutes(-5), 40_000)
            ]);

            // Explicitly assert pre-merge DB state and in-memory slot snapshots before hitting HTTP.
            var persistedBefore = await harness.HarnessStore.GetRegistryEntriesAsync(includeNotInstalled: true);
            var persistedCursor = persistedBefore.Single(static e => e.HarnessId == HarnessIds.Cursor && e.InstanceSlot == "windows");
            Check(persistedCursor.InstallState == HarnessInstallState.Active && persistedCursor.LastProbeAt == staleTime,
                "Pre-merge DB must still hold older Active Cursor row at staleTime.");
            Check(discovery.CurrentStatuses.Count == 0,
                "Pre-merge CurrentStatuses must be empty for a never-persisted NotInstalled probe.");
            var memoryProbe = discovery.CurrentProbes.Single();
            Check(memoryProbe.HarnessId == HarnessIds.Cursor
                  && memoryProbe.InstanceSlot == "windows"
                  && memoryProbe.InstallState == HarnessInstallState.NotInstalled
                  && memoryProbe.ProbedAtUtc == latestTime,
                "Pre-merge CurrentProbes must hold newer NotInstalled probe for slot 'windows'.");

            harness.Host.AttachHarnessServices(harness.HarnessStore, discovery);
            await harness.StartAsync();

            var visibleSources = (await harness.GetJsonAsync("harnesses/sources")).GetProperty("sources").EnumerateArray().ToArray();
            Check(visibleSources.All(static s => s.GetProperty("harnessId").GetString() != "cursor"),
                "In-memory CurrentProbes NotInstalled must supersede stale persisted Active slot on default sources.");

            var allSources = (await harness.GetJsonAsync("harnesses/sources?includeNotInstalled=true")).GetProperty("sources").EnumerateArray().ToArray();
            var cursorAll = allSources.Single(static s => s.GetProperty("harnessId").GetString() == "cursor");
            Check(cursorAll.GetProperty("installState").GetString() == "not_installed",
                "includeNotInstalled=true must reflect latest CurrentProbes state (not_installed), not stale persisted active.");

            var bootDoc = await harness.GetJsonAsync("overview/bootstrap?tz=UTC", ("X-TokenScope-Harnesses", "1"));
            var summary = bootDoc.GetProperty("harnessSummary");
            Check(summary.GetProperty("activeHarnessCount").GetInt32() == 1,
                "Merged NotInstalled Cursor must be excluded from bootstrap activeHarnessCount.");
            Check(!summary.GetProperty("todayByHarness").TryGetProperty("cursor", out _),
                "Merged NotInstalled Cursor must be excluded from bootstrap todayByHarness.");
            Check(ReadTokenBigInt(summary.GetProperty("todayExactTokens")) == 60_000
                  && summary.GetProperty("isExactConserved").GetBoolean(),
                "Bootstrap summary must drop merged NotInstalled Cursor from todayExactTokens and remain conserved at 60,000.");
        }

        // Scenario B (Pure API Merge): Generate harness-level ("default", windows, Disabled) in-memory on an empty store first,
        // then write older Windows, independent active WSL, and OTLP rows into the store to prove MergeHarnessSlots
        // supersedes only older same-platform Windows rows while keeping active WSL and OTLP slots intact.
        {
            var latestTime = new DateTimeOffset(2026, 12, 27, 13, 30, 0, TimeSpan.Zero);
            var staleTime = latestTime.AddMinutes(-10);
            await using var harness = await ApiWorld.CreateAsync(latestTime);

            await using var clineCollector = new StaticProbeHarnessCollector(
                HarnessIds.Cline,
                "Cline",
                HarnessSourceTier.WrapperHarnessTurn,
                new HarnessProbeResult(
                    HarnessIds.Cline, "windows", HarnessInstallState.Active,
                    HarnessDiscoveryKind.LocalProbe, HarnessPlatformEnvs.Windows, null, null, latestTime));
            await using var cursorCollector = new StaticProbeHarnessCollector(
                HarnessIds.Cursor,
                "Cursor",
                HarnessSourceTier.WrapperHarnessTurn,
                new HarnessProbeResult(
                    HarnessIds.Cursor, "windows", HarnessInstallState.Active,
                    HarnessDiscoveryKind.LocalProbe, HarnessPlatformEnvs.Windows, null, null, latestTime));

            await using var discovery = new HarnessDiscoveryService(
                harness.HarnessStore,
                [clineCollector, cursorCollector],
                new HarnessDiscoveryOptions
                {
                    WslDiscoveryEnabled = false,
                    DisabledHarnesses = new HashSet<string>(StringComparer.Ordinal) { HarnessIds.Cline, HarnessIds.Cursor },
                    UtcNow = () => latestTime
                });
            var disabledCycle = await discovery.RefreshAsync(forceProbe: true);
            Check(disabledCycle.RegistryWrites == 0,
                $"Pure-merge Disabled refresh on empty DB must perform 0 registry writes, saw {disabledCycle.RegistryWrites}.");

            await harness.HarnessStore.UpsertRegistryEntriesAsync(
            [
                new HarnessRegistryEntry(
                    HarnessIds.Cline, "windows", "Cline",
                    HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.LocalProbe, HarnessInstallState.Active,
                    HarnessPlatformEnvs.Windows, null, null, staleTime, staleTime),
                new HarnessRegistryEntry(
                    HarnessIds.Cursor, "windows", "Cursor",
                    HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.LocalProbe, HarnessInstallState.Active,
                    HarnessPlatformEnvs.Windows, null, null, staleTime, staleTime),
                new HarnessRegistryEntry(
                    HarnessIds.Cursor, "wsl:Ubuntu-24.04", "Cursor",
                    HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.WslProbe, HarnessInstallState.Active,
                    HarnessPlatformEnvs.Wsl, "Ubuntu-24.04", null, staleTime, staleTime),
                new HarnessRegistryEntry(
                    HarnessIds.Cursor, "otlp", "Cursor",
                    HarnessSourceTier.VerifiedOtlpGenAi, HarnessDiscoveryKind.OtlpAuto, HarnessInstallState.Active,
                    HarnessPlatformEnvs.OtlpLoopback, null, null, staleTime, staleTime)
            ]);
            await harness.HarnessStore.UpsertUsageEventsAsync(
            [
                CreateExactEvent("ev-merge-b-cline", HarnessIds.Cline, BillingProviderIds.Anthropic, latestTime.AddMinutes(-15), 25_000),
                CreateExactEvent("ev-merge-b-cursor", HarnessIds.Cursor, BillingProviderIds.OpenAi, latestTime.AddMinutes(-10), 75_000, HarnessPlatformEnvs.Wsl)
            ]);

            // Explicitly assert pre-merge DB rows (all Active at staleTime) and in-memory default/Disabled slots.
            var persistedBefore = await harness.HarnessStore.GetRegistryEntriesAsync(includeNotInstalled: true);
            Check(persistedBefore.Count == 4
                  && persistedBefore.All(e => e.InstallState == HarnessInstallState.Active && e.LastProbeAt == staleTime),
                "Pre-merge DB must hold all 4 older Active entries (Cline Windows, Cursor Windows/WSL/OTLP).");
            Check(discovery.CurrentStatuses.Count == 2
                  && discovery.CurrentStatuses.All(s => s.InstanceSlot == "default"
                                                        && s.InstallState == HarnessInstallState.Disabled
                                                        && s.PlatformEnv == HarnessPlatformEnvs.Windows
                                                        && s.LastProbeAt == latestTime),
                "Pre-merge CurrentStatuses must hold harness-level 'default' Disabled slots at latestTime.");
            Check(discovery.CurrentProbes.Count == 2
                  && discovery.CurrentProbes.All(p => p.InstanceSlot == "default"
                                                      && p.InstallState == HarnessInstallState.Disabled
                                                      && p.PlatformEnv == HarnessPlatformEnvs.Windows
                                                      && p.ProbedAtUtc == latestTime),
                "Pre-merge CurrentProbes must hold harness-level 'default' Disabled slots at latestTime.");

            harness.Host.AttachHarnessServices(harness.HarnessStore, discovery);
            await harness.StartAsync();

            var sources = (await harness.GetJsonAsync("harnesses/sources")).GetProperty("sources").EnumerateArray().ToArray();

            var clineSlots = sources.Where(static s => s.GetProperty("harnessId").GetString() == "cline").ToArray();
            Check(clineSlots.Length == 1
                  && clineSlots[0].GetProperty("installState").GetString() == "disabled"
                  && clineSlots[0].GetProperty("platformEnv").GetString() == "windows",
                "Harness-level default/Disabled slot must supersede stale persisted Windows Active slot for Cline.");

            var cursorSlots = sources.Where(static s => s.GetProperty("harnessId").GetString() == "cursor").ToArray();
            Check(cursorSlots.Count(static s => s.GetProperty("platformEnv").GetString() == "windows") == 1
                  && cursorSlots.Single(static s => s.GetProperty("platformEnv").GetString() == "windows").GetProperty("installState").GetString() == "disabled",
                "Harness-level default/Disabled slot must supersede stale Windows Active slot for Cursor without duplicating Windows rows.");
            Check(cursorSlots.Any(static s => s.GetProperty("platformEnv").GetString() == "wsl"
                                              && s.GetProperty("wslDistro").GetString() == "Ubuntu-24.04"
                                              && s.GetProperty("installState").GetString() == "active"),
                "Pure API merge of default/Disabled on Windows must preserve independent active WSL slot.");
            Check(cursorSlots.Any(static s => s.GetProperty("platformEnv").GetString() == "otlp_loopback"
                                              && s.GetProperty("installState").GetString() == "active"),
                "Pure API merge of default/Disabled on Windows must preserve independent active OTLP loopback slot.");

            var bootDoc = await harness.GetJsonAsync("overview/bootstrap?tz=UTC", ("X-TokenScope-Harnesses", "1"));
            var summary = bootDoc.GetProperty("harnessSummary");
            Check(summary.GetProperty("activeHarnessCount").GetInt32() == 1,
                "Disabled-only Cline must be hidden while Cursor with active WSL/OTLP stays visible.");
            var todayByHarness = summary.GetProperty("todayByHarness");
            Check(!todayByHarness.TryGetProperty("cline", out _)
                  && ReadTokenBigInt(todayByHarness.GetProperty("cursor")) == 75_000,
                "todayByHarness must exclude disabled-only Cline and keep Cursor (75,000).");
            Check(ReadTokenBigInt(summary.GetProperty("todayExactTokens")) == 75_000
                  && summary.GetProperty("isExactConserved").GetBoolean(),
                "todayExactTokens must equal 75,000 and remain conserved.");
        }

        // Scenario C (Real Same-DB Restart Retirement aligned with PR-2 HarnessDiscoveryService.cs:381-464):
        // Pre-seed Windows, WSL, and OTLP registrations in the same DB before constructing the disabled discovery service.
        // PR-2 reuses the existing Windows slot as Disabled, retires old WSL to NotInstalled (hidden by default), and keeps OTLP Active.
        {
            var restartTime = new DateTimeOffset(2026, 12, 27, 13, 30, 0, TimeSpan.Zero);
            var priorWindowsTime = restartTime.AddMinutes(-10);
            var priorWslTime = restartTime.AddMinutes(-11);
            await using var harness = await ApiWorld.CreateAsync(restartTime);

            await harness.HarnessStore.UpsertRegistryEntriesAsync(
            [
                new HarnessRegistryEntry(
                    HarnessIds.Cline, "windows", "Cline",
                    HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.LocalProbe, HarnessInstallState.Active,
                    HarnessPlatformEnvs.Windows, null, null, priorWindowsTime, priorWindowsTime),
                new HarnessRegistryEntry(
                    HarnessIds.Cursor, "windows", "Cursor",
                    HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.LocalProbe, HarnessInstallState.Active,
                    HarnessPlatformEnvs.Windows, null, null, priorWindowsTime, priorWindowsTime),
                new HarnessRegistryEntry(
                    HarnessIds.Cursor, "wsl:Ubuntu-24.04", "Cursor",
                    HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.WslProbe, HarnessInstallState.Active,
                    HarnessPlatformEnvs.Wsl, "Ubuntu-24.04", null, priorWslTime, priorWslTime),
                new HarnessRegistryEntry(
                    HarnessIds.Cursor, "otlp", "Cursor",
                    HarnessSourceTier.VerifiedOtlpGenAi, HarnessDiscoveryKind.OtlpAuto, HarnessInstallState.Active,
                    HarnessPlatformEnvs.OtlpLoopback, null, null, priorWindowsTime, priorWindowsTime)
            ]);
            await harness.HarnessStore.UpsertUsageEventsAsync(
            [
                CreateExactEvent("ev-restart-c-cline", HarnessIds.Cline, BillingProviderIds.Anthropic, restartTime.AddMinutes(-15), 25_000),
                CreateExactEvent("ev-restart-c-cursor", HarnessIds.Cursor, BillingProviderIds.OpenAi, restartTime.AddMinutes(-10), 75_000, HarnessPlatformEnvs.OtlpLoopback)
            ]);

            await using var clineCollector = new StaticProbeHarnessCollector(
                HarnessIds.Cline,
                "Cline",
                HarnessSourceTier.WrapperHarnessTurn,
                new HarnessProbeResult(
                    HarnessIds.Cline, "windows", HarnessInstallState.Active,
                    HarnessDiscoveryKind.LocalProbe, HarnessPlatformEnvs.Windows, null, null, restartTime));
            await using var cursorCollector = new StaticProbeHarnessCollector(
                HarnessIds.Cursor,
                "Cursor",
                HarnessSourceTier.WrapperHarnessTurn,
                new HarnessProbeResult(
                    HarnessIds.Cursor, "windows", HarnessInstallState.Active,
                    HarnessDiscoveryKind.LocalProbe, HarnessPlatformEnvs.Windows, null, null, restartTime));

            await using var discovery = new HarnessDiscoveryService(
                harness.HarnessStore,
                [clineCollector, cursorCollector],
                new HarnessDiscoveryOptions
                {
                    WslDiscoveryEnabled = false,
                    DisabledHarnesses = new HashSet<string>(StringComparer.Ordinal) { HarnessIds.Cline, HarnessIds.Cursor },
                    UtcNow = () => restartTime
                });

            var firstCycle = await discovery.RefreshAsync(forceProbe: true);
            Check(firstCycle is { ProbedCount: 0, CollectedCount: 0, RegistryWrites: 3 },
                $"Real restart disable must write Cline/windows Disabled, Cursor/windows Disabled, and Cursor/wsl NotInstalled (3 writes), got {firstCycle}.");
            Check(discovery.CurrentStatuses.Count == 2
                  && discovery.CurrentStatuses.All(static s => s.InstanceSlot == "windows"
                                                               && s.InstallState == HarnessInstallState.Disabled),
                "PR-2 restart disable must reuse existing 'windows' slots rather than creating 'default' slots.");

            var persistedAfter = await harness.HarnessStore.GetRegistryEntriesAsync(includeNotInstalled: true);
            Check(persistedAfter.Single(static e => e.HarnessId == HarnessIds.Cline && e.InstanceSlot == "windows").InstallState == HarnessInstallState.Disabled,
                "DB must record Cline windows slot as Disabled.");
            Check(persistedAfter.Single(static e => e.HarnessId == HarnessIds.Cursor && e.InstanceSlot == "windows").InstallState == HarnessInstallState.Disabled,
                "DB must record Cursor windows slot as Disabled.");
            Check(persistedAfter.Single(static e => e.HarnessId == HarnessIds.Cursor && e.InstanceSlot == "wsl:Ubuntu-24.04").InstallState == HarnessInstallState.NotInstalled,
                "PR-2 must retire stale Cursor WSL slot to NotInstalled.");
            Check(persistedAfter.Single(static e => e.HarnessId == HarnessIds.Cursor && e.InstanceSlot == "otlp").InstallState == HarnessInstallState.Active,
                "PR-2 must preserve independent OTLP slot as Active.");

            var secondCycle = await discovery.RefreshAsync(forceProbe: true);
            Check(secondCycle.RegistryWrites == 0,
                $"Repeated unchanged restart cycle must perform 0 registry writes, got {secondCycle.RegistryWrites}.");

            harness.Host.AttachHarnessServices(harness.HarnessStore, discovery);
            await harness.StartAsync();

            var visibleSources = (await harness.GetJsonAsync("harnesses/sources")).GetProperty("sources").EnumerateArray().ToArray();
            var clineSlots = visibleSources.Where(static s => s.GetProperty("harnessId").GetString() == "cline").ToArray();
            Check(clineSlots.Length == 1
                  && clineSlots[0].GetProperty("platformEnv").GetString() == "windows"
                  && clineSlots[0].GetProperty("installState").GetString() == "disabled",
                "Real restart sources must show Cline windows slot as disabled.");

            var cursorVisible = visibleSources.Where(static s => s.GetProperty("harnessId").GetString() == "cursor").ToArray();
            Check(cursorVisible.Length == 2,
                $"Real restart default sources must expose Cursor windows (disabled) + otlp_loopback (active) and hide retired WSL, got {cursorVisible.Length}.");
            Check(cursorVisible.Single(static s => s.GetProperty("platformEnv").GetString() == "windows").GetProperty("installState").GetString() == "disabled",
                "Real restart Cursor windows slot must be disabled.");
            Check(cursorVisible.Single(static s => s.GetProperty("platformEnv").GetString() == "otlp_loopback").GetProperty("installState").GetString() == "active",
                "Real restart Cursor OTLP slot must remain active.");
            Check(cursorVisible.All(static s => s.GetProperty("platformEnv").GetString() != "wsl"),
                "API must NOT resurrect retired Cursor WSL slot on default /sources.");

            var allSources = (await harness.GetJsonAsync("harnesses/sources?includeNotInstalled=true")).GetProperty("sources").EnumerateArray().ToArray();
            var retiredWsl = allSources.Single(static s => s.GetProperty("harnessId").GetString() == "cursor"
                                                           && s.GetProperty("platformEnv").GetString() == "wsl");
            Check(retiredWsl.GetProperty("wslDistro").GetString() == "Ubuntu-24.04"
                  && retiredWsl.GetProperty("installState").GetString() == "not_installed",
                "includeNotInstalled=true must surface retired Cursor WSL slot as not_installed.");

            var bootDoc = await harness.GetJsonAsync("overview/bootstrap?tz=UTC", ("X-TokenScope-Harnesses", "1"));
            var summary = bootDoc.GetProperty("harnessSummary");
            Check(summary.GetProperty("activeHarnessCount").GetInt32() == 1,
                "Disabled-only Cline must stay hidden while Cursor with active OTLP stays visible.");
            var todayByHarness = summary.GetProperty("todayByHarness");
            Check(!todayByHarness.TryGetProperty("cline", out _)
                  && ReadTokenBigInt(todayByHarness.GetProperty("cursor")) == 75_000,
                "todayByHarness must exclude disabled-only Cline and keep OTLP-active Cursor (75,000).");
            Check(ReadTokenBigInt(summary.GetProperty("todayExactTokens")) == 75_000
                  && summary.GetProperty("isExactConserved").GetBoolean(),
                "Real restart bootstrap.harnessSummary must remain exact-conserved at 75,000.");
        }
    }

    private static async Task HarnessRescanUnattachedAndRateLimitedAsync()
    {
        var fixedNow = new DateTimeOffset(2026, 12, 27, 13, 30, 0, TimeSpan.Zero);
        await using var harness = await ApiWorld.CreateAsync(fixedNow);
        await harness.StartAsync();

        // 1) Unattached discovery service: returns 200 empty result without crashing.
        var unattachedDoc = await harness.PostJsonAsync("harnesses/rescan");
        Check(!unattachedDoc.GetProperty("attached").GetBoolean(), "Unattached rescan must report attached=false.");
        Check(unattachedDoc.GetProperty("probedCount").GetInt32() == 0, "Unattached rescan must report probedCount=0.");
        Check(unattachedDoc.GetProperty("collectedCount").GetInt32() == 0, "Unattached rescan must report collectedCount=0.");
        Check(unattachedDoc.GetProperty("sources").GetArrayLength() == 0, "Unattached rescan must return empty sources.");

        // 2) Attached discovery service: triggers RefreshAsync(forceProbe: true) (probe + incremental sync),
        //    prevents concurrent re-entry, enforces cooldown with matching Retry-After header/body, and recovers after cooldown.
        var probeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var collector = new ControlledHarnessCollector(probeEntered, releaseProbe);
        await using var discovery = new HarnessDiscoveryService(
            harness.HarnessStore,
            [collector],
            new HarnessDiscoveryOptions
            {
                WslDiscoveryEnabled = false,
                UtcNow = () => fixedNow
            });
        harness.Host.HarnessRescanMinInterval = TimeSpan.FromSeconds(10);
        harness.Host.AttachHarnessServices(harness.HarnessStore, discovery);

        var firstTask = harness.SendAsync(HttpMethod.Post, "harnesses/rescan");
        try
        {
            await probeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Concurrent re-entry must be rejected immediately with 429 and consistent Retry-After header + JSON body.
            using (var concurrentResponse = await harness.SendAsync(HttpMethod.Post, "harnesses/rescan"))
            {
                await AssertRescan429Async(
                    concurrentResponse,
                    expectedErrorCode: "rescan_in_progress",
                    expectedInProgress: true);
            }
        }
        finally
        {
            releaseProbe.TrySetResult();
        }

        using (var firstResponse = await firstTask)
        {
            firstResponse.EnsureSuccessStatusCode();
            using var body = JsonDocument.Parse(await firstResponse.Content.ReadAsStringAsync());
            var root = body.RootElement;
            Check(root.GetProperty("attached").GetBoolean(), "Attached rescan must report attached=true.");
            Check(!root.GetProperty("throttled").GetBoolean() && !root.GetProperty("inProgress").GetBoolean(),
                "Successful rescan must report throttled=false and inProgress=false.");
            Check(root.GetProperty("probedCount").GetInt32() == 1, "Attached rescan must report probedCount=1.");
            Check(root.GetProperty("collectedCount").GetInt32() == 1,
                "Attached rescan via RefreshAsync(forceProbe: true) must report collectedCount=1.");
            Check(root.GetProperty("eventsRead").GetInt32() == 2 && root.GetProperty("eventsInserted").GetInt32() == 1
                  && root.GetProperty("checkpointsFlushed").GetInt32() == 1 && root.GetProperty("registryWrites").GetInt32() == 1,
                "Attached rescan must faithfully surface incremental sync counters returned by RefreshAsync(forceProbe: true).");
            Check(root.GetProperty("sources").GetArrayLength() == 1, "Rescan must return discovered source.");
        }
        Check(collector.ProbeCount == 1 && collector.CollectCount == 1,
            $"RefreshAsync must execute ProbeAsync and CollectOnceAsync once across concurrent requests, saw probe={collector.ProbeCount}, collect={collector.CollectCount}.");

        // Immediate retry within cooldown window must return 429 with matching Retry-After header + JSON body.
        using (var throttledResponse = await harness.SendAsync(HttpMethod.Post, "harnesses/rescan"))
        {
            await AssertRescan429Async(
                throttledResponse,
                expectedErrorCode: "rescan_rate_limited",
                expectedInProgress: false);
        }
        Check(collector.ProbeCount == 1 && collector.CollectCount == 1,
            "Cooldown-throttled rescan must not re-invoke ProbeAsync or CollectOnceAsync.");

        // 3) Once cooldown elapses, subsequent rescan succeeds cleanly and runs a fresh cycle.
        harness.Host.HarnessRescanMinInterval = TimeSpan.FromMilliseconds(40);
        await Task.Delay(100);
        var recoveredDoc = await harness.PostJsonAsync("harnesses/rescan");
        Check(recoveredDoc.GetProperty("attached").GetBoolean()
              && !recoveredDoc.GetProperty("throttled").GetBoolean()
              && !recoveredDoc.GetProperty("inProgress").GetBoolean()
              && recoveredDoc.GetProperty("probedCount").GetInt32() == 1
              && recoveredDoc.GetProperty("collectedCount").GetInt32() == 1,
            "Rescan must recover cleanly after cooldown expires.");
        Check(collector.ProbeCount == 2 && collector.CollectCount == 2,
            $"Recovered rescan must invoke a second discovery/collect cycle, saw probe={collector.ProbeCount}, collect={collector.CollectCount}.");

        // 4) Historical visible slot transitioning to NotInstalled via POST /rescan:
        //    no usage collection (collectedCount=0), retires registry once (registryWrites=1),
        //    and a repeated unchanged POST writes 0 registry rows (registryWrites=0).
        {
            await using var retireWorld = await ApiWorld.CreateAsync(fixedNow);
            await retireWorld.HarnessStore.UpsertRegistryEntriesAsync(
            [
                new HarnessRegistryEntry(
                    HarnessIds.Cursor, "windows", "Cursor",
                    HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.LocalProbe, HarnessInstallState.Active,
                    HarnessPlatformEnvs.Windows, null, null, fixedNow.AddMinutes(-10), fixedNow.AddMinutes(-10))
            ]);

            await using var uninstalledCursor = new StaticProbeHarnessCollector(
                HarnessIds.Cursor,
                "Cursor",
                HarnessSourceTier.WrapperHarnessTurn,
                new HarnessProbeResult(
                    HarnessId: HarnessIds.Cursor,
                    InstanceSlot: "windows",
                    InstallState: HarnessInstallState.NotInstalled,
                    DiscoveryKind: HarnessDiscoveryKind.LocalProbe,
                    PlatformEnv: HarnessPlatformEnvs.Windows,
                    WslDistro: null,
                    RootLocatorHash: null,
                    ProbedAtUtc: fixedNow));
            await using var retireDiscovery = new HarnessDiscoveryService(
                retireWorld.HarnessStore,
                [uninstalledCursor],
                new HarnessDiscoveryOptions
                {
                    WslDiscoveryEnabled = false,
                    UtcNow = () => fixedNow
                });
            retireWorld.Host.HarnessRescanMinInterval = TimeSpan.Zero;
            retireWorld.Host.AttachHarnessServices(retireWorld.HarnessStore, retireDiscovery);
            await retireWorld.StartAsync();

            var firstRetireDoc = await retireWorld.PostJsonAsync("harnesses/rescan");
            Check(firstRetireDoc.GetProperty("attached").GetBoolean()
                  && firstRetireDoc.GetProperty("probedCount").GetInt32() == 1
                  && firstRetireDoc.GetProperty("collectedCount").GetInt32() == 0
                  && firstRetireDoc.GetProperty("eventsRead").GetInt32() == 0
                  && firstRetireDoc.GetProperty("eventsInserted").GetInt32() == 0
                  && firstRetireDoc.GetProperty("checkpointsFlushed").GetInt32() == 0
                  && firstRetireDoc.GetProperty("registryWrites").GetInt32() == 1
                  && firstRetireDoc.GetProperty("sources").GetArrayLength() == 0,
                "First POST /rescan retiring a historically visible slot must report collectedCount=0, registryWrites=1, and hide the retired slot.");
            Check(uninstalledCursor.CollectCount == 0,
                "Retiring a slot to NotInstalled must never invoke CollectOnceAsync.");

            var allAfterRetire = (await retireWorld.GetJsonAsync("harnesses/sources?includeNotInstalled=true"))
                .GetProperty("sources").EnumerateArray().ToArray();
            var retiredCursor = allAfterRetire.Single(static s => s.GetProperty("harnessId").GetString() == "cursor");
            Check(retiredCursor.GetProperty("installState").GetString() == "not_installed",
                "Retired Cursor slot must be persisted as not_installed.");

            var secondRetireDoc = await retireWorld.PostJsonAsync("harnesses/rescan");
            Check(secondRetireDoc.GetProperty("attached").GetBoolean()
                  && secondRetireDoc.GetProperty("probedCount").GetInt32() == 1
                  && secondRetireDoc.GetProperty("collectedCount").GetInt32() == 0
                  && secondRetireDoc.GetProperty("registryWrites").GetInt32() == 0
                  && secondRetireDoc.GetProperty("sources").GetArrayLength() == 0,
                "Second unchanged POST /rescan after retirement must report collectedCount=0 and registryWrites=0.");
            Check(uninstalledCursor.CollectCount == 0,
                "Repeated NotInstalled POST /rescan must still never invoke CollectOnceAsync.");
        }

        // 5) Single atomic attached snapshot per POST /rescan request:
        //    swapping AttachHarnessServices while A's probe is paused must still return A's counts AND A's sources.
        {
            await using var swapWorld = await ApiWorld.CreateAsync(fixedNow);
            var swapProbeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var swapReleaseProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var collectorA = new ControlledHarnessCollector(swapProbeEntered, swapReleaseProbe);
            await using var discoveryA = new HarnessDiscoveryService(
                swapWorld.HarnessStore,
                [collectorA],
                new HarnessDiscoveryOptions
                {
                    WslDiscoveryEnabled = false,
                    UtcNow = () => fixedNow
                });

            var storeB = new HarnessUsageStore(Path.Combine(swapWorld.RootPath, "swap-b.db"));
            try
            {
                await storeB.EnsureSchemaAsync();
                await storeB.UpsertRegistryEntriesAsync(
                [
                    new HarnessRegistryEntry(
                        HarnessIds.Cursor, "windows", "Cursor",
                        HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.LocalProbe, HarnessInstallState.Active,
                        HarnessPlatformEnvs.Windows, null, null, fixedNow, fixedNow)
                ]);
                await using var discoveryB = new HarnessDiscoveryService(
                    storeB,
                    Array.Empty<IHarnessCollector>(),
                    new HarnessDiscoveryOptions
                    {
                        WslDiscoveryEnabled = false,
                        UtcNow = () => fixedNow
                    });

                swapWorld.Host.HarnessRescanMinInterval = TimeSpan.Zero;
                swapWorld.Host.AttachHarnessServices(swapWorld.HarnessStore, discoveryA);
                await swapWorld.StartAsync();

                var inflightRescan = swapWorld.SendAsync(HttpMethod.Post, "harnesses/rescan");
                try
                {
                    await swapProbeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    // Swap attached services to B while A's rescan is paused mid-flight.
                    swapWorld.Host.AttachHarnessServices(storeB, discoveryB);
                }
                finally
                {
                    swapReleaseProbe.TrySetResult();
                }

                using var inflightResponse = await inflightRescan;
                inflightResponse.EnsureSuccessStatusCode();
                using var inflightBody = JsonDocument.Parse(await inflightResponse.Content.ReadAsStringAsync());
                var inflightRoot = inflightBody.RootElement;
                Check(inflightRoot.GetProperty("attached").GetBoolean()
                      && inflightRoot.GetProperty("probedCount").GetInt32() == 1
                      && inflightRoot.GetProperty("collectedCount").GetInt32() == 1
                      && inflightRoot.GetProperty("registryWrites").GetInt32() == 1,
                    "In-flight POST /rescan must return snapshot A's cycle counts.");
                var inflightSources = inflightRoot.GetProperty("sources").EnumerateArray().ToArray();
                Check(inflightSources.Length == 1
                      && inflightSources[0].GetProperty("harnessId").GetString() == HarnessIds.GeminiCli,
                    "In-flight POST /rescan must read sources from the same atomic attached snapshot A (gemini_cli), never B (cursor).");

                var afterSwapSources = (await swapWorld.GetJsonAsync("harnesses/sources")).GetProperty("sources").EnumerateArray().ToArray();
                Check(afterSwapSources.Length == 1
                      && afterSwapSources[0].GetProperty("harnessId").GetString() == HarnessIds.Cursor,
                    "Subsequent request after swap must observe attached snapshot B (cursor).");
            }
            finally
            {
                storeB.ClearIdleConnectionPool();
            }
        }
    }

    private static async Task HarnessUnattachedFallbackStoreConcurrentColdReadAndShutdownAsync()
    {
        var fixedNow = new DateTimeOffset(2026, 12, 27, 13, 30, 0, TimeSpan.Zero);
        // Do NOT pre-create harness schema and do NOT call AttachHarnessServices -> exercises lazy fallback store cold start.
        await using var harness = await ApiWorld.CreateAsync(fixedNow, preCreateHarnessSchema: false);
        await harness.StartAsync();

        var overviewTask = harness.GetJsonAsync("harnesses/overview?range=today&tz=UTC");
        var sourcesTask = harness.GetJsonAsync("harnesses/sources");
        var bootstrapTask = harness.GetJsonAsync("overview/bootstrap?tz=UTC", ("X-TokenScope-Harnesses", "1"));
        var rescanTask = harness.PostJsonAsync("harnesses/rescan");

        await Task.WhenAll(overviewTask, sourcesTask, bootstrapTask, rescanTask);

        var overviewDoc = overviewTask.Result;
        Check(overviewDoc.GetProperty("isExactConserved").GetBoolean()
              && ReadTokenBigInt(overviewDoc.GetProperty("activeEventCount")) == 0,
            "Unattached fallback cold overview must read cold database without creating schema tables and report conserved empty state.");

        var sourcesDoc = sourcesTask.Result;
        Check(sourcesDoc.GetProperty("sources").GetArrayLength() == 0,
            "Unattached fallback cold sources must return empty list.");
        Check(!sourcesDoc.GetProperty("attached").GetBoolean()
              && !sourcesDoc.GetProperty("discoveryPending").GetBoolean(),
            "Unattached fallback cold sources must report attached=false and discoveryPending=false.");

        var summary = bootstrapTask.Result.GetProperty("harnessSummary");
        Check(summary.GetProperty("activeHarnessCount").GetInt32() == 0
              && ReadTokenBigInt(summary.GetProperty("todayExactTokens")) == 0
              && summary.GetProperty("isExactConserved").GetBoolean(),
            "Unattached fallback cold bootstrap.harnessSummary must return conserved empty state.");

        var rescanDoc = rescanTask.Result;
        Check(!rescanDoc.GetProperty("attached").GetBoolean()
              && rescanDoc.GetProperty("probedCount").GetInt32() == 0
              && rescanDoc.GetProperty("sources").GetArrayLength() == 0,
            "Unattached rescan must stay attached=false with empty sources.");

        // P1-1: Unattached cold fallback reads must never open ReadWriteCreate or create sidecar schema tables.
        await using (var roConn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = harness.Repository.DatabasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString()))
        {
            await roConn.OpenAsync();
            await using var tableCheck = roConn.CreateCommand();
            tableCheck.CommandText =
                "SELECT COUNT(*) FROM sqlite_schema WHERE type = 'table' AND name IN ('harness_registry', 'harness_usage_events', 'harness_checkpoints');";
            var harnessTableCount = Convert.ToInt64(await tableCheck.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
            Check(harnessTableCount == 0,
                $"Unattached cold fallback reads must create 0 harness sidecar tables, found {harnessTableCount}.");
        }

        // Write into the same SQLite DB through an independent store instance and verify the fallback store reads it.
        var externalStore = new HarnessUsageStore(harness.Repository.DatabasePath);
        await externalStore.UpsertUsageEventsAsync(
        [
            CreateExactEvent("ev-fallback-read", HarnessIds.Cursor, BillingProviderIds.Anthropic, fixedNow.AddMinutes(-5), 50_000)
        ]);
        externalStore.ClearIdleConnectionPool();

        var postWriteOverview = await harness.GetJsonAsync("harnesses/overview?range=today&tz=UTC");
        Check(ReadTokenBigInt(postWriteOverview.GetProperty("globalExactTokens").GetProperty("totalTokens")) == 50_000
              && postWriteOverview.GetProperty("isExactConserved").GetBoolean(),
            "Unattached fallback store must observe persisted sidecar events from the shared database.");

        // Exercise real shutdown order (StopAsync -> DisposeAsync) without pre-clearing global SQLite pools.
        await harness.Host.StopAsync();
        await harness.Host.DisposeAsync();
    }

    private static async Task HarnessDiscoveryLifecycleAndHostRestartIsolationAsync()
    {
        var fixedNow = new DateTimeOffset(2026, 12, 27, 13, 30, 0, TimeSpan.Zero);

        // 1) Normal shutdown cancels and drains in-flight POST /rescan before disposing collector once.
        {
            await using var world = await ApiWorld.CreateAsync(fixedNow);
            var collectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseCollect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var collector = new BlockingDisposableHarnessCollector(
                HarnessIds.OpenCode,
                collectEntered,
                releaseCollect,
                honorCancellation: true);
            var discovery = new HarnessDiscoveryService(
                world.HarnessStore,
                [collector],
                new HarnessDiscoveryOptions
                {
                    WslDiscoveryEnabled = false,
                    UtcNow = () => fixedNow
                });
            world.Host.HarnessRescanMinInterval = TimeSpan.Zero;
            world.Host.AttachHarnessServices(world.HarnessStore, discovery);
            await world.StartAsync();

            var beforeSources = await world.GetJsonAsync("harnesses/sources");
            Check(beforeSources.GetProperty("attached").GetBoolean()
                  && beforeSources.GetProperty("discoveryPending").GetBoolean()
                  && beforeSources.GetProperty("lastProbeAtUtc").ValueKind == JsonValueKind.Null,
                "Before first discovery cycle completes, GET /harnesses/sources must report attached=true and discoveryPending=true.");

            var inflightRescan = world.SendAsync(HttpMethod.Post, "harnesses/rescan");
            try
            {
                await collectEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await world.Host.StopAsync();
            }
            finally
            {
                releaseCollect.TrySetResult();
            }

            try
            {
                using var stoppedResponse = await inflightRescan.WaitAsync(TimeSpan.FromSeconds(5));
                Check(stoppedResponse.StatusCode == HttpStatusCode.ServiceUnavailable,
                    $"Shutdown-interrupted POST /rescan must return 503 when response arrives, got {(int)stoppedResponse.StatusCode}.");
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                // Acceptable if Kestrel closed the loopback connection during teardown.
            }

            await discovery.DisposeAsync();
            Check(collector.DisposeCount == 1 && !collector.DisposedWhileCollecting,
                $"Collector must be disposed exactly once after active refresh exits, saw count={collector.DisposeCount}, whileCollecting={collector.DisposedWhileCollecting}.");
            await discovery.DisposeAsync();
            Check(collector.DisposeCount == 1,
                $"Repeated DisposeAsync must never dispose a collector more than once, saw {collector.DisposeCount}.");
        }

        // 2a) Pre-timeout release boundary: verify DisposeAsync genuinely waits on _gate before DisposeTimeout
        //     expires (never returns early while RefreshAsync is still collecting), then completes cleanly once released.
        {
            await using var world = await ApiWorld.CreateAsync(fixedNow);
            var collectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseCollect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var collector = new BlockingDisposableHarnessCollector(
                HarnessIds.Cursor,
                collectEntered,
                releaseCollect,
                honorCancellation: false);
            var discovery = new HarnessDiscoveryService(
                world.HarnessStore,
                [collector],
                new HarnessDiscoveryOptions
                {
                    WslDiscoveryEnabled = false,
                    DisposeTimeout = TimeSpan.FromSeconds(5),
                    UtcNow = () => fixedNow
                });

            var refreshTask = discovery.RefreshAsync(forceProbe: true);
            Task? disposeTask = null;
            try
            {
                await collectEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                disposeTask = discovery.DisposeAsync().AsTask();
                await Task.Delay(80);
                Check(!disposeTask.IsCompleted,
                    "DisposeAsync must wait for in-flight RefreshAsync before DisposeTimeout expires rather than returning early.");
                Check(collector.DisposeCount == 0 && !collector.DisposedWhileCollecting,
                    $"Collector must not be disposed while RefreshAsync is still active before release, saw count={collector.DisposeCount}.");
            }
            finally
            {
                releaseCollect.TrySetResult();
            }

            await refreshTask.WaitAsync(TimeSpan.FromSeconds(5));
            if (disposeTask is not null)
            {
                await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
            }

            Check(collector.DisposeCount == 1 && !collector.DisposedWhileCollecting,
                $"Pre-timeout release must dispose collector exactly once without overlap, saw count={collector.DisposeCount}, whileCollecting={collector.DisposedWhileCollecting}.");
        }

        // 2b) Drain timeout boundary: DisposeAsync stays bounded AND never disposes collector while RefreshAsync is active;
        //     once the blocked collector unblocks, deferred cleanup disposes it exactly once.
        {
            await using var world = await ApiWorld.CreateAsync(fixedNow);
            var collectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseCollect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var collector = new BlockingDisposableHarnessCollector(
                HarnessIds.GeminiCli,
                collectEntered,
                releaseCollect,
                honorCancellation: false);
            var discovery = new HarnessDiscoveryService(
                world.HarnessStore,
                [collector],
                new HarnessDiscoveryOptions
                {
                    WslDiscoveryEnabled = false,
                    DisposeTimeout = TimeSpan.FromMilliseconds(150),
                    UtcNow = () => fixedNow
                });

            var refreshTask = discovery.RefreshAsync(forceProbe: true);
            try
            {
                await collectEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                var watch = Stopwatch.StartNew();
                await discovery.DisposeAsync();
                watch.Stop();
                Check(watch.Elapsed < TimeSpan.FromSeconds(2),
                    $"DisposeAsync must stay bounded by DisposeTimeout when RefreshAsync is stuck, took {watch.Elapsed.TotalMilliseconds:F0}ms.");
                Check(collector.DisposeCount == 0 && !collector.DisposedWhileCollecting,
                    $"DisposeAsync must NEVER dispose a collector while RefreshAsync is still active, saw count={collector.DisposeCount}, whileCollecting={collector.DisposedWhileCollecting}.");
            }
            finally
            {
                releaseCollect.TrySetResult();
            }

            await refreshTask.WaitAsync(TimeSpan.FromSeconds(5));
            Check(collector.DisposeCount == 1 && !collector.DisposedWhileCollecting,
                $"Deferred collector disposal after RefreshAsync unwinds must run exactly once without overlap, saw count={collector.DisposeCount}, whileCollecting={collector.DisposedWhileCollecting}.");
            await discovery.DisposeAsync();
            Check(collector.DisposeCount == 1,
                $"Second DisposeAsync after deferred disposal must keep DisposeCount == 1, saw {collector.DisposeCount}.");
        }

        // 2c) RunAsync() with CancellationToken.None (no external cancellation) must exit cleanly when
        //     interleaved with DisposeAsync() — _disposeCts must never be prematurely disposed by RefreshAsync.
        {
            await using var world = await ApiWorld.CreateAsync(fixedNow);
            var collectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseCollect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var collector = new BlockingDisposableHarnessCollector(
                HarnessIds.OpenCode,
                collectEntered,
                releaseCollect,
                honorCancellation: false);
            var discovery = new HarnessDiscoveryService(
                world.HarnessStore,
                [collector],
                new HarnessDiscoveryOptions
                {
                    WslDiscoveryEnabled = false,
                    InitialDelay = TimeSpan.Zero,
                    ActivePollInterval = TimeSpan.FromMilliseconds(10),
                    IdlePollInterval = TimeSpan.FromMilliseconds(10),
                    DisposeTimeout = TimeSpan.FromSeconds(5),
                    UtcNow = () => fixedNow
                });

            var runTask = discovery.RunAsync(CancellationToken.None);
            Task? disposeTask = null;
            try
            {
                await collectEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                disposeTask = discovery.DisposeAsync().AsTask();
                await Task.Delay(50);
                Check(!disposeTask.IsCompleted, "DisposeAsync must wait for in-flight RunAsync refresh before release.");
            }
            finally
            {
                releaseCollect.TrySetResult();
            }

            if (disposeTask is not null)
            {
                await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
            }

            await runTask.WaitAsync(TimeSpan.FromSeconds(5));
            Check(collector.DisposeCount == 1 && !collector.DisposedWhileCollecting,
                $"RunAsync(CancellationToken.None) interleaved with DisposeAsync must exit cleanly and dispose collector once, saw count={collector.DisposeCount}, whileCollecting={collector.DisposedWhileCollecting}.");
        }

        // 3) Overlapping StopAsync / StartAsync generation isolation & per-generation rate-limit isolation:
        //    explicitly verify gen-1 StopAsync is STILL in-flight when gen-2 starts, old StopAsync does not
        //    await gen-2 background tasks, old response returns 503 if delivered, gen-2 first POST succeeds
        //    with 200 OK even under a non-zero cooldown window (independent of gen-1 rate-limit), and gen-2
        //    subsequent immediate POST returns 429 rescan_rate_limited.
        {
            await using var world = await ApiWorld.CreateAsync(fixedNow);
            var collectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseCollect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var collector = new BlockingDisposableHarnessCollector(
                HarnessIds.OpenCode,
                collectEntered,
                releaseCollect,
                honorCancellation: false);
            await using var discovery = new HarnessDiscoveryService(
                world.HarnessStore,
                [collector],
                new HarnessDiscoveryOptions
                {
                    WslDiscoveryEnabled = false,
                    UtcNow = () => fixedNow
                });
            // Keep a long non-zero cooldown window to verify per-generation rate-limit isolation.
            world.Host.HarnessRescanMinInterval = TimeSpan.FromSeconds(30);
            world.Host.AttachHarnessServices(world.HarnessStore, discovery);
            await world.StartAsync();

            var gen1Rescan = world.SendAsync(HttpMethod.Post, "harnesses/rescan");
            Task? gen1Stop = null;
            try
            {
                await collectEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                gen1Stop = world.Host.StopAsync();

                var deadline = Stopwatch.StartNew();
                while (world.Host.BaseUri is not null && deadline.Elapsed < TimeSpan.FromSeconds(5))
                {
                    await Task.Delay(10);
                }

                Check(world.Host.BaseUri is null, "Gen-1 StopAsync must clear BaseUri before finishing drain.");
                Check(!gen1Stop.IsCompleted,
                    "Gen-1 StopAsync must still be in-flight draining lifecycle1 BEFORE gen-2 starts.");

                // Start gen-2 while gen-1 StopAsync is explicitly blocked draining lifecycle1.
                await world.StartAsync();
                Check(!gen1Stop.IsCompleted,
                    "Gen-1 StopAsync must remain blocked on lifecycle1 until releaseCollect is signaled, confirming true overlap with gen-2.");
            }
            finally
            {
                releaseCollect.TrySetResult();
            }

            if (gen1Stop is not null)
            {
                await gen1Stop.WaitAsync(TimeSpan.FromSeconds(5));
            }

            try
            {
                using var gen1Resp = await gen1Rescan.WaitAsync(TimeSpan.FromSeconds(5));
                Check(gen1Resp.StatusCode == HttpStatusCode.ServiceUnavailable,
                    $"Stopping gen-1 POST /rescan must return 503 ServiceUnavailable when HTTP response arrives, got {(int)gen1Resp.StatusCode}.");
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                // Acceptable if Kestrel closed the loopback socket during gen-1 teardown.
            }

            // Gen-2 first POST /rescan must succeed (200 OK) even under a 30s min interval, proving both
            // per-generation gate isolation and per-generation rate-limit timestamp isolation.
            var gen2Doc = await world.PostJsonAsync("harnesses/rescan");
            Check(gen2Doc.GetProperty("attached").GetBoolean()
                  && gen2Doc.GetProperty("probedCount").GetInt32() == 1,
                "Gen-2 first POST /rescan must return 200 OK after overlapping gen-1 StopAsync completes.");

            // Immediate 2nd POST on gen-2 must return 429 rescan_rate_limited (distinct from 503 shutdown gate).
            using (var gen2RateLimited = await world.SendAsync(HttpMethod.Post, "harnesses/rescan"))
            {
                await AssertRescan429Async(
                    gen2RateLimited,
                    expectedErrorCode: "rescan_rate_limited",
                    expectedInProgress: false);
            }

            // Clean stop + immediate restart within the 30s window must start gen-3 with a fresh rate-limit timestamp.
            await world.Host.StopAsync();
            await world.StartAsync();
            var gen3Doc = await world.PostJsonAsync("harnesses/rescan");
            Check(gen3Doc.GetProperty("attached").GetBoolean()
                  && gen3Doc.GetProperty("probedCount").GetInt32() == 1,
                "Gen-3 first POST /rescan must not be rate-limited by gen-2's completed timestamp.");

            var afterSources = await world.GetJsonAsync("harnesses/sources");
            Check(afterSources.GetProperty("attached").GetBoolean()
                  && !afterSources.GetProperty("discoveryPending").GetBoolean()
                  && afterSources.GetProperty("lastProbeAtUtc").ValueKind == JsonValueKind.String,
                "After a completed discovery cycle, GET /harnesses/sources must report discoveryPending=false and non-null lastProbeAtUtc.");

            // Verify overview.activeHarnessCount reflects historical estimated usage (yesterday T4 Aider + today Cursor)
            // even on range=today.
            await world.HarnessStore.UpsertUsageEventsAsync(
            [
                CreateExactEvent("ev-lc-cursor-today", HarnessIds.Cursor, BillingProviderIds.Anthropic, fixedNow.AddMinutes(-5), 10_000),
                new HarnessUsageEvent
                {
                    EventKey = "ev-lc-aider-yesterday-est",
                    HarnessId = HarnessIds.Aider,
                    HarnessSourceTier = HarnessSourceTier.FallbackEstimate,
                    BillingProviderId = BillingProviderIds.OpenAi,
                    BillingMode = BillingMode.ApiMetered,
                    SessionId = "sess-lc-aider",
                    ObservedAt = fixedNow.AddDays(-1),
                    ModelRaw = "gpt-4.1",
                    FreshInputTokens = 300,
                    OutputTokens = 100,
                    Exactness = HarnessExactness.Estimated,
                    PlatformEnv = HarnessPlatformEnvs.Windows,
                    SourcePosition = "1"
                }
            ]);

            var todayOverview = await world.GetJsonAsync("harnesses/overview?range=today&tz=UTC");
            Check(todayOverview.GetProperty("activeHarnessCount").GetInt32() == 2,
                $"GET /harnesses/overview?range=today must report all-history activeHarnessCount=2 (Cursor today exact + Aider yesterday estimated), got {todayOverview.GetProperty("activeHarnessCount").GetInt32()}.");
        }
    }

    private static async Task OtelSnippetsRedactedWithoutSecretLeakAsync()
    {
        var fixedNow = new DateTimeOffset(2026, 12, 27, 13, 30, 0, TimeSpan.Zero);
        const string realSecret = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        await using var harness = await ApiWorld.CreateAsync(fixedNow, otelPort: 4329, otelSecretOnDisk: realSecret);
        await harness.StartAsync();

        var doc = await harness.GetJsonAsync("otel/snippets");
        var raw = doc.GetRawText();
        Check(!raw.Contains(realSecret, StringComparison.OrdinalIgnoreCase),
            "GET /api/v1/otel/snippets must NEVER disclose the real local Bearer secret.");
        Check(doc.GetProperty("port").GetInt32() == 4329, "Expected configured OTLP port 4329.");
        Check(doc.GetProperty("endpoint").GetString() == "http://127.0.0.1:4329", "Expected loopback OTLP endpoint.");
        Check(doc.GetProperty("redacted").GetBoolean() && doc.GetProperty("readOnly").GetBoolean(),
            "Snippets response must be explicitly redacted and readOnly.");

        var snippets = doc.GetProperty("snippets").EnumerateArray().ToArray();
        Check(snippets.Length == 4, $"Expected 4 OTLP snippet entries, got {snippets.Length}.");

        var byId = snippets.ToDictionary(static s => s.GetProperty("id").GetString()!, StringComparer.Ordinal);
        foreach (var envId in new[] { "genai", "claude_code", "gemini_env" })
        {
            var item = byId[envId];
            Check(item.GetProperty("redacted").GetBoolean(), $"{envId} must be marked redacted=true.");
            var preview = item.GetProperty("redactedPreview").GetString() ?? string.Empty;
            Check(preview.Contains("Authorization=Bearer <local-secret>", StringComparison.Ordinal),
                $"{envId} preview must use <local-secret> placeholder.");
            Check(!preview.Contains(realSecret, StringComparison.OrdinalIgnoreCase),
                $"{envId} preview must never contain real secret.");
        }

        var geminiJson = byId["gemini_cli"].GetProperty("redactedPreview").GetString() ?? string.Empty;
        using var parsedGemini = JsonDocument.Parse(geminiJson);
        var telemetry = parsedGemini.RootElement.GetProperty("telemetry");
        Check(telemetry.GetProperty("otlpEndpoint").GetString() == "http://127.0.0.1:4329"
              && !telemetry.GetProperty("logPrompts").GetBoolean(),
            "Gemini CLI JSON snippet must target local loopback port with logPrompts=false.");

        // Attempting to pass query parameters (such as ?includeSecret=true) must be rejected with 400.
        using var badQuery = await harness.SendAsync(HttpMethod.Get, "otel/snippets?includeSecret=true");
        Check(badQuery.StatusCode == HttpStatusCode.BadRequest,
            $"GET /api/v1/otel/snippets with query parameters must return 400, got {(int)badQuery.StatusCode}.");
    }

    private static async Task Auth401AndInvalidQuery400Async()
    {
        var fixedNow = new DateTimeOffset(2026, 12, 27, 13, 30, 0, TimeSpan.Zero);
        await using var harness = await ApiWorld.CreateAsync(fixedNow);
        await harness.StartAsync();

        // Missing auth token -> 401 across all 4 endpoints.
        using var unauthClient = new HttpClient { BaseAddress = new Uri(harness.Host.BaseUri!, "api/v1/") };
        foreach (var (method, path) in new[]
                 {
                     (HttpMethod.Get, "harnesses/overview"),
                     (HttpMethod.Get, "harnesses/sources"),
                     (HttpMethod.Post, "harnesses/rescan"),
                     (HttpMethod.Get, "otel/snippets")
                 })
        {
            using var req = new HttpRequestMessage(method, path);
            using var resp = await unauthClient.SendAsync(req);
            Check(resp.StatusCode == HttpStatusCode.Unauthorized,
                $"{method} /api/v1/{path} without token must return 401, got {(int)resp.StatusCode}.");
        }

        // Wrong auth token -> 401.
        using (var wrongTokenReq = new HttpRequestMessage(HttpMethod.Get, "harnesses/overview"))
        {
            wrongTokenReq.Headers.Add("X-TokenScope-Token", "invalid-token");
            using var wrongResp = await unauthClient.SendAsync(wrongTokenReq);
            Check(wrongResp.StatusCode == HttpStatusCode.Unauthorized, "Wrong access token must return 401.");
        }

        // Authenticated invalid range / tz / unknown / duplicate query parameters -> 400.
        foreach (var badPath in new[]
                 {
                     "harnesses/overview?range=invalid",
                     "harnesses/overview?range=24h",
                     "harnesses/overview?range=today&range=7d",
                     "harnesses/overview?tz=Bad%2FZone",
                     "harnesses/overview?tz=Eastern%20Standard%20Time",
                     "harnesses/overview?unknown=1",
                     "harnesses/sources?unknown=1",
                     "harnesses/sources?includeNotInstalled=maybe"
                 })
        {
            using var resp = await harness.SendAsync(HttpMethod.Get, badPath);
            Check(resp.StatusCode == HttpStatusCode.BadRequest,
                $"GET /api/v1/{badPath} must return 400, got {(int)resp.StatusCode}.");
        }

        using (var badRescan = await harness.SendAsync(HttpMethod.Post, "harnesses/rescan?force=1"))
        {
            Check(badRescan.StatusCode == HttpStatusCode.BadRequest,
                $"POST /api/v1/harnesses/rescan?force=1 must return 400, got {(int)badRescan.StatusCode}.");
        }
    }

    private static async Task AssertRescan429Async(
        HttpResponseMessage response,
        string expectedErrorCode,
        bool expectedInProgress)
    {
        Check(response.StatusCode == HttpStatusCode.TooManyRequests,
            $"Expected 429 TooManyRequests for {expectedErrorCode}, got {(int)response.StatusCode}.");
        Check(response.Headers.CacheControl?.NoStore == true,
            $"429 response for {expectedErrorCode} must set Cache-Control: no-store.");
        Check(response.Headers.TryGetValues("Retry-After", out var retryValues),
            $"429 response for {expectedErrorCode} must include Retry-After header.");
        var retryStrings = retryValues!.ToArray();
        var headerSeconds = 0;
        Check(retryStrings.Length == 1
              && int.TryParse(retryStrings[0], NumberStyles.None, CultureInfo.InvariantCulture, out headerSeconds)
              && headerSeconds >= 1,
            $"429 Retry-After header must be a single positive integer, got [{string.Join(", ", retryStrings)}].");

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = body.RootElement;
        Check(root.GetProperty("errorCode").GetString() == expectedErrorCode,
            $"Expected 429 errorCode={expectedErrorCode}, got '{root.GetProperty("errorCode").GetString()}'.");
        Check(root.GetProperty("throttled").GetBoolean(),
            $"429 {expectedErrorCode} must set throttled=true.");
        Check(root.GetProperty("inProgress").GetBoolean() == expectedInProgress,
            $"429 {expectedErrorCode} must set inProgress={expectedInProgress}.");
        Check(root.GetProperty("retryAfterSeconds").GetInt32() == headerSeconds,
            $"429 {expectedErrorCode} body retryAfterSeconds ({root.GetProperty("retryAfterSeconds").GetInt32()}) must equal Retry-After header ({headerSeconds}).");
        Check(!root.TryGetProperty("sources", out _),
            $"429 {expectedErrorCode} body must not include sources.");
    }

    private static async Task<JsonElement> WaitForReadyBootstrapAsync(ApiWorld harness, string path)
    {
        var doc = await harness.GetJsonAsync(path);
        for (var attempt = 0; attempt < 20; attempt++)
        {
            if (doc.GetProperty("refreshState").GetString() == "ready"
                && !doc.GetProperty("refreshPending").GetBoolean())
            {
                return doc;
            }

            var receipt = $"{doc.GetProperty("bootId").GetString()}/{doc.GetProperty("scopeEpoch").GetInt64()}/{doc.GetProperty("snapshotSeq").GetInt64()}";
            doc = await harness.GetJsonAsync(path, ("X-TokenScope-After", receipt));
            if (doc.GetProperty("refreshState").GetString() == "ready"
                && !doc.GetProperty("refreshPending").GetBoolean())
            {
                return doc;
            }

            await Task.Delay(50);
        }

        throw new InvalidOperationException("Bootstrap snapshot did not settle to ready within bounded wait.");
    }

    private static HarnessUsageEvent CreateExactEvent(
        string eventKey,
        string harnessId,
        string billingProviderId,
        DateTimeOffset observedAt,
        long freshTokens,
        string platformEnv = HarnessPlatformEnvs.Windows)
    {
        return new HarnessUsageEvent
        {
            EventKey = eventKey,
            HarnessId = harnessId,
            HarnessSourceTier = HarnessSourceTier.WrapperHarnessTurn,
            BillingProviderId = billingProviderId,
            BillingMode = BillingMode.ApiMetered,
            SessionId = "sess-" + eventKey,
            ResponseId = "resp-" + eventKey,
            ObservedAt = observedAt,
            ModelRaw = "gpt-5",
            FreshInputTokens = freshTokens,
            Exactness = HarnessExactness.Exact,
            PlatformEnv = platformEnv,
            SourcePosition = eventKey
        };
    }

    private static async Task SeedConservationFixturesAsync(HarnessUsageStore store, DateTimeOffset fixedNow)
    {
        var todayMidnight = new DateTimeOffset(fixedNow.UtcDateTime.Date, TimeSpan.Zero);

        await store.UpsertRegistryEntriesAsync(
        [
            new HarnessRegistryEntry(
                HarnessIds.T3Code, "windows", "T3 Code",
                HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.Builtin, HarnessInstallState.Active,
                HarnessPlatformEnvs.Windows, null, null, fixedNow, fixedNow),
            new HarnessRegistryEntry(
                HarnessIds.T3Code, "wsl:Ubuntu-24.04", "T3 Code",
                HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.WslProbe, HarnessInstallState.Active,
                HarnessPlatformEnvs.Wsl, "Ubuntu-24.04", null, fixedNow, fixedNow),
            new HarnessRegistryEntry(
                HarnessIds.Cursor, "windows", "Cursor",
                HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.LocalProbe, HarnessInstallState.Active,
                HarnessPlatformEnvs.Windows, null, null, fixedNow, fixedNow),
            new HarnessRegistryEntry(
                HarnessIds.Aider, "windows", "Aider",
                HarnessSourceTier.FallbackEstimate, HarnessDiscoveryKind.LocalProbe, HarnessInstallState.InstalledIdle,
                HarnessPlatformEnvs.Windows, null, null, fixedNow, fixedNow),
            new HarnessRegistryEntry(
                HarnessIds.Goose, "windows", "Goose",
                HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.LocalProbe, HarnessInstallState.NotInstalled,
                HarnessPlatformEnvs.Windows, null, null, fixedNow)
        ]);

        await store.UpsertUsageEventsAsync(
        [
            // Today: T3 wrapping Codex CLI exact 600,000 (at exact midnight Day(0) to test [from, to) boundary).
            new HarnessUsageEvent
            {
                EventKey = "ev-t3-today-midnight",
                HarnessId = HarnessIds.T3Code,
                InnerHarnessId = HarnessIds.CodexCli,
                HarnessSourceTier = HarnessSourceTier.NativeResponseLedger,
                BillingProviderId = BillingProviderIds.OpenAi,
                BillingMode = BillingMode.SubscriptionPool,
                SessionId = "sess-t3-today",
                ResponseId = "resp_t3_today_1",
                ObservedAt = todayMidnight,
                ModelRaw = "gpt-5",
                FreshInputTokens = 400_000,
                CachedInputTokens = 100_000,
                OutputTokens = 100_000,
                ReasoningOutputTokens = 20_000,
                Exactness = HarnessExactness.Exact,
                PlatformEnv = HarnessPlatformEnvs.Windows,
                SourcePosition = "1"
            },
            // Today: Cursor exact 400,000.
            new HarnessUsageEvent
            {
                EventKey = "ev-cursor-today",
                HarnessId = HarnessIds.Cursor,
                HarnessSourceTier = HarnessSourceTier.WrapperHarnessTurn,
                BillingProviderId = BillingProviderIds.Anthropic,
                BillingMode = BillingMode.ApiMetered,
                SessionId = "sess-cursor-today",
                ResponseId = "msg_cursor_today_1",
                ObservedAt = fixedNow.AddMinutes(-15),
                ModelRaw = "claude-sonnet-4",
                FreshInputTokens = 250_000,
                CachedInputTokens = 50_000,
                OutputTokens = 100_000,
                Exactness = HarnessExactness.Exact,
                PlatformEnv = HarnessPlatformEnvs.Windows,
                SourcePosition = "2"
            },
            // Today: Tier 4 Aider estimate 1,545 (must never enter exact totals).
            new HarnessUsageEvent
            {
                EventKey = "ev-aider-today-est",
                HarnessId = HarnessIds.Aider,
                HarnessSourceTier = HarnessSourceTier.FallbackEstimate,
                BillingProviderId = BillingProviderIds.OpenAi,
                BillingMode = BillingMode.ApiMetered,
                SessionId = "sess-aider-today",
                ObservedAt = fixedNow.AddMinutes(-10),
                ModelRaw = "gpt-4.1",
                FreshInputTokens = 1_000,
                OutputTokens = 545,
                Exactness = HarnessExactness.Exact, // Deduplicator forces T4 to Estimated.
                PlatformEnv = HarnessPlatformEnvs.Windows,
                SourcePosition = "3"
            },
            // Yesterday: 1 tick before today's midnight = 150,000 exact.
            new HarnessUsageEvent
            {
                EventKey = "ev-t3-yesterday-edge",
                HarnessId = HarnessIds.T3Code,
                InnerHarnessId = HarnessIds.CodexCli,
                HarnessSourceTier = HarnessSourceTier.NativeResponseLedger,
                BillingProviderId = BillingProviderIds.OpenAi,
                SessionId = "sess-t3-yesterday",
                ResponseId = "resp_t3_yesterday_1",
                ObservedAt = todayMidnight.AddTicks(-1),
                ModelRaw = "gpt-5",
                FreshInputTokens = 100_000,
                OutputTokens = 50_000,
                Exactness = HarnessExactness.Exact,
                PlatformEnv = HarnessPlatformEnvs.Windows,
                SourcePosition = "4"
            },
            // 5 days ago (inside 7d window): 50,000 exact.
            new HarnessUsageEvent
            {
                EventKey = "ev-t3-5d-ago",
                HarnessId = HarnessIds.T3Code,
                InnerHarnessId = HarnessIds.CodexCli,
                HarnessSourceTier = HarnessSourceTier.NativeResponseLedger,
                BillingProviderId = BillingProviderIds.OpenAi,
                SessionId = "sess-t3-5d",
                ResponseId = "resp_t3_5d_1",
                ObservedAt = todayMidnight.AddDays(-5).AddHours(6),
                ModelRaw = "gpt-5",
                FreshInputTokens = 40_000,
                OutputTokens = 10_000,
                Exactness = HarnessExactness.Exact,
                PlatformEnv = HarnessPlatformEnvs.Windows,
                SourcePosition = "5"
            }
        ]);
    }

    private static Int128 ReadTokenBigInt(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.Number => element.GetInt64(),
            JsonValueKind.String => Int128.Parse(element.GetString()!, CultureInfo.InvariantCulture),
            _ => throw new InvalidOperationException($"Unexpected token count JSON kind: {element.ValueKind}.")
        };
    }

    private static void AssertExactKeys(JsonElement obj, string[] expectedKeys, string label)
    {
        Check(obj.ValueKind == JsonValueKind.Object, $"{label}: expected JSON object.");
        var actual = obj.EnumerateObject().Select(static p => p.Name).OrderBy(static k => k, StringComparer.Ordinal).ToArray();
        var expected = expectedKeys.OrderBy(static k => k, StringComparer.Ordinal).ToArray();
        Check(actual.SequenceEqual(expected),
            $"{label}: key set mismatch. Expected [{string.Join(", ", expected)}], actual [{string.Join(", ", actual)}].");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private long _utcTicks = initialUtc.ToUniversalTime().UtcTicks;

        public DateTimeOffset UtcNow
        {
            get => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);
            set => Interlocked.Exchange(ref _utcTicks, value.ToUniversalTime().UtcTicks);
        }

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class ApiWorld : IAsyncDisposable
    {
        private readonly DirectoryInfo _root;
        private readonly CodexCollector _collector;
        private readonly CodexOtelRuntime? _otelRuntime;
        private HttpClient? _client;

        public string RootPath => _root.FullName;
        public MutableTimeProvider Clock { get; }
        public TelemetryRepository Repository { get; }
        public HarnessUsageStore HarnessStore { get; }
        public LocalDashboardHost Host { get; }

        private ApiWorld(
            DirectoryInfo root,
            MutableTimeProvider clock,
            TelemetryRepository repository,
            HarnessUsageStore harnessStore,
            CodexCollector collector,
            CodexOtelRuntime? otelRuntime,
            LocalDashboardHost host)
        {
            _root = root;
            Clock = clock;
            Repository = repository;
            HarnessStore = harnessStore;
            _collector = collector;
            _otelRuntime = otelRuntime;
            Host = host;
        }

        public static async Task<ApiWorld> CreateAsync(
            DateTimeOffset fixedNow,
            int? otelPort = null,
            string? otelSecretOnDisk = null,
            bool preCreateHarnessSchema = true)
        {
            var root = Directory.CreateTempSubdirectory("tokenscope-harness-api-");
            var fixture = FixtureSources.Open(root.FullName);
            Directory.CreateDirectory(fixture.CodexSessionsRoot);
            Directory.CreateDirectory(Path.Combine(fixture.T3Home, "userdata"));
            Directory.CreateDirectory(Path.Combine(fixture.T3Home, "caches"));
            var webRoot = Directory.CreateDirectory(Path.Combine(root.FullName, "web")).FullName;

            var dbPath = Path.Combine(root.FullName, "tokenscope.db");
            var repository = new TelemetryRepository(dbPath);
            await repository.InitializeAsync();
            var harnessStore = new HarnessUsageStore(dbPath);
            if (preCreateHarnessSchema)
            {
                await harnessStore.EnsureSchemaAsync();
            }

            if (!string.IsNullOrEmpty(otelSecretOnDisk))
            {
                await File.WriteAllTextAsync(Path.Combine(root.FullName, "otel-receiver.secret"), otelSecretOnDisk);
            }

            CodexOtelRuntime? otelRuntime = null;
            if (otelPort.HasValue)
            {
                otelRuntime = new CodexOtelRuntime(repository, root.FullName, enabled: false, port: otelPort.Value);
            }

            var settings = new SettingsStore(Path.Combine(root.FullName, "settings.json"));
            var collector = new CodexCollector(
                new CodexCollectorOptions
                {
                    SessionsRoot = fixture.CodexSessionsRoot,
                    CaptureMessageContent = false,
                    EnableFileSystemWatcher = false
                },
                new TelemetryIngestor(new CodexEventParser(), repository),
                repository);

            var clock = new MutableTimeProvider(fixedNow);
            var host = new LocalDashboardHost(
                repository,
                collector,
                settings,
                new CodexProcessMonitor(sampleHostProcesses: false),
                webRoot,
                otelRuntime: otelRuntime,
                sessionTitleIndex: new CodexSessionTitleIndex(repository, fixture.CodexSessionIndex));
            host.AttachFixtureSources(fixture);
            host.OverviewClock = clock;
            host.HarnessClock = () => clock.UtcNow;

            return new ApiWorld(root, clock, repository, harnessStore, collector, otelRuntime, host);
        }

        public async Task StartAsync()
        {
            await Host.StartAsync();
            _client = new HttpClient { BaseAddress = new Uri(Host.BaseUri!, "api/v1/") };
            _client.DefaultRequestHeaders.Add(
                "X-TokenScope-Token",
                Host.GetDashboardUri().Fragment["#token=".Length..]);
        }

        public async Task<HttpResponseMessage> SendAsync(
            HttpMethod method,
            string relativePath,
            params (string Name, string Value)[] headers)
        {
            var client = _client ?? throw new InvalidOperationException("Host has not been started.");
            using var request = new HttpRequestMessage(method, relativePath);
            foreach (var (name, value) in headers)
            {
                request.Headers.Add(name, value);
            }

            return await client.SendAsync(request);
        }

        public async Task<JsonElement> GetJsonAsync(
            string relativePath,
            params (string Name, string Value)[] headers)
        {
            using var response = await SendAsync(HttpMethod.Get, relativePath, headers);
            response.EnsureSuccessStatusCode();
            Check(response.Headers.CacheControl?.NoStore == true, $"GET /api/v1/{relativePath} must return Cache-Control: no-store.");
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return doc.RootElement.Clone();
        }

        public async Task<JsonElement> PostJsonAsync(
            string relativePath,
            params (string Name, string Value)[] headers)
        {
            using var response = await SendAsync(HttpMethod.Post, relativePath, headers);
            response.EnsureSuccessStatusCode();
            Check(response.Headers.CacheControl?.NoStore == true, $"POST /api/v1/{relativePath} must return Cache-Control: no-store.");
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return doc.RootElement.Clone();
        }

        public async ValueTask DisposeAsync()
        {
            _client?.Dispose();
            await Host.DisposeAsync();
            if (_otelRuntime is not null)
            {
                await _otelRuntime.DisposeAsync();
            }

            await _collector.DisposeAsync();
            HarnessStore.ClearIdleConnectionPool();
            Repository.ClearIdleConnectionPool();
            SqliteConnection.ClearAllPools();
            _root.Delete(recursive: true);
        }
    }

    private sealed class CountingHarnessUsageStore(IHarnessUsageStore inner) : IHarnessUsageStore
    {
        private int _readCallCount;
        public int ReadCallCount => Volatile.Read(ref _readCallCount);

        public Task EnsureSchemaAsync(CancellationToken cancellationToken = default) =>
            inner.EnsureSchemaAsync(cancellationToken);

        public Task UpsertRegistryEntryAsync(HarnessRegistryEntry entry, CancellationToken cancellationToken = default) =>
            inner.UpsertRegistryEntryAsync(entry, cancellationToken);

        public Task UpsertRegistryEntriesAsync(IReadOnlyList<HarnessRegistryEntry> entries, CancellationToken cancellationToken = default) =>
            inner.UpsertRegistryEntriesAsync(entries, cancellationToken);

        public Task<IReadOnlyList<HarnessRegistryEntry>> GetRegistryEntriesAsync(bool includeNotInstalled = false, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _readCallCount);
            return inner.GetRegistryEntriesAsync(includeNotInstalled, cancellationToken);
        }

        public Task<HarnessUsageWriteResult> UpsertUsageEventsAsync(IReadOnlyList<HarnessUsageEvent> events, CancellationToken cancellationToken = default) =>
            inner.UpsertUsageEventsAsync(events, cancellationToken);

        public Task<HarnessUsageWriteResult> UpsertUsageEventsAsync(IReadOnlyList<HarnessUsageEvent> events, HarnessDedupContext? dedupContext, CancellationToken cancellationToken = default) =>
            inner.UpsertUsageEventsAsync(events, dedupContext, cancellationToken);

        public Task<int> ReconcileHigherTierEventsAsync(IReadOnlyList<HarnessUsageEvent> higherTierEvents, CancellationToken cancellationToken = default) =>
            inner.ReconcileHigherTierEventsAsync(higherTierEvents, cancellationToken);

        public Task<HarnessCheckpoint?> GetCheckpointAsync(string harnessId, string sourcePath, CancellationToken cancellationToken = default) =>
            inner.GetCheckpointAsync(harnessId, sourcePath, cancellationToken);

        public Task UpsertCheckpointAsync(HarnessCheckpoint checkpoint, CancellationToken cancellationToken = default) =>
            inner.UpsertCheckpointAsync(checkpoint, cancellationToken);

        public Task UpsertCheckpointsAsync(IReadOnlyList<HarnessCheckpoint> checkpoints, CancellationToken cancellationToken = default) =>
            inner.UpsertCheckpointsAsync(checkpoints, cancellationToken);

        public Task<HarnessUsageOverviewSnapshot> GetUsageOverviewAsync(DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _readCallCount);
            return inner.GetUsageOverviewAsync(fromUtc, toUtc, cancellationToken);
        }

        public Task<IReadOnlyList<HarnessUsageBreakdownRow>> GetUsageByHarnessAsync(DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _readCallCount);
            return inner.GetUsageByHarnessAsync(fromUtc, toUtc, cancellationToken);
        }

        public Task<IReadOnlyList<BillingProviderUsageBreakdownRow>> GetUsageByBillingProviderAsync(DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _readCallCount);
            return inner.GetUsageByBillingProviderAsync(fromUtc, toUtc, cancellationToken);
        }
    }

    private sealed class StubHarnessUsageStore(HarnessUsageOverviewSnapshot snapshot) : IHarnessUsageStore
    {
        public HarnessUsageOverviewSnapshot Snapshot { get; set; } = snapshot;

        public Task EnsureSchemaAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task UpsertRegistryEntryAsync(HarnessRegistryEntry entry, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task UpsertRegistryEntriesAsync(IReadOnlyList<HarnessRegistryEntry> entries, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<HarnessRegistryEntry>> GetRegistryEntriesAsync(bool includeNotInstalled = false, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<HarnessRegistryEntry>>(Array.Empty<HarnessRegistryEntry>());

        public Task<HarnessUsageWriteResult> UpsertUsageEventsAsync(IReadOnlyList<HarnessUsageEvent> events, CancellationToken cancellationToken = default) =>
            Task.FromResult(new HarnessUsageWriteResult(0, 0, 0, 0, 0, 0, 0, 0, 0));

        public Task<HarnessUsageWriteResult> UpsertUsageEventsAsync(IReadOnlyList<HarnessUsageEvent> events, HarnessDedupContext? dedupContext, CancellationToken cancellationToken = default) =>
            Task.FromResult(new HarnessUsageWriteResult(0, 0, 0, 0, 0, 0, 0, 0, 0));

        public Task<int> ReconcileHigherTierEventsAsync(IReadOnlyList<HarnessUsageEvent> higherTierEvents, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        public Task<HarnessCheckpoint?> GetCheckpointAsync(string harnessId, string sourcePath, CancellationToken cancellationToken = default) =>
            Task.FromResult<HarnessCheckpoint?>(null);

        public Task UpsertCheckpointAsync(HarnessCheckpoint checkpoint, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task UpsertCheckpointsAsync(IReadOnlyList<HarnessCheckpoint> checkpoints, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<HarnessUsageOverviewSnapshot> GetUsageOverviewAsync(DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Snapshot);

        public Task<IReadOnlyList<HarnessUsageBreakdownRow>> GetUsageByHarnessAsync(DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Snapshot.ByHarness);

        public Task<IReadOnlyList<BillingProviderUsageBreakdownRow>> GetUsageByBillingProviderAsync(DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Snapshot.ByBillingProvider);
    }

    private sealed class StaticProbeHarnessCollector(
        string harnessId,
        string displayName,
        HarnessSourceTier sourceTier,
        HarnessProbeResult probeResult) : IHarnessCollector
    {
        private int _collectCount;
        public int CollectCount => Volatile.Read(ref _collectCount);

        public string HarnessId { get; } = harnessId;
        public string DisplayName { get; } = displayName;
        public HarnessSourceTier SourceTier { get; } = sourceTier;
        public bool SupportsWsl => false;

        public ValueTask<HarnessProbeResult> ProbeAsync(
            HarnessDiscoveryContext context,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(probeResult);

        public Task<HarnessCollectResult> CollectOnceAsync(
            HarnessCollectContext context,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _collectCount);
            return Task.FromResult(new HarnessCollectResult(
                HarnessId: HarnessId,
                InstanceSlot: context.Probe.InstanceSlot,
                EventsRead: 0,
                EventsInserted: 0,
                EventsSuperseded: 0,
                EventsCorroborationOnly: 0,
                EventsDuplicate: 0,
                CheckpointsUpdated: 0,
                LatestObservedAtUtc: null));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ControlledHarnessCollector(
        TaskCompletionSource probeEntered,
        TaskCompletionSource releaseProbe) : IHarnessCollector
    {
        private int _probeCount;
        private int _collectCount;
        public int ProbeCount => Volatile.Read(ref _probeCount);
        public int CollectCount => Volatile.Read(ref _collectCount);

        public string HarnessId => HarnessIds.GeminiCli;
        public string DisplayName => "Gemini CLI";
        public HarnessSourceTier SourceTier => HarnessSourceTier.NativeResponseLedger;
        public bool SupportsWsl => false;

        public async ValueTask<HarnessProbeResult> ProbeAsync(
            HarnessDiscoveryContext context,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _probeCount);
            probeEntered.TrySetResult();
            await releaseProbe.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new HarnessProbeResult(
                HarnessId: HarnessIds.GeminiCli,
                InstanceSlot: "windows",
                InstallState: HarnessInstallState.Active,
                DiscoveryKind: HarnessDiscoveryKind.LocalProbe,
                PlatformEnv: HarnessPlatformEnvs.Windows,
                WslDistro: null,
                RootLocatorHash: null,
                ProbedAtUtc: context.NowUtc,
                LastActivityAtUtc: context.NowUtc);
        }

        public Task<HarnessCollectResult> CollectOnceAsync(
            HarnessCollectContext context,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _collectCount);
            return Task.FromResult(new HarnessCollectResult(
                HarnessId: HarnessIds.GeminiCli,
                InstanceSlot: context.Probe.InstanceSlot,
                EventsRead: 2,
                EventsInserted: 1,
                EventsSuperseded: 0,
                EventsCorroborationOnly: 0,
                EventsDuplicate: 1,
                CheckpointsUpdated: 1,
                LatestObservedAtUtc: context.NowUtc));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class BlockingDisposableHarnessCollector(
        string harnessId,
        TaskCompletionSource collectEntered,
        TaskCompletionSource releaseCollect,
        bool honorCancellation) : IHarnessCollector
    {
        private int _activeCollectCount;
        private int _disposeCount;
        private int _disposedWhileCollecting;

        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public bool DisposedWhileCollecting => Volatile.Read(ref _disposedWhileCollecting) != 0;

        public string HarnessId { get; } = harnessId;
        public string DisplayName => HarnessRegistryDefaults.ResolveDisplayName(HarnessId);
        public HarnessSourceTier SourceTier => HarnessSourceTier.NativeResponseLedger;
        public bool SupportsWsl => false;

        public ValueTask<HarnessProbeResult> ProbeAsync(
            HarnessDiscoveryContext context,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new HarnessProbeResult(
                HarnessId: HarnessId,
                InstanceSlot: "windows",
                InstallState: HarnessInstallState.Active,
                DiscoveryKind: HarnessDiscoveryKind.LocalProbe,
                PlatformEnv: HarnessPlatformEnvs.Windows,
                WslDistro: null,
                RootLocatorHash: null,
                ProbedAtUtc: context.NowUtc,
                LastActivityAtUtc: context.NowUtc));

        public async Task<HarnessCollectResult> CollectOnceAsync(
            HarnessCollectContext context,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _activeCollectCount);
            try
            {
                collectEntered.TrySetResult();
                if (honorCancellation)
                {
                    await releaseCollect.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await releaseCollect.Task.ConfigureAwait(false);
                }

                return new HarnessCollectResult(
                    HarnessId: HarnessId,
                    InstanceSlot: context.Probe.InstanceSlot,
                    EventsRead: 1,
                    EventsInserted: 0,
                    EventsSuperseded: 0,
                    EventsCorroborationOnly: 0,
                    EventsDuplicate: 1,
                    CheckpointsUpdated: 0,
                    LatestObservedAtUtc: context.NowUtc);
            }
            finally
            {
                Interlocked.Decrement(ref _activeCollectCount);
            }
        }

        public ValueTask DisposeAsync()
        {
            if (Volatile.Read(ref _activeCollectCount) > 0)
            {
                Volatile.Write(ref _disposedWhileCollecting, 1);
            }

            Interlocked.Increment(ref _disposeCount);
            return ValueTask.CompletedTask;
        }
    }
}
