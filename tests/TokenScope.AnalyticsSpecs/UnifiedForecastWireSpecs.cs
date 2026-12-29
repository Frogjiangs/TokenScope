using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using TokenScope.Core.Forecast;

/// <summary>
/// r47 PR-3 Step 1 wire protocol, rollout policy, and privacy-sentinel regression suite.
/// Verifies sanitized v4 DTO serialization, strict key whitelists, zero sentinel leakage across
/// all 3 providers + nested Hero + all 4 error codes, cross-account numeric isolation,
/// all 4 confidence tiers, all 3 price tiers, all 9 basis codes, both T4 semantics,
/// pool-only intervals, controlled slots/figureIds, model sanitization, and rollout policy parsing.
/// </summary>
public static class UnifiedForecastWireSpecs
{
    private static readonly DateTimeOffset FixedAsOf = new(2026, 12, 27, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset FixedObservedAt = new(2026, 12, 27, 9, 59, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset FixedResetsAt = new(2026, 12, 27, 13, 0, 0, TimeSpan.Zero);

    private static readonly Regex UtcIso8601Regex = new(
        @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?Z$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly HashSet<string> ResponseAllowedKeys = new(StringComparer.Ordinal)
    {
        "schemaVersion",
        "methodVersion",
        "provider",
        "asOf",
        "bootId",
        "scopeEpoch",
        "pools"
    };

    private static readonly HashSet<string> PoolAllowedKeys = new(StringComparer.Ordinal)
    {
        "figureId",
        "slot",
        "windowMinutes",
        "observedAt",
        "resetsAt",
        "remainingPercent",
        "poolConfidenceTier",
        "poolRoundUsd",
        "sharing",
        "unavailableReason",
        "models"
    };

    private static readonly HashSet<string> ModelAllowedKeys = new(StringComparer.Ordinal)
    {
        "modelId",
        "confidenceTier",
        "priceTier",
        "multiplierBeta",
        "roundUsd",
        "leftUsd",
        "usdPerMillion",
        "roundTokens",
        "leftTokens",
        "relativeHalfWidth90",
        "basisCode"
    };

    private static readonly HashSet<string> IntervalAllowedKeys = new(StringComparer.Ordinal)
    {
        "value",
        "low90",
        "high90"
    };

    private static readonly HashSet<string> ErrorAllowedKeys = new(StringComparer.Ordinal)
    {
        "error"
    };

    // Mirrors FORBIDDEN_FORECAST_FIELDS in wwwroot/unified-forecast.js (case-insensitive).
    private static readonly HashSet<string> ForbiddenFieldNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "accountId",
        "accountKey",
        "orgKey",
        "orgId",
        "planId",
        "scopeKey",
        "poolKey",
        "poolLabel",
        "windowKey",
        "basisNote",
        "regime",
        "instanceKey",
        "accountEmail",
        "userLabel",
        "rawInput"
    };

    public static async Task RunAllAsync()
    {
        Section1FixtureAndExactSchemaRoundTrip();
        await ThreeProvidersAndNestedHeroPrivacySentinelSweepAsync();
        await TwoAccountsIdenticalReadingsDistinctAmountsIsolationAsync();
        AllConfidenceTiersPriceTiersAndBasisCodes();
        T4DualSemanticsAndPoolOnlyWithoutModels();
        ControlledSlotsFigureIdsAndRejections();
        PublicModelIdSanitizationAndNeutralOrdinals();
        RolloutPolicyParsingAndAliases();
    }

    // -------------------------------------------------------------------------
    // 1. Section 1 REPORT.md synthetic fixture, exact keys, UTC Z format, and round-trip
    // -------------------------------------------------------------------------
    private static void Section1FixtureAndExactSchemaRoundTrip()
    {
        var fixture = new UnifiedForecastWireResponse(
            provider: "openai",
            asOf: new DateTimeOffset(2026, 12, 27, 18, 0, 0, TimeSpan.FromHours(8)), // +08:00 -> must serialize as 10:00:00Z
            bootId: "test-boot",
            scopeEpoch: 8,
            pools:
            [
                new UnifiedForecastWirePool(
                    figureId: "openai.5h",
                    slot: "current",
                    windowMinutes: 300,
                    observedAt: new DateTimeOffset(2026, 12, 27, 4, 59, 0, TimeSpan.FromHours(-5)), // -05:00 -> 09:59:00Z
                    resetsAt: new DateTimeOffset(2026, 12, 27, 21, 0, 0, TimeSpan.FromHours(8)), // +08:00 -> 13:00:00Z
                    remainingPercent: 40,
                    poolConfidenceTier: "T1",
                    poolRoundUsd: new UnifiedForecastWireInterval(100m, 80m, 125m),
                    unavailableReason: null,
                    models:
                    [
                        new UnifiedForecastWireModel(
                            modelId: "gpt-6.3-astra",
                            confidenceTier: "T1",
                            priceTier: "exact_official",
                            multiplierBeta: 1.0,
                            roundUsd: new UnifiedForecastWireInterval(100m, 80m, 125m),
                            leftUsd: 40m,
                            usdPerMillion: 2m,
                            roundTokens: 50_000_000L,
                            leftTokens: 20_000_000L,
                            relativeHalfWidth90: 0.225,
                            basisCode: "calibrated")
                    ])
            ]);

        string json = UnifiedForecastWireProjector.Serialize(fixture);
        Require(!json.Contains("+08:00", StringComparison.Ordinal) && !json.Contains("-05:00", StringComparison.Ordinal),
            "Wire JSON must normalize timestamps to UTC 'Z' and never leak local timezone offsets.");
        Require(json.Contains("\"asOf\":\"2026-12-27T10:00:00Z\"", StringComparison.Ordinal),
            $"Expected UTC Z asOf timestamp, got: {json}");
        Require(json.Contains("\"observedAt\":\"2026-12-27T09:59:00Z\"", StringComparison.Ordinal),
            $"Expected UTC Z observedAt timestamp, got: {json}");
        Require(json.Contains("\"resetsAt\":\"2026-12-27T13:00:00Z\"", StringComparison.Ordinal),
            $"Expected UTC Z resetsAt timestamp, got: {json}");
        Require(json.Contains("\"unavailableReason\":null", StringComparison.Ordinal),
            "DefaultIgnoreCondition=Never must serialize unavailableReason:null explicitly.");

        using var doc = JsonDocument.Parse(json);
        AssertWireResponseShape(doc.RootElement, expectedProvider: "openai", sentinels: []);

        var roundTripped = JsonSerializer.Deserialize<UnifiedForecastWireResponse>(json, UnifiedForecastWireJson.Options);
        Require(roundTripped is not null, "Wire response failed JSON round-trip deserialization.");
        Require(roundTripped.SchemaVersion == 4 && roundTripped.MethodVersion == "unified-bayesian-v1",
            "Round-tripped schema/method version mismatch.");
        Require(roundTripped.AsOf == FixedAsOf && roundTripped.AsOf.Offset == TimeSpan.Zero,
            "Round-tripped asOf must remain UTC.");

        // Empty pools array is valid and unambiguous on ProjectProvider(..., [])
        var emptyPoolsWire = UnifiedForecastWireProjector.ProjectProvider("openai", FixedAsOf, "test-boot", 9, []);
        string emptyPoolsJson = UnifiedForecastWireProjector.Serialize(emptyPoolsWire);
        Require(emptyPoolsJson.Contains("\"pools\":[]", StringComparison.Ordinal),
            $"Empty pools array must serialize cleanly, got: {emptyPoolsJson}");
        using (var emptyDoc = JsonDocument.Parse(emptyPoolsJson))
            AssertWireResponseShape(emptyDoc.RootElement, "openai", []);
        Require(roundTripped.Pools.Count == 1
                && roundTripped.Pools[0].FigureId == "openai.5h"
                && roundTripped.Pools[0].ObservedAt == FixedObservedAt
                && roundTripped.Pools[0].ResetsAt == FixedResetsAt
                && roundTripped.Pools[0].Models.Count == 1
                && roundTripped.Pools[0].Models[0].LeftTokens == 20_000_000L
                && roundTripped.Pools[0].Models[0].RoundTokens == 50_000_000L
                && roundTripped.Pools[0].Models[0].BasisCode == "calibrated",
            "Round-tripped pool/model values mismatch.");

        // Even under default PascalCase or Web serializer options, explicit JsonPropertyName & string enums stay intact.
        string webJson = JsonSerializer.Serialize(fixture, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var webDoc = JsonDocument.Parse(webJson);
        AssertWireResponseShape(webDoc.RootElement, expectedProvider: "openai", sentinels: [], requireStrictUtcZ: false);

        string defaultOptsJson = JsonSerializer.Serialize(fixture);
        using var defaultDoc = JsonDocument.Parse(defaultOptsJson);
        AssertWireResponseShape(defaultDoc.RootElement, expectedProvider: "openai", sentinels: [], requireStrictUtcZ: false);
    }

    // -------------------------------------------------------------------------
    // 2. Full privacy sentinel sweep across OpenAI, Claude, Google, nested Hero, and all 4 error codes
    // -------------------------------------------------------------------------
    private static async Task ThreeProvidersAndNestedHeroPrivacySentinelSweepAsync()
    {
        var sentinels = new[]
        {
            "SENTINEL_ACCT_OA_9F8E7D6C",
            "SENTINEL_ACCT_CL_PERSONAL_1A2B",
            "SENTINEL_ACCT_CL_SCHOOL_3C4D",
            "SENTINEL_ACCT_CL_SELECTED_5E6F",
            "SENTINEL_ACCT_GG_PRIMARY_7G8H",
            "SENTINEL_ACCT_GG_SECOND_9I0J",
            "SENTINEL_ACCOUNT_KEY_AABBCC11",
            "SENTINEL_ORG_KEY_DDEEFF22",
            "SENTINEL_PLAN_ID_PRO_MAX_3344",
            "SENTINEL_SCOPE_KEY_55667788",
            "SENTINEL_POOL_KEY_9900AABB",
            "SENTINEL_POOL_LABEL_SECRET_LABEL",
            "SENTINEL_WINDOW_KEY_CLAUDE_COMP",
            "SENTINEL_BASIS_NOTE_INTERNALS",
            @"C:\Users\SENTINEL_WINUSER\AppData\Local\tokenscope\secret.db",
            "SENTINEL_WINUSER",
            "/home/SENTINEL_POSIX_USER/.claude/credentials.json",
            "SENTINEL_POSIX_USER",
            "SENTINEL_EMAIL_ALICE@private-corp.example.com",
            "SENTINEL_EMAIL_ALICE",
            "SENTINEL_EXCEPTION_SQLITE_LOCKED_SECRET_PATH",
            "SENTINEL_RAW_QUERY_PARAM_LEAK",
            "SENTINEL_UNSAFE_MODEL_TOKEN_8877",
            "SENTINEL_INTERNAL_REASON_LEAK"
        };

        var engine = new UnifiedForecastEngine();

        // OpenAI via EvaluateProviderAsync with sentinel-laden AccountId, PlanId, PoolKey, PoolLabel
        var oaPoolInput = BuildCalibratedPoolInput(
            provider: "openai",
            accountId: "SENTINEL_ACCT_OA_9F8E7D6C",
            planId: "SENTINEL_PLAN_ID_PRO_MAX_3344",
            poolKey: "SENTINEL_POOL_KEY_9900AABB:SENTINEL_ACCOUNT_KEY_AABBCC11",
            poolLabel: @"SENTINEL_POOL_LABEL_SECRET_LABEL C:\Users\SENTINEL_WINUSER\AppData\Local\tokenscope\secret.db",
            windowMinutes: 300,
            modelId: "gpt-6.3-astra",
            highlightModels: ["gpt-6.3-astra", "gpt-6.2-sol"],
            truePoolUsd: 400.0,
            stepCount: 8,
            stepPoints: 5.0,
            endObservedAt: FixedObservedAt,
            resetsAt: FixedResetsAt,
            meterStep: 0.1);
        var oaAdapter = new FakeProviderAdapter("codex", [oaPoolInput]);
        var oaSnapshot = await engine.EvaluateProviderAsync(oaAdapter, FixedAsOf, live: true);
        Require(oaSnapshot.Pools.Count == 1, "Expected 1 OpenAI evaluated pool.");

        // Inject sentinel-poisoned BasisNote, unsafe model names, and poisoned WindowKey/PoolKey into a second pool
        var oaSecondPool = oaSnapshot.Pools[0] with
        {
            WindowMinutes = 10080,
            PoolKey = "acct:SENTINEL_WINDOW_KEY_CLAUDE_COMP:SENTINEL_ORG_KEY_DDEEFF22:SENTINEL_SCOPE_KEY_55667788",
            PoolLabel = "SENTINEL_EMAIL_ALICE@private-corp.example.com",
            Models =
            [
                oaSnapshot.Pools[0].Models[0] with { BasisNote = "SENTINEL_BASIS_NOTE_INTERNALS" },
                oaSnapshot.Pools[0].Models[1] with
                {
                    ModelId = @"C:\Users\SENTINEL_WINUSER\AppData\Local\tokenscope\secret.db",
                    BasisNote = "/home/SENTINEL_POSIX_USER/.claude/credentials.json"
                }
            ]
        };

        var oaWire = UnifiedForecastWireProjector.ProjectProvider(
            provider: "codex",
            asOf: FixedAsOf,
            bootId: "test-boot",
            scopeEpoch: 11,
            pools:
            [
                new UnifiedForecastPoolProjection(oaSnapshot.Pools[0], "current", FixedObservedAt),
                new UnifiedForecastPoolProjection(oaSecondPool, "current", FixedObservedAt)
            ]);

        // Claude via EvaluateProviderAsync across personal, personal scoped-fable, school, selected
        var clPersonalInput = BuildCalibratedPoolInput(
            provider: "claude",
            accountId: "SENTINEL_ACCT_CL_PERSONAL_1A2B",
            planId: "SENTINEL_PLAN_ID_PRO_MAX_3344:SENTINEL_ORG_KEY_DDEEFF22",
            poolKey: "SENTINEL_WINDOW_KEY_CLAUDE_COMP:SENTINEL_ACCOUNT_KEY_AABBCC11",
            poolLabel: "SENTINEL_POOL_LABEL_SECRET_LABEL",
            windowMinutes: 10080,
            modelId: "claude-opus-5-6",
            highlightModels: ["claude-opus-5-6"],
            truePoolUsd: 500.0,
            stepCount: 8,
            stepPoints: 5.0,
            endObservedAt: FixedObservedAt,
            resetsAt: FixedAsOf.AddDays(5),
            meterStep: 0.1);
        var clFableInput = BuildCalibratedPoolInput(
            provider: "claude",
            accountId: "SENTINEL_ACCT_CL_PERSONAL_1A2B",
            planId: "SENTINEL_PLAN_ID_PRO_MAX_3344",
            poolKey: "weekly_scoped:model:fable:SENTINEL_ORG_KEY_DDEEFF22",
            poolLabel: "SENTINEL_EMAIL_ALICE@private-corp.example.com",
            windowMinutes: 10080,
            modelId: "claude-fable-5-2",
            highlightModels: ["claude-fable-5-2"],
            truePoolUsd: 240.0,
            stepCount: 6,
            stepPoints: 5.0,
            endObservedAt: FixedObservedAt,
            resetsAt: FixedAsOf.AddDays(5),
            meterStep: 0.1);
        var clSchoolInput = BuildCalibratedPoolInput(
            provider: "claude",
            accountId: "SENTINEL_ACCT_CL_SCHOOL_3C4D",
            planId: "SENTINEL_PLAN_ID_PRO_MAX_3344",
            poolKey: "SENTINEL_SCOPE_KEY_55667788:five_hour",
            poolLabel: "/home/SENTINEL_POSIX_USER/.claude/credentials.json",
            windowMinutes: 300,
            modelId: "claude-opus-5-6",
            highlightModels: ["claude-opus-5-6"],
            truePoolUsd: 160.0,
            stepCount: 6,
            stepPoints: 5.0,
            endObservedAt: FixedObservedAt,
            resetsAt: FixedResetsAt,
            meterStep: 0.1);
        var clSelectedT4 = new UnifiedPoolForecast(
            Provider: "claude",
            AccountId: "SENTINEL_ACCT_CL_SELECTED_5E6F",
            PlanId: "SENTINEL_PLAN_ID_PRO_MAX_3344",
            PoolKey: "SENTINEL_POOL_KEY_9900AABB",
            PoolLabel: "SENTINEL_POOL_LABEL_SECRET_LABEL",
            WindowMinutes: 300,
            RemainingPercent: 75.0,
            ResetsAt: FixedResetsAt,
            PoolConfidenceTier: ForecastConfidenceTier.T4_OfficialOnly,
            PoolRoundUsd: null,
            Regime: new ForecastRegimeState(false, 0.0, 0, 0, false, false),
            Models: [],
            UnavailableReason: "SENTINEL_INTERNAL_REASON_LEAK");

        var clAdapter = new FakeProviderAdapter("anthropic", [clPersonalInput, clFableInput, clSchoolInput]);
        var clSnapshot = await engine.EvaluateProviderAsync(clAdapter, FixedAsOf, live: true);
        var clWire = UnifiedForecastWireProjector.ProjectProvider(
            provider: "anthropic",
            asOf: FixedAsOf,
            bootId: "test-boot",
            scopeEpoch: 11,
            pools:
            [
                new UnifiedForecastPoolProjection(clSnapshot.Pools[0], "personal", FixedObservedAt),
                new UnifiedForecastPoolProjection(clSnapshot.Pools[1], "personal", FixedObservedAt, ScopedModelFamily: "scoped-fable-5"),
                new UnifiedForecastPoolProjection(clSnapshot.Pools[2], "school", FixedObservedAt),
                new UnifiedForecastPoolProjection(clSelectedT4, "selected", FixedObservedAt)
            ]);

        // Google via EvaluateProviderAsync across google (7d + 5h) and google-2 (7d)
        var gg1Weekly = BuildCalibratedPoolInput(
            provider: "google",
            accountId: "SENTINEL_ACCT_GG_PRIMARY_7G8H",
            planId: "SENTINEL_PLAN_ID_PRO_MAX_3344",
            poolKey: "SENTINEL_SCOPE_KEY_55667788:gemini-weekly",
            poolLabel: @"C:\Users\SENTINEL_WINUSER\AppData\Local\tokenscope\secret.db",
            windowMinutes: 10080,
            modelId: "gemini-4-neon",
            highlightModels: ["gemini-4-neon", "gemini-4-flash"],
            truePoolUsd: 2000.0,
            stepCount: 8,
            stepPoints: 5.0,
            endObservedAt: FixedObservedAt,
            resetsAt: FixedAsOf.AddDays(6),
            meterStep: 0.1);
        var gg1FiveHour = BuildCalibratedPoolInput(
            provider: "google",
            accountId: "SENTINEL_ACCT_GG_PRIMARY_7G8H",
            planId: "SENTINEL_PLAN_ID_PRO_MAX_3344",
            poolKey: "SENTINEL_POOL_KEY_9900AABB:gemini-5h",
            poolLabel: "SENTINEL_EMAIL_ALICE@private-corp.example.com",
            windowMinutes: 300,
            modelId: "gemini-4-neon",
            highlightModels: ["gemini-4-neon"],
            truePoolUsd: 300.0,
            stepCount: 6,
            stepPoints: 5.0,
            endObservedAt: FixedObservedAt,
            resetsAt: FixedResetsAt,
            meterStep: 0.1);
        var gg2Weekly = BuildCalibratedPoolInput(
            provider: "google",
            accountId: "SENTINEL_ACCT_GG_SECOND_9I0J",
            planId: "SENTINEL_PLAN_ID_PRO_MAX_3344",
            poolKey: "SENTINEL_WINDOW_KEY_CLAUDE_COMP:google-2",
            poolLabel: "SENTINEL_UNSAFE_MODEL_TOKEN_8877",
            windowMinutes: 10080,
            modelId: "gemini-4-neon",
            highlightModels: ["gemini-4-neon", "SENTINEL_UNSAFE_MODEL_TOKEN_8877"],
            truePoolUsd: 1600.0,
            stepCount: 6,
            stepPoints: 5.0,
            endObservedAt: FixedObservedAt,
            resetsAt: FixedAsOf.AddDays(5),
            meterStep: 0.1);

        var ggAdapter = new FakeProviderAdapter("antigravity", [gg1Weekly, gg1FiveHour, gg2Weekly]);
        var ggSnapshot = await engine.EvaluateProviderAsync(ggAdapter, FixedAsOf, live: true);
        var ggWire = UnifiedForecastWireProjector.ProjectProvider(
            provider: "gemini",
            asOf: FixedAsOf,
            bootId: "test-boot",
            scopeEpoch: 11,
            pools:
            [
                new UnifiedForecastPoolProjection(ggSnapshot.Pools[0], UnifiedForecastWireProjector.FormatGoogleSlot(1), FixedObservedAt),
                new UnifiedForecastPoolProjection(ggSnapshot.Pools[1], UnifiedForecastWireProjector.FormatGoogleSlot(1), FixedObservedAt),
                new UnifiedForecastPoolProjection(ggSnapshot.Pools[2], UnifiedForecastWireProjector.FormatGoogleSlot(2), FixedObservedAt)
            ]);

        // Verify all 3 standalone provider JSON payloads
        foreach (var (wire, expectedProvider) in new[]
                 {
                     (oaWire, "openai"),
                     (clWire, "claude"),
                     (ggWire, "google")
                 })
        {
            string rawJson = UnifiedForecastWireProjector.Serialize(wire);
            AssertNoSentinelsInRawText(rawJson, sentinels, expectedProvider);
            using var doc = JsonDocument.Parse(rawJson);
            AssertWireResponseShape(doc.RootElement, expectedProvider, sentinels);
        }

        // Verify exact FigureIds produced for all 3 providers
        Require(oaWire.Pools[0].FigureId == "openai.5h" && oaWire.Pools[1].FigureId == "openai.7d",
            "OpenAI figureIds mismatch.");
        Require(oaWire.Pools[1].Models[1].ModelId == "model-1",
            $"Unsafe path modelId in OpenAI pool must sanitize to model-1, got '{oaWire.Pools[1].Models[1].ModelId}'.");
        Require(clWire.Pools[0].FigureId == "claude.personal.7d"
                && clWire.Pools[1].FigureId == "claude.personal.7d.scoped-fable-5"
                && clWire.Pools[2].FigureId == "claude.school.5h"
                && clWire.Pools[3].FigureId == "claude.selected.5h"
                && clWire.Pools[3].UnavailableReason == "unmatched",
            "Claude slots/figureIds/sanitized T4 reason mismatch.");
        Require(ggWire.Pools[0].FigureId == "google.gemini.7d"
                && ggWire.Pools[1].FigureId == "google.gemini.5h"
                && ggWire.Pools[2].FigureId == "google-2.gemini.7d"
                && ggWire.Pools[2].Models.Any(m => m.ModelId == "model-1"),
            "Google multi-instance figureIds or unsafe model sanitization mismatch.");

        // Verify nested Hero payload containing all 3 providers in forecasts[]
        var nestedHero = new
        {
            asOf = FixedAsOf,
            openai = new { windowLabel = "5 小时主窗", remainingPercent = 60.0 },
            anthropic = new { accounts = Array.Empty<object>() },
            google = new { windows = Array.Empty<object>() },
            forecasts = new[] { oaWire, clWire, ggWire }
        };
        string heroJson = JsonSerializer.Serialize(nestedHero, UnifiedForecastWireJson.Options);
        AssertNoSentinelsInRawText(heroJson, sentinels, "nested-hero");
        using (var heroDoc = JsonDocument.Parse(heroJson))
        {
            AssertNoForbiddenKeysOrSentinelsRecursive(heroDoc.RootElement, sentinels, "nested-hero");
            var forecasts = heroDoc.RootElement.GetProperty("forecasts");
            Require(forecasts.ValueKind == JsonValueKind.Array && forecasts.GetArrayLength() == 3,
                "Nested Hero forecasts must contain all 3 providers.");
            AssertWireResponseShape(forecasts[0], "openai", sentinels);
            AssertWireResponseShape(forecasts[1], "claude", sentinels);
            AssertWireResponseShape(forecasts[2], "google", sentinels);
        }

        // Verify all 4 wire error codes never leak exception messages, paths, or query parameters
        var secretException = new InvalidOperationException(
            @"SENTINEL_EXCEPTION_SQLITE_LOCKED_SECRET_PATH C:\Users\SENTINEL_WINUSER\AppData\Local\tokenscope\secret.db");
        var errors = new[]
        {
            (UnifiedForecastWireError.InvalidQuery, "invalid_query"),
            (UnifiedForecastWireError.ForecastDisabled, "forecast_disabled"),
            (UnifiedForecastWireError.ScopeChanged, "scope_changed"),
            (UnifiedForecastWireError.ForecastUnavailable, "forecast_unavailable"),
            (UnifiedForecastWireError.FromException(secretException), "forecast_unavailable"),
            (UnifiedForecastWireError.FromCodeOrDefault("SENTINEL_RAW_QUERY_PARAM_LEAK", UnifiedForecastWireError.InvalidQuery), "invalid_query")
        };

        foreach (var (err, expectedCode) in errors)
        {
            string errJson = UnifiedForecastWireProjector.Serialize(err);
            AssertNoSentinelsInRawText(errJson, sentinels, $"error:{expectedCode}");
            using var errDoc = JsonDocument.Parse(errJson);
            AssertExactKeySet(errDoc.RootElement, ErrorAllowedKeys, $"error:{expectedCode}");
            Require(errDoc.RootElement.GetProperty("error").GetString() == expectedCode,
                $"Error wire code mismatch: expected '{expectedCode}', got '{errJson}'.");
        }
    }

    // -------------------------------------------------------------------------
    // 3. Two accounts with identical timestamps/resets/remainingPercent but distinct amounts
    // -------------------------------------------------------------------------
    private static async Task TwoAccountsIdenticalReadingsDistinctAmountsIsolationAsync()
    {
        var engine = new UnifiedForecastEngine();
        var sameObservedAt = FixedObservedAt;
        var sameResetsAt = FixedAsOf.AddDays(6);

        var acctAInput = BuildCalibratedPoolInput(
            provider: "openai",
            accountId: "SENTINEL_ACCOUNT_ALPHA_1111",
            planId: "pro",
            poolKey: "codex:7d:SENTINEL_ACCOUNT_ALPHA_1111",
            poolLabel: "Alpha Weekly",
            windowMinutes: 10080,
            modelId: "gpt-6.3-astra",
            highlightModels: ["gpt-6.3-astra"],
            truePoolUsd: 2137.0,
            stepCount: 8,
            stepPoints: 5.0,
            endObservedAt: sameObservedAt,
            resetsAt: sameResetsAt,
            meterStep: 0.1);

        var acctBInput = BuildCalibratedPoolInput(
            provider: "openai",
            accountId: "SENTINEL_ACCOUNT_BETA_2222",
            planId: "plus",
            poolKey: "codex:7d:SENTINEL_ACCOUNT_BETA_2222",
            poolLabel: "Beta Weekly",
            windowMinutes: 10080,
            modelId: "gpt-6.3-astra",
            highlightModels: ["gpt-6.3-astra"],
            truePoolUsd: 479.0,
            stepCount: 8,
            stepPoints: 5.0,
            endObservedAt: sameObservedAt,
            resetsAt: sameResetsAt,
            meterStep: 0.1);

        var adapter = new FakeProviderAdapter("openai", [acctAInput, acctBInput]);
        var snapshot = await engine.EvaluateProviderAsync(adapter, FixedAsOf, live: true);
        Require(snapshot.Pools.Count == 2, "Expected 2 evaluated account pools.");

        var poolA = snapshot.Pools[0];
        var poolB = snapshot.Pools[1];
        var modelA = poolA.FindModel("gpt-6.3-astra");
        var modelB = poolB.FindModel("gpt-6.3-astra");
        Require(modelA is not null && modelB is not null, "Expected gpt-6.3-astra model in both Account A and Account B pools.");

        // Same reading timestamp, same reset, same remainingPercent (60%), strictly distinct USD & tokens.
        Require(Math.Abs(poolA.RemainingPercent - poolB.RemainingPercent) < 1e-6
                && poolA.ResetsAt == poolB.ResetsAt
                && poolA.PoolRoundUsd is not null
                && poolB.PoolRoundUsd is not null,
            "Test setup requires identical remainingPercent and resetsAt across Account A and Account B.");
        Require(modelA.RoundUsd.Value != modelB.RoundUsd.Value
                && modelA.LeftUsd != modelB.LeftUsd
                && modelA.RoundTokens != modelB.RoundTokens
                && modelA.LeftTokens != modelB.LeftTokens,
            "Account A and Account B must have distinct calibrated amounts.");

        // Project ONLY Account A; assert zero trace of Account B's identity OR monetary/token numbers.
        var wireA = UnifiedForecastWireProjector.ProjectProvider(
            "openai", FixedAsOf, "boot-iso", 3,
            [new UnifiedForecastPoolProjection(poolA, "current", sameObservedAt)]);
        string jsonA = UnifiedForecastWireProjector.Serialize(wireA);

        var forbiddenBValues = CollectDistinctAmountValues(poolB, modelB);
        var forbiddenBSentinels = new[] { "SENTINEL_ACCOUNT_ALPHA_1111", "SENTINEL_ACCOUNT_BETA_2222" };
        AssertNoSentinelsInRawText(jsonA, forbiddenBSentinels, "account-A-selected");
        AssertForbiddenNumbersAbsent(jsonA, forbiddenBValues, "Account B amounts leaked into Account A response");
        Require(wireA.Pools[0].Models[0].RoundUsd.Value == modelA.RoundUsd.Value
                && wireA.Pools[0].Models[0].LeftTokens == modelA.LeftTokens,
            "Selected Account A amounts must be preserved accurately.");

        // Project ONLY Account B; assert zero trace of Account A's identity OR monetary/token numbers.
        var wireB = UnifiedForecastWireProjector.ProjectProvider(
            "openai", FixedAsOf, "boot-iso", 4,
            [new UnifiedForecastPoolProjection(poolB, "current", sameObservedAt)]);
        string jsonB = UnifiedForecastWireProjector.Serialize(wireB);

        var forbiddenAValues = CollectDistinctAmountValues(poolA, modelA);
        AssertNoSentinelsInRawText(jsonB, forbiddenBSentinels, "account-B-selected");
        AssertForbiddenNumbersAbsent(jsonB, forbiddenAValues, "Account A amounts leaked into Account B response");
        Require(wireB.Pools[0].Models[0].RoundUsd.Value == modelB.RoundUsd.Value
                && wireB.Pools[0].Models[0].LeftTokens == modelB.LeftTokens,
            "Selected Account B amounts must be preserved accurately.");
    }

    // -------------------------------------------------------------------------
    // 4. All 4 ConfidenceTiers, all 3 PriceTiers, and all 9 BasisCodes
    // -------------------------------------------------------------------------
    private static void AllConfidenceTiersPriceTiersAndBasisCodes()
    {
        // All 4 ConfidenceTiers
        Require(UnifiedForecastWireProjector.FormatConfidenceTier(ForecastConfidenceTier.T1_Calibrated) == "T1", "T1 map mismatch.");
        Require(UnifiedForecastWireProjector.FormatConfidenceTier(ForecastConfidenceTier.T2_PoolExtrapolated) == "T2", "T2 map mismatch.");
        Require(UnifiedForecastWireProjector.FormatConfidenceTier(ForecastConfidenceTier.T3_Adapting) == "T3", "T3 map mismatch.");
        Require(UnifiedForecastWireProjector.FormatConfidenceTier(ForecastConfidenceTier.T4_OfficialOnly) == "T4", "T4 map mismatch.");

        // All 3 PriceTiers
        Require(UnifiedForecastWireProjector.FormatPriceTier(ForecastPriceTier.ExactOfficial) == "exact_official", "ExactOfficial map mismatch.");
        Require(UnifiedForecastWireProjector.FormatPriceTier(ForecastPriceTier.FamilyPrior) == "family_prior", "FamilyPrior map mismatch.");
        Require(UnifiedForecastWireProjector.FormatPriceTier(ForecastPriceTier.UnlistedPrior) == "unlisted_prior", "UnlistedPrior map mismatch.");

        // All 9 BasisCodes via deterministic structured ResolveBasisCode(model, regime) with sentinel-poisoned BasisNote
        const string poisonedNote = "SENTINEL_BASIS_NOTE_MUST_NEVER_BE_PARSED_OR_EMITTED";
        static UnifiedModelForecast MakeModel(
            string id,
            ForecastConfidenceTier conf,
            ForecastPriceTier price,
            double beta,
            string note = poisonedNote) =>
            new(id, conf, price, beta, new ForecastInterval(100m, 80m, 125m), 40m, 2m, 50_000_000L, 20_000_000L, 0.225, note);

        var regimeChangeState = new ForecastRegimeState(ChangePointDetected: true, ActivePoints: 3.0, ActiveSteps: 2, ExternalGlitchSteps: 0, PriorCarried: false, PriorRejected: false);
        var priorRejectedState = new ForecastRegimeState(ChangePointDetected: true, ActivePoints: 3.0, ActiveSteps: 2, ExternalGlitchSteps: 0, PriorCarried: false, PriorRejected: true);
        var priorCarriedState = new ForecastRegimeState(ChangePointDetected: false, ActivePoints: 1.0, ActiveSteps: 1, ExternalGlitchSteps: 0, PriorCarried: true, PriorRejected: false);
        var firstSpanState = new ForecastRegimeState(ChangePointDetected: false, ActivePoints: 1.0, ActiveSteps: 1, ExternalGlitchSteps: 0, PriorCarried: false, PriorRejected: false);
        var steadyState = new ForecastRegimeState(ChangePointDetected: false, ActivePoints: 12.0, ActiveSteps: 8, ExternalGlitchSteps: 0, PriorCarried: false, PriorRejected: false);

        var basisMatrix = new (string Expected, UnifiedModelForecast Model, ForecastRegimeState Regime)[]
        {
            ("pending_change", MakeModel("gpt-6.3-astra", ForecastConfidenceTier.T3_Adapting, ForecastPriceTier.ExactOfficial, 1.0), steadyState with { PendingChange = true }),
            ("pending_change", MakeModel("gpt-7-nova", ForecastConfidenceTier.T3_Adapting, ForecastPriceTier.UnlistedPrior, 1.0), steadyState with { PendingChange = true }),
            ("regime_change", MakeModel("gpt-6.3-astra", ForecastConfidenceTier.T3_Adapting, ForecastPriceTier.ExactOfficial, 1.0), regimeChangeState),
            ("regime_change", MakeModel("gpt-6.4-astra", ForecastConfidenceTier.T3_Adapting, ForecastPriceTier.FamilyPrior, 1.0), priorRejectedState),
            ("family_prior", MakeModel("gpt-6.4-astra", ForecastConfidenceTier.T3_Adapting, ForecastPriceTier.FamilyPrior, 1.0), steadyState),
            ("family_prior", MakeModel("gpt-6.4-astra", ForecastConfidenceTier.T2_PoolExtrapolated, ForecastPriceTier.FamilyPrior, 1.0), steadyState),
            ("unlisted_prior", MakeModel("gpt-7-nova", ForecastConfidenceTier.T3_Adapting, ForecastPriceTier.UnlistedPrior, 1.0), steadyState),
            ("unlisted_prior", MakeModel("gpt-7-nova", ForecastConfidenceTier.T2_PoolExtrapolated, ForecastPriceTier.UnlistedPrior, 1.0), steadyState),
            ("prior_carried", MakeModel("gpt-6.3-astra", ForecastConfidenceTier.T3_Adapting, ForecastPriceTier.ExactOfficial, 1.0), priorCarriedState),
            ("first_span", MakeModel("gpt-6.3-astra", ForecastConfidenceTier.T3_Adapting, ForecastPriceTier.ExactOfficial, 1.0), firstSpanState),
            ("calibrated_ratio", MakeModel("gpt-6.2-sol", ForecastConfidenceTier.T1_Calibrated, ForecastPriceTier.ExactOfficial, 1.45), steadyState),
            ("calibrated_ratio", MakeModel("gpt-6.2-sol", ForecastConfidenceTier.T1_Calibrated, ForecastPriceTier.ExactOfficial, 0.80), steadyState),
            ("calibrated", MakeModel("gpt-6.3-astra", ForecastConfidenceTier.T1_Calibrated, ForecastPriceTier.ExactOfficial, 1.0), steadyState),
            ("calibrated", MakeModel("gpt-6.3-astra", ForecastConfidenceTier.T1_Calibrated, ForecastPriceTier.ExactOfficial, 1.10), steadyState),
            ("pool_extrapolated", MakeModel("gpt-6.2-sol", ForecastConfidenceTier.T2_PoolExtrapolated, ForecastPriceTier.ExactOfficial, 1.0), steadyState)
        };

        var seenBasisCodes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (expected, model, regime) in basisMatrix)
        {
            string actual = UnifiedForecastWireProjector.ResolveBasisCode(model, regime);
            Require(actual == expected, $"ResolveBasisCode(model, regime) expected '{expected}', got '{actual}'.");
            seenBasisCodes.Add(actual);
        }
        Require(seenBasisCodes.SetEquals(UnifiedForecastWireContract.AllBasisCodes),
            "Structured ResolveBasisCode matrix must cover all 9 basisCode values.");

        // 1-arg ResolveBasisCode(model) also covers all 9 values deterministically
        var singleArgChecks = new (string Expected, UnifiedModelForecast Model)[]
        {
            ("pending_change", MakeModel("gpt-6.3-astra", ForecastConfidenceTier.T3_Adapting, ForecastPriceTier.ExactOfficial, 1.0, UnifiedForecastEngine.PendingChangeNote)),
            ("regime_change", MakeModel("gpt-6.3-astra", ForecastConfidenceTier.T3_Adapting, ForecastPriceTier.ExactOfficial, 1.0, "检测到官方额度动态调整，正在快速收敛")),
            ("family_prior", MakeModel("gpt-6.4-astra", ForecastConfidenceTier.T3_Adapting, ForecastPriceTier.FamilyPrior, 1.0)),
            ("unlisted_prior", MakeModel("gpt-7-nova", ForecastConfidenceTier.T3_Adapting, ForecastPriceTier.UnlistedPrior, 1.0)),
            ("prior_carried", MakeModel("gpt-6.3-astra", ForecastConfidenceTier.T3_Adapting, ForecastPriceTier.ExactOfficial, 1.0, "新轮初期，融合上轮弱先验")),
            ("first_span", MakeModel("gpt-6.3-astra", ForecastConfidenceTier.T3_Adapting, ForecastPriceTier.ExactOfficial, 1.0, "新轮首段实测")),
            ("calibrated_ratio", MakeModel("gpt-6.2-sol", ForecastConfidenceTier.T1_Calibrated, ForecastPriceTier.ExactOfficial, 1.35)),
            ("calibrated", MakeModel("gpt-6.3-astra", ForecastConfidenceTier.T1_Calibrated, ForecastPriceTier.ExactOfficial, 1.02)),
            ("pool_extrapolated", MakeModel("gpt-6.2-sol", ForecastConfidenceTier.T2_PoolExtrapolated, ForecastPriceTier.ExactOfficial, 1.0))
        };
        foreach (var (expected, model) in singleArgChecks)
        {
            string actual = UnifiedForecastWireProjector.ResolveBasisCode(model);
            Require(actual == expected, $"ResolveBasisCode(model) expected '{expected}', got '{actual}'.");
        }

        // End-to-end real UnifiedForecastEngine runs proving independent model tiers (T1/T2/T3),
        // all 3 PriceTiers, and real engine -> wire basisCode alignment!
        var engine = new UnifiedForecastEngine();

        // Pool 1: T1 calibrated (gpt-6.3-astra), T2 pool_extrapolated (gpt-6.2-sol), T3 family_prior (gpt-6.4-astra), T3 unlisted_prior (gpt-7-nova)
        var multiTierInput = BuildCalibratedPoolInput(
            provider: "openai",
            accountId: "acct-tier-check",
            planId: "pro",
            poolKey: "primary",
            poolLabel: "Weekly",
            windowMinutes: 10080,
            modelId: "gpt-6.3-astra",
            highlightModels: ["gpt-6.3-astra", "gpt-6.2-sol", "gpt-6.4-astra", "gpt-7-nova"],
            truePoolUsd: 1000.0,
            stepCount: 8,
            stepPoints: 5.0,
            endObservedAt: FixedObservedAt,
            resetsAt: FixedAsOf.AddDays(5),
            meterStep: 0.1);
        var multiTierEval = engine.EvaluatePool(multiTierInput, FixedAsOf);
        var multiTierWire = UnifiedForecastWireProjector.ProjectPool(multiTierEval, "current", FixedObservedAt, FixedAsOf);

        Require(multiTierWire.PoolConfidenceTier == "T1", $"Expected pool tier T1, got {multiTierWire.PoolConfidenceTier}.");
        var wireAstra = multiTierWire.Models.Single(m => m.ModelId == "gpt-6.3-astra");
        var wireSol = multiTierWire.Models.Single(m => m.ModelId == "gpt-6.2-sol");
        var wireFam = multiTierWire.Models.Single(m => m.ModelId == "gpt-6.4-astra");
        var wireUnlisted = multiTierWire.Models.Single(m => m.ModelId == "gpt-7-nova");

        Require(wireAstra.ConfidenceTier == "T1" && wireAstra.PriceTier == "exact_official" && wireAstra.BasisCode == "calibrated",
            $"Expected astra T1/exact_official/calibrated, got {wireAstra.ConfidenceTier}/{wireAstra.PriceTier}/{wireAstra.BasisCode}.");
        Require(wireSol.ConfidenceTier == "T2" && wireSol.PriceTier == "exact_official" && wireSol.BasisCode == "pool_extrapolated",
            $"Expected unused sol T2/exact_official/pool_extrapolated (not overwritten by pool T1), got {wireSol.ConfidenceTier}/{wireSol.PriceTier}/{wireSol.BasisCode}.");
        Require(wireFam.ConfidenceTier == "T3" && wireFam.PriceTier == "family_prior" && wireFam.BasisCode == "family_prior",
            $"Expected family prior T3/family_prior/family_prior, got {wireFam.ConfidenceTier}/{wireFam.PriceTier}/{wireFam.BasisCode}.");
        Require(wireUnlisted.ConfidenceTier == "T3" && wireUnlisted.PriceTier == "unlisted_prior" && wireUnlisted.BasisCode == "unlisted_prior",
            $"Expected unlisted prior T3/unlisted_prior/unlisted_prior, got {wireUnlisted.ConfidenceTier}/{wireUnlisted.PriceTier}/{wireUnlisted.BasisCode}.");

        // Same calls, but the last $50 now costs 10 points instead of 5.
        var shocked = multiTierInput with
        {
            Readings = [.. multiTierInput.Readings.SkipLast(1), multiTierInput.Readings[^1] with { UsedPercent = 45.0 }]
        };
        var pending = engine.EvaluatePool(shocked, FixedAsOf);
        var pendingWire = UnifiedForecastWireProjector.ProjectPool(pending, "current", FixedObservedAt, FixedAsOf);
        Require(pending.Regime.PendingChange && pendingWire.PoolConfidenceTier == "T3"
                && pendingWire.RemainingPercent == 55.0 && pendingWire.PoolRoundUsd is not null
                && pendingWire.Models.Count == multiTierWire.Models.Count
                && pendingWire.Models.All(m => m.ConfidenceTier == "T3" && m.BasisCode == "pending_change"
                    && m.PriceTier == multiTierWire.Models.Single(old => old.ModelId == m.ModelId).PriceTier
                    && m.RoundUsd.Value > 0m && m.LeftUsd > 0m && m.LeftTokens > 0),
            "Pending change must keep all amounts, price sources and the official remainder.");
        string pendingJson = UnifiedForecastWireProjector.Serialize(
            UnifiedForecastWireProjector.CreateProviderResponse("openai", FixedAsOf, "boot-pending", 1, [pendingWire]));
        using (var doc = JsonDocument.Parse(pendingJson))
            AssertWireResponseShape(doc.RootElement, "openai", ["acct-tier-check", UnifiedForecastEngine.PendingChangeNote]);

        // Pool 2: Real engine first_span (single 1.0% step, no prior)
        var firstSpanReadings = new List<UnifiedReading>
        {
            new(FixedObservedAt.AddMinutes(-20), 0.0, FixedResetsAt, 0.1, "round", "pro", "acct-fs"),
            new(FixedObservedAt, 1.0, FixedResetsAt, 0.1, "round", "pro", "acct-fs")
        };
        var firstSpanCalls = new List<UnifiedCall>
        {
            MakeExactUsdCall(FixedObservedAt.AddMinutes(-10), "openai", "gpt-6.3-astra", 10.0m)
        };
        var firstSpanEval = engine.EvaluatePool(
            new UnifiedPoolInput("openai", "acct-fs", "pro", "5h", "5h", 300, firstSpanReadings, firstSpanCalls, ["gpt-6.3-astra"]),
            FixedAsOf);
        var firstSpanWire = UnifiedForecastWireProjector.ProjectPool(firstSpanEval, "current", FixedObservedAt, FixedAsOf);
        Require(firstSpanWire.Models.Single().ConfidenceTier == "T3" && firstSpanWire.Models.Single().BasisCode == "first_span",
            $"Expected real-engine first_span, got {firstSpanWire.Models.Single().ConfidenceTier}/{firstSpanWire.Models.Single().BasisCode}.");

        // Pool 3: Real engine prior_carried (Cycle 1 calibrated, Cycle 2 freshly reset at 0%)
        var r1 = FixedAsOf.AddHours(-2);
        var r2 = FixedAsOf.AddHours(3);
        var carriedReadings = new List<UnifiedReading>();
        var carriedCalls = new List<UnifiedCall>();
        var t = r1.AddHours(-4);
        carriedReadings.Add(new(t, 0.0, r1, 0.1, "round", "pro", "acct-pc"));
        for (int s = 1; s <= 6; s++)
        {
            t = t.AddMinutes(15);
            carriedCalls.Add(MakeExactUsdCall(t.AddMinutes(-5), "openai", "gpt-6.3-astra", 20.0m));
            carriedReadings.Add(new(t, s * 5.0, r1, 0.1, "round", "pro", "acct-pc"));
        }
        carriedReadings.Add(new(FixedObservedAt, 0.0, r2, 0.1, "round", "pro", "acct-pc"));
        var priorCarriedEval = engine.EvaluatePool(
            new UnifiedPoolInput("openai", "acct-pc", "pro", "5h", "5h", 300, carriedReadings, carriedCalls, ["gpt-6.3-astra"]),
            FixedAsOf);
        var priorCarriedWire = UnifiedForecastWireProjector.ProjectPool(priorCarriedEval, "current", FixedObservedAt, FixedAsOf);
        Require(priorCarriedWire.Models.Single().ConfidenceTier == "T3" && priorCarriedWire.Models.Single().BasisCode == "prior_carried",
            $"Expected real-engine prior_carried, got {priorCarriedWire.Models.Single().ConfidenceTier}/{priorCarriedWire.Models.Single().BasisCode}.");

        // Pool 4: Real engine regime_change (Cycle 1 at $2,000, Cycle 2 sharply cut to $250 for 2 steps -> PriorRejected & ActiveSteps < 4)
        var rcReadings = new List<UnifiedReading>();
        var rcCalls = new List<UnifiedCall>();
        var rct = r1.AddHours(-4);
        rcReadings.Add(new(rct, 0.0, r1, 0.1, "round", "pro", "acct-rc"));
        for (int s = 1; s <= 8; s++)
        {
            rct = rct.AddMinutes(15);
            rcCalls.Add(MakeExactUsdCall(rct.AddMinutes(-5), "openai", "gpt-6.3-astra", 100.0m)); // $2000 pool -> +5%
            rcReadings.Add(new(rct, s * 5.0, r1, 0.1, "round", "pro", "acct-rc"));
        }
        rcReadings.Add(new(FixedObservedAt.AddMinutes(-30), 0.0, r2, 0.1, "round", "pro", "acct-rc"));
        rcCalls.Add(MakeExactUsdCall(FixedObservedAt.AddMinutes(-20), "openai", "gpt-6.3-astra", 25.0m)); // $250 pool -> +10%
        rcReadings.Add(new(FixedObservedAt.AddMinutes(-15), 10.0, r2, 0.1, "round", "pro", "acct-rc"));
        rcCalls.Add(MakeExactUsdCall(FixedObservedAt.AddMinutes(-5), "openai", "gpt-6.3-astra", 25.0m)); // $250 pool -> +10%
        rcReadings.Add(new(FixedObservedAt, 20.0, r2, 0.1, "round", "pro", "acct-rc"));
        var rcEval = engine.EvaluatePool(
            new UnifiedPoolInput("openai", "acct-rc", "pro", "5h", "5h", 300, rcReadings, rcCalls, ["gpt-6.3-astra"]),
            FixedAsOf);
        var rcWire = UnifiedForecastWireProjector.ProjectPool(rcEval, "current", FixedObservedAt, FixedAsOf);
        Require(rcWire.Models.Single().ConfidenceTier == "T3" && rcWire.Models.Single().BasisCode == "regime_change",
            $"Expected real-engine regime_change, got {rcWire.Models.Single().ConfidenceTier}/{rcWire.Models.Single().BasisCode} (cp={rcEval.Regime.ChangePointDetected}, rej={rcEval.Regime.PriorRejected}, steps={rcEval.Regime.ActiveSteps}).");

        // Pool 5: Real engine calibrated_ratio (half-cycle 1x Opus vs 2.5x Fable -> T1 with |beta - 1| > 0.12)
        var crReadings = new List<UnifiedReading> { new(FixedObservedAt.AddHours(-4), 0.0, FixedAsOf.AddDays(5), 0.1, "round", "max", "acct-cr") };
        var crCalls = new List<UnifiedCall>();
        double crUsed = 0.0;
        var crt = FixedObservedAt.AddHours(-4);
        for (int s = 1; s <= 16; s++)
        {
            crt = crt.AddMinutes(14);
            if (s <= 8)
            {
                crCalls.Add(MakeExactUsdCall(crt.AddMinutes(-2), "claude", "claude-opus-5-6", 15.0m));
                crUsed += 15.0 / 500.0 * 100.0;
            }
            else
            {
                crCalls.Add(MakeExactUsdCall(crt.AddMinutes(-2), "claude", "claude-fable-5-2", 6.0m));
                crUsed += 6.0 * 2.5 / 500.0 * 100.0;
            }
            crReadings.Add(new(crt, Math.Round(crUsed, 1), FixedAsOf.AddDays(5), 0.1, "round", "max", "acct-cr"));
        }
        var crEval = engine.EvaluatePool(
            new UnifiedPoolInput("claude", "acct-cr", "max", "weekly_all", "Weekly", 10080, crReadings, crCalls, ["claude-opus-5-6", "claude-fable-5-2"]),
            FixedAsOf);
        var crWire = UnifiedForecastWireProjector.ProjectPool(crEval, "personal", crt, FixedAsOf);
        Require(crWire.Models.Any(m => m.ConfidenceTier == "T1" && m.BasisCode == "calibrated_ratio"),
            "Expected real-engine calibrated_ratio on 1x vs 2.5x multi-model pool.");
    }

    // -------------------------------------------------------------------------
    // 5. Two T4 semantics (no_verified_readings vs insufficient_initial_evidence) + pool-only without models
    // -------------------------------------------------------------------------
    private static void T4DualSemanticsAndPoolOnlyWithoutModels()
    {
        var engine = new UnifiedForecastEngine();

        // 5a. T4 no_verified_readings: engine internal RemainingPercent defaults to 0.0 -> wire MUST emit null (never fake 0%)
        var noReadingsEval = engine.EvaluatePool(
            new UnifiedPoolInput("openai", "SENTINEL_T4_ACCT", "pro", "codex:5h", "5h", 300, [], [], ["gpt-6.3-astra"]),
            FixedAsOf);
        Require(noReadingsEval.PoolConfidenceTier == ForecastConfidenceTier.T4_OfficialOnly
                && noReadingsEval.UnavailableReason == "no_verified_readings"
                && noReadingsEval.RemainingPercent == 0.0,
            "Engine fixture precondition: no_verified_readings defaults internal RemainingPercent to 0.0.");

        var noReadingsWire = UnifiedForecastWireProjector.ProjectPool(noReadingsEval, "current", observedAt: null, FixedAsOf);
        string noReadingsJson = UnifiedForecastWireProjector.Serialize(
            UnifiedForecastWireProjector.CreateProviderResponse("openai", FixedAsOf, "boot-t4", 1, [noReadingsWire]));
        Require(noReadingsWire.ObservedAt is null
                && noReadingsWire.ResetsAt is null
                && noReadingsWire.RemainingPercent is null
                && noReadingsWire.PoolConfidenceTier == "T4"
                && noReadingsWire.PoolRoundUsd is null
                && noReadingsWire.UnavailableReason == "no_verified_readings"
                && noReadingsWire.Models.Count == 0,
            "T4 no_verified_readings must project null observedAt/resetsAt/remainingPercent/poolRoundUsd and empty models.");
        Require(noReadingsJson.Contains("\"remainingPercent\":null", StringComparison.Ordinal)
                && noReadingsJson.Contains("\"observedAt\":null", StringComparison.Ordinal)
                && !noReadingsJson.Contains("\"remainingPercent\":0", StringComparison.Ordinal),
            $"T4 no_verified_readings must never serialize remainingPercent:0, got: {noReadingsJson}");
        using (var doc = JsonDocument.Parse(noReadingsJson))
            AssertWireResponseShape(doc.RootElement, "openai", ["SENTINEL_T4_ACCT"]);

        // Even if a caller mistakenly passes a non-null observedAt with no_verified_readings, projector enforces null reading
        var noReadingsWithSpuriousObs = UnifiedForecastWireProjector.ProjectPool(noReadingsEval, "current", observedAt: FixedObservedAt, FixedAsOf);
        Require(noReadingsWithSpuriousObs.ObservedAt is null && noReadingsWithSpuriousObs.RemainingPercent is null,
            "ProjectPool must force null reading whenever reason is no_verified_readings.");

        // CreateOfficialOnlyPool also enforces null reading on no_verified_readings
        var officialNoReading = UnifiedForecastWireProjector.CreateOfficialOnlyPool(
            "google", "google", 10080, FixedAsOf, FixedObservedAt, FixedResetsAt, 0.0, "no_verified_readings");
        Require(officialNoReading.ObservedAt is null && officialNoReading.RemainingPercent is null && officialNoReading.ResetsAt is null,
            "CreateOfficialOnlyPool must force null reading for no_verified_readings.");

        // 5b. T4 insufficient_initial_evidence: MUST preserve true 0% exhausted AND true 100% idle readings!
        var exhaustedEval = engine.EvaluatePool(
            new UnifiedPoolInput(
                "claude", "SENTINEL_T4_ZERO", "max", "five_hour", "5h", 300,
                [new UnifiedReading(FixedObservedAt, 100.0, FixedResetsAt, 1.0, "round", "max", "SENTINEL_T4_ZERO")],
                [],
                ["claude-opus-5-6"]),
            FixedAsOf);
        var exhaustedWire = UnifiedForecastWireProjector.ProjectPool(exhaustedEval, "personal", FixedObservedAt, FixedAsOf);
        string exhaustedJson = UnifiedForecastWireProjector.Serialize(
            UnifiedForecastWireProjector.CreateProviderResponse("claude", FixedAsOf, "boot-t4", 2, [exhaustedWire]));
        Require(exhaustedWire.PoolConfidenceTier == "T4"
                && exhaustedWire.UnavailableReason == "insufficient_initial_evidence"
                && exhaustedWire.RemainingPercent == 0.0
                && exhaustedWire.ObservedAt == FixedObservedAt
                && exhaustedWire.ResetsAt == FixedResetsAt
                && exhaustedWire.PoolRoundUsd is null
                && exhaustedWire.Models.Count == 0,
            "T4 insufficient_initial_evidence must preserve real 0% exhausted reading.");
        Require(exhaustedJson.Contains("\"remainingPercent\":0", StringComparison.Ordinal),
            $"Expected remainingPercent:0 for exhausted T4, got: {exhaustedJson}");
        using (var doc = JsonDocument.Parse(exhaustedJson))
            AssertWireResponseShape(doc.RootElement, "claude", ["SENTINEL_T4_ZERO"]);

        var idleEval = engine.EvaluatePool(
            new UnifiedPoolInput(
                "claude", "SENTINEL_T4_IDLE", "max", "weekly_all", "7d", 10080,
                [new UnifiedReading(FixedObservedAt, 0.0, null, 1.0, "round", "max", "SENTINEL_T4_IDLE")],
                [],
                ["claude-opus-5-6"]),
            FixedAsOf);
        var idleWire = UnifiedForecastWireProjector.ProjectPool(idleEval, "personal", FixedObservedAt, FixedAsOf);
        string idleJson = UnifiedForecastWireProjector.Serialize(
            UnifiedForecastWireProjector.CreateProviderResponse("claude", FixedAsOf, "boot-t4", 3, [idleWire]));
        Require(idleWire.PoolConfidenceTier == "T4"
                && idleWire.UnavailableReason == "insufficient_initial_evidence"
                && idleWire.RemainingPercent == 100.0
                && idleWire.ObservedAt == FixedObservedAt
                && idleWire.ResetsAt is null
                && idleWire.PoolRoundUsd is null
                && idleWire.Models.Count == 0,
            "T4 insufficient_initial_evidence must preserve real 100% idle reading with null resetsAt.");
        Require(idleJson.Contains("\"remainingPercent\":100", StringComparison.Ordinal)
                && idleJson.Contains("\"resetsAt\":null", StringComparison.Ordinal),
            $"Expected remainingPercent:100 and resetsAt:null for idle T4, got: {idleJson}");
        using (var doc = JsonDocument.Parse(idleJson))
            AssertWireResponseShape(doc.RootElement, "claude", ["SENTINEL_T4_IDLE"]);

        // 5c. Pool-only interval without models (engine lines 336-341 + direct T2 pool-only)
        var poolOnlyReadings = new List<UnifiedReading>
        {
            new(FixedObservedAt.AddHours(-2), 0.0, FixedResetsAt, 0.1, "round", "pro", "SENTINEL_POOL_ONLY")
        };
        var poolOnlyCalls = new List<UnifiedCall>();
        var pt = FixedObservedAt.AddHours(-2);
        for (int s = 1; s <= 6; s++)
        {
            pt = pt.AddMinutes(15);
            // Empty ModelId on OpenAI normalizes to "(unknown)" and is excluded from Models while still calibrating PoolRoundUsd.
            poolOnlyCalls.Add(new UnifiedCall(pt.AddMinutes(-5), "openai", "", "standard", 0, 0, 0, 0, 0, SideChargeUsd: 20.0m));
            poolOnlyReadings.Add(new(pt, s * 5.0, FixedResetsAt, 0.1, "round", "pro", "SENTINEL_POOL_ONLY"));
        }
        var poolOnlyEval = engine.EvaluatePool(
            new UnifiedPoolInput("openai", "SENTINEL_POOL_ONLY", "pro", "5h", "5h", 300, poolOnlyReadings, poolOnlyCalls, []),
            FixedAsOf);
        Require(poolOnlyEval.Models.Count == 0
                && poolOnlyEval.PoolRoundUsd is not null
                && poolOnlyEval.PoolConfidenceTier != ForecastConfidenceTier.T4_OfficialOnly,
            $"Real engine pool-only precondition failed: tier={poolOnlyEval.PoolConfidenceTier}, models={poolOnlyEval.Models.Count}, poolUsd={poolOnlyEval.PoolRoundUsd}.");

        var poolOnlyWire = UnifiedForecastWireProjector.ProjectPool(poolOnlyEval, "current", pt, FixedAsOf);
        string poolOnlyJson = UnifiedForecastWireProjector.Serialize(
            UnifiedForecastWireProjector.CreateProviderResponse("openai", FixedAsOf, "boot-po", 5, [poolOnlyWire]));
        Require(poolOnlyWire.Models.Count == 0
                && poolOnlyWire.PoolRoundUsd is not null
                && poolOnlyWire.PoolConfidenceTier == "T1"
                && poolOnlyWire.UnavailableReason is null,
            "Pool-only projection must preserve pool interval and tier without fabricating models.");
        using (var doc = JsonDocument.Parse(poolOnlyJson))
            AssertWireResponseShape(doc.RootElement, "openai", ["SENTINEL_POOL_ONLY"]);

        // Direct T2 pool-only case
        var t2PoolOnly = new UnifiedPoolForecast(
            "google", "SENTINEL_GG_PO", "ag", "gemini-weekly", "Weekly", 10080, 72.5, FixedAsOf.AddDays(4),
            ForecastConfidenceTier.T2_PoolExtrapolated, new ForecastInterval(120m, 90m, 160m),
            new ForecastRegimeState(false, 4.0, 4, 0, false, false), []);
        var t2PoolOnlyWire = UnifiedForecastWireProjector.ProjectPool(t2PoolOnly, "google", FixedObservedAt, FixedAsOf);
        Require(t2PoolOnlyWire.PoolConfidenceTier == "T2"
                && t2PoolOnlyWire.Models.Count == 0
                && t2PoolOnlyWire.PoolRoundUsd == new UnifiedForecastWireInterval(120m, 90m, 160m),
            "T2 pool-only interval projection mismatch.");
    }

    // -------------------------------------------------------------------------
    // 6. Controlled Slots, FigureIds, Numeric Bounds, and Strict Validation Rejections
    // -------------------------------------------------------------------------
    private static void ControlledSlotsFigureIdsAndRejections()
    {
        // Controlled slots & FigureId generation
        Require(UnifiedForecastWireProjector.FormatGoogleSlot(1) == "google", "Google slot 1 must be 'google'.");
        Require(UnifiedForecastWireProjector.FormatGoogleSlot(2) == "google-2", "Google slot 2 must be 'google-2'.");
        Require(UnifiedForecastWireProjector.FormatGoogleSlot(10) == "google-10", "Google slot 10 must be 'google-10'.");
        RequireThrows<ArgumentOutOfRangeException>(() => UnifiedForecastWireProjector.FormatGoogleSlot(0), "Google slot 0 must throw.");

        Require(UnifiedForecastWireProjector.BuildFigureId("openai", "current", 300) == "openai.5h", "openai.5h mismatch.");
        Require(UnifiedForecastWireProjector.BuildFigureId("codex", "current", 10080) == "openai.7d", "openai.7d mismatch.");
        Require(UnifiedForecastWireProjector.BuildFigureId("claude", "personal", 10080) == "claude.personal.7d", "claude.personal.7d mismatch.");
        Require(UnifiedForecastWireProjector.BuildFigureId("claude", "personal", 10080, "scoped-fable-5") == "claude.personal.7d.scoped-fable-5", "claude scoped-fable-5 mismatch.");
        Require(UnifiedForecastWireProjector.BuildFigureId("anthropic", "personal", 10080, "weekly_scoped:model:fable") == "claude.personal.7d.scoped-fable", "claude weekly_scoped:model:fable mismatch.");
        Require(UnifiedForecastWireProjector.BuildFigureId("claude", "personal", 10080, "opus") == "claude.personal.7d.opus", "claude opus scope mismatch.");
        Require(UnifiedForecastWireProjector.BuildFigureId("claude", "school", 300) == "claude.school.5h", "claude.school.5h mismatch.");
        Require(UnifiedForecastWireProjector.BuildFigureId("claude", "selected", 300) == "claude.selected.5h", "claude.selected.5h mismatch.");
        Require(UnifiedForecastWireProjector.BuildFigureId("google", "google", 10080) == "google.gemini.7d", "google.gemini.7d mismatch.");
        Require(UnifiedForecastWireProjector.BuildFigureId("antigravity", "google-2", 300) == "google-2.gemini.5h", "google-2.gemini.5h mismatch.");

        // Invalid slots & raw WindowKey/PoolKey figureId rejections
        foreach (var badSlot in new[] { "", " ", "google-0", "google-1", "google-02", "user-private", "acct-1", "primary" })
        {
            Require(!UnifiedForecastWireContract.IsValidSlot(badSlot), $"Slot '{badSlot}' must be rejected.");
            RequireThrows<ArgumentException>(() => new UnifiedForecastWirePool(
                "openai.5h", badSlot, 300, null, null, null, "T4", null, "no_verified_readings", []),
                $"Wire pool constructor must reject slot '{badSlot}'.");
        }

        foreach (var badFigureId in new[]
                 {
                     "",
                     "acct:1234:org:5678:pro",
                     "SENTINEL_POOL_KEY",
                     "openai.5h\" onclick=\"alert(1)",
                     "claude.personal.7d.acct-secret",
                     "claude.school.5h", // mismatches slot "personal"
                     "google-2.gemini.7d", // mismatches slot "personal"
                     "openai.0h"
                 })
        {
            RequireThrows<ArgumentException>(() => new UnifiedForecastWirePool(
                badFigureId, "personal", 10080, null, null, null, "T4", null, "no_verified_readings", []),
                $"Wire pool constructor must reject unsafe/mismatched figureId '{badFigureId}'.");
        }
        RequireThrows<ArgumentException>(() => new UnifiedForecastWirePool(
            "openai.0h", "current", 300, null, null, null, "T4", null, "no_verified_readings", []),
            "Wire pool constructor must reject zero window tag 'openai.0h' even on matching slot 'current'.");

        // Provider/slot mismatches and bad scopes on BuildFigureId
        RequireThrows<ArgumentException>(() => UnifiedForecastWireProjector.BuildFigureId("openai", "personal", 300), "openai+personal must throw.");
        RequireThrows<ArgumentException>(() => UnifiedForecastWireProjector.BuildFigureId("claude", "current", 300), "claude+current must throw.");
        RequireThrows<ArgumentException>(() => UnifiedForecastWireProjector.BuildFigureId("google", "selected", 300), "google+selected must throw.");
        RequireThrows<ArgumentException>(() => UnifiedForecastWireProjector.BuildFigureId("claude", "personal", 10080, "acct_secret_99"), "uncontrolled Claude scope must throw.");

        // T4 invariants
        RequireThrows<ArgumentException>(() => new UnifiedForecastWirePool(
            "openai.5h", "current", 300, null, null, 0.0, "T4", null, "no_verified_readings", []),
            "T4 with null observedAt and 0% remainingPercent must throw.");
        RequireThrows<ArgumentException>(() => new UnifiedForecastWirePool(
            "openai.5h", "current", 300, FixedObservedAt, null, 0.0, "T4", null, "no_verified_readings", []),
            "T4 no_verified_readings with non-null reading must throw.");
        RequireThrows<ArgumentException>(() => new UnifiedForecastWirePool(
            "openai.5h", "current", 300, FixedObservedAt, null, null, "T4", null, "insufficient_initial_evidence", []),
            "T4 with observedAt present and remainingPercent null must throw.");
        RequireThrows<ArgumentException>(() => new UnifiedForecastWirePool(
            "openai.5h", "current", 300, FixedObservedAt, null, 50.0, "T4", new UnifiedForecastWireInterval(100m, 80m, 125m), "insufficient_initial_evidence", []),
            "T4 with non-null poolRoundUsd must throw.");
        var validModel = new UnifiedForecastWireModel(
            "gpt-6.3-astra", "T1", "exact_official", 1.0,
            new UnifiedForecastWireInterval(100m, 80m, 125m), 40m, 2m, 50_000_000L, 20_000_000L, 0.225, "calibrated");
        RequireThrows<ArgumentException>(() => new UnifiedForecastWirePool(
            "openai.5h", "current", 300, FixedObservedAt, null, 50.0, "T4", null, "insufficient_initial_evidence", [validModel]),
            "T4 with non-empty models must throw.");
        RequireThrows<ArgumentException>(() => new UnifiedForecastWirePool(
            "openai.5h", "current", 300, FixedObservedAt, FixedResetsAt, 40.0, "T1", null, "no_verified_readings", []),
            "Non-T4 with non-null unavailableReason must throw.");

        // Interval bounds
        RequireThrows<ArgumentOutOfRangeException>(() => new UnifiedForecastWireInterval(100m, -1m, 125m), "Negative low90 must throw.");
        RequireThrows<ArgumentOutOfRangeException>(() => new UnifiedForecastWireInterval(80m, 100m, 125m), "low90 > value must throw.");
        RequireThrows<ArgumentOutOfRangeException>(() => new UnifiedForecastWireInterval(130m, 80m, 125m), "value > high90 must throw.");
        RequireThrows<ArgumentOutOfRangeException>(() => UnifiedForecastWireInterval.FromDoubles(double.NaN, 80, 125), "NaN interval must throw.");
        RequireThrows<ArgumentOutOfRangeException>(() => UnifiedForecastWireInterval.FromDoubles(100, 80, double.PositiveInfinity), "Infinity interval must throw.");

        // Model bounds
        var iv = new UnifiedForecastWireInterval(100m, 80m, 125m);
        RequireThrows<ArgumentOutOfRangeException>(() => new UnifiedForecastWireModel("gpt-6.3-astra", "T1", "exact_official", 0.0, iv, 40m, 2m, 100L, 40L, 0.2, "calibrated"), "beta=0 must throw.");
        RequireThrows<ArgumentOutOfRangeException>(() => new UnifiedForecastWireModel("gpt-6.3-astra", "T1", "exact_official", double.NaN, iv, 40m, 2m, 100L, 40L, 0.2, "calibrated"), "NaN beta must throw.");
        RequireThrows<ArgumentOutOfRangeException>(() => new UnifiedForecastWireModel("gpt-6.3-astra", "T1", "exact_official", 1.0, iv, 40m, 2m, 100L, 101L, 0.2, "calibrated"), "leftTokens > roundTokens must throw.");
        RequireThrows<ArgumentOutOfRangeException>(() => new UnifiedForecastWireModel("gpt-6.3-astra", "T1", "exact_official", 1.0, iv, 40m, 2m, UnifiedForecastWireContract.MaxSafeJsonInteger + 1L, 0L, 0.2, "calibrated"), "roundTokens > MAX_SAFE_INTEGER must throw.");
        RequireThrows<ArgumentOutOfRangeException>(() => new UnifiedForecastWireModel("gpt-6.3-astra", "T1", "exact_official", 1.0, iv, -0.01m, 2m, 100L, 40L, 0.2, "calibrated"), "negative leftUsd must throw.");
        RequireThrows<ArgumentOutOfRangeException>(() => new UnifiedForecastWireModel("gpt-6.3-astra", "T1", "exact_official", 1.0, iv, 40m, 2m, 100L, 40L, double.PositiveInfinity, "calibrated"), "Infinity relHalf must throw.");
        RequireThrows<ArgumentException>(() => new UnifiedForecastWireModel("gpt-6.3-astra", "T1", "exact_official", 1.0, iv, 40m, 2m, 100L, 40L, 0.2, "free_text_basis"), "invalid basisCode must throw.");
        RequireThrows<ArgumentException>(() => new UnifiedForecastWireModel("alice@corp.example.com", "T1", "exact_official", 1.0, iv, 40m, 2m, 100L, 40L, 0.2, "calibrated"), "raw email modelId must throw.");

        // Response invariants: observedAt > asOf, duplicate figureId, provider/slot mismatch, invalid error code
        var futurePool = new UnifiedForecastWirePool("openai.5h", "current", 300, FixedAsOf.AddSeconds(1), FixedResetsAt, 40.0, "T1", iv, null, [validModel]);
        RequireThrows<ArgumentException>(() => new UnifiedForecastWireResponse("openai", FixedAsOf, "boot", 1, [futurePool]), "observedAt > asOf must throw.");
        var p1 = new UnifiedForecastWirePool("openai.5h", "current", 300, FixedObservedAt, FixedResetsAt, 40.0, "T1", iv, null, [validModel]);
        RequireThrows<ArgumentException>(() => new UnifiedForecastWireResponse("openai", FixedAsOf, "boot", 1, [p1, p1]), "duplicate figureId must throw.");
        RequireThrows<ArgumentException>(() => new UnifiedForecastWireResponse("claude", FixedAsOf, "boot", 1, [p1]), "provider/slot mismatch must throw.");
        RequireThrows<ArgumentException>(() => new UnifiedForecastWireError("SQLite error at C:\\secret\\db"), "arbitrary wire error must throw.");

        // ProjectPool clamps out-of-range LeftTokens > RoundTokens safely to keep wire invariant
        var clampedSourcePool = new UnifiedPoolForecast(
            "openai", "acct", "pro", "5h", "5h", 300, 100.0, FixedResetsAt,
            ForecastConfidenceTier.T1_Calibrated, new ForecastInterval(100m, 80m, 125m),
            new ForecastRegimeState(false, 10.0, 8, 0, false, false),
            [
                new UnifiedModelForecast(
                    "gpt-6.3-astra", ForecastConfidenceTier.T1_Calibrated, ForecastPriceTier.ExactOfficial,
                    1.0, new ForecastInterval(100m, 80m, 125m), 100m, 2m,
                    RoundTokens: 50_000_000L, LeftTokens: 50_000_001L, RelativeHalfWidth90: 0.225, BasisNote: "ok")
            ]);
        var clampedWire = UnifiedForecastWireProjector.ProjectPool(clampedSourcePool, "current", FixedObservedAt, FixedAsOf);
        Require(clampedWire.Models[0].LeftTokens == 50_000_000L && clampedWire.Models[0].LeftTokens <= clampedWire.Models[0].RoundTokens,
            "ProjectPool must guarantee leftTokens <= roundTokens.");
    }

    // -------------------------------------------------------------------------
    // 7. Public model ID normalization and non-public model sanitization to neutral ordinals
    // -------------------------------------------------------------------------
    private static void PublicModelIdSanitizationAndNeutralOrdinals()
    {
        // Allowed public models across all 3 providers
        var allowedCases = new (string Raw, string Provider, string Expected)[]
        {
            ("gpt-6.3-astra", "openai", "gpt-6.3-astra"),
            ("GPT-6.2-Sol", "codex", "gpt-6.2-sol"),
            ("gpt-6.4-preview", "openai", "gpt-6.4-preview"),
            ("gpt-7-nova", "openai", "gpt-7-nova"),
            ("o3-mini", "openai", "o3-mini"),
            ("o3", "openai", "o3"),
            ("claude-opus-5-6", "claude", "claude-opus-5-6"),
            ("anthropic.claude-sonnet-4-5-20250929", "anthropic", "claude-sonnet-4-5"),
            ("claude-sonnet-4-5@20250929", "claude", "claude-sonnet-4-5"),
            ("claude-opus-5-6[1m]", "claude", "claude-opus-5-6"),
            ("claude-fable-5-2", "claude", "claude-fable-5-2"),
            ("claude-opus-5-7", "claude", "claude-opus-5-7"),
            ("gemini-4-neon", "google", "gemini-4-neon"),
            ("models/gemini-4-neon-xhigh", "google", "gemini-4-neon"),
            ("Gemini 4 Neon (High)", "google", "gemini-4-neon"),
            ("models/gemini_4_flash_preview_2026-12-01", "antigravity", "gemini-4-flash"),
            ("gemini-4-hydrogen-tiered-high", "google", "gemini-4-hydrogen"),
            ("gemini-helium-xhigh", "google", "gemini-helium")
        };

        foreach (var (raw, provider, expected) in allowedCases)
        {
            string sanitized = UnifiedForecastWireProjector.SanitizePublicModelId(raw, provider, fallbackOrdinal: 9);
            Require(sanitized == expected, $"Public model '{raw}' ({provider}) expected '{expected}', got '{sanitized}'.");
        }

        // Unsafe/private/internal model identifiers -> MUST become neutral model-N with zero leakage
        var unsafeCases = new (string? Raw, string Provider)[]
        {
            (null, "openai"),
            ("", "google"), // Must NOT turn empty string into gemini-4-neon!
            ("   ", "claude"),
            ("(unknown)", "openai"),
            (@"C:\Users\alice\models\gpt-6.3-astra", "openai"),
            ("/home/bob/private/gemini-4-neon", "google"),
            ("models/gemini-4-neon/secret-acct", "google"),
            ("models/secret-user-123", "google"),
            ("alice@corp.example.com", "claude"),
            ("claude-opus-5-6@corp.example.com", "claude"),
            ("gpt-6.3-astra@corp.example.com", "openai"),
            ("acct-9f8e7d6c5b4a", "openai"),
            ("org_deadbeef1234", "claude"),
            ("ft:gpt-4o:my-secret-org:custom:abc123", "openai"),
            ("gpt-6.3-astra-acct-998877", "openai"),
            ("claude-opus-5-6-user-alice", "claude"),
            ("gemini-4-neon-9f8e7d6c5b4a", "google"),
            ("Gemini 4 Neon (acct-secret-123)", "google"),
            ("<img src=x onerror=alert(1)>", "openai"),
            ("my-private-deployment", "openai"),
            ("claude-opus-5-6", "openai"), // cross-provider mismatch
            ("gpt-6.3-astra-99887766", "openai")
        };

        for (int i = 0; i < unsafeCases.Length; i++)
        {
            var (raw, provider) = unsafeCases[i];
            int ordinal = i + 1;
            string expected = $"model-{ordinal.ToString(CultureInfo.InvariantCulture)}";
            string actual = UnifiedForecastWireProjector.SanitizePublicModelId(raw, provider, ordinal);
            Require(actual == expected, $"Unsafe model '{raw ?? "(null)"}' ({provider}) expected '{expected}', got '{actual}'.");
        }

        // Multiple unsafe models in one pool receive unique neutral ordinals model-1, model-2, model-3 alongside public model
        var mixedPool = new UnifiedPoolForecast(
            "openai", "SENTINEL_MIXED_ACCT", "pro", "5h", "5h", 300, 50.0, FixedResetsAt,
            ForecastConfidenceTier.T1_Calibrated, new ForecastInterval(200m, 160m, 250m),
            new ForecastRegimeState(false, 10.0, 8, 0, false, false),
            [
                new UnifiedModelForecast(@"C:\Users\SENTINEL_A\m1", ForecastConfidenceTier.T2_PoolExtrapolated, ForecastPriceTier.UnlistedPrior, 1.0, new ForecastInterval(200m, 150m, 260m), 100m, 2m, 100_000_000L, 50_000_000L, 0.275, "SENTINEL_NOTE_1"),
                new UnifiedModelForecast("gpt-6.3-astra", ForecastConfidenceTier.T1_Calibrated, ForecastPriceTier.ExactOfficial, 1.0, new ForecastInterval(200m, 160m, 250m), 100m, 2m, 100_000_000L, 50_000_000L, 0.225, "SENTINEL_NOTE_2"),
                new UnifiedModelForecast("SENTINEL_B@corp.example", ForecastConfidenceTier.T3_Adapting, ForecastPriceTier.UnlistedPrior, 1.0, new ForecastInterval(200m, 120m, 320m), 100m, 2m, 100_000_000L, 50_000_000L, 0.5, "SENTINEL_NOTE_3"),
                new UnifiedModelForecast("ft:gpt-6:SENTINEL_C:custom:123", ForecastConfidenceTier.T3_Adapting, ForecastPriceTier.UnlistedPrior, 1.0, new ForecastInterval(200m, 120m, 320m), 100m, 2m, 100_000_000L, 50_000_000L, 0.5, "SENTINEL_NOTE_4")
            ]);
        var mixedWire = UnifiedForecastWireProjector.ProjectProvider(
            "openai", FixedAsOf, "boot-san", 6,
            [new UnifiedForecastPoolProjection(mixedPool, "current", FixedObservedAt)]);

        string[] projectedIds = mixedWire.Pools[0].Models.Select(m => m.ModelId).ToArray();
        Require(projectedIds.SequenceEqual(new[] { "model-1", "gpt-6.3-astra", "model-2", "model-3" }),
            $"Expected neutral ordinals [model-1, gpt-6.3-astra, model-2, model-3], got [{string.Join(", ", projectedIds)}].");

        string mixedJson = UnifiedForecastWireProjector.Serialize(mixedWire);
        var mixedSentinels = new[] { "SENTINEL_MIXED_ACCT", "SENTINEL_A", "SENTINEL_B", "SENTINEL_C", "SENTINEL_NOTE_1", "SENTINEL_NOTE_2", "SENTINEL_NOTE_3", "SENTINEL_NOTE_4" };
        AssertNoSentinelsInRawText(mixedJson, mixedSentinels, "mixed-sanitized-pool");
        using var mixedDoc = JsonDocument.Parse(mixedJson);
        AssertWireResponseShape(mixedDoc.RootElement, "openai", mixedSentinels);
    }

    // -------------------------------------------------------------------------
    // 8. TOKENSCOPE_UNIFIED_FORECAST rollout policy parsing, aliases, fail-closed, and env var
    // -------------------------------------------------------------------------
    private static void RolloutPolicyParsingAndAliases()
    {
        // Empty / null / whitespace -> all disabled
        foreach (var empty in new string?[] { null, "", "   ", "\t, ; " })
        {
            var policy = UnifiedForecastRolloutPolicy.Parse(empty);
            Require(!policy.IsAnyEnabled && !policy.IsAllEnabled && policy.EnabledProviders.Count == 0,
                $"Empty rollout policy '{empty ?? "(null)"}' must disable all providers.");
            Require(!policy.IsEnabled("openai") && !policy.IsEnabled("codex")
                    && !policy.IsEnabled("claude") && !policy.IsEnabled("anthropic")
                    && !policy.IsEnabled("google") && !policy.IsEnabled("antigravity") && !policy.IsEnabled("gemini"),
                "Disabled rollout policy must return false for every provider and alias.");
        }

        // Single provider + alias queries
        var oaOnly = UnifiedForecastRolloutPolicy.Parse("codex");
        Require(oaOnly.IsEnabled("openai") && oaOnly.IsEnabled("codex") && oaOnly.IsEnabled("OpenAI")
                && !oaOnly.IsEnabled("claude") && !oaOnly.IsEnabled("google")
                && oaOnly.OrderedEnabledProviders.SequenceEqual(new[] { "openai" }),
            "Single alias 'codex' must enable only openai.");

        // Subset + aliases + deduplication + canonical ordering
        var twoProviders = UnifiedForecastRolloutPolicy.Parse("  Anthropic ; GEMINI , claude , antigravity ");
        Require(twoProviders.EnabledProviders.Count == 2
                && !twoProviders.IsEnabled("openai")
                && twoProviders.IsEnabled("claude") && twoProviders.IsEnabled("anthropic")
                && twoProviders.IsEnabled("google") && twoProviders.IsEnabled("antigravity") && twoProviders.IsEnabled("gemini")
                && twoProviders.OrderedEnabledProviders.SequenceEqual(new[] { "claude", "google" }),
            "Alias subset normalization and deduplication failed.");

        // Full set
        var all = UnifiedForecastRolloutPolicy.Parse("google,openai,claude");
        Require(all.IsAllEnabled && all.OrderedEnabledProviders.SequenceEqual(new[] { "openai", "claude", "google" }),
            "Full provider set must preserve canonical ordering [openai, claude, google].");

        // Unknown tokens fail closed (never throw, never enable unknown providers)
        var failClosed = UnifiedForecastRolloutPolicy.Parse("deepseek,all,*,none,off,foo");
        Require(!failClosed.IsAnyEnabled && !failClosed.IsEnabled("deepseek") && !failClosed.IsEnabled(null),
            "Unknown tokens must fail closed with all providers disabled.");

        var mixedKnownUnknown = UnifiedForecastRolloutPolicy.Parse("openai,deepseek,unknown");
        Require(mixedKnownUnknown.EnabledProviders.Count == 1
                && mixedKnownUnknown.IsEnabled("openai")
                && !mixedKnownUnknown.IsEnabled("claude")
                && !mixedKnownUnknown.IsEnabled("google")
                && !mixedKnownUnknown.IsEnabled("deepseek"),
            "Mixed known/unknown tokens must enable only recognized providers.");

        // Provider normalization helper direct assertions
        Require(UnifiedForecastWireProjector.NormalizePublicProvider("codex") == "openai"
                && UnifiedForecastWireProjector.NormalizePublicProvider("OpenAI") == "openai"
                && UnifiedForecastWireProjector.NormalizePublicProvider("anthropic") == "claude"
                && UnifiedForecastWireProjector.NormalizePublicProvider("Claude") == "claude"
                && UnifiedForecastWireProjector.NormalizePublicProvider("antigravity") == "google"
                && UnifiedForecastWireProjector.NormalizePublicProvider("gemini") == "google"
                && UnifiedForecastWireProjector.NormalizePublicProvider("deepseek") is null
                && UnifiedForecastWireProjector.NormalizePublicProvider("  ") is null,
            "NormalizePublicProvider alias mapping mismatch.");

        // Environment variable round-trip with guaranteed restoration
        string? priorEnv = Environment.GetEnvironmentVariable(UnifiedForecastRolloutPolicy.EnvironmentVariableName);
        try
        {
            Environment.SetEnvironmentVariable(UnifiedForecastRolloutPolicy.EnvironmentVariableName, null);
            Require(!UnifiedForecastRolloutPolicy.FromEnvironment().IsAnyEnabled,
                "Unset TOKENSCOPE_UNIFIED_FORECAST must default to all disabled.");

            Environment.SetEnvironmentVariable(UnifiedForecastRolloutPolicy.EnvironmentVariableName, "codex,anthropic");
            var envPolicy = UnifiedForecastRolloutPolicy.FromEnvironment();
            Require(envPolicy.IsEnabled("openai") && envPolicy.IsEnabled("claude") && !envPolicy.IsEnabled("google"),
                "FromEnvironment must read and normalize TOKENSCOPE_UNIFIED_FORECAST.");
        }
        finally
        {
            Environment.SetEnvironmentVariable(UnifiedForecastRolloutPolicy.EnvironmentVariableName, priorEnv);
        }
    }

    // -------------------------------------------------------------------------
    // Helpers & recursive JSON schema/privacy assertions
    // -------------------------------------------------------------------------
    private sealed class FakeProviderAdapter(string providerId, IReadOnlyList<UnifiedPoolInput> pools) : IQuotaProviderAdapter
    {
        public string ProviderId => providerId;

        public Task<IReadOnlyList<UnifiedPoolInput>> ReadPoolsAsync(
            DateTimeOffset asOf,
            bool live,
            CancellationToken cancellationToken = default)
        {
            _ = asOf;
            _ = live;
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(pools);
        }
    }

    private static UnifiedCall MakeExactUsdCall(DateTimeOffset at, string provider, string modelId, decimal targetUsd)
    {
        // Use a fixed unit probe to derive exact token count matching targetUsd cleanly across any official card.
        var unit = UnifiedRateCardRegistry.Default.UnitQuoteForMix(provider, modelId, at, 1.0, 0.0, 0.0, 0.0, 0.0);
        decimal ratePerM = unit.InputPerMillion > 0m ? unit.InputPerMillion : 2.50m;
        long freshTokens = Math.Max(1L, (long)Math.Round(targetUsd / ratePerM * 1_000_000m, MidpointRounding.AwayFromZero));
        return new UnifiedCall(at, provider, modelId, "standard", freshTokens, 0, 0, 0, 0);
    }

    private static UnifiedPoolInput BuildCalibratedPoolInput(
        string provider,
        string accountId,
        string planId,
        string poolKey,
        string poolLabel,
        int windowMinutes,
        string modelId,
        IReadOnlyList<string> highlightModels,
        double truePoolUsd,
        int stepCount,
        double stepPoints,
        DateTimeOffset endObservedAt,
        DateTimeOffset resetsAt,
        double meterStep)
    {
        var readings = new List<UnifiedReading>(stepCount + 1);
        var calls = new List<UnifiedCall>(stepCount);
        var t = endObservedAt.AddMinutes(-stepCount * 15);
        readings.Add(new UnifiedReading(t, 0.0, resetsAt, meterStep, "round", planId, accountId));
        decimal usdPerStep = (decimal)(truePoolUsd * stepPoints / 100.0);
        for (int s = 1; s <= stepCount; s++)
        {
            t = t.AddMinutes(15);
            calls.Add(MakeExactUsdCall(t.AddMinutes(-5), provider, modelId, usdPerStep));
            readings.Add(new UnifiedReading(t, Math.Round(s * stepPoints, 1), resetsAt, meterStep, "round", planId, accountId));
        }

        return new UnifiedPoolInput(provider, accountId, planId, poolKey, poolLabel, windowMinutes, readings, calls, highlightModels);
    }

    private static HashSet<decimal> CollectDistinctAmountValues(UnifiedPoolForecast pool, UnifiedModelForecast model)
    {
        var values = new HashSet<decimal>();
        static void AddPositive(HashSet<decimal> set, decimal v)
        {
            if (v > 0m) set.Add(v);
        }

        if (pool.PoolRoundUsd is { } pr)
        {
            AddPositive(values, pr.Value);
            AddPositive(values, pr.Low90);
            AddPositive(values, pr.High90);
        }
        AddPositive(values, model.RoundUsd.Value);
        AddPositive(values, model.RoundUsd.Low90);
        AddPositive(values, model.RoundUsd.High90);
        AddPositive(values, model.LeftUsd);
        if (model.RoundTokens > 0) values.Add(model.RoundTokens);
        if (model.LeftTokens > 0) values.Add(model.LeftTokens);
        return values;
    }

    private static void AssertForbiddenNumbersAbsent(string json, IEnumerable<decimal> forbiddenNumbers, string message)
    {
        using var doc = JsonDocument.Parse(json);
        var observedNumbers = new HashSet<decimal>();
        var observedStrings = new List<string>();
        CollectNumbersAndStrings(doc.RootElement, observedNumbers, observedStrings);
        foreach (var forbidden in forbiddenNumbers)
        {
            Require(!observedNumbers.Contains(forbidden),
                $"{message}: found forbidden numeric value '{forbidden.ToString(CultureInfo.InvariantCulture)}' in JSON: {json}");
            string formatted = forbidden.ToString("0.##", CultureInfo.InvariantCulture);
            for (int i = 0; i < observedStrings.Count; i++)
            {
                Require(!observedStrings[i].Contains(formatted, StringComparison.Ordinal),
                    $"{message}: found forbidden value '{formatted}' inside JSON string '{observedStrings[i]}'.");
            }
        }
    }

    private static void CollectNumbersAndStrings(JsonElement element, HashSet<decimal> numbers, List<string> strings)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Number:
                if (element.TryGetDecimal(out var dec))
                    numbers.Add(dec);
                break;
            case JsonValueKind.String:
                strings.Add(element.GetString() ?? string.Empty);
                break;
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                    CollectNumbersAndStrings(prop.Value, numbers, strings);
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    CollectNumbersAndStrings(item, numbers, strings);
                break;
        }
    }

    private static void AssertNoSentinelsInRawText(string rawJson, IReadOnlyList<string> sentinels, string context)
    {
        for (int i = 0; i < sentinels.Count; i++)
        {
            string sentinel = sentinels[i];
            Require(!rawJson.Contains(sentinel, StringComparison.OrdinalIgnoreCase),
                $"[{context}] Privacy sentinel leaked in raw JSON: '{sentinel}'.");
            string escapedBackslash = sentinel.Replace("\\", "\\\\", StringComparison.Ordinal);
            Require(!rawJson.Contains(escapedBackslash, StringComparison.OrdinalIgnoreCase),
                $"[{context}] Escaped privacy sentinel leaked in raw JSON: '{sentinel}'.");
        }
    }

    private static void AssertNoForbiddenKeysOrSentinelsRecursive(JsonElement element, IReadOnlyList<string> sentinels, string path)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                {
                    string childPath = $"{path}.{prop.Name}";
                    Require(!ForbiddenFieldNames.Contains(prop.Name),
                        $"Forbidden sensitive JSON key '{prop.Name}' found at {childPath}.");
                    for (int i = 0; i < sentinels.Count; i++)
                    {
                        Require(!prop.Name.Contains(sentinels[i], StringComparison.OrdinalIgnoreCase),
                            $"Privacy sentinel '{sentinels[i]}' leaked in JSON key at {childPath}.");
                    }
                    AssertNoForbiddenKeysOrSentinelsRecursive(prop.Value, sentinels, childPath);
                }
                break;
            case JsonValueKind.Array:
                int idx = 0;
                foreach (var item in element.EnumerateArray())
                {
                    AssertNoForbiddenKeysOrSentinelsRecursive(item, sentinels, $"{path}[{idx}]");
                    idx++;
                }
                break;
            case JsonValueKind.String:
                string text = element.GetString() ?? string.Empty;
                for (int i = 0; i < sentinels.Count; i++)
                {
                    Require(!text.Contains(sentinels[i], StringComparison.OrdinalIgnoreCase),
                        $"Privacy sentinel '{sentinels[i]}' leaked in decoded JSON string at {path}: '{text}'.");
                }
                break;
        }
    }

    private static void AssertWireResponseShape(
        JsonElement root,
        string expectedProvider,
        IReadOnlyList<string> sentinels,
        bool requireStrictUtcZ = true)
    {
        AssertNoForbiddenKeysOrSentinelsRecursive(root, sentinels, expectedProvider);
        AssertExactKeySet(root, ResponseAllowedKeys, $"response({expectedProvider})");

        Require(root.GetProperty("schemaVersion").GetInt32() == 4, "schemaVersion must be 4.");
        Require(root.GetProperty("methodVersion").GetString() == "unified-bayesian-v1", "methodVersion mismatch.");
        Require(root.GetProperty("provider").GetString() == expectedProvider, $"provider mismatch: expected {expectedProvider}.");

        string asOfText = root.GetProperty("asOf").GetString() ?? string.Empty;
        if (requireStrictUtcZ)
            Require(UtcIso8601Regex.IsMatch(asOfText), $"asOf must be UTC ISO-8601 ending in Z, got '{asOfText}'.");
        var asOf = DateTimeOffset.Parse(asOfText, CultureInfo.InvariantCulture);

        Require(!string.IsNullOrWhiteSpace(root.GetProperty("bootId").GetString()), "bootId must be non-empty.");
        long epoch = root.GetProperty("scopeEpoch").GetInt64();
        Require(epoch >= 0L && epoch <= UnifiedForecastWireContract.MaxSafeJsonInteger, "scopeEpoch out of safe integer bounds.");

        var pools = root.GetProperty("pools");
        Require(pools.ValueKind == JsonValueKind.Array, "pools must be an array.");

        var seenFigureIds = new HashSet<string>(StringComparer.Ordinal);
        int poolIndex = 0;
        foreach (var pool in pools.EnumerateArray())
        {
            string poolPath = $"{expectedProvider}.pools[{poolIndex}]";
            AssertExactKeySet(pool, PoolAllowedKeys, poolPath);

            string figureId = pool.GetProperty("figureId").GetString() ?? string.Empty;
            string slot = pool.GetProperty("slot").GetString() ?? string.Empty;
            Require(UnifiedForecastWireContract.IsValidSlotForProvider(slot, expectedProvider),
                $"{poolPath}: invalid slot '{slot}' for provider '{expectedProvider}'.");
            Require(UnifiedForecastWireContract.IsControlledFigureIdForSlot(figureId, slot),
                $"{poolPath}: uncontrolled figureId '{figureId}' for slot '{slot}'.");
            Require(seenFigureIds.Add(figureId), $"{poolPath}: duplicate figureId '{figureId}'.");

            Require(pool.GetProperty("windowMinutes").GetInt32() > 0, $"{poolPath}: windowMinutes must be > 0.");
            Require(pool.GetProperty("sharing").GetString() == "exclusive_scenarios", $"{poolPath}: sharing mismatch.");

            string poolTier = pool.GetProperty("poolConfidenceTier").GetString() ?? string.Empty;
            Require(UnifiedForecastWireContract.IsValidConfidenceTier(poolTier), $"{poolPath}: invalid poolConfidenceTier '{poolTier}'.");
            bool isT4 = poolTier == "T4";

            var obsProp = pool.GetProperty("observedAt");
            var remProp = pool.GetProperty("remainingPercent");
            bool hasObs = obsProp.ValueKind != JsonValueKind.Null;
            bool hasRem = remProp.ValueKind != JsonValueKind.Null;
            Require(hasObs == hasRem, $"{poolPath}: observedAt and remainingPercent must be paired.");

            if (hasObs)
            {
                string obsText = obsProp.GetString() ?? string.Empty;
                if (requireStrictUtcZ)
                    Require(UtcIso8601Regex.IsMatch(obsText), $"{poolPath}.observedAt must be UTC ISO-8601 Z, got '{obsText}'.");
                Require(DateTimeOffset.Parse(obsText, CultureInfo.InvariantCulture) <= asOf,
                    $"{poolPath}.observedAt cannot exceed asOf.");
            }
            else
            {
                Require(isT4, $"{poolPath}: non-T4 pool must have observedAt.");
            }

            if (hasRem)
            {
                double rem = remProp.GetDouble();
                Require(double.IsFinite(rem) && rem >= 0.0 && rem <= 100.0, $"{poolPath}.remainingPercent out of [0,100].");
            }

            var resetProp = pool.GetProperty("resetsAt");
            if (resetProp.ValueKind != JsonValueKind.Null && requireStrictUtcZ)
            {
                string resetText = resetProp.GetString() ?? string.Empty;
                Require(UtcIso8601Regex.IsMatch(resetText), $"{poolPath}.resetsAt must be UTC ISO-8601 Z, got '{resetText}'.");
            }

            var poolRoundProp = pool.GetProperty("poolRoundUsd");
            if (isT4)
            {
                Require(poolRoundProp.ValueKind == JsonValueKind.Null, $"{poolPath}: T4 poolRoundUsd must be null.");
            }
            else if (poolRoundProp.ValueKind != JsonValueKind.Null)
            {
                AssertIntervalShape(poolRoundProp, $"{poolPath}.poolRoundUsd");
            }

            var reasonProp = pool.GetProperty("unavailableReason");
            if (!isT4)
            {
                Require(reasonProp.ValueKind == JsonValueKind.Null, $"{poolPath}: non-T4 unavailableReason must be null.");
            }
            else if (reasonProp.ValueKind != JsonValueKind.Null)
            {
                string reason = reasonProp.GetString() ?? string.Empty;
                Require(UnifiedForecastWireContract.IsValidUnavailableReason(reason),
                    $"{poolPath}: invalid T4 unavailableReason '{reason}'.");
                if (reason == "no_verified_readings")
                    Require(!hasObs && !hasRem, $"{poolPath}: no_verified_readings must have null reading.");
            }

            var models = pool.GetProperty("models");
            Require(models.ValueKind == JsonValueKind.Array, $"{poolPath}.models must be an array.");
            if (isT4)
                Require(models.GetArrayLength() == 0, $"{poolPath}: T4 models must be empty.");

            var seenModelIds = new HashSet<string>(StringComparer.Ordinal);
            int modelIndex = 0;
            foreach (var model in models.EnumerateArray())
            {
                string modelPath = $"{poolPath}.models[{modelIndex}]";
                AssertExactKeySet(model, ModelAllowedKeys, modelPath);

                string modelId = model.GetProperty("modelId").GetString() ?? string.Empty;
                Require(UnifiedForecastWireProjector.IsWireSafeModelId(modelId), $"{modelPath}: unsafe modelId '{modelId}'.");
                Require(seenModelIds.Add(modelId), $"{modelPath}: duplicate modelId '{modelId}'.");

                string tier = model.GetProperty("confidenceTier").GetString() ?? string.Empty;
                Require(UnifiedForecastWireContract.IsValidConfidenceTier(tier), $"{modelPath}: invalid confidenceTier '{tier}'.");

                string priceTier = model.GetProperty("priceTier").GetString() ?? string.Empty;
                Require(UnifiedForecastWireContract.IsValidPriceTier(priceTier), $"{modelPath}: invalid priceTier '{priceTier}'.");

                double beta = model.GetProperty("multiplierBeta").GetDouble();
                Require(double.IsFinite(beta) && beta > 0.0, $"{modelPath}: multiplierBeta must be finite and > 0.");

                AssertIntervalShape(model.GetProperty("roundUsd"), $"{modelPath}.roundUsd");
                Require(model.GetProperty("leftUsd").GetDecimal() >= 0m, $"{modelPath}: leftUsd must be >= 0.");
                Require(model.GetProperty("usdPerMillion").GetDecimal() >= 0m, $"{modelPath}: usdPerMillion must be >= 0.");

                long roundTokens = model.GetProperty("roundTokens").GetInt64();
                long leftTokens = model.GetProperty("leftTokens").GetInt64();
                Require(roundTokens >= 0L && roundTokens <= UnifiedForecastWireContract.MaxSafeJsonInteger,
                    $"{modelPath}: roundTokens out of safe integer bounds.");
                Require(leftTokens >= 0L && leftTokens <= roundTokens,
                    $"{modelPath}: leftTokens must be in [0, roundTokens].");

                double relHalf = model.GetProperty("relativeHalfWidth90").GetDouble();
                Require(double.IsFinite(relHalf) && relHalf >= 0.0, $"{modelPath}: relativeHalfWidth90 must be finite >= 0.");

                string basisCode = model.GetProperty("basisCode").GetString() ?? string.Empty;
                Require(UnifiedForecastWireContract.IsValidBasisCode(basisCode), $"{modelPath}: invalid basisCode '{basisCode}'.");

                modelIndex++;
            }

            poolIndex++;
        }
    }

    private static void AssertIntervalShape(JsonElement interval, string path)
    {
        AssertExactKeySet(interval, IntervalAllowedKeys, path);
        decimal value = interval.GetProperty("value").GetDecimal();
        decimal low90 = interval.GetProperty("low90").GetDecimal();
        decimal high90 = interval.GetProperty("high90").GetDecimal();
        Require(low90 >= 0m && low90 <= value && value <= high90,
            $"{path}: invalid interval bounds low90={low90}, value={value}, high90={high90}.");
    }

    private static void AssertExactKeySet(JsonElement obj, HashSet<string> expectedKeys, string path)
    {
        Require(obj.ValueKind == JsonValueKind.Object, $"{path}: expected JSON object.");
        var actualKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prop in obj.EnumerateObject())
            actualKeys.Add(prop.Name);
        Require(actualKeys.SetEquals(expectedKeys),
            $"{path}: JSON keys mismatch. Expected [{string.Join(", ", expectedKeys)}], got [{string.Join(", ", actualKeys)}].");
    }

    private static void Require([DoesNotReturnIf(false)] bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static void RequireThrows<TException>(Action action, string message)
        where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }
        throw new InvalidOperationException(message);
    }
}
