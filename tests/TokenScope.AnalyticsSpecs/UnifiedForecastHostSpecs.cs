using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Accounting;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Collectors;
using TokenScope.Core.Configuration;
using TokenScope.Core.Domain;
using TokenScope.Core.Forecast;
using TokenScope.Core.Forecast.Adapters;
using TokenScope.Core.Hosting;
using TokenScope.Core.Ingestion;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;
using TokenScope.Core.T3Code;

/// <summary>
/// End-to-end loopback HTTP host integration specs for r47 PR-3 Step 2:
/// <c>GET /api/v1/quota/unified-forecast?provider=openai|claude|google[&amp;slot=...]</c>.
/// Verifies loopback auth (401), strict query validation (400 invalid_query without echo),
/// default fail-closed rollout (404 forecast_disabled with zero extra queries and zero impact
/// on r45/r46 routes), per-provider rollout and alias routing, end-to-end sanitized v4 JSON
/// for OpenAI/Claude/Google with full privacy sentinel sweeps, real 0% / T4 semantics,
/// background fits, current ownership, and isolated failure recovery.
/// </summary>
public static partial class UnifiedForecastHostSpecs
{
    private const string EndpointPath = "api/v1/quota/unified-forecast";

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

    public static async Task DisabledAndPersistenceAsync()
    {
        await using var world = await HostWorld.CreateEmptyAsync();
        var file = Path.Combine(world.Repository.DatabaseDirectory, "unified-forecast-v4-openai.json");
        world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.Disabled;
        var actual = await world.Client.GetByteArrayAsync("api/v1/overview/hero-estimates");
        using var legacy = JsonDocument.Parse(actual);
        string stamp = legacy.RootElement.GetProperty("asOf").GetRawText();
        var expected = """{"asOf":""" + stamp + ""","openai":{"windowLabel":"主窗","remainingPercent":null,"observedAt":null,"resetsAt":null,"basis":"unavailable","apiRefLeftUsd":null,"apiRefRoundUsd":null,"models":[]},"anthropic":{"accounts":[]},"google":{"windows":[]}}""";
        Require(actual.SequenceEqual(Encoding.UTF8.GetBytes(expected)) && !File.Exists(file),
            $"Disabled empty hero bytes changed: {Encoding.UTF8.GetString(actual)}");
        using var error = await world.Client.GetAsync(EndpointPath + "?provider=openai");
        Require(error.StatusCode == HttpStatusCode.NotFound
            && await error.Content.ReadAsStringAsync() == """{"error":"forecast_disabled"}""", "Disabled wire changed.");

        var first = CodexRateLimitObservationExtractor.AccountScopeHash("SENTINEL_FIRST");
        var second = CodexRateLimitObservationExtractor.AccountScopeHash("SENTINEL_SECOND");
        var now = world.Now;
        var reset = now.AddDays(5);
        world.Host.UnifiedForecastClock = () => now;
        await world.SeedOpenAiCalibratedSeriesAsync(first, "first", "pro", reset,
            CodexRateLimitObservationSources.CodexAppServer, 1, true, endOffsetMinutes: -4);
        world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.Parse("openai");
        int fits = 0;
        world.Host.UnifiedForecastBeforeEvaluateHook = (_, _) => { ++fits; return Task.CompletedTask; };
        await world.RefreshAsync("openai");
        var initial = await File.ReadAllTextAsync(file);
        Require(!initial.Contains(first) && initial.Length < 32_768, "Unexpected account or ledger data in cache.");
        world.Host._snapshotRevisions.Advance(SnapshotSource.Codex);
        await world.Host.RefreshUnifiedForecastAsync("openai", viewed: false, default);
        Require(fits == 1, "Usage alone should not trigger an idle evaluation.");
        now = now.AddMinutes(6);
        await world.RefreshAsync("openai");
        Require(fits == 2 && await File.ReadAllTextAsync(file) == initial, "A time change alone rewrote the calibration.");
        // Use the two independently calibrated streams from 7E and switch the
        // official window only after both streams have complete evidence.
        await world.SeedOpenAiCalibratedSeriesAsync(second, "second", "pro", reset,
            CodexRateLimitObservationSources.CodexJsonl, 5, false, endOffsetMinutes: -4);
        await world.InsertVerifiedOpenAiOfficialWindowAsync(second, "pro", "primary", 10080, 25, reset, world.Now.AddMinutes(-3));
        await world.Host.RefreshUnifiedForecastAsync("openai", viewed: false, default);
        var next = await File.ReadAllTextAsync(file);
        using var changed = JsonDocument.Parse(await world.Client.GetStringAsync(EndpointPath + "?provider=openai"));
        var pool = FindPool(changed.RootElement.GetProperty("pools"), "openai.7d");
        Require(fits == 3 && pool.GetProperty("models").GetArrayLength() > 0,
            $"Second account needs a calibrated reading, fits={fits}, pool={pool.GetRawText()}");
        Require(next != initial && !next.Contains(second), "Changed idle reading did not update the saved calibration.");
        await world.InsertVerifiedOpenAiOfficialWindowAsync(first, "pro", "primary", 10080, 25, reset, world.Now.AddMinutes(-2));
        now = now.AddMinutes(1);
        await world.RefreshAsync("openai");
        using var back = JsonDocument.Parse(await world.Client.GetStringAsync(EndpointPath + "?provider=openai"));
        Require(fits == 4 && FindPool(back.RootElement.GetProperty("pools"), "openai.7d").GetProperty("models").GetArrayLength() > 0,
            $"Expected a second material update before five minutes, fits={fits}, response={back.RootElement.GetRawText()}");
        Require(await File.ReadAllTextAsync(file) == next, "Changed calibration wrote twice within five minutes.");
        now = now.AddMinutes(4);
        await world.Host.RefreshUnifiedForecastAsync("openai", viewed: false, default);
        Require(await File.ReadAllTextAsync(file) != next, "Changed calibration not flushed after five minutes.");
    }

    public static async Task WorkerPacingAsync()
    {
        await using var world = await HostWorld.CreatePopulatedAsync();
        var second = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watch = new Stopwatch();
        world.Host.UnifiedForecastBeforeEvaluateHook = (_, _) =>
        {
            if (watch.IsRunning) second.TrySetResult(watch.Elapsed);
            return Task.CompletedTask;
        };
        world.Host.UnifiedForecastAfterEvaluateHook = async (_, token) =>
        {
            if (watch.IsRunning) return;
            await Task.Delay(1000, token);
            watch.Start();
            first.TrySetResult();
        };
        world.Host.UnifiedForecastManualRefresh = false;
        world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.Parse("openai");
        await first.Task.WaitAsync(TimeSpan.FromSeconds(10)); // No request to initiate the first fit.
        await world.Client.GetStringAsync(EndpointPath + "?provider=openai");
        var interval = await second.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Require(interval >= TimeSpan.FromSeconds(15), $"Worker restarted after {interval}.");
        Console.WriteLine($"OpenAI completion to next evaluation: {interval.TotalSeconds:F2}s");
    }

    public static async Task ContinuousUsageAsync()
    {
        await using var world = await HostWorld.CreatePopulatedAsync();
        world.Host.UnifiedForecastManualRefresh = false;
        world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
        const string hero = "api/v1/overview/hero-estimates";
        static bool Ready(JsonElement root) => root.GetProperty("forecasts") is var rows
            && rows.GetArrayLength() == 3 && rows.EnumerateArray().All(row =>
                row.GetProperty("pools").EnumerateArray().Any(pool => pool.GetProperty("models").GetArrayLength() > 0));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            using var initial = JsonDocument.Parse(await world.Client.GetStringAsync(hero, timeout.Token));
            if (Ready(initial.RootElement)) break;
            await Task.Delay(50, timeout.Token);
        }

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Host.UnifiedForecastAfterEvaluateHook = (_, token) =>
        {
            entered.TrySetResult();
            return release.Task.WaitAsync(token);
        };
        var pending = world.RefreshAsync("openai");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            const string session = "oa-calibrated-session";
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
            double longest = 0;
            for (int n = 6; n < 16; n++)
            {
                await timer.WaitForNextTickAsync(timeout.Token);
                var at = DateTimeOffset.UtcNow;
                var delta = new TokenUsage(100, 0, 0, 10, 0, 110);
                var total = new TokenUsage(28500000 + n * 100, 25000000, 1000000, 1500000 + n * 10, 500000, 30000000 + n * 110);
                await world.Repository.InsertTokenSampleAsync(new TokenSample(
                    $"serve-{n}", "codex", session, at, total, delta, false, ProvenanceGrade.LocalExact)
                {
                    LogicalEventKey = EventKeyFactory.CreateLogicalToken("codex", session, n),
                    TokenOrdinal = n,
                    SemanticFingerprint = EventKeyFactory.CreateTokenSemanticFingerprint(at, total, delta, null)
                });
                world.Host._snapshotRevisions.Advance(SnapshotSource.Codex | SnapshotSource.Claude);
                var started = Stopwatch.GetTimestamp();
                var json = await world.Client.GetStringAsync(hero, timeout.Token);
                var ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                longest = Math.Max(longest, ms);
                using var response = JsonDocument.Parse(json);
                Require(ms < 100 && Ready(response.RootElement),
                    $"Usage every 200ms: hero {ms:F1}ms, forecasts={response.RootElement.GetProperty("forecasts").GetArrayLength()}, expected <100ms with three calibrated columns.");
            }
            Console.WriteLine($"10 hero requests under 200ms usage updates, max {longest:F1}ms");
        }
        finally { release.TrySetResult(); }
        await pending;
    }

    public static async Task RestartAndSwitchAsync()
    {
        await using var world = await HostWorld.CreateEmptyAsync();
        var account = CodexRateLimitObservationExtractor.AccountScopeHash("SENTINEL_RESTART");
        var reset = world.Now.AddDays(5);
        await world.SeedOpenAiCalibratedSeriesAsync(account, "restart", "pro", reset,
            CodexRateLimitObservationSources.CodexAppServer, 1, insertQuotaSample: true);
        world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.Parse("openai");
        const string route = EndpointPath + "?provider=openai";
        await world.RefreshAsync("openai");
        using var warm = JsonDocument.Parse(await world.Client.GetStringAsync(route));
        var first = FindPool(warm.RootElement.GetProperty("pools"), "openai.7d");
        Require(first.GetProperty("models").GetArrayLength() != 0, "No initial fit for restart.");
        await world.Host.StopAsync();
        await using var restarted = world.NewHost();
        restarted.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.Parse("openai");
        restarted.UnifiedForecastBeforeEvaluateHook = (_, _) => throw new IOException("SENTINEL_FAILURE");
        await restarted.StartAsync();
        using var client = new HttpClient { BaseAddress = restarted.BaseUri };
        client.DefaultRequestHeaders.Add("X-TokenScope-Token", restarted.GetDashboardUri().Fragment["#token=".Length..]);
        using var cold = JsonDocument.Parse(await client.GetStringAsync(route));
        var saved = FindPool(cold.RootElement.GetProperty("pools"), "openai.7d");
        Require(saved.GetProperty("models").GetRawText() == first.GetProperty("models").GetRawText()
            && saved.GetProperty("calculatedAt").GetDateTimeOffset() == first.GetProperty("calculatedAt").GetDateTimeOffset(),
            "The first response must use the saved calibration and its original time, even when a fit fails.");
        var other = CodexRateLimitObservationExtractor.AccountScopeHash("SENTINEL_RESTART_NEW");
        await world.InsertVerifiedOpenAiOfficialWindowAsync(other, "pro", "primary", 10080, 25, reset, world.Now.AddMinutes(-1));
        using var next = JsonDocument.Parse(await client.GetStringAsync(route));
        Require(FindPool(next.RootElement.GetProperty("pools"), "openai.7d").GetProperty("models").GetArrayLength() == 0,
            "An identical reading from another account must never use the previous calibration.");
    }

    public static async Task LiveBalanceAsync()
    {
        await using var world = await HostWorld.CreateEmptyAsync();
        var account = CodexRateLimitObservationExtractor.AccountScopeHash("SENTINEL_BALANCE");
        var reset = world.Now.AddSeconds(60);
        await world.SeedOpenAiCalibratedSeriesAsync(account, "balance", "pro", reset,
            CodexRateLimitObservationSources.CodexAppServer, 1, insertQuotaSample: true, endOffsetMinutes: -4);
        world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.Parse("openai");
        const string route = EndpointPath + "?provider=openai";
        await world.RefreshAsync("openai");
        using var warm = JsonDocument.Parse(await world.Client.GetStringAsync(route));
        var first = FindPool(warm.RootElement.GetProperty("pools"), "openai.7d");
        var before = first.GetProperty("models")[0];
        world.Host.UnifiedForecastBeforeEvaluateHook = (_, _) => throw new IOException("SENTINEL_FAILURE");
        foreach (int used in new[] { 55, 100, 5 })
        {
            // Of two polls in one minute only the first is kept, so they are further apart than that.
            var at = used == 5 ? reset.AddSeconds(1) : world.Now.AddSeconds(used == 55 ? -75 : -10);
            if (used == 5) world.Host.UnifiedForecastClock = () => at.AddSeconds(1);
            await world.InsertVerifiedOpenAiOfficialWindowAsync(account, "pro", "primary", 10080, used,
                used == 5 ? reset.AddDays(7) : reset, at);
            using var current = JsonDocument.Parse(await world.Client.GetStringAsync(route));
            var p = FindPool(current.RootElement.GetProperty("pools"), "openai.7d");
            var model = p.GetProperty("models")[0];
            Require(p.GetProperty("remainingPercent").GetDouble() == 100 - used
                && p.GetProperty("observedAt").GetDateTimeOffset() == at
                && p.GetProperty("calculatedAt").GetDateTimeOffset() == first.GetProperty("calculatedAt").GetDateTimeOffset()
                && model.GetProperty("roundTokens").GetInt64() == before.GetProperty("roundTokens").GetInt64()
                && model.GetProperty("leftTokens").GetInt64() == (long)Math.Round(before.GetProperty("roundTokens").GetInt64() * (100 - used) / 100d, MidpointRounding.AwayFromZero)
                && model.GetProperty("leftUsd").GetDecimal() == Math.Round(before.GetProperty("roundUsd").GetProperty("value").GetDecimal() * (100 - used) / 100m, 2),
                $"Expected live {100 - used}% and rescaled balance using the previous calibration.");
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    // -------------------------------------------------------------------------
    // Scenarios 1-4: 401 Auth, 400 Query Validation, Default Fail-Closed Rollout,
    // Per-Provider & Alias Rollout, and 3-Provider End-to-End Redacted v4 JSON
    // -------------------------------------------------------------------------
    public static async Task AuthStrictQueryDefaultRolloutAndThreeProvidersEndToEndAsync()
    {
        await using var world = await HostWorld.CreatePopulatedAsync();

        // 1. Unauthorized requests must fail with 401 and no-store, private headers.
        using (var unauthClient = new HttpClient { BaseAddress = world.Host.BaseUri! })
        {
            using var missingToken = await unauthClient.GetAsync(EndpointPath + "?provider=openai");
            Require(missingToken.StatusCode == HttpStatusCode.Unauthorized,
                $"Expected 401 without token, got {(int)missingToken.StatusCode}.");
            AssertNoStorePrivate(missingToken);

            unauthClient.DefaultRequestHeaders.Add("X-TokenScope-Token", "invalid-token-sentinel");
            using var badToken = await unauthClient.GetAsync(EndpointPath + "?provider=openai");
            Require(badToken.StatusCode == HttpStatusCode.Unauthorized,
                $"Expected 401 with wrong token, got {(int)badToken.StatusCode}.");
            AssertNoStorePrivate(badToken);
        }

        // 2. Strict query parameter validation (400 invalid_query, zero echo) under both disabled and enabled rollout.
        string[] malformedQueries =
        [
            "",
            "?provider=",
            "?provider=SENTINEL_BAD_PROVIDER_XYZ",
            "?provider=openai&provider=claude",
            "?provider=openai&provider=openai",
            "?provider=%20openai%20",
            "?provider=openai&evil=SENTINEL_EXTRA_QUERY_LEAK",
            "?provider=claude&account=SENTINEL_ACCOUNT_QUERY_LEAK",
            "?provider=openai&slot=",
            "?provider=openai&slot=current&slot=current",
            "?provider=openai&slot=personal",
            "?provider=claude&slot=current",
            "?provider=google&slot=google-0",
            "?provider=google&slot=google-1",
            "?provider=google&slot=google-02",
            "?provider=openai&slot=" + Uri.EscapeDataString("<script>SENTINEL_XSS_PAYLOAD</script>"),
            "?provider=claude&slot=" + Uri.EscapeDataString("../SENTINEL_PATH_TRAVERSAL")
        ];

        foreach (var policy in new UnifiedForecastRolloutPolicy?[] { null, UnifiedForecastRolloutPolicy.AllEnabled })
        {
            world.Host.UnifiedForecastRolloutOverride = policy;
            foreach (var query in malformedQueries)
            {
                using var response = await world.Client.GetAsync(EndpointPath + query);
                string body = await response.Content.ReadAsStringAsync();
                Require(response.StatusCode == HttpStatusCode.BadRequest,
                    $"Query '{query}' must return 400, got {(int)response.StatusCode}: {body}");
                AssertNoStorePrivate(response);
                AssertWireError(body, UnifiedForecastWireContract.ErrorInvalidQuery);
                Require(!body.Contains("SENTINEL_", StringComparison.OrdinalIgnoreCase),
                    $"Query '{query}' echoed sentinel text in error body: {body}");
            }
        }

        // 3. Default fail-closed rollout (TOKENSCOPE_UNIFIED_FORECAST unset):
        //    all 3 providers & aliases return 404 forecast_disabled with ZERO evaluations
        //    and zero impact on /api/v1/overview/bootstrap and existing quota routes.
        var previousEnv = Environment.GetEnvironmentVariable(UnifiedForecastRolloutPolicy.EnvironmentVariableName);
        int unexpectedEvaluations = 0;
        world.Host.UnifiedForecastRolloutOverride = null;
        world.Host.UnifiedForecastBeforeEvaluateHook = (_, _) =>
        {
            Interlocked.Increment(ref unexpectedEvaluations);
            return Task.CompletedTask;
        };

        try
        {
            Environment.SetEnvironmentVariable(UnifiedForecastRolloutPolicy.EnvironmentVariableName, null);
            foreach (var provider in new[] { "openai", "codex", "claude", "anthropic", "google", "antigravity", "gemini" })
            {
                using var disabled = await world.Client.GetAsync($"{EndpointPath}?provider={provider}");
                string body = await disabled.Content.ReadAsStringAsync();
                Require(disabled.StatusCode == HttpStatusCode.NotFound,
                    $"Unconfigured rollout for '{provider}' must fail closed with 404, got {(int)disabled.StatusCode}: {body}");
                AssertNoStorePrivate(disabled);
                AssertWireError(body, UnifiedForecastWireContract.ErrorForecastDisabled);
            }

            Require(Volatile.Read(ref unexpectedEvaluations) == 0,
                $"Disabled rollout must execute zero evaluations/queries, observed {unexpectedEvaluations}.");

            // Existing r45/r46 endpoints stay completely unaffected while rollout is disabled.
            await AssertLegacyEndpointsHealthyAsync(world.Client);
            using (var disabledHero = JsonDocument.Parse(await world.Client.GetStringAsync("api/v1/overview/hero-estimates")))
            {
                Require(!disabledHero.RootElement.TryGetProperty("forecasts", out _)
                        && !disabledHero.RootElement.TryGetProperty("forecastProviders", out _)
                        && unexpectedEvaluations == 0, "Disabled hero must preserve the legacy contract without starting a fit.");
            }

            // 4. Per-provider rollout via both TOKENSCOPE_UNIFIED_FORECAST env var (canonical + aliases)
            //    and UnifiedForecastRolloutOverride.
            world.Host.UnifiedForecastBeforeEvaluateHook = null;

            (string RawPolicy, string EnabledCanonical, string[] AcceptedAliases, string[] DisabledProviders)[] rolloutCases =
            [
                ("openai", "openai", ["openai", "codex"], ["claude", "google"]),
                ("codex", "openai", ["openai", "codex"], ["claude", "google"]),
                ("claude", "claude", ["claude", "anthropic"], ["openai", "google"]),
                ("anthropic", "claude", ["claude", "anthropic"], ["openai", "google"]),
                ("google", "google", ["google", "antigravity", "gemini"], ["openai", "claude"]),
                ("antigravity", "google", ["google", "antigravity"], ["openai", "claude"])
            ];

            for (int i = 0; i < rolloutCases.Length; i++)
            {
                var tc = rolloutCases[i];
                bool useEnvVar = (i % 2) == 1; // Exercise real env var on all alias cases and override on canonical cases.
                if (useEnvVar)
                {
                    world.Host.UnifiedForecastRolloutOverride = null;
                    Environment.SetEnvironmentVariable(UnifiedForecastRolloutPolicy.EnvironmentVariableName, tc.RawPolicy);
                }
                else
                {
                    Environment.SetEnvironmentVariable(UnifiedForecastRolloutPolicy.EnvironmentVariableName, null);
                    world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.Parse(tc.RawPolicy);
                }

                foreach (var alias in tc.AcceptedAliases)
                {
                    using var ok = await world.Client.GetAsync($"{EndpointPath}?provider={alias}");
                    string json = await ok.Content.ReadAsStringAsync();
                    Require(ok.StatusCode == HttpStatusCode.OK,
                        $"Rollout '{tc.RawPolicy}' must admit '{alias}', got {(int)ok.StatusCode}: {json}");
                    AssertNoStorePrivate(ok);
                    using var doc = JsonDocument.Parse(json);
                    AssertWireResponseContract(doc.RootElement, json, tc.EnabledCanonical, world.Sentinels);
                }

                foreach (var blocked in tc.DisabledProviders)
                {
                    using var denied = await world.Client.GetAsync($"{EndpointPath}?provider={blocked}");
                    string body = await denied.Content.ReadAsStringAsync();
                    Require(denied.StatusCode == HttpStatusCode.NotFound,
                        $"Rollout '{tc.RawPolicy}' must still block '{blocked}' with 404, got {(int)denied.StatusCode}: {body}");
                    AssertWireError(body, UnifiedForecastWireContract.ErrorForecastDisabled);
                }
            }

            // Unknown tokens in TOKENSCOPE_UNIFIED_FORECAST fail closed.
            world.Host.UnifiedForecastRolloutOverride = null;
            Environment.SetEnvironmentVariable(UnifiedForecastRolloutPolicy.EnvironmentVariableName, "unknown_vendor,bogus");
            foreach (var provider in new[] { "openai", "claude", "google" })
            {
                using var denied = await world.Client.GetAsync($"{EndpointPath}?provider={provider}");
                Require(denied.StatusCode == HttpStatusCode.NotFound,
                    $"Unknown env rollout token must fail closed for '{provider}'.");
                AssertWireError(await denied.Content.ReadAsStringAsync(), UnifiedForecastWireContract.ErrorForecastDisabled);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(UnifiedForecastRolloutPolicy.EnvironmentVariableName, previousEnv);
            world.Host.UnifiedForecastBeforeEvaluateHook = null;
        }

        // 5. Full end-to-end 3-provider v4 payload verification with slot filtering and privacy sentinel sweeps.
        world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;

        // 5a. OpenAI: calibrated 7d + 5h pools on slot=current, foreign historical account isolated.
        {
            await world.RefreshAsync("openai");
            var (oaDoc, oaJson) = await GetOkWireAsync(world.Client, "?provider=openai", "openai", world.Sentinels);
            using (oaDoc)
            {
                var pools = oaDoc.RootElement.GetProperty("pools");
                Require(pools.GetArrayLength() == 2,
                    $"Expected 2 OpenAI pools (5h and 7d), got {pools.GetArrayLength()}: {oaJson}");
                var pool5h = FindPool(pools, "openai.5h");
                var pool7d = FindPool(pools, "openai.7d");
                Require(pool5h.GetProperty("slot").GetString() == "current"
                        && pool5h.GetProperty("windowMinutes").GetInt32() == 300
                        && Math.Abs(pool5h.GetProperty("remainingPercent").GetDouble() - 50.0) <= 1e-6,
                    $"Unexpected OpenAI 5h pool: {pool5h.GetRawText()}");
                Require(pool7d.GetProperty("slot").GetString() == "current"
                        && pool7d.GetProperty("windowMinutes").GetInt32() == 10080
                        && Math.Abs(pool7d.GetProperty("remainingPercent").GetDouble() - 75.0) <= 1e-6
                        && pool7d.GetProperty("poolConfidenceTier").GetString() is "T1" or "T2" or "T3"
                        && pool7d.GetProperty("poolRoundUsd").ValueKind == JsonValueKind.Object,
                    $"Expected calibrated OpenAI 7d pool, got: {pool7d.GetRawText()}");

                var models7d = pool7d.GetProperty("models");
                Require(models7d.GetArrayLength() >= 2,
                    $"Expected Astra and Sol models on calibrated OpenAI 7d pool: {pool7d.GetRawText()}");
                Require(HasModel(models7d, CodexRateLedger.Astra63) && HasModel(models7d, "gpt-6.2-sol"),
                    $"Expected gpt-6.3-astra and gpt-6.2-sol in OpenAI 7d models: {models7d.GetRawText()}");
            }

            var (oaSlotDoc, _) = await GetOkWireAsync(world.Client, "?provider=codex&slot=current", "openai", world.Sentinels);
            using (oaSlotDoc)
            {
                Require(oaSlotDoc.RootElement.GetProperty("pools").GetArrayLength() == 2,
                    "Explicit slot=current must return OpenAI current pools.");
            }
        }

        // 5b. Claude: personal (calibrated + controlled scoped-fable, uncontrolled sentinel scope excluded)
        //     and school (verified T4) isolated by slot.
        {
            await world.RefreshAsync("claude");
            var (clDoc, clJson) = await GetOkWireAsync(world.Client, "?provider=claude", "claude", world.Sentinels);
            using (clDoc)
            {
                var pools = clDoc.RootElement.GetProperty("pools");
                var figureIds = EnumerateFigureIds(pools);
                Require(figureIds.Contains("claude.personal.5h")
                        && figureIds.Contains("claude.personal.7d")
                        && figureIds.Contains("claude.school.5h")
                        && figureIds.Contains("claude.school.7d"),
                    $"Expected personal and school Claude pools, got [{string.Join(", ", figureIds)}]: {clJson}");
                Require(figureIds.Contains("claude.personal.7d.scoped-fable"),
                    $"Expected controlled Fable scoped pool in Claude response, got [{string.Join(", ", figureIds)}].");

                var personal5h = FindPool(pools, "claude.personal.5h");
                Require(personal5h.GetProperty("slot").GetString() == "personal"
                        && personal5h.GetProperty("poolConfidenceTier").GetString() is "T1" or "T2" or "T3"
                        && personal5h.GetProperty("poolRoundUsd").ValueKind == JsonValueKind.Object
                        && HasModel(personal5h.GetProperty("models"), ClaudeModelPricing.CurrentOpus)
                        && HasModel(personal5h.GetProperty("models"), "claude-fable-5-2"),
                    $"Expected calibrated Claude personal 5h pool with Opus and Fable highlights: {personal5h.GetRawText()}");

                var personalFable = FindPool(pools, "claude.personal.7d.scoped-fable");
                var fableModels = personalFable.GetProperty("models");
                Require(personalFable.GetProperty("slot").GetString() == "personal"
                        && personalFable.GetProperty("poolConfidenceTier").GetString() is "T1" or "T2" or "T3"
                        && personalFable.GetProperty("poolRoundUsd").ValueKind == JsonValueKind.Object
                        && fableModels.GetArrayLength() == 1
                        && HasModel(fableModels, "claude-fable-5-2")
                        && !HasModel(fableModels, ClaudeModelPricing.CurrentOpus),
                    $"Expected calibrated Fable scoped pool with exclusive claude-fable-5-2 membership: {personalFable.GetRawText()}");

                var school7d = FindPool(pools, "claude.school.7d");
                Require(school7d.GetProperty("slot").GetString() == "school"
                        && Math.Abs(school7d.GetProperty("remainingPercent").GetDouble() - 65.0) <= 1e-6
                        && school7d.GetProperty("poolConfidenceTier").GetString() == "T4"
                        && school7d.GetProperty("poolRoundUsd").ValueKind == JsonValueKind.Null
                        && school7d.GetProperty("models").GetArrayLength() == 0
                        && school7d.GetProperty("unavailableReason").GetString() == UnifiedForecastWireContract.ReasonInsufficientInitialEvidence,
                    $"Unexpected Claude school 7d pool: {school7d.GetRawText()}");
            }

            var (personalOnlyDoc, _) = await GetOkWireAsync(world.Client, "?provider=anthropic&slot=personal", "claude", world.Sentinels);
            using (personalOnlyDoc)
            {
                var pools = personalOnlyDoc.RootElement.GetProperty("pools");
                Require(pools.GetArrayLength() >= 2, "slot=personal must return personal Claude pools.");
                foreach (var p in pools.EnumerateArray())
                    Require(p.GetProperty("slot").GetString() == "personal", "slot=personal leaked non-personal pool.");
            }

            var (schoolOnlyDoc, _) = await GetOkWireAsync(world.Client, "?provider=claude&slot=school", "claude", world.Sentinels);
            using (schoolOnlyDoc)
            {
                var pools = schoolOnlyDoc.RootElement.GetProperty("pools");
                Require(pools.GetArrayLength() >= 2, "slot=school must return school Claude pools.");
                foreach (var p in pools.EnumerateArray())
                    Require(p.GetProperty("slot").GetString() == "school", "slot=school leaked non-school pool.");
            }
        }

        // 5c. Google: multi-instance slot=google (calibrated 7d+5h) and slot=google-2 (true 0% T4),
        //     slot filter isolation, and zero privacy leaks.
        {
            await world.RefreshAsync("google");
            var (ggDoc, ggJson) = await GetOkWireAsync(world.Client, "?provider=google", "google", world.Sentinels);
            using (ggDoc)
            {
                var pools = ggDoc.RootElement.GetProperty("pools");
                var figureIds = EnumerateFigureIds(pools);
                Require(figureIds.Contains("google.gemini.5h")
                        && figureIds.Contains("google.gemini.7d")
                        && figureIds.Contains("google-2.gemini.7d"),
                    $"Expected google 5h/7d and google-2 7d pools, got [{string.Join(", ", figureIds)}]: {ggJson}");

                var gg7d = FindPool(pools, "google.gemini.7d");
                Require(gg7d.GetProperty("slot").GetString() == "google"
                        && gg7d.GetProperty("windowMinutes").GetInt32() == 10080
                        && Math.Abs(gg7d.GetProperty("remainingPercent").GetDouble() - 80.0) <= 1e-6
                        && gg7d.GetProperty("poolConfidenceTier").GetString() is "T1" or "T2" or "T3"
                        && gg7d.GetProperty("poolRoundUsd").ValueKind == JsonValueKind.Object
                        && HasModel(gg7d.GetProperty("models"), "gemini-4-neon"),
                    $"Expected calibrated Google primary 7d pool with gemini-4-neon: {gg7d.GetRawText()}");

                var gg2Weekly = FindPool(pools, "google-2.gemini.7d");
                Require(gg2Weekly.GetProperty("slot").GetString() == "google-2"
                        && gg2Weekly.GetProperty("poolConfidenceTier").GetString() == "T4"
                        && gg2Weekly.GetProperty("observedAt").ValueKind == JsonValueKind.String
                        && Math.Abs(gg2Weekly.GetProperty("remainingPercent").GetDouble() - 0.0) <= 1e-6
                        && gg2Weekly.GetProperty("poolRoundUsd").ValueKind == JsonValueKind.Null
                        && gg2Weekly.GetProperty("models").GetArrayLength() == 0
                        && gg2Weekly.GetProperty("unavailableReason").GetString() == UnifiedForecastWireContract.ReasonInsufficientInitialEvidence,
                    $"Google second instance must preserve real 0% remaining T4 semantics: {gg2Weekly.GetRawText()}");
            }

            var (gg2OnlyDoc, _) = await GetOkWireAsync(world.Client, "?provider=antigravity&slot=google-2", "google", world.Sentinels);
            using (gg2OnlyDoc)
            {
                var pools = gg2OnlyDoc.RootElement.GetProperty("pools");
                Require(pools.GetArrayLength() == 1
                        && pools[0].GetProperty("figureId").GetString() == "google-2.gemini.7d",
                    "slot=google-2 must return only google-2 pool.");
            }
        }

        // Use the production URL that the overview already asks for, with the same
        // calibration as the detail route and without exposing internal account keys.
        using (var hero = JsonDocument.Parse(await world.Client.GetStringAsync("api/v1/overview/hero-estimates")))
        {
            var root = hero.RootElement;
            var enabled = root.GetProperty("forecastProviders").EnumerateArray().Select(p => p.GetString()).ToArray();
            var forecasts = root.GetProperty("forecasts").EnumerateArray().ToArray();
            Require(enabled.SequenceEqual(new[] { "openai", "claude", "google" }) && forecasts.Length == 3,
                "A warmed overview must contain all three enabled forecasts.");
            for (var i = 0; i < forecasts.Length; ++i)
            {
                AssertWireResponseContract(forecasts[i], forecasts[i].GetRawText(), enabled[i]!, world.Sentinels);
                Require(forecasts[i].GetProperty("scopeEpoch").GetInt64() == world.Host._snapshotRevisions.Capture().ScopeEpoch,
                    "An overview must not mix forecasts from different scopes.");
            }
            Require(root.GetProperty("openai").GetProperty("remainingPercent").GetDouble() == 50,
                "OpenAI compatibility card must follow the active short window.");
            var google = FindPool(forecasts[2].GetProperty("pools"), "google-2.gemini.7d");
            Require(google.GetProperty("remainingPercent").GetDouble() == 0
                    && google.GetProperty("models").GetArrayLength() == 0,
                "The second Google instance's official zero must survive in the overview.");
        }

        // Verify RuntimeOperationMetrics recorded unified forecast traffic cleanly.
        using (var metricsResp = await world.Client.GetAsync("api/v1/runtime/metrics"))
        {
            Require(metricsResp.StatusCode == HttpStatusCode.OK, "Runtime metrics endpoint failed.");
            using var metricsDoc = JsonDocument.Parse(await metricsResp.Content.ReadAsStringAsync());
            var ops = metricsDoc.RootElement.GetProperty("operations").EnumerateArray().ToArray();
            var unifiedOp = ops.FirstOrDefault(o =>
                o.GetProperty("operation").GetString() == "dashboard.query.unified_forecast");
            Require(unifiedOp.ValueKind == JsonValueKind.Object
                    && unifiedOp.GetProperty("count").GetInt64() >= 6
                    && unifiedOp.GetProperty("failureCount").GetInt64() == 0,
                "RuntimeOperationMetrics must track dashboard.query.unified_forecast cleanly.");
        }

        world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.Parse("google,openai");
        world.Host.UnifiedForecastBeforeEvaluateHook = (provider, _) => provider switch
        {
            "google" => Task.FromException(new IOException("SENTINEL_TEMPORARY_LEDGER_FAILURE")),
            "openai" => Task.CompletedTask,
            _ => throw new InvalidOperationException("Disabled column evaluated")
        };
        await world.RefreshAsync("google");
        using var mixed = JsonDocument.Parse(await world.Client.GetStringAsync("api/v1/overview/hero-estimates"));
        var partial = mixed.RootElement;
        Require(partial.GetProperty("forecastProviders").GetArrayLength() == 2
                && partial.GetProperty("forecasts").GetArrayLength() == 2
                && partial.GetProperty("forecasts")[0].GetProperty("provider").GetString() == "openai"
                && partial.GetProperty("google").GetProperty("windows").GetArrayLength() > 0
                && partial.GetProperty("anthropic").GetProperty("accounts").ValueKind == JsonValueKind.Array
                && !partial.GetRawText().Contains("SENTINEL_TEMPORARY", StringComparison.Ordinal),
            "A failed Google fit must retain its previous models alongside OpenAI in a partial rollout.");
    }

    // -------------------------------------------------------------------------
    // Scenario 5: Real 0% exhausted T4 vs unverified no_verified_readings T4,
    // empty pools, and r45 snapshot coexistence
    // -------------------------------------------------------------------------
    public static async Task RealZeroPercentT4SemanticsAndR45CoexistenceAsync()
    {
        // 5A. Real 0% exhausted OpenAI reading (verified native account, 0 calls -> T4 insufficient_initial_evidence with remainingPercent=0)
        //     + empty Claude / Google stores return valid pools:[] (never fabricated 0%).
        await using (var zeroWorld = await HostWorld.CreateEmptyAsync())
        {
            zeroWorld.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            string exhaustedAccount = CodexRateLimitObservationExtractor.AccountScopeHash("SENTINEL_EXHAUSTED_ACCT_0001");
            await zeroWorld.WriteOpenAiExhaustedSingleReadingAsync(exhaustedAccount);

            await zeroWorld.RefreshAsync("openai");
            var (oaDoc, _) = await GetOkWireAsync(zeroWorld.Client, "?provider=openai", "openai", [exhaustedAccount, "SENTINEL_EXHAUSTED_ACCT_0001"]);
            using (oaDoc)
            {
                var pools = oaDoc.RootElement.GetProperty("pools");
                Require(pools.GetArrayLength() == 1, "Expected 1 exhausted OpenAI pool.");
                var p = pools[0];
                Require(p.GetProperty("figureId").GetString() == "openai.7d"
                        && p.GetProperty("poolConfidenceTier").GetString() == "T4"
                        && p.GetProperty("observedAt").ValueKind == JsonValueKind.String
                        && p.GetProperty("resetsAt").ValueKind == JsonValueKind.String
                        && Math.Abs(p.GetProperty("remainingPercent").GetDouble() - 0.0) <= 1e-6
                        && p.GetProperty("poolRoundUsd").ValueKind == JsonValueKind.Null
                        && p.GetProperty("models").GetArrayLength() == 0
                        && p.GetProperty("unavailableReason").GetString() == UnifiedForecastWireContract.ReasonInsufficientInitialEvidence,
                    $"Real 0% exhausted OpenAI pool must preserve remainingPercent=0 and observedAt on T4: {p.GetRawText()}");
            }

            // Empty Claude & Google providers must return pools:[] without fabricating 0%.
            foreach (var emptyProvider in new[] { "claude", "google" })
            {
                var (emptyDoc, _) = await GetOkWireAsync(zeroWorld.Client, $"?provider={emptyProvider}", emptyProvider, []);
                using (emptyDoc)
                {
                    Require(emptyDoc.RootElement.GetProperty("pools").GetArrayLength() == 0,
                        $"Unpopulated provider '{emptyProvider}' must return empty pools[], never a fabricated 0% pool.");
                }
            }

            // Legacy r45 overview bootstrap, hero-estimates, and codex v2 remain fully intact while v4 is enabled.
            await AssertLegacyEndpointsHealthyAsync(zeroWorld.Client, includeClaudeLegacy: false);
        }

        // 5B. Unverified/anonymous OpenAI reading (quota_samples without native account link)
        //     must emit T4 no_verified_readings with null observedAt and null remainingPercent (never fake 0%).
        await using (var unverifiedWorld = await HostWorld.CreateEmptyAsync())
        {
            unverifiedWorld.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            var at = unverifiedWorld.Now.AddMinutes(-3);
            var reset = unverifiedWorld.Now.AddDays(5);
            await unverifiedWorld.Repository.InsertQuotaSampleAsync(
                EventKeyFactory.CreateCodexQuotaPoll(QuotaSources.CodexAppServerV2, "primary", reset, at),
                "codex",
                null,
                at,
                new QuotaWindow("primary", 42.0, 10080, reset, "pro", ProvenanceGrade.OfficialLive)
                {
                    Source = QuotaSources.CodexAppServerV2,
                    FetchedAt = at
                });
            unverifiedWorld.Host._snapshotRevisions.Advance(SnapshotSource.Codex);

            var (oaDoc, _) = await GetOkWireAsync(unverifiedWorld.Client, "?provider=openai", "openai", []);
            using (oaDoc)
            {
                var pools = oaDoc.RootElement.GetProperty("pools");
                Require(pools.GetArrayLength() == 1, "Expected 1 unverified OpenAI T4 pool.");
                var p = pools[0];
                Require(p.GetProperty("poolConfidenceTier").GetString() == "T4"
                        && p.GetProperty("observedAt").ValueKind == JsonValueKind.Null
                        && p.GetProperty("resetsAt").ValueKind == JsonValueKind.Null
                        && p.GetProperty("remainingPercent").ValueKind == JsonValueKind.Null
                        && p.GetProperty("poolRoundUsd").ValueKind == JsonValueKind.Null
                        && p.GetProperty("models").GetArrayLength() == 0
                        && p.GetProperty("unavailableReason").GetString() == UnifiedForecastWireContract.ReasonNoVerifiedReadings,
                    $"Unverified OpenAI reading must return T4 no_verified_readings with null remainingPercent/observedAt: {p.GetRawText()}");
            }
        }
    }

    // -------------------------------------------------------------------------
    // 6. A paused fit never owns an HTTP request. Usage revision and another
    // provider's scope change do not cancel the only successful calibration.
    public static async Task IndependentReadersAndFailuresAsync()
    {
        await using var world = await HostWorld.CreatePopulatedAsync();
        world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = new List<string>();
        world.Host.UnifiedForecastBeforeEvaluateHook = (provider, _) =>
        {
            starts.Add(provider);
            return Task.CompletedTask;
        };
        world.Host.UnifiedForecastAfterEvaluateHook = (provider, token) =>
        {
            if (provider != "openai") return Task.CompletedTask;
            entered.TrySetResult();
            return release.Task.WaitAsync(token);
        };
        var fit = world.RefreshAsync("openai");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var google = world.RefreshAsync("google");
        var claude = world.RefreshAsync("claude");
        const string route = EndpointPath + "?provider=openai";
        try
        {
            world.Host._snapshotRevisions.Advance(SnapshotSource.Codex);
            world.Host._snapshotRevisions.Advance(SnapshotSource.Claude, scopeChanged: true);
            await Task.WhenAll(Enumerable.Range(0, 6).Select(async _ =>
            {
                using var result = JsonDocument.Parse(await world.Client.GetStringAsync(route));
                Require(FindPool(result.RootElement.GetProperty("pools"), "openai.7d").GetProperty("models").GetArrayLength() == 0,
                    "Cold readers should get only the verified reading.");
            })).WaitAsync(TimeSpan.FromSeconds(3));
            Require(starts.SequenceEqual(["openai"]), "Only one provider can fit at a time.");
        }
        finally { release.TrySetResult(); }
        await Task.WhenAll(fit, google, claude);
        Require(starts.Count == 3, "All three providers must get an evaluation turn.");
        const string hero = "api/v1/overview/hero-estimates";
        using var baseline = JsonDocument.Parse(await world.Client.GetStringAsync(hero));
        static DateTimeOffset Time(JsonDocument doc, int index) =>
            doc.RootElement.GetProperty("forecasts")[index].GetProperty("pools").EnumerateArray()
                .First(p => p.GetProperty("models").GetArrayLength() > 0).GetProperty("calculatedAt").GetDateTimeOffset();
        world.Host.UnifiedForecastBeforeEvaluateHook = (p, _) =>
            p == "claude" ? throw new IOException("SENTINEL_FAILED_FIT") : Task.CompletedTask;
        world.Host.UnifiedForecastAfterEvaluateHook = null;
        world.Host.UnifiedForecastClock = () => world.Now.AddSeconds(30);
        foreach (var provider in starts) await world.RefreshAsync(provider);
        using var latest = JsonDocument.Parse(await world.Client.GetStringAsync(hero));
        Require(Time(latest, 0) > Time(baseline, 0) && Time(latest, 2) > Time(baseline, 2)
            && Time(latest, 1) == Time(baseline, 1) && !latest.RootElement.GetRawText().Contains("SENTINEL"),
            "A failed Claude refresh should retain its fit and age while both other forecasts update.");
    }

    // -------------------------------------------------------------------------
    // Scenario 7 (P1 #1): OpenAI per-window attribution, expired-history-only,
    // same-account plan switch / unknown plan, same-instant differing percent,
    // and same-instant/reset/percent dual-account baseline numeric isolation
    // -------------------------------------------------------------------------
    public static async Task OpenAiPerWindowAttributionAndIsolationSpecsAsync()
    {
        // 7A. Coexisting verified weekly window + fresh anonymous 100% 5h window:
        //     5h must degrade to T4 no_verified_readings (observedAt=null, remainingPercent=null),
        //     never borrowing weekly window's account, while weekly stays calibrated and unaffected.
        await using (var world = await HostWorld.CreateEmptyAsync())
        {
            world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            string acct = CodexRateLimitObservationExtractor.AccountScopeHash("SENTINEL_OA_MIXED_ANON_ACCT");
            var reset7d = world.Now.AddDays(5);
            var reset5h = world.Now.AddHours(4);
            await world.SeedOpenAiCalibratedSeriesAsync(
                acct,
                sessionId: "oa-mixed-anon-sess",
                plan: "pro",
                reset7d: reset7d,
                source: CodexRateLimitObservationSources.CodexAppServer,
                stepUsdMultiplier: 1,
                insertQuotaSample: true);

            // Insert a fresh, anonymous (no observation / no account link), 100%-used 5h official sample.
            var anonAt = world.Now.AddMinutes(-1);
            await world.Repository.InsertQuotaSampleAsync(
                EventKeyFactory.CreateCodexQuotaPoll(QuotaSources.CodexAppServerV2, "secondary", reset5h, anonAt),
                "codex",
                null,
                anonAt,
                new QuotaWindow("secondary", 100.0, 300, reset5h, "pro", ProvenanceGrade.OfficialLive)
                {
                    Source = QuotaSources.CodexAppServerV2,
                    FetchedAt = anonAt
                });
            world.Host._snapshotRevisions.Advance(SnapshotSource.Codex);

            await world.RefreshAsync("openai");
            var (doc, json) = await GetOkWireAsync(world.Client, "?provider=openai", "openai", [acct, "SENTINEL_OA_MIXED_ANON_ACCT"]);
            using (doc)
            {
                var pools = doc.RootElement.GetProperty("pools");
                Require(pools.GetArrayLength() == 2, $"Expected 5h and 7d pools, got: {json}");

                var pool5h = FindPool(pools, "openai.5h");
                Require(pool5h.GetProperty("poolConfidenceTier").GetString() == "T4"
                        && pool5h.GetProperty("observedAt").ValueKind == JsonValueKind.Null
                        && pool5h.GetProperty("resetsAt").ValueKind == JsonValueKind.Null
                        && pool5h.GetProperty("remainingPercent").ValueKind == JsonValueKind.Null
                        && pool5h.GetProperty("poolRoundUsd").ValueKind == JsonValueKind.Null
                        && pool5h.GetProperty("models").GetArrayLength() == 0
                        && pool5h.GetProperty("unavailableReason").GetString() == UnifiedForecastWireContract.ReasonNoVerifiedReadings,
                    $"Anonymous 5h window must degrade to null-reading T4 without borrowing 7d account: {pool5h.GetRawText()}");

                var pool7d = FindPool(pools, "openai.7d");
                Require(pool7d.GetProperty("poolConfidenceTier").GetString() is "T1" or "T2" or "T3"
                        && Math.Abs(pool7d.GetProperty("remainingPercent").GetDouble() - 75.0) <= 1e-6
                        && pool7d.GetProperty("poolRoundUsd").ValueKind == JsonValueKind.Object
                        && pool7d.GetProperty("models").GetArrayLength() >= 2,
                    $"Verified 7d window must stay calibrated and unaffected by anonymous 5h window: {pool7d.GetRawText()}");
            }
        }

        // 7B. Only expired historical ledger left (no current official windows, then expired official window):
        //     must NEVER infer signed-in account from historical ledger; expired known window degrades to null-reading T4.
        await using (var world = await HostWorld.CreateEmptyAsync())
        {
            world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            string acct = CodexRateLimitObservationExtractor.AccountScopeHash("SENTINEL_OA_EXPIRED_HIST_ACCT");
            var expiredReset = world.Now.AddHours(-2);
            await world.SeedOpenAiCalibratedSeriesAsync(
                acct,
                sessionId: "oa-expired-hist-sess",
                plan: "pro",
                reset7d: expiredReset,
                source: CodexRateLimitObservationSources.CodexAppServer,
                stepUsdMultiplier: 1,
                insertQuotaSample: false,
                endOffsetMinutes: -180);

            // Part 1: zero official quota_samples -> must return empty pools[] (never guess current account from history).
            var (emptyDoc, emptyJson) = await GetOkWireAsync(world.Client, "?provider=openai", "openai", [acct]);
            using (emptyDoc)
            {
                Require(emptyDoc.RootElement.GetProperty("pools").GetArrayLength() == 0,
                    $"Historical-only OpenAI observations without official window must return pools:[], got: {emptyJson}");
            }

            // Part 2: expired official quota_samples window -> known window must degrade to T4 no_verified_readings (null).
            var oldAt = world.Now.AddMinutes(-180);
            await world.Repository.InsertQuotaSampleAsync(
                EventKeyFactory.CreateCodexQuotaPoll(QuotaSources.CodexAppServerV2, "primary", expiredReset, oldAt),
                "codex",
                null,
                oldAt,
                new QuotaWindow("primary", 25.0, 10080, expiredReset, "pro", ProvenanceGrade.OfficialLive)
                {
                    Source = QuotaSources.CodexAppServerV2,
                    FetchedAt = oldAt
                });
            world.Host._snapshotRevisions.Advance(SnapshotSource.Codex);

            var (expiredDoc, expiredJson) = await GetOkWireAsync(world.Client, "?provider=openai", "openai", [acct]);
            using (expiredDoc)
            {
                var pools = expiredDoc.RootElement.GetProperty("pools");
                Require(pools.GetArrayLength() == 1, $"Expected 1 degraded expired window, got: {expiredJson}");
                var p = FindPool(pools, "openai.7d");
                Require(p.GetProperty("poolConfidenceTier").GetString() == "T4"
                        && p.GetProperty("observedAt").ValueKind == JsonValueKind.Null
                        && p.GetProperty("resetsAt").ValueKind == JsonValueKind.Null
                        && p.GetProperty("remainingPercent").ValueKind == JsonValueKind.Null
                        && p.GetProperty("poolRoundUsd").ValueKind == JsonValueKind.Null
                        && p.GetProperty("models").GetArrayLength() == 0
                        && p.GetProperty("unavailableReason").GetString() == UnifiedForecastWireContract.ReasonNoVerifiedReadings,
                    $"Expired official OpenAI window must degrade to null-reading T4: {p.GetRawText()}");
            }
        }

        // 7C + P1-3. Same verified account switching plans (pro -> plus) and unknown plan (null):
        //     FIRST verify the pro baseline at 25.0% and reset7d genuinely produces calibrated models (200),
        //     THEN switch official window to plus AND null at the EXACT SAME reset7d and EXACT SAME 25.0%
        //     The first response must show only the new plan's official balance.
        //     FINALLY on the unknown-plan world, inject an equal-precision same-instant JSONL 60% conflict
        //     at the exact unknown-plan instant -> must degrade to T4 unmatched with all 3 reading fields null.
        await using (var world = await HostWorld.CreateEmptyAsync())
        {
            world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            await using var prewarmPause = await world.PauseOverviewPrewarmAsync();
            string acct = CodexRateLimitObservationExtractor.AccountScopeHash("SENTINEL_OA_PLAN_SWITCH_ACCT");
            var reset7d = world.Now.AddDays(5);
            await world.SeedOpenAiCalibratedSeriesAsync(
                acct,
                sessionId: "oa-plan-switch-sess",
                plan: "pro",
                reset7d: reset7d,
                source: CodexRateLimitObservationSources.CodexAppServer,
                stepUsdMultiplier: 1,
                insertQuotaSample: true,
                endOffsetMinutes: -4);

            // Prove pro baseline actually produces a calibrated model before testing plan switches.
            long proEpoch;
            await world.RefreshAsync("openai");
            var (proDoc, _) = await GetOkWireAsync(world.Client, "?provider=openai", "openai", [acct]);
            using (proDoc)
            {
                proEpoch = proDoc.RootElement.GetProperty("scopeEpoch").GetInt64();
                var p = FindPool(proDoc.RootElement.GetProperty("pools"), "openai.7d");
                Require(p.GetProperty("poolConfidenceTier").GetString() is "T1" or "T2" or "T3"
                        && p.GetProperty("poolRoundUsd").ValueKind == JsonValueKind.Object
                        && p.GetProperty("models").GetArrayLength() >= 2
                        && Math.Abs(p.GetProperty("remainingPercent").GetDouble() - 75.0) <= 1e-6,
                    $"7C precondition failed: pro baseline at 25% must produce calibrated models: {p.GetRawText()}");
            }

            // Switch to plus at the exact same reset7d and exact same 25.0% used (75.0% remaining).
            var plusAt = world.Now.AddMinutes(-2);
            await world.InsertVerifiedOpenAiOfficialWindowAsync(acct, "plus", "primary", 10080, 25.0, reset7d, plusAt);
            var (plusDoc, _) = await GetOkWireAsync(world.Client, "?provider=openai", "openai", [acct]);
            using (plusDoc)
            {
                long plusEpoch = plusDoc.RootElement.GetProperty("scopeEpoch").GetInt64();
                Require(plusEpoch > proEpoch,
                    $"7C first post-switch response must expose advanced scopeEpoch > {proEpoch}, got {plusEpoch}.");
                var p = FindPool(plusDoc.RootElement.GetProperty("pools"), "openai.7d");
                Require(p.GetProperty("poolConfidenceTier").GetString() == "T4"
                        && p.GetProperty("observedAt").ValueKind == JsonValueKind.String
                        && Math.Abs(p.GetProperty("remainingPercent").GetDouble() - 75.0) <= 1e-6
                        && p.GetProperty("poolRoundUsd").ValueKind == JsonValueKind.Null
                        && p.GetProperty("models").GetArrayLength() == 0
                        && p.GetProperty("unavailableReason").GetString() == UnifiedForecastWireContract.ReasonInsufficientInitialEvidence,
                    $"Same-account plan change (pro -> plus, same reset & same 25%) must not inherit pro calibration: {p.GetRawText()}");
            }
        }

        await using (var unknownPlanWorld = await HostWorld.CreateEmptyAsync())
        {
            unknownPlanWorld.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            await using var prewarmPause = await unknownPlanWorld.PauseOverviewPrewarmAsync();
            string acct = CodexRateLimitObservationExtractor.AccountScopeHash("SENTINEL_OA_UNKNOWN_PLAN_ACCT");
            var reset7d = unknownPlanWorld.Now.AddDays(5);
            await unknownPlanWorld.SeedOpenAiCalibratedSeriesAsync(
                acct,
                sessionId: "oa-unknown-plan-sess",
                plan: "pro",
                reset7d: reset7d,
                source: CodexRateLimitObservationSources.CodexAppServer,
                stepUsdMultiplier: 1,
                insertQuotaSample: true,
                endOffsetMinutes: -4);

            // Prove pro baseline genuinely yields calibrated models at 25.0% / reset7d.
            long proEpoch;
            await unknownPlanWorld.RefreshAsync("openai");
            var (proDoc, _) = await GetOkWireAsync(unknownPlanWorld.Client, "?provider=openai", "openai", [acct]);
            using (proDoc)
            {
                proEpoch = proDoc.RootElement.GetProperty("scopeEpoch").GetInt64();
                var p = FindPool(proDoc.RootElement.GetProperty("pools"), "openai.7d");
                Require(p.GetProperty("poolConfidenceTier").GetString() is "T1" or "T2" or "T3"
                        && p.GetProperty("models").GetArrayLength() >= 2,
                    $"7C unknown-plan precondition failed: pro baseline must produce calibrated models: {p.GetRawText()}");
            }

            // Now publish an unknown-plan (null) official window with the EXACT SAME reset7d and 25.0%.
            var unknownAt = unknownPlanWorld.Now.AddMinutes(-2);
            await unknownPlanWorld.InsertVerifiedOpenAiOfficialWindowAsync(acct, null, "primary", 10080, 25.0, reset7d, unknownAt);
            // Without any same-instant conflict, unknown plan preserves the official 75% reading as T4.
            var (unkDoc, _) = await GetOkWireAsync(unknownPlanWorld.Client, "?provider=openai", "openai", [acct]);
            using (unkDoc)
            {
                long unkEpoch = unkDoc.RootElement.GetProperty("scopeEpoch").GetInt64();
                Require(unkEpoch > proEpoch,
                    $"7C first unknown-plan response must expose advanced scopeEpoch > {proEpoch}, got {unkEpoch}.");
                var p = FindPool(unkDoc.RootElement.GetProperty("pools"), "openai.7d");
                Require(p.GetProperty("poolConfidenceTier").GetString() == "T4"
                        && p.GetProperty("observedAt").ValueKind == JsonValueKind.String
                        && Math.Abs(p.GetProperty("remainingPercent").GetDouble() - 75.0) <= 1e-6
                        && p.GetProperty("poolRoundUsd").ValueKind == JsonValueKind.Null
                        && p.GetProperty("models").GetArrayLength() == 0
                        && p.GetProperty("unavailableReason").GetString() == UnifiedForecastWireContract.ReasonInsufficientInitialEvidence,
                    $"Unknown plan on official OpenAI window (same reset & same 25%, no conflict) must keep 75% as T4: {p.GetRawText()}");
            }

            // P1-3: Inject an equal-precision same-instant JSONL 60% observation (same account, same reset,
            // unknown plan; quota_samples still holds ONLY the official 25% app-server reading).
            // Same-instant conflict check MUST run BEFORE the unknown-plan branch -> T4 unmatched, all 3 reading fields null!
            string unkConflictKey = HostWorld.Hash32("oa-unk-same-instant-conflict-" + acct);
            await unknownPlanWorld.Repository.InsertCodexRateLimitObservationsAsync([
                new CodexRateLimitObservation
                {
                    SourceEventKey = unkConflictKey,
                    EquivalenceKey = unkConflictKey,
                    Source = CodexRateLimitObservationSources.CodexJsonl,
                    ThreadId = "oa-unk-jsonl-conflict",
                    OriginThreadId = "oa-unk-jsonl-conflict",
                    CollectionItem = "rateLimits",
                    LimitId = "codex",
                    PlanType = null,
                    ObservedAt = unknownAt,
                    ObservedAtRaw = unknownAt.UtcDateTime.ToString("O"),
                    FetchedAt = unknownAt,
                    IngestedAt = unknownAt,
                    PrimaryUsedPercent = 60.0,
                    PrimaryWindowMinutes = 10080,
                    PrimaryResetsAtUnix = reset7d.ToUnixTimeSeconds()
                }
            ]);
            await unknownPlanWorld.Repository.InsertCodexRateLimitAccountLinksAsync([
                CodexRateLimitObservationExtractor.CreateAccountLink(
                    "observation",
                    unkConflictKey,
                    null,
                    acct,
                    CodexRateLimitAccountEvidence.AppServerAccountHash,
                    null,
                    unknownAt,
                    unknownAt)
            ]);

            await unknownPlanWorld.RefreshAsync("openai");
            var (unkConflictDoc, _) = await GetOkWireAsync(unknownPlanWorld.Client, "?provider=openai", "openai", [acct]);
            using (unkConflictDoc)
            {
                var p = FindPool(unkConflictDoc.RootElement.GetProperty("pools"), "openai.7d");
                Require(p.GetProperty("poolConfidenceTier").GetString() == "T4"
                        && p.GetProperty("observedAt").ValueKind == JsonValueKind.Null
                        && p.GetProperty("resetsAt").ValueKind == JsonValueKind.Null
                        && p.GetProperty("remainingPercent").ValueKind == JsonValueKind.Null
                        && p.GetProperty("poolRoundUsd").ValueKind == JsonValueKind.Null
                        && p.GetProperty("models").GetArrayLength() == 0
                        && p.GetProperty("unavailableReason").GetString() == UnifiedForecastWireContract.ReasonUnmatched,
                    $"P1-3 unknown-plan same-instant 60% vs 25% conflict must output T4 unmatched with all 3 reading fields null: {p.GetRawText()}");
            }
        }

        // 7D-i. Same-instant differing percentage (finer-step 60.3% vs official 25.0% at identical timestamp):
        //       must NEVER pass by timestamp equality alone; degrades to T4 unmatched with null readings.
        await using (var world = await HostWorld.CreateEmptyAsync())
        {
            world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            string acct = CodexRateLimitObservationExtractor.AccountScopeHash("SENTINEL_OA_SAME_INSTANT_PCT");
            var reset7d = world.Now.AddDays(5);
            var endAt = await world.SeedOpenAiCalibratedSeriesAsync(
                acct,
                sessionId: "oa-same-instant-sess",
                plan: "pro",
                reset7d: reset7d,
                source: CodexRateLimitObservationSources.CodexAppServer,
                stepUsdMultiplier: 1,
                insertQuotaSample: true);

            // Inject a finer-step (0.1) observation at the exact same instant with a conflicting 60.3% value
            // so OpenAiQuotaAdapter picks 60.3% while official quota_samples reports 25.0% at endAt.
            string conflictObsKey = HostWorld.Hash32("oa-same-instant-conflict-" + acct);
            await world.Repository.InsertCodexRateLimitObservationsAsync([
                new CodexRateLimitObservation
                {
                    SourceEventKey = conflictObsKey,
                    EquivalenceKey = conflictObsKey,
                    Source = CodexRateLimitObservationSources.CodexJsonl,
                    ThreadId = "oa-same-instant-jsonl",
                    OriginThreadId = "oa-same-instant-jsonl",
                    CollectionItem = "rateLimits",
                    LimitId = "codex",
                    PlanType = "pro",
                    ObservedAt = endAt,
                    ObservedAtRaw = endAt.UtcDateTime.ToString("O"),
                    FetchedAt = endAt,
                    IngestedAt = endAt,
                    PrimaryUsedPercent = 60.3,
                    PrimaryWindowMinutes = 10080,
                    PrimaryResetsAtUnix = reset7d.ToUnixTimeSeconds()
                }
            ]);
            await world.Repository.InsertCodexRateLimitAccountLinksAsync([
                CodexRateLimitObservationExtractor.CreateAccountLink(
                    "observation",
                    conflictObsKey,
                    null,
                    acct,
                    CodexRateLimitAccountEvidence.AppServerAccountHash,
                    null,
                    endAt,
                    endAt)
            ]);
            world.Host._snapshotRevisions.Advance(SnapshotSource.Codex);

            await world.RefreshAsync("openai");
            var (doc, _) = await GetOkWireAsync(world.Client, "?provider=openai", "openai", [acct]);
            using (doc)
            {
                var p = FindPool(doc.RootElement.GetProperty("pools"), "openai.7d");
                Require(p.GetProperty("poolConfidenceTier").GetString() == "T4"
                        && p.GetProperty("observedAt").ValueKind == JsonValueKind.Null
                        && p.GetProperty("resetsAt").ValueKind == JsonValueKind.Null
                        && p.GetProperty("remainingPercent").ValueKind == JsonValueKind.Null
                        && p.GetProperty("poolRoundUsd").ValueKind == JsonValueKind.Null
                        && p.GetProperty("models").GetArrayLength() == 0
                        && p.GetProperty("unavailableReason").GetString() == UnifiedForecastWireContract.ReasonUnmatched,
                    $"Same-instant differing OpenAI percentage must not pass by timestamp alone: {p.GetRawText()}");
            }
        }

        // 7D-ii & 7F. Plateau official reading (same 25% two minutes later) + equal-precision same-instant conflict:
        //   (a) Legitimate plateau at t6 = t5 + 2m (25% again, same reset) MUST bind wire observedAt == t6
        //       and resetsAt == officialReset so Overview and unified-forecast.js align;
        //   (b) Adding an EQUAL-PRECISION (integer step) JSONL 60% observation at t6 (same account, same reset,
        //       official quota_samples still 25%) MUST NOT be masked by the earlier t5=25% step and MUST
        //       withdraw both model and unverified reading (T4 unmatched, null observedAt/resetsAt/remainingPercent).
        await using (var world = await HostWorld.CreateEmptyAsync())
        {
            world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            string acct = CodexRateLimitObservationExtractor.AccountScopeHash("SENTINEL_OA_PLATEAU_EQPREC");
            var reset7d = world.Now.AddDays(5);
            var t5 = await world.SeedOpenAiCalibratedSeriesAsync(
                acct,
                sessionId: "oa-plateau-sess",
                plan: "pro",
                reset7d: reset7d,
                source: CodexRateLimitObservationSources.CodexAppServer,
                stepUsdMultiplier: 1,
                insertQuotaSample: true,
                endOffsetMinutes: -4);

            // Step (a): Official plateau reading at t6 = t5 + 2m reporting 25.0% again with reset7d.
            var t6 = t5.AddMinutes(2);
            await world.InsertVerifiedOpenAiOfficialWindowAsync(acct, "pro", "primary", 10080, 25.0, reset7d, t6);

            await world.RefreshAsync("openai");
            var (plateauDoc, _) = await GetOkWireAsync(world.Client, "?provider=openai", "openai", [acct]);
            using (plateauDoc)
            {
                var p = FindPool(plateauDoc.RootElement.GetProperty("pools"), "openai.7d");
                Require(p.GetProperty("poolConfidenceTier").GetString() is "T1" or "T2" or "T3"
                        && p.GetProperty("models").GetArrayLength() >= 2
                        && p.GetProperty("observedAt").GetDateTimeOffset() == t6
                        && p.GetProperty("resetsAt").GetDateTimeOffset() == reset7d
                        && Math.Abs(p.GetProperty("remainingPercent").GetDouble() - 75.0) <= 1e-6,
                    $"OpenAI plateau reading at {t6:O} must output latest official observedAt/resetsAt rather than step time {t5:O}: {p.GetRawText()}");
            }

            // Step (b): Equal-precision (integer step 1.0) JSONL 60% observation at exact same instant t6
            //           for the same account & same reset (only 25% is in quota_samples).
            string eqPrecConflictKey = HostWorld.Hash32("oa-eqprec-conflict-" + acct);
            await world.Repository.InsertCodexRateLimitObservationsAsync([
                new CodexRateLimitObservation
                {
                    SourceEventKey = eqPrecConflictKey,
                    EquivalenceKey = eqPrecConflictKey,
                    Source = CodexRateLimitObservationSources.CodexJsonl,
                    ThreadId = "oa-plateau-jsonl-conflict",
                    OriginThreadId = "oa-plateau-jsonl-conflict",
                    CollectionItem = "rateLimits",
                    LimitId = "codex",
                    PlanType = "pro",
                    ObservedAt = t6,
                    ObservedAtRaw = t6.UtcDateTime.ToString("O"),
                    FetchedAt = t6,
                    IngestedAt = t6,
                    PrimaryUsedPercent = 60.0,
                    PrimaryWindowMinutes = 10080,
                    PrimaryResetsAtUnix = reset7d.ToUnixTimeSeconds()
                }
            ]);
            await world.Repository.InsertCodexRateLimitAccountLinksAsync([
                CodexRateLimitObservationExtractor.CreateAccountLink(
                    "observation",
                    eqPrecConflictKey,
                    null,
                    acct,
                    CodexRateLimitAccountEvidence.AppServerAccountHash,
                    null,
                    t6,
                    t6)
            ]);
            world.Host._snapshotRevisions.Advance(SnapshotSource.Codex);

            await world.RefreshAsync("openai");
            var (eqDoc, _) = await GetOkWireAsync(world.Client, "?provider=openai", "openai", [acct]);
            using (eqDoc)
            {
                var p = FindPool(eqDoc.RootElement.GetProperty("pools"), "openai.7d");
                Require(p.GetProperty("poolConfidenceTier").GetString() == "T4"
                        && p.GetProperty("observedAt").ValueKind == JsonValueKind.Null
                        && p.GetProperty("resetsAt").ValueKind == JsonValueKind.Null
                        && p.GetProperty("remainingPercent").ValueKind == JsonValueKind.Null
                        && p.GetProperty("poolRoundUsd").ValueKind == JsonValueKind.Null
                        && p.GetProperty("models").GetArrayLength() == 0
                        && p.GetProperty("unavailableReason").GetString() == UnifiedForecastWireContract.ReasonUnmatched,
                    $"Equal-precision same-instant conflict (60% integer JSONL vs 25% official at t6) must not be masked by t5=25% step: {p.GetRawText()}");
            }
        }

        // 7E. Dual-account isolation benchmark: identical timestamps, identical reset, identical remainingPercent,
        //     5x spend difference on Account B -> Account A HTTP numbers must match single-account baseline exactly,
        //     AND Account B in the exact same mixed store must possess its own distinct (~5x) fitted round USD.
        string acctA = CodexRateLimitObservationExtractor.AccountScopeHash("SENTINEL_OA_BENCH_A");
        string acctB = CodexRateLimitObservationExtractor.AccountScopeHash("SENTINEL_OA_BENCH_B");
        var sharedBaseNow = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var sharedReset = sharedBaseNow.AddDays(5);

        decimal baselineRoundUsd;
        decimal baselineLeftUsd;
        long baselineRoundTokens;
        long baselineLeftTokens;

        await using (var baseWorld = await HostWorld.CreateEmptyAsync(sharedBaseNow))
        {
            baseWorld.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            await baseWorld.SeedOpenAiCalibratedSeriesAsync(
                acctA,
                sessionId: "oa-bench-a",
                plan: "pro",
                reset7d: sharedReset,
                source: CodexRateLimitObservationSources.CodexAppServer,
                stepUsdMultiplier: 1,
                insertQuotaSample: true);

            await baseWorld.RefreshAsync("openai");
            var (doc, _) = await GetOkWireAsync(baseWorld.Client, "?provider=openai", "openai", [acctA, acctB]);
            using (doc)
            {
                var pool = FindPool(doc.RootElement.GetProperty("pools"), "openai.7d");
                var astra = FindModel(pool.GetProperty("models"), CodexRateLedger.Astra63);
                baselineRoundUsd = astra.GetProperty("roundUsd").GetProperty("value").GetDecimal();
                baselineLeftUsd = astra.GetProperty("leftUsd").GetDecimal();
                baselineRoundTokens = astra.GetProperty("roundTokens").GetInt64();
                baselineLeftTokens = astra.GetProperty("leftTokens").GetInt64();
                Require(baselineRoundUsd > 0m && baselineLeftUsd > 0m && baselineRoundTokens > 0L,
                    "Baseline Account A must produce calibrated positive amounts.");
            }
        }

        await using (var mixedWorld = await HostWorld.CreateEmptyAsync(sharedBaseNow))
        {
            mixedWorld.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            await mixedWorld.SeedOpenAiCalibratedSeriesAsync(
                acctA,
                sessionId: "oa-bench-a",
                plan: "pro",
                reset7d: sharedReset,
                source: CodexRateLimitObservationSources.CodexAppServer,
                stepUsdMultiplier: 1,
                insertQuotaSample: true);
            await mixedWorld.SeedOpenAiCalibratedSeriesAsync(
                acctB,
                sessionId: "oa-bench-b",
                plan: "pro",
                reset7d: sharedReset,
                source: CodexRateLimitObservationSources.CodexJsonl,
                stepUsdMultiplier: 5,
                insertQuotaSample: false);

            await mixedWorld.RefreshAsync("openai");
            var (doc, _) = await GetOkWireAsync(mixedWorld.Client, "?provider=openai", "openai", [acctA, acctB]);
            using (doc)
            {
                var pool = FindPool(doc.RootElement.GetProperty("pools"), "openai.7d");
                var astra = FindModel(pool.GetProperty("models"), CodexRateLedger.Astra63);
                decimal mixedRoundUsd = astra.GetProperty("roundUsd").GetProperty("value").GetDecimal();
                decimal mixedLeftUsd = astra.GetProperty("leftUsd").GetDecimal();
                long mixedRoundTokens = astra.GetProperty("roundTokens").GetInt64();
                long mixedLeftTokens = astra.GetProperty("leftTokens").GetInt64();
                Require(mixedRoundUsd == baselineRoundUsd
                        && mixedLeftUsd == baselineLeftUsd
                        && mixedRoundTokens == baselineRoundTokens
                        && mixedLeftTokens == baselineLeftTokens,
                    $"Account B with identical readings & 5x spend polluted Account A: baseline=({baselineRoundUsd},{baselineLeftUsd},{baselineRoundTokens},{baselineLeftTokens}) vs mixed=({mixedRoundUsd},{mixedLeftUsd},{mixedRoundTokens},{mixedLeftTokens}).");
            }

            // Directly prove Account B in the same mixed input has its own distinct (~5x) calibrated fit.
            var mixedPools = await new OpenAiQuotaAdapter(mixedWorld.Repository).ReadPoolsAsync(sharedBaseNow, live: true);
            var poolBInput = mixedPools.Single(p => p.AccountId == acctB && p.PlanId == "pro" && p.WindowMinutes == 10080);
            var evalB = new UnifiedForecastEngine().EvaluatePool(poolBInput, sharedBaseNow);
            var astraB = evalB.Models.Single(m => m.ModelId == CodexRateLedger.Astra63);
            Require(evalB.PoolConfidenceTier != ForecastConfidenceTier.T4_OfficialOnly
                    && astraB.RoundUsd.Value > baselineRoundUsd * 3m
                    && astraB.RoundUsd.Value != baselineRoundUsd
                    && astraB.LeftUsd > baselineLeftUsd * 3m,
                $"7E strength check failed: Account B in mixed input must have its own distinct ~5x fit (A={baselineRoundUsd}, B={astraB.RoundUsd.Value}).");
        }
    }

    // -------------------------------------------------------------------------
    // Scenario 8 (P1 #2 + slot=selected): Claude native-first state gate on
    // both ordinary (5h/7d) and Fable scoped pools (idle, conflict, inactive,
    // org switch), plus slot=selected with 0, 1, and 2+ candidates
    // -------------------------------------------------------------------------
    public static async Task ClaudeNativeStateAndSelectedSlotSpecsAsync()
    {
        // 8A. Calibrated old round -> fresh active idle 0% no-reset snapshot on BOTH ordinary 5h and Fable scoped:
        //     both must return T4, remainingPercent=100, resetsAt=null, models=[] (never previous-round models).
        await using (var world = await HostWorld.CreateClaudeFixtureAsync(extraTeamAccounts: 0))
        {
            world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;

            // Verify both ordinary 5h and Fable scoped are calibrated before idle transition.
            await world.RefreshAsync("claude");
            var (beforeDoc, _) = await GetOkWireAsync(world.Client, "?provider=claude&slot=personal", "claude", world.Sentinels);
            using (beforeDoc)
            {
                var pools = beforeDoc.RootElement.GetProperty("pools");
                var before5h = FindPool(pools, "claude.personal.5h");
                var beforeFable = FindPool(pools, "claude.personal.7d.scoped-fable");
                Require(before5h.GetProperty("poolConfidenceTier").GetString() is "T1" or "T2" or "T3"
                        && beforeFable.GetProperty("poolConfidenceTier").GetString() is "T1" or "T2" or "T3"
                        && beforeFable.GetProperty("models").GetArrayLength() == 1
                        && HasModel(beforeFable.GetProperty("models"), "claude-fable-5-2"),
                    "Precondition failed: expected calibrated ordinary 5h and exclusive Fable scoped pools.");
            }

            // Archive previous .claude.json so old calibrated round remains in ledger, then write fresh idle 0% no-reset snapshot.
            world.ArchivePersonalClaudeJson("backup.prev");
            var idleAt = world.Now.AddMinutes(-1);
            world.WritePersonalClaudeSnapshotAndTouch(
                fetchedAt: idleAt,
                organization: world.PersonalOrg,
                profileFetchedAt: world.ClaudeProfileFetchedAt,
                includeFiveHour: true, fiveHourActive: true, fiveHourUsed: 0.0, resets5h: null,
                includeWeeklyAll: true, weeklyActive: true, weeklyUsed: 10.0, resets7d: world.ClaudeReset7d,
                includeFable: true, fableActive: true, fableUsed: 0.0, resetsFable: null);
            await world.ClaudeSignals!.RunOnceAsync();

            var (idleDoc, _) = await GetOkWireAsync(world.Client, "?provider=claude&slot=personal", "claude", world.Sentinels);
            using (idleDoc)
            {
                var pools = idleDoc.RootElement.GetProperty("pools");
                foreach (var figId in new[] { "claude.personal.5h", "claude.personal.7d.scoped-fable" })
                {
                    var p = FindPool(pools, figId);
                    Require(p.GetProperty("poolConfidenceTier").GetString() == "T4"
                            && p.GetProperty("observedAt").ValueKind == JsonValueKind.String
                            && p.GetProperty("resetsAt").ValueKind == JsonValueKind.Null
                            && Math.Abs(p.GetProperty("remainingPercent").GetDouble() - 100.0) <= 1e-6
                            && p.GetProperty("poolRoundUsd").ValueKind == JsonValueKind.Null
                            && p.GetProperty("models").GetArrayLength() == 0
                            && p.GetProperty("unavailableReason").GetString() == UnifiedForecastWireContract.ReasonInsufficientInitialEvidence,
                        $"Claude '{figId}' transitioned to idle 0%/no-reset must return T4/100%/no-reset/empty-models: {p.GetRawText()}");
                }
            }
        }

        // 8B. Conflict on BOTH ordinary 5h and Fable scoped:
        //     withdraw old calibrated models and unverified percentages -> T4 unmatched with null reading.
        await using (var world = await HostWorld.CreateClaudeFixtureAsync(extraTeamAccounts: 0))
        {
            world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            world.ArchivePersonalClaudeJson("backup.prev");
            var conflictAt = world.Now.AddMinutes(-1);
            world.WritePersonalClaudeSnapshotAndTouch(
                fetchedAt: conflictAt,
                organization: world.PersonalOrg,
                profileFetchedAt: world.ClaudeProfileFetchedAt,
                includeFiveHour: true, fiveHourActive: true, fiveHourUsed: 25.0, resets5h: world.ClaudeReset5h,
                includeWeeklyAll: true, weeklyActive: true, weeklyUsed: 10.0, resets7d: world.ClaudeReset7d,
                includeFable: true, fableActive: true, fableUsed: 15.0, resetsFable: world.ClaudeReset7d);
            world.WritePersonalClaudeBackupSnapshotAndTouch(
                "backup.conflict",
                fetchedAt: conflictAt,
                organization: world.PersonalOrg,
                profileFetchedAt: world.ClaudeProfileFetchedAt,
                includeFiveHour: true, fiveHourActive: true, fiveHourUsed: 55.0, resets5h: world.ClaudeReset5h,
                includeWeeklyAll: true, weeklyActive: true, weeklyUsed: 10.0, resets7d: world.ClaudeReset7d,
                includeFable: true, fableActive: true, fableUsed: 45.0, resetsFable: world.ClaudeReset7d);
            await world.ClaudeSignals!.RunOnceAsync();

            await world.RefreshAsync("claude");
            var (doc, _) = await GetOkWireAsync(world.Client, "?provider=claude&slot=personal", "claude", world.Sentinels);
            using (doc)
            {
                var pools = doc.RootElement.GetProperty("pools");
                foreach (var figId in new[] { "claude.personal.5h", "claude.personal.7d.scoped-fable" })
                {
                    var p = FindPool(pools, figId);
                    Require(p.GetProperty("poolConfidenceTier").GetString() == "T4"
                            && p.GetProperty("observedAt").ValueKind == JsonValueKind.Null
                            && p.GetProperty("resetsAt").ValueKind == JsonValueKind.Null
                            && p.GetProperty("remainingPercent").ValueKind == JsonValueKind.Null
                            && p.GetProperty("poolRoundUsd").ValueKind == JsonValueKind.Null
                            && p.GetProperty("models").GetArrayLength() == 0
                            && p.GetProperty("unavailableReason").GetString() == UnifiedForecastWireContract.ReasonUnmatched,
                        $"Conflicted Claude '{figId}' must withdraw old models and unverified percentage: {p.GetRawText()}");
                }
            }
        }

        // 8C. is_active marks the current bottleneck. A consumed pool remains real.
        foreach (var (sessionUsed, fableUsed) in new[] { (0d, 0d), (20d, 12d), (103d, 100d) })
        {
            await using var world = await HostWorld.CreateClaudeFixtureAsync(extraTeamAccounts: 0);
            world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            world.ArchivePersonalClaudeJson("backup.prev");
            var inactiveAt = world.Now.AddMinutes(-1);
            world.WritePersonalClaudeSnapshotAndTouch(
                fetchedAt: inactiveAt,
                organization: world.PersonalOrg,
                profileFetchedAt: world.ClaudeProfileFetchedAt,
                includeFiveHour: true, fiveHourActive: false, fiveHourUsed: sessionUsed, resets5h: world.ClaudeReset5h,
                includeWeeklyAll: true, weeklyActive: true, weeklyUsed: 10.0, resets7d: world.ClaudeReset7d,
                includeFable: true, fableActive: false, fableUsed: fableUsed, resetsFable: world.ClaudeReset7d);
            await world.ClaudeSignals!.RunOnceAsync();

            await world.RefreshAsync("claude");
            var (doc, json) = await GetOkWireAsync(world.Client, "?provider=claude&slot=personal", "claude", world.Sentinels);
            using (doc)
            {
                var pools = doc.RootElement.GetProperty("pools");
                var ids = EnumerateFigureIds(pools);
                foreach (var (id, used) in new[] { ("claude.personal.5h", sessionUsed), ("claude.personal.7d.scoped-fable", fableUsed) })
                {
                    if (used == 0)
                        Require(!ids.Contains(id), $"Unused inactive pool {id} must stay withdrawn: {json}");
                    else
                    {
                        var p = FindPool(pools, id);
                        Require(Math.Abs(p.GetProperty("remainingPercent").GetDouble() - Math.Max(0, 100 - used)) < 1e-6,
                            $"Consumed pool {id} must keep its official reading even if not limiting: {json}");
                        if (used >= 100)
                            Require(p.GetProperty("models").EnumerateArray().All(m => m.GetProperty("leftTokens").GetInt64() == 0),
                                $"Exhausted pool {id} cannot still have available tokens.");
                    }
                }
                Require(FindPool(pools, "claude.personal.7d").GetProperty("remainingPercent").GetDouble() == 90,
                    $"The shared weekly reading must remain unchanged: {json}");
            }
        }

        // 8D. Organization switch (Org 1 -> Org 2) and multi-org conflict withdraw old Org 1 ordinary & Fable calibrated models:
        await using (var world = await HostWorld.CreateClaudeFixtureAsync(extraTeamAccounts: 0))
        {
            world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            world.ArchivePersonalClaudeJson("backup.prev");
            string newOrg = Guid.NewGuid().ToString();
            var switchAt = world.Now.AddMinutes(-1);
            world.WritePersonalClaudeSnapshotAndTouch(
                fetchedAt: switchAt,
                organization: newOrg,
                profileFetchedAt: switchAt.AddSeconds(-10),
                includeFiveHour: false, fiveHourActive: false, fiveHourUsed: 0.0, resets5h: null,
                includeWeeklyAll: true, weeklyActive: true, weeklyUsed: 10.0, resets7d: world.ClaudeReset7d,
                includeFable: false, fableActive: false, fableUsed: 0.0, resetsFable: null);
            await world.ClaudeSignals!.RunOnceAsync();

            var extraSentinels = world.Sentinels.Concat([newOrg, ClaudeQuotaSignalKeys.Hash(newOrg)!]).ToArray();
            await world.RefreshAsync("claude");
            var (doc, json) = await GetOkWireAsync(world.Client, "?provider=claude&slot=personal", "claude", extraSentinels);
            using (doc)
            {
                var pools = doc.RootElement.GetProperty("pools");
                var ids = EnumerateFigureIds(pools);
                Require(!ids.Contains("claude.personal.5h") && !ids.Contains("claude.personal.7d.scoped-fable"),
                    $"Org switch must withdraw old org's 5h and Fable calibrated pools, got [{string.Join(", ", ids)}]: {json}");
                var wk = FindPool(pools, "claude.personal.7d");
                Require(wk.GetProperty("poolConfidenceTier").GetString() == "T4"
                        && Math.Abs(wk.GetProperty("remainingPercent").GetDouble() - 90.0) <= 1e-6
                        && wk.GetProperty("models").GetArrayLength() == 0,
                    $"New org weekly pool must be T4 without inheriting old org calibration: {wk.GetRawText()}");
            }

            // Even when the new org subsequently reports active 5h and Fable pools, neither may inherit old org calibration.
            var switchAt2 = world.Now.AddSeconds(-30);
            world.WritePersonalClaudeSnapshotAndTouch(
                fetchedAt: switchAt2,
                organization: newOrg,
                profileFetchedAt: switchAt.AddSeconds(-10),
                includeFiveHour: true, fiveHourActive: true, fiveHourUsed: 12.0, resets5h: world.ClaudeReset5h,
                includeWeeklyAll: true, weeklyActive: true, weeklyUsed: 10.0, resets7d: world.ClaudeReset7d,
                includeFable: true, fableActive: true, fableUsed: 8.0, resetsFable: world.ClaudeReset7d);
            await world.ClaudeSignals!.RunOnceAsync();

            var (doc2, _) = await GetOkWireAsync(world.Client, "?provider=claude&slot=personal", "claude", extraSentinels);
            using (doc2)
            {
                var pools = doc2.RootElement.GetProperty("pools");
                var p5h = FindPool(pools, "claude.personal.5h");
                var pFable = FindPool(pools, "claude.personal.7d.scoped-fable");
                Require(p5h.GetProperty("poolConfidenceTier").GetString() == "T4"
                        && Math.Abs(p5h.GetProperty("remainingPercent").GetDouble() - 88.0) <= 1e-6
                        && p5h.GetProperty("models").GetArrayLength() == 0,
                    $"New org 5h pool must remain uncalibrated T4 without inheriting old org calibration: {p5h.GetRawText()}");
                Require(pFable.GetProperty("poolConfidenceTier").GetString() == "T4"
                        && Math.Abs(pFable.GetProperty("remainingPercent").GetDouble() - 92.0) <= 1e-6
                        && pFable.GetProperty("models").GetArrayLength() == 0,
                    $"New org Fable scoped pool must remain uncalibrated T4 without inheriting old org calibration: {pFable.GetRawText()}");
            }
        }

        // Multi-org conflict: same account simultaneously logged into Org 1 and Org 2 across two instances -> pools withdrawn.
        await using (var multiOrgWorld = await HostWorld.CreateClaudeMultiOrgConflictFixtureAsync())
        {
            multiOrgWorld.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            var (doc, json) = await GetOkWireAsync(multiOrgWorld.Client, "?provider=claude", "claude", multiOrgWorld.Sentinels);
            using (doc)
            {
                Require(doc.RootElement.GetProperty("pools").GetArrayLength() == 0,
                    $"Multi-org Claude account conflict must withdraw all pools, got: {json}");
            }
        }

        // 8E. slot=selected coverage: 0 candidates -> empty, 1 candidate -> selected pools (omitted from default query),
        //     2+ candidates -> empty (ambiguous selected login never projected).
        await using (var zeroSel = await HostWorld.CreateClaudeFixtureAsync(extraTeamAccounts: 0))
        {
            zeroSel.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            var (defDoc, _) = await GetOkWireAsync(zeroSel.Client, "?provider=claude", "claude", zeroSel.Sentinels);
            using (defDoc)
            {
                foreach (var p in defDoc.RootElement.GetProperty("pools").EnumerateArray())
                    Require(p.GetProperty("slot").GetString() != "selected", "Default Claude query must never include selected.");
            }

            var (selDoc, _) = await GetOkWireAsync(zeroSel.Client, "?provider=claude&slot=selected", "claude", zeroSel.Sentinels);
            using (selDoc)
            {
                Require(selDoc.RootElement.GetProperty("pools").GetArrayLength() == 0,
                    "slot=selected with 0 extra candidates must return empty pools[].");
            }
        }

        await using (var oneSel = await HostWorld.CreateClaudeFixtureAsync(extraTeamAccounts: 1))
        {
            oneSel.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            await oneSel.RefreshAsync("claude");
            var (defDoc, _) = await GetOkWireAsync(oneSel.Client, "?provider=claude", "claude", oneSel.Sentinels);
            using (defDoc)
            {
                foreach (var p in defDoc.RootElement.GetProperty("pools").EnumerateArray())
                    Require(p.GetProperty("slot").GetString() != "selected",
                        "Default Claude query must exclude slot=selected even when a unique selected login exists.");
            }

            var (selDoc, selJson) = await GetOkWireAsync(oneSel.Client, "?provider=claude&slot=selected", "claude", oneSel.Sentinels);
            using (selDoc)
            {
                var selPools = selDoc.RootElement.GetProperty("pools");
                var selIds = EnumerateFigureIds(selPools);
                Require(selPools.GetArrayLength() == 2
                        && selIds.Contains("claude.selected.5h")
                        && selIds.Contains("claude.selected.7d"),
                    $"slot=selected with 1 unique candidate must project selected pools, got [{string.Join(", ", selIds)}]: {selJson}");
                foreach (var p in selPools.EnumerateArray())
                    Require(p.GetProperty("slot").GetString() == "selected", "slot=selected returned non-selected pool.");
            }
        }

        await using (var twoSel = await HostWorld.CreateClaudeFixtureAsync(extraTeamAccounts: 2))
        {
            twoSel.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            var (selDoc, _) = await GetOkWireAsync(twoSel.Client, "?provider=claude&slot=selected", "claude", twoSel.Sentinels);
            using (selDoc)
            {
                Require(selDoc.RootElement.GetProperty("pools").GetArrayLength() == 0,
                    "slot=selected with 2+ candidates must return empty pools[] rather than picking arbitrarily.");
            }
        }

        // 8F (P2-1). Claude native collector health (degraded / error / log backlog) + 15-minute freshness
        //            boundary with ZERO new writes (covering both ordinary pools and Fable scoped, including idle no-reset).
        await using (var world = await HostWorld.CreateClaudeFixtureAsync(extraTeamAccounts: 0))
        {
            world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;

            // Warm cache while collector is healthy; verify ordinary 5h and Fable scoped are calibrated.
            await world.RefreshAsync("claude");
            var (healthyDoc, _) = await GetOkWireAsync(world.Client, "?provider=claude&slot=personal", "claude", world.Sentinels);
            using (healthyDoc)
            {
                var pools = healthyDoc.RootElement.GetProperty("pools");
                Require(FindPool(pools, "claude.personal.5h").GetProperty("poolConfidenceTier").GetString() is "T1" or "T2" or "T3"
                        && FindPool(pools, "claude.personal.7d.scoped-fable").GetProperty("poolConfidenceTier").GetString() is "T1" or "T2" or "T3",
                    "8F precondition: expected calibrated ordinary 5h and Fable scoped pools.");
            }

            // (a1) Collector transitions healthy -> state="degraded" ONLY (LastError=null, LastPassAt valid, logs caught up):
            //      MUST NOT hit warm cache AND MUST NOT cold-fit on old bindings -> ordinary & Fable withdrawn.
            world.SetClaudeCollectorStatus(state: "degraded", lastError: null, logsCaughtUp: true, clearLastPassAt: false);
            var (degradedWarmDoc, degradedWarmJson) = await GetOkWireAsync(world.Client, "?provider=claude&slot=personal", "claude", world.Sentinels);
            using (degradedWarmDoc)
            {
                Require(degradedWarmDoc.RootElement.GetProperty("pools").GetArrayLength() == 0,
                    $"Degraded Claude collector must not reuse warm cache; ordinary & Fable must withdraw: {degradedWarmJson}");
            }
            await world.RefreshAsync("claude");
            var (degradedColdDoc, degradedColdJson) = await GetOkWireAsync(world.Client, "?provider=claude&slot=personal", "claude", world.Sentinels);
            using (degradedColdDoc)
            {
                Require(degradedColdDoc.RootElement.GetProperty("pools").GetArrayLength() == 0,
                    $"Degraded Claude collector cold read must not fit on old bindings: {degradedColdJson}");
            }

            // (a2) ONLY LastError non-null (State remains "watching", LastPassAt valid, logs caught up):
            //      warm cache first, then flip ONLY LastError -> MUST withdraw both warm & cold!
            world.SetClaudeCollectorStatus(state: "watching", lastError: null, logsCaughtUp: true, clearLastPassAt: false);
            using (var rewarm1 = (await GetOkWireAsync(world.Client, "?provider=claude&slot=personal", "claude", world.Sentinels)).Doc)
            {
                Require(rewarm1.RootElement.GetProperty("pools").GetArrayLength() >= 2, "Expected warm Claude pools before error-only test.");
            }
            world.SetClaudeCollectorStatus(state: "watching", lastError: "IOException", logsCaughtUp: true, clearLastPassAt: false);
            var (errOnlyWarmDoc, errOnlyWarmJson) = await GetOkWireAsync(world.Client, "?provider=claude&slot=personal", "claude", world.Sentinels);
            using (errOnlyWarmDoc)
            {
                Require(errOnlyWarmDoc.RootElement.GetProperty("pools").GetArrayLength() == 0,
                    $"Claude collector with LastError != null (while watching) must withdraw warm cache: {errOnlyWarmJson}");
            }
            await world.RefreshAsync("claude");
            var (errOnlyColdDoc, errOnlyColdJson) = await GetOkWireAsync(world.Client, "?provider=claude&slot=personal", "claude", world.Sentinels);
            using (errOnlyColdDoc)
            {
                Require(errOnlyColdDoc.RootElement.GetProperty("pools").GetArrayLength() == 0,
                    $"Claude collector with LastError != null (while watching) must withdraw cold read: {errOnlyColdJson}");
            }

            // (a3) ONLY LastPassAt == null (State remains "watching", LastError == null, logs caught up):
            //      warm cache first, then clear ONLY LastPassAt -> MUST withdraw both warm & cold!
            world.SetClaudeCollectorStatus(state: "watching", lastError: null, logsCaughtUp: true, clearLastPassAt: false);
            using (var rewarm2 = (await GetOkWireAsync(world.Client, "?provider=claude&slot=personal", "claude", world.Sentinels)).Doc)
            {
                Require(rewarm2.RootElement.GetProperty("pools").GetArrayLength() >= 2, "Expected warm Claude pools before LastPassAt-null test.");
            }
            world.SetClaudeCollectorStatus(state: "watching", lastError: null, logsCaughtUp: true, clearLastPassAt: true);
            var (noPassWarmDoc, noPassWarmJson) = await GetOkWireAsync(world.Client, "?provider=claude&slot=personal", "claude", world.Sentinels);
            using (noPassWarmDoc)
            {
                Require(noPassWarmDoc.RootElement.GetProperty("pools").GetArrayLength() == 0,
                    $"Claude collector with LastPassAt == null (while watching) must withdraw warm cache: {noPassWarmJson}");
            }
            await world.RefreshAsync("claude");
            var (noPassColdDoc, noPassColdJson) = await GetOkWireAsync(world.Client, "?provider=claude&slot=personal", "claude", world.Sentinels);
            using (noPassColdDoc)
            {
                Require(noPassColdDoc.RootElement.GetProperty("pools").GetArrayLength() == 0,
                    $"Claude collector with LastPassAt == null (while watching) must withdraw cold read: {noPassColdJson}");
            }

            // (b) ONLY log backlog (CaughtUp = false; State="watching", LastError=null, LastPassAt valid):
            world.SetClaudeCollectorStatus(state: "watching", lastError: null, logsCaughtUp: false, clearLastPassAt: false);
            var (backlogDoc, backlogJson) = await GetOkWireAsync(world.Client, "?provider=claude&slot=personal", "claude", world.Sentinels);
            using (backlogDoc)
            {
                Require(backlogDoc.RootElement.GetProperty("pools").GetArrayLength() == 0,
                    $"Claude collector with uncaught-up log backlog must withdraw ordinary & Fable pools: {backlogJson}");
            }

            // Restore healthy -> immediate recovery without manual cache clear.
            world.SetClaudeCollectorStatus(state: "watching", lastError: null, logsCaughtUp: true, clearLastPassAt: false);
            await world.RefreshAsync("claude");
            var (recoveredDoc, _) = await GetOkWireAsync(world.Client, "?provider=claude&slot=personal", "claude", world.Sentinels);
            using (recoveredDoc)
            {
                var pools = recoveredDoc.RootElement.GetProperty("pools");
                Require(FindPool(pools, "claude.personal.5h").GetProperty("poolConfidenceTier").GetString() is "T1" or "T2" or "T3"
                        && FindPool(pools, "claude.personal.7d.scoped-fable").GetProperty("poolConfidenceTier").GetString() is "T1" or "T2" or "T3",
                    "Recovered healthy Claude collector must restore calibrated ordinary & Fable pools.");
            }

            // (c) Idle 0% no-reset ordinary 5h & Fable scoped crossing the 15-minute freshness boundary
            //     between background fits (t0 + 14m58s -> t0 + 15m02s, ZERO new DB writes!):
            world.ArchivePersonalClaudeJson("backup.fresh");
            var idleAt = world.Now.AddMinutes(-1);
            world.WritePersonalClaudeSnapshotAndTouch(
                fetchedAt: idleAt,
                organization: world.PersonalOrg,
                profileFetchedAt: world.ClaudeProfileFetchedAt,
                includeFiveHour: true, fiveHourActive: true, fiveHourUsed: 0.0, resets5h: null,
                includeWeeklyAll: true, weeklyActive: true, weeklyUsed: 10.0, resets7d: world.ClaudeReset7d,
                includeFable: true, fableActive: true, fableUsed: 0.0, resetsFable: null);
            await world.ClaudeSignals!.RunOnceAsync();

            var syntheticNow = idleAt.AddMinutes(14).AddSeconds(58);
            world.Host.UnifiedForecastClock = () => syntheticNow;
            try
            {
                // At +14m58s: both idle ordinary 5h and idle Fable scoped are fresh (100% remaining, T4) and cached!
                var (freshIdleDoc, _) = await GetOkWireAsync(world.Client, "?provider=claude&slot=personal", "claude", world.Sentinels);
                using (freshIdleDoc)
                {
                    var pools = freshIdleDoc.RootElement.GetProperty("pools");
                    foreach (var figId in new[] { "claude.personal.5h", "claude.personal.7d.scoped-fable" })
                    {
                        var p = FindPool(pools, figId);
                        Require(p.GetProperty("poolConfidenceTier").GetString() == "T4"
                                && p.GetProperty("observedAt").ValueKind == JsonValueKind.String
                                && p.GetProperty("resetsAt").ValueKind == JsonValueKind.Null
                                && Math.Abs(p.GetProperty("remainingPercent").GetDouble() - 100.0) <= 1e-6,
                            $"At +14m58s Claude idle '{figId}' must still be fresh 100%: {p.GetRawText()}");
                    }
                }

                // Advance clock by only 4 seconds (before the next fit) with ZERO new writes -> +15m02s!
                syntheticNow = idleAt.AddMinutes(15).AddSeconds(2);
                var (staleIdleDoc, _) = await GetOkWireAsync(world.Client, "?provider=claude&slot=personal", "claude", world.Sentinels);
                using (staleIdleDoc)
                {
                    var pools = staleIdleDoc.RootElement.GetProperty("pools");
                    foreach (var figId in new[] { "claude.personal.5h", "claude.personal.7d.scoped-fable" })
                    {
                        var p = FindPool(pools, figId);
                        Require(p.GetProperty("poolConfidenceTier").GetString() == "T4"
                                && p.GetProperty("observedAt").ValueKind == JsonValueKind.Null
                                && p.GetProperty("resetsAt").ValueKind == JsonValueKind.Null
                                && p.GetProperty("remainingPercent").ValueKind == JsonValueKind.Null
                                && p.GetProperty("models").GetArrayLength() == 0
                                && p.GetProperty("unavailableReason").GetString() == UnifiedForecastWireContract.ReasonNoVerifiedReadings,
                            $"Past 15m freshness boundary (+15m02s, zero writes) Claude idle '{figId}' must withdraw immediately: {p.GetRawText()}");
                    }
                }
            }
            finally
            {
                world.Host.UnifiedForecastClock = null;
            }
        }
    }

    // -------------------------------------------------------------------------
    // Scenario 9 (P1 #3 + read_failed + public model neutralization):
    // Google single grouping authority, zero cross-instance borrowing & no
    // skipping over conflict, single solve per shared group, read_failed -> 503
    // uncached without slot shifting, and real adapter -> HTTP model neutralization
    // -------------------------------------------------------------------------
    public static async Task GoogleGroupingBorrowingSingleSolveReadFailedAndModelNeutralizationSpecsAsync()
    {
        // 9A. 3 matching pairs under non-stitchable labels on instance B:
        //     GoogleQuotaAdapter keeps A and B in distinct groups -> host MUST NOT paste A's forecast onto B.
        await using (var world = await HostWorld.CreateEmptyAsync())
        {
            world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            await world.StopBackgroundAgWorkerAsync();
            string slot = AntigravityObservationStore.SourceSlot(world.Sources.T3Home);
            var (idA, idB) = FindOrderedGooglePair(slot, "ag-nst");
            world.WriteAntigravityT3Settings([idA, idB]);
            await world.SeedGoogleT3TurnsAsync(idA, ["gemini-4-neon", "gemini-4-neon", "gemini-4-neon"], [-20, -14, -8]);

            var reset7d = world.Now.AddDays(6);
            for (int k = 0; k <= 3; k++)
            {
                var at = world.Now.AddMinutes(-24 + k * 6);
                var bWindows = k == 0
                    ? Array.Empty<AgCacheWindow>()
                    : k <= 2
                        ? new AgCacheWindow[]
                        {
                            new(new AgPoolIdentity("Gemini Legacy · Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds), k * 5.0, reset7d)
                        }
                        : new AgCacheWindow[]
                        {
                            new(new AgPoolIdentity("Gemini New · Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds), k * 5.0, reset7d)
                        };

                world.AgStore.Apply(
                    new AgCachePoll([
                        new AgCacheSource(slot, null, [
                            new AgCacheInstance(idA, at, [
                                new AgCacheWindow(new AgPoolIdentity("Gemini Models · Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds), k * 5.0, reset7d)
                            ], []),
                            new AgCacheInstance(idB, k == 0 ? null : at, bWindows, [])
                        ])
                    ], []),
                    default);
            }

            await world.RefreshAsync("google");
            var (doc, json) = await GetOkWireAsync(world.Client, "?provider=google", "google", world.Sentinels);
            using (doc)
            {
                var pools = doc.RootElement.GetProperty("pools");
                var g1 = FindPool(pools, "google.gemini.7d");
                var g2 = FindPool(pools, "google-2.gemini.7d");
                Require(g1.GetProperty("poolConfidenceTier").GetString() is "T1" or "T2" or "T3"
                        && g1.GetProperty("models").GetArrayLength() >= 1,
                    $"Instance A must be calibrated: {g1.GetRawText()}");
                Require(g2.GetProperty("poolConfidenceTier").GetString() == "T4"
                        && g2.GetProperty("poolRoundUsd").ValueKind == JsonValueKind.Null
                        && g2.GetProperty("models").GetArrayLength() == 0
                        && Math.Abs(g2.GetProperty("remainingPercent").GetDouble() - 85.0) <= 1e-6
                        && g2.GetProperty("unavailableReason").GetString() == UnifiedForecastWireContract.ReasonInsufficientInitialEvidence,
                    $"Instance B with non-stitchable labels must stay isolated (T4) and never inherit A's fit: {g2.GetRawText()} ({json})");
            }
        }

        // 9B. Confirmed same-account group where A's 5h is 100% exhausted while B's 5h only has missing,
        //     followed by B receiving valid history + latest conflict (must NEVER borrow A or jump over conflict).
        await using (var world = await HostWorld.CreateEmptyAsync())
        {
            world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            await world.StopBackgroundAgWorkerAsync();
            string slot = AntigravityObservationStore.SourceSlot(world.Sources.T3Home);
            var (idA, idB) = FindOrderedGooglePair(slot, "ag-noborrow");
            world.WriteAntigravityT3Settings([idA, idB]);
            await world.SeedGoogleT3TurnsAsync(idA, ["gemini-4-neon", "gemini-4-neon", "gemini-4-neon"], [-20, -14, -8]);

            var reset7d = world.Now.AddDays(6);
            var reset5h = world.Now.AddHours(4);
            for (int k = 0; k <= 3; k++)
            {
                var at = world.Now.AddMinutes(-24 + k * 6);
                var aWindows = new List<AgCacheWindow>
                {
                    new(new AgPoolIdentity("Gemini Models · Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds), k * 5.0, reset7d)
                };
                var bWindows = new List<AgCacheWindow>
                {
                    new(new AgPoolIdentity("Gemini Models · Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds), k * 5.0, reset7d)
                };
                if (k == 3)
                {
                    aWindows.Add(new(new AgPoolIdentity("Gemini Models · 5-hour", "Gemini Models", GoogleQuotaAdapter.FiveHourWindowSeconds), 100.0, reset5h));
                    bWindows.Add(new(new AgPoolIdentity("Gemini Models · 5-hour", "Gemini Models", GoogleQuotaAdapter.FiveHourWindowSeconds), null, reset5h));
                }

                world.AgStore.Apply(
                    new AgCachePoll([
                        new AgCacheSource(slot, null, [
                            new AgCacheInstance(idA, at, aWindows, []),
                            new AgCacheInstance(idB, at, bWindows, [])
                        ])
                    ], []),
                    default);
            }

            await world.RefreshAsync("google");
            var (docMissing, _) = await GetOkWireAsync(world.Client, "?provider=google", "google", world.Sentinels);
            using (docMissing)
            {
                var pools = docMissing.RootElement.GetProperty("pools");
                var a5h = FindPool(pools, "google.gemini.5h");
                var b5h = FindPool(pools, "google-2.gemini.5h");
                Require(a5h.GetProperty("observedAt").ValueKind == JsonValueKind.String
                        && Math.Abs(a5h.GetProperty("remainingPercent").GetDouble() - 0.0) <= 1e-6,
                    $"Instance A exhausted 5h must report 0% remaining: {a5h.GetRawText()}");
                Require(b5h.GetProperty("poolConfidenceTier").GetString() == "T4"
                        && b5h.GetProperty("observedAt").ValueKind == JsonValueKind.Null
                        && b5h.GetProperty("resetsAt").ValueKind == JsonValueKind.Null
                        && b5h.GetProperty("remainingPercent").ValueKind == JsonValueKind.Null
                        && b5h.GetProperty("models").GetArrayLength() == 0
                        && b5h.GetProperty("unavailableReason").GetString() == UnifiedForecastWireContract.ReasonNoVerifiedReadings,
                    $"Instance B with missing 5h must never borrow A's timestamp, reset, or 0%: {b5h.GetRawText()}");
            }

            // Now add a valid 5h history point on B followed by two conflicting rows at the latest timestamp:
            // B MUST return T4 unmatched (null) and NEVER fall back across the latest conflict to prior history.
            var histAt = world.Now.AddMinutes(-4);
            var conflictAt = world.Now.AddMinutes(-2);
            var wkAt = world.Now.AddMinutes(-6);
            void ApplyB5h(DateTimeOffset at, double used)
            {
                world.AgStore.Apply(
                    new AgCachePoll([
                        new AgCacheSource(slot, null, [
                            new AgCacheInstance(idA, wkAt, [
                                new AgCacheWindow(new AgPoolIdentity("Gemini Models · Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds), 15.0, reset7d),
                                new AgCacheWindow(new AgPoolIdentity("Gemini Models · 5-hour", "Gemini Models", GoogleQuotaAdapter.FiveHourWindowSeconds), 100.0, reset5h)
                            ], []),
                            new AgCacheInstance(idB, at, [
                                new AgCacheWindow(new AgPoolIdentity("Gemini Models · Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds), 15.0, reset7d),
                                new AgCacheWindow(new AgPoolIdentity("Gemini Models · 5-hour", "Gemini Models", GoogleQuotaAdapter.FiveHourWindowSeconds), used, reset5h)
                            ], [])
                        ])
                    ], []),
                    default);
            }

            ApplyB5h(histAt, 40.0);
            ApplyB5h(conflictAt, 50.0);
            ApplyB5h(conflictAt, 75.0);

            await world.RefreshAsync("google");
            var (docConflict, _) = await GetOkWireAsync(world.Client, "?provider=google", "google", world.Sentinels);
            using (docConflict)
            {
                var b5h = FindPool(docConflict.RootElement.GetProperty("pools"), "google-2.gemini.5h");
                Require(b5h.GetProperty("poolConfidenceTier").GetString() == "T4"
                        && b5h.GetProperty("observedAt").ValueKind == JsonValueKind.Null
                        && b5h.GetProperty("resetsAt").ValueKind == JsonValueKind.Null
                        && b5h.GetProperty("remainingPercent").ValueKind == JsonValueKind.Null
                        && b5h.GetProperty("models").GetArrayLength() == 0
                        && b5h.GetProperty("unavailableReason").GetString() == UnifiedForecastWireContract.ReasonUnmatched,
                    $"Latest conflict on B's 5h must not skip back to historical 40% point: {b5h.GetRawText()}");
            }
        }

        // 9C. Confirmed same-account group with staggered 20% and 21% latest weekly readings:
        //     engine MUST solve the shared group EXACTLY ONCE and scale leftUsd/leftTokens per slot.
        await using (var world = await HostWorld.CreateEmptyAsync())
        {
            world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            await world.StopBackgroundAgWorkerAsync();
            string slot = AntigravityObservationStore.SourceSlot(world.Sources.T3Home);
            var (idA, idB) = FindOrderedGooglePair(slot, "ag-once");
            world.WriteAntigravityT3Settings([idA, idB]);
            await world.SeedGoogleT3TurnsAsync(idA, ["gemini-4-neon", "gemini-4-neon", "gemini-4-neon", "gemini-4-neon"], [-25, -19, -13, -7]);

            var reset7d = world.Now.AddDays(6);
            for (int k = 0; k <= 3; k++)
            {
                var at = world.Now.AddMinutes(-28 + k * 6);
                world.AgStore.Apply(
                    new AgCachePoll([
                        new AgCacheSource(slot, null, [
                            new AgCacheInstance(idA, at, [
                                new AgCacheWindow(new AgPoolIdentity("Gemini Models · Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds), k * 5.0, reset7d)
                            ], []),
                            new AgCacheInstance(idB, at, [
                                new AgCacheWindow(new AgPoolIdentity("Gemini Models · Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds), k * 5.0, reset7d)
                            ], [])
                        ])
                    ], []),
                    default);
            }

            var tA = world.Now.AddMinutes(-4);
            var tB = world.Now.AddMinutes(-2);
            world.AgStore.Apply(
                new AgCachePoll([
                    new AgCacheSource(slot, null, [
                        new AgCacheInstance(idA, tA, [
                            new AgCacheWindow(new AgPoolIdentity("Gemini Models · Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds), 20.0, reset7d)
                        ], []),
                        new AgCacheInstance(idB, world.Now.AddMinutes(-10), [
                            new AgCacheWindow(new AgPoolIdentity("Gemini Models · Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds), 15.0, reset7d)
                        ], [])
                    ])
                ], []),
                default);
            world.AgStore.Apply(
                new AgCachePoll([
                    new AgCacheSource(slot, null, [
                        new AgCacheInstance(idA, tA, [
                            new AgCacheWindow(new AgPoolIdentity("Gemini Models · Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds), 20.0, reset7d)
                        ], []),
                        new AgCacheInstance(idB, tB, [
                            new AgCacheWindow(new AgPoolIdentity("Gemini Models · Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds), 21.0, reset7d)
                        ], [])
                    ])
                ], []),
                default);

            int solveBatchCalls = 0;
            int totalSolvedPoolInputs = 0;
            world.Host.UnifiedForecastPoolsEvaluatedHook = (prov, count) =>
            {
                if (prov == "google")
                {
                    Interlocked.Increment(ref solveBatchCalls);
                    Interlocked.Add(ref totalSolvedPoolInputs, count);
                }
            };

            try
            {
                await world.RefreshAsync("google");
                var (doc, json) = await GetOkWireAsync(world.Client, "?provider=google", "google", world.Sentinels);
                using (doc)
                {
                    Require(Volatile.Read(ref solveBatchCalls) == 1 && Volatile.Read(ref totalSolvedPoolInputs) == 1,
                        $"Shared Google weekly group (20%/21%) must solve EXACTLY ONCE, observed batches={solveBatchCalls}, inputs={totalSolvedPoolInputs}.");

                    var pools = doc.RootElement.GetProperty("pools");
                    var g1 = FindPool(pools, "google.gemini.7d");
                    var g2 = FindPool(pools, "google-2.gemini.7d");
                    Require(g1.GetProperty("observedAt").GetDateTimeOffset() == tA
                            && Math.Abs(g1.GetProperty("remainingPercent").GetDouble() - 80.0) <= 1e-6,
                        $"Slot google must keep A's own timestamp and 80% remaining: {g1.GetRawText()}");
                    Require(g2.GetProperty("observedAt").GetDateTimeOffset() == tB
                            && Math.Abs(g2.GetProperty("remainingPercent").GetDouble() - 79.0) <= 1e-6,
                        $"Slot google-2 must keep B's own timestamp and 79% remaining: {g2.GetRawText()}");

                    var m1 = FindModel(g1.GetProperty("models"), "gemini-4-neon");
                    var m2 = FindModel(g2.GetProperty("models"), "gemini-4-neon");
                    decimal roundUsd = m1.GetProperty("roundUsd").GetProperty("value").GetDecimal();
                    long roundTokens = m1.GetProperty("roundTokens").GetInt64();
                    Require(roundUsd == m2.GetProperty("roundUsd").GetProperty("value").GetDecimal()
                            && roundTokens == m2.GetProperty("roundTokens").GetInt64(),
                        $"Shared group must share identical solved roundUsd/roundTokens: {json}");

                    decimal leftUsd1 = m1.GetProperty("leftUsd").GetDecimal();
                    decimal leftUsd2 = m2.GetProperty("leftUsd").GetDecimal();
                    long leftTok1 = m1.GetProperty("leftTokens").GetInt64();
                    long leftTok2 = m2.GetProperty("leftTokens").GetInt64();
                    Require(leftUsd1 > leftUsd2 && leftTok1 > leftTok2,
                        $"80% slot must exceed 79% slot on leftUsd ({leftUsd1} vs {leftUsd2}) and leftTokens ({leftTok1} vs {leftTok2}).");
                    Require(Math.Abs(leftUsd1 - Math.Round(roundUsd * 0.80m, 2)) <= 0.02m
                            && Math.Abs(leftUsd2 - Math.Round(roundUsd * 0.79m, 2)) <= 0.02m
                            && Math.Abs(leftTok1 - (long)Math.Round(roundTokens * 0.80)) <= 2
                            && Math.Abs(leftTok2 - (long)Math.Round(roundTokens * 0.79)) <= 2,
                        $"Per-slot remaining USD/tokens did not scale accurately from single solved round ({roundUsd}, {roundTokens}).");
                }
            }
            finally
            {
                world.Host.UnifiedForecastPoolsEvaluatedHook = null;
            }
        }

        // 9D. Google read_failed maps to fixed 503 forecast_unavailable, is NEVER cached,
        //     and does NOT let a healthy second source shift forward to steal slot "google".
        await using (var world = await HostWorld.CreateEmptyAsync())
        {
            world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            await world.StopBackgroundAgWorkerAsync();

            // Truly empty store returns 200 with empty pools[].
            var (emptyDoc, _) = await GetOkWireAsync(world.Client, "?provider=google", "google", world.Sentinels);
            using (emptyDoc)
            {
                Require(emptyDoc.RootElement.GetProperty("pools").GetArrayLength() == 0,
                    "Truly empty Google store must return 200 pools:[].");
            }

            string dir1 = Path.Combine(world.Sources.T3Home, "src-one");
            string dir2 = Path.Combine(world.Sources.T3Home, "src-two");
            Directory.CreateDirectory(dir1);
            Directory.CreateDirectory(dir2);
            string slotA = AntigravityObservationStore.SourceSlot(dir1);
            string slotB = AntigravityObservationStore.SourceSlot(dir2);
            string firstSlot = string.CompareOrdinal(slotA, slotB) <= 0 ? slotA : slotB;
            string secondSlot = ReferenceEquals(firstSlot, slotA) ? slotB : slotA;

            var at = world.Now.AddMinutes(-3);
            var reset7d = world.Now.AddDays(5);
            world.AgStore.Apply(
                new AgCachePoll([
                    new AgCacheSource(firstSlot, null, [
                        new AgCacheInstance("ag-first", at, [
                            new AgCacheWindow(new AgPoolIdentity("Gemini Models · Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds), 20.0, reset7d)
                        ], [])
                    ]),
                    new AgCacheSource(secondSlot, null, [
                        new AgCacheInstance("ag-second", at, [
                            new AgCacheWindow(new AgPoolIdentity("Gemini Models · Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds), 35.0, reset7d)
                        ], [])
                    ])
                ], []),
                default);

            string firstDbPath = world.AgStore.DatabasePath(firstSlot);
            await using (var ckConn = new SqliteConnection($"Data Source={firstDbPath};Pooling=False"))
            {
                await ckConn.OpenAsync();
                await using var ckCmd = ckConn.CreateCommand();
                ckCmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                await ckCmd.ExecuteNonQueryAsync();
            }
            byte[] validBackup = await File.ReadAllBytesAsync(firstDbPath);

            // Corrupt source 1 DB -> read_failed must yield 503 (never 200 empty, never shifting ag-second into slot "google")
            // and MUST NOT be cached so restoring the file immediately recovers without manual cache invalidation.
            foreach (var sidecar in new[] { firstDbPath + "-wal", firstDbPath + "-shm" })
            {
                if (File.Exists(sidecar)) File.Delete(sidecar);
            }
            await File.WriteAllBytesAsync(firstDbPath, Encoding.UTF8.GetBytes("CORRUPT_SQLITE_HEADER_SENTINEL_READ_FAILED"));
            using (var failedResp = await world.Client.GetAsync($"{EndpointPath}?provider=google"))
            {
                string body = await failedResp.Content.ReadAsStringAsync();
                Require(failedResp.StatusCode == HttpStatusCode.ServiceUnavailable,
                    $"Google read_failed must return 503, got {(int)failedResp.StatusCode}: {body}");
                AssertNoStorePrivate(failedResp);
                AssertWireError(body, UnifiedForecastWireContract.ErrorForecastUnavailable);
            }

            // Restore DB without clearing unified forecast cache -> must immediately recover to 200 with both slots intact.
            foreach (var sidecar in new[] { firstDbPath + "-wal", firstDbPath + "-shm" })
            {
                if (File.Exists(sidecar)) File.Delete(sidecar);
            }
            await File.WriteAllBytesAsync(firstDbPath, validBackup);
            var (recoveredDoc, _) = await GetOkWireAsync(world.Client, "?provider=google", "google", world.Sentinels);
            using (recoveredDoc)
            {
                var pools = recoveredDoc.RootElement.GetProperty("pools");
                var ids = EnumerateFigureIds(pools);
                Require(ids.Contains("google.gemini.7d") && ids.Contains("google-2.gemini.7d"),
                    $"Restored Google DB must recover both slots without shifting, got [{string.Join(", ", ids)}].");
                var g1 = FindPool(pools, "google.gemini.7d");
                Require(Math.Abs(g1.GetProperty("remainingPercent").GetDouble() - 80.0) <= 1e-6,
                    $"Slot google must belong to ag-first (80%), got: {g1.GetRawText()}");
            }
        }

        // 9E (P2-3). End-to-end real adapter -> engine -> HTTP public model allowlist & custom-suffix neutralization:
        //     - Allows all 3 official rate cards, UnifiedForecastWireSpecs positive examples, and versioned/aliased
        //       public IDs (gpt-5.3-codex-spark, gpt-4o-2024-08-06, gemini-2.0-flash-001);
        //     - Neutralizes custom names even when trailing segments happen to hit modifier words
        //       (gpt-6.3-astra-nova, gemini-4-neon-fast, gemini-4-neon-acme, gemini-4-neon-secretcorp).
        await using (var world = await HostWorld.CreateEmptyAsync())
        {
            world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            await world.StopBackgroundAgWorkerAsync();
            string slot = AntigravityObservationStore.SourceSlot(world.Sources.T3Home);
            world.WriteAntigravityT3Settings(["ag-priv"]);
            await world.SeedGoogleT3TurnsAsync(
                "ag-priv",
                [
                    "gemini-4-neon",
                    "gemini-2.0-flash-001",
                    "gemini-4-neon-fast",
                    "gemini-4-neon-acme",
                    "gemini-4-neon-secretcorp"
                ],
                [-26, -21, -16, -11, -6]);

            var reset7d = world.Now.AddDays(6);
            for (int k = 0; k <= 5; k++)
            {
                var at = world.Now.AddMinutes(-30 + k * 5);
                world.AgStore.Apply(
                    new AgCachePoll([
                        new AgCacheSource(slot, null, [
                            new AgCacheInstance("ag-priv", at, [
                                new AgCacheWindow(new AgPoolIdentity("Gemini Models · Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds), k * 4.0, reset7d)
                            ], [])
                        ])
                    ], []),
                    default);
            }

            var sentinels = world.Sentinels.Concat(
                ["acme", "secretcorp", "gemini-4-neon-fast", "gemini-4-neon-acme", "gemini-4-neon-secretcorp"]).ToArray();
            await world.RefreshAsync("google");
            var (doc, json) = await GetOkWireAsync(world.Client, "?provider=google", "google", sentinels);
            using (doc)
            {
                var g1 = FindPool(doc.RootElement.GetProperty("pools"), "google.gemini.7d");
                var models = g1.GetProperty("models");
                Require(HasModel(models, "gemini-4-neon")
                        && HasModel(models, "gemini-2.0-flash-001")
                        && HasModel(models, "model-1")
                        && HasModel(models, "model-2")
                        && HasModel(models, "model-3")
                        && !HasModel(models, "gemini-4-neon-fast")
                        && !HasModel(models, "gemini-4-neon-acme")
                        && !HasModel(models, "gemini-4-neon-secretcorp"),
                    $"Google adapter->HTTP must keep gemini-4-neon & gemini-2.0-flash-001 and neutralize gemini-4-neon-fast/acme/secretcorp: {json}");
            }

            // End-to-end OpenAI real adapter -> engine -> HTTP with gpt-5.3-codex-spark, gpt-4o-2024-08-06,
            // and unconfirmed/invalid-calendar names gpt-4o-nova & gpt-4o-2024-02-31 (must neutralize to model-N!).
            string oaAcct = CodexRateLimitObservationExtractor.AccountScopeHash("SENTINEL_OA_MODEL_ALLOWLIST");
            await world.SeedOpenAiCalibratedSeriesAsync(
                oaAcct,
                sessionId: "oa-model-allowlist-sess",
                plan: "pro",
                reset7d: world.Now.AddDays(5),
                source: CodexRateLimitObservationSources.CodexAppServer,
                stepUsdMultiplier: 1,
                insertQuotaSample: true,
                stepModels: new[]
                {
                    CodexRateLedger.Astra63,
                    "gpt-5.3-codex-spark",
                    "gpt-4o-2024-08-06",
                    "gpt-4o-nova",
                    "gpt-4o-2024-02-31"
                });

            var oaSentinels = new[] { oaAcct, "gpt-4o-nova", "gpt-4o-2024-02-31" };
            await world.RefreshAsync("openai");
            var (oaDoc, oaJson) = await GetOkWireAsync(world.Client, "?provider=openai", "openai", oaSentinels);
            using (oaDoc)
            {
                var p7d = FindPool(oaDoc.RootElement.GetProperty("pools"), "openai.7d");
                var models = p7d.GetProperty("models");
                Require(HasModel(models, CodexRateLedger.Astra63)
                        && HasModel(models, "gpt-5.3-codex-spark")
                        && HasModel(models, "gpt-4o-2024-08-06")
                        && HasModel(models, "model-1")
                        && HasModel(models, "model-2")
                        && !HasModel(models, "gpt-4o-nova")
                        && !HasModel(models, "gpt-4o-2024-02-31"),
                    $"OpenAI adapter->HTTP must keep gpt-5.3-codex-spark & gpt-4o-2024-08-06 and neutralize gpt-4o-nova & gpt-4o-2024-02-31: {oaJson}");
            }

            // Verify all 3 official rate cards + closed public base allowlist & valid calendar dates pass
            // while arbitrary version+family combinations and invalid calendar dates fail closed.
            var rateCardDate = new DateTimeOffset(CodexRateLedger.CheckedOn.Year, CodexRateLedger.CheckedOn.Month, CodexRateLedger.CheckedOn.Day, 0, 0, 0, TimeSpan.Zero);
            foreach (var oaModel in CodexRateLedger.StandardModels(rateCardDate, "pro")
                .Concat(CodexRateLedger.October.Keys)
                .Concat(CodexRateLedger.August.Keys)
                .Concat(["gpt-6.4-astra", "gpt-6.4-preview", "gpt-7-nova", "gpt-5.3-codex-spark", "gpt-4o-2024-08-06", "o3-mini", "o3"])
                .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string expected = oaModel.ToLowerInvariant();
                string actual = UnifiedForecastWireProjector.SanitizePublicModelId(oaModel, "openai", 7);
                Require(actual == expected, $"Official/public OpenAI model '{oaModel}' was unexpectedly altered to '{actual}'.");
            }
            foreach (var claudeModel in new[]
            {
                "claude-fable-5-2", "claude-mythos-5-2", "claude-fable-5-1", "claude-mythos-5-1", "claude-fable-5", "claude-mythos-5",
                "claude-opus-5-6", "claude-opus-5-5", "claude-opus-5", "claude-opus-4-8", "claude-opus-4-7", "claude-opus-4-6",
                "claude-opus-4-5", "claude-opus-4-1", "claude-opus-4", "claude-sonnet-5-5", "claude-sonnet-5",
                "claude-sonnet-4-6", "claude-sonnet-4-5", "claude-sonnet-4", "claude-3-7-sonnet",
                "claude-haiku-5-5", "claude-haiku-4-5", "claude-3-5-haiku", "claude-opus-5-7"
            })
            {
                string actual = UnifiedForecastWireProjector.SanitizePublicModelId(claudeModel, "claude", 7);
                Require(actual == claudeModel, $"Official/public Claude model '{claudeModel}' was unexpectedly altered to '{actual}'.");
            }
            foreach (var googleModel in GoogleGeminiRateCard.All.Keys
                .Concat(["gemini-2.0-flash-001", "gemini-2.0-flash-lite-001", "gemini-2.5-flash-lite", "gemini-4-hydrogen", "gemini-helium"]))
            {
                string actual = UnifiedForecastWireProjector.SanitizePublicModelId(googleModel, "google", 7);
                Require(actual == googleModel, $"Official/public Google model '{googleModel}' was unexpectedly altered to '{actual}'.");
            }
            foreach (var (customModel, provider) in new (string, string)[]
            {
                ("gpt-4o-nova", "openai"),
                ("gpt-4o-2024-02-31", "openai"),
                ("gpt-4o-2025-02-29", "openai"),
                ("gpt-4-astra", "openai"),
                ("gpt-6.3-astra-nova", "openai"),
                ("gpt-6.3-astra-pro", "openai"),
                ("gpt-6.3-astra-fast", "openai"),
                ("gemini-4-neon-fast", "google"),
                ("gemini-4-neon-lite", "google"),
                ("gemini-4-neon-acme", "google"),
                ("gemini-4-flash-2024-02-31", "google"),
                ("gemini-9-neon", "google"),
                ("claude-sonnet-4-5-20240231", "claude"),
                ("claude-sonnet-4-5@20240231", "claude"),
                ("claude-opus-9-9", "claude"),
                ("claude-opus-5-6-fast", "claude"),
                ("claude-opus-5-6-pro", "claude")
            })
            {
                string actual = UnifiedForecastWireProjector.SanitizePublicModelId(customModel, provider, 9);
                Require(actual == "model-9", $"Unconfirmed or invalid-calendar model '{customModel}' ({provider}) must neutralize to 'model-9', got '{actual}'.");
            }
        }

        // 9F-i (P1-3). Non-Gemini standard-duration instance ("Claude and GPT" 5h) MUST occupy slot 1 ("google")
        //              matching QuotaFigures.cs:109, so Instance B (Gemini 7d) is google-2.gemini.7d in BOTH
        //              Overview and UnifiedForecast, slot=google-2 returns B, and slot=google does NOT steal B.
        await using (var world = await HostWorld.CreateEmptyAsync())
        {
            world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            await world.StopBackgroundAgWorkerAsync(keepOverviewGoogleReader: true);
            string slot = AntigravityObservationStore.SourceSlot(world.Sources.T3Home);
            string idOther = "ag-a-other";
            string idGemini = "ag-b-gemini";
            world.WriteAntigravityT3Settings([idOther, idGemini]);
            await world.SeedGoogleT3TurnsAsync(idGemini, ["gemini-4-neon", "gemini-4-neon", "gemini-4-neon"], [-20, -14, -8]);

            var reset5h = world.Now.AddHours(4);
            var reset7d = world.Now.AddDays(6);
            for (int k = 0; k <= 3; k++)
            {
                var at = world.Now.AddMinutes(-24 + k * 6);
                world.AgStore.Apply(
                    new AgCachePoll([
                        new AgCacheSource(slot, null, [
                            new AgCacheInstance(idOther, at, [
                                new AgCacheWindow(new AgPoolIdentity("Claude and GPT · 5-hour", "Claude and GPT", GoogleQuotaAdapter.FiveHourWindowSeconds), k * 10.0, reset5h)
                            ], []),
                            new AgCacheInstance(idGemini, at, [
                                new AgCacheWindow(new AgPoolIdentity("Gemini Models · Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds), k * 5.0, reset7d)
                            ], [])
                        ])
                    ], []),
                    default);
            }

            // Warm Overview and inspect its exact Google QuotaFigure IDs.
            var overviewFigures = await world.WarmOverviewQuotaFiguresAsync();
            var ovOther = overviewFigures.FirstOrDefault(f => f.GetProperty("id").GetString() == "google.other.5h.claude-and-gpt");
            var ovGemini = overviewFigures.FirstOrDefault(f => f.GetProperty("id").GetString() == "google-2.gemini.7d");
            Require(ovOther.ValueKind == JsonValueKind.Object && ovGemini.ValueKind == JsonValueKind.Object,
                $"Overview must assign A=google.other.5h.claude-and-gpt and B=google-2.gemini.7d.");

            await world.RefreshAsync("google");
            var (allDoc, allJson) = await GetOkWireAsync(world.Client, "?provider=google", "google", world.Sentinels);
            using (allDoc)
            {
                var pools = allDoc.RootElement.GetProperty("pools");
                var ids = EnumerateFigureIds(pools);
                Require(ids.SequenceEqual(new[] { "google-2.gemini.7d" }),
                    $"UnifiedForecast must align B to google-2.gemini.7d (never shifting to google.gemini.7d), got [{string.Join(", ", ids)}]: {allJson}");
                var bPool = FindPool(pools, "google-2.gemini.7d");
                Require(bPool.GetProperty("slot").GetString() == "google-2"
                        && bPool.GetProperty("poolConfidenceTier").GetString() is "T1" or "T2" or "T3"
                        && Math.Abs(bPool.GetProperty("remainingPercent").GetDouble() - 85.0) <= 1e-6,
                    $"Unexpected google-2.gemini.7d pool: {bPool.GetRawText()}");
            }

            var (slot1Doc, _) = await GetOkWireAsync(world.Client, "?provider=google&slot=google", "google", world.Sentinels);
            using (slot1Doc)
            {
                Require(slot1Doc.RootElement.GetProperty("pools").GetArrayLength() == 0,
                    "slot=google belongs to non-Gemini instance A and must NOT hijack Gemini instance B.");
            }

            var (slot2Doc, _) = await GetOkWireAsync(world.Client, "?provider=google&slot=google-2", "google", world.Sentinels);
            using (slot2Doc)
            {
                var pools = slot2Doc.RootElement.GetProperty("pools");
                Require(pools.GetArrayLength() == 1
                        && pools[0].GetProperty("figureId").GetString() == "google-2.gemini.7d"
                        && pools[0].GetProperty("models").GetArrayLength() >= 1,
                    "slot=google-2 must return calibrated Gemini instance B.");
            }
        }

        // 9F-ii (P1-3). Historical Google owner order retention (QuotaFigureBook.cs:192):
        //               establish b and c first, then add alphabetically-earlier a -> a MUST stay slot 3
        //               (google-3.gemini.7d), matching Overview figure IDs, single-slot responses, and USD amounts.
        await using (var world = await HostWorld.CreateEmptyAsync())
        {
            world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            await world.StopBackgroundAgWorkerAsync(keepOverviewGoogleReader: true);
            string slot = AntigravityObservationStore.SourceSlot(world.Sources.T3Home);
            string idA = "ag-slot-a";
            string idB = "ag-slot-b";
            string idC = "ag-slot-c";
            var resetA = world.Now.AddDays(3);
            var resetB = world.Now.AddDays(5);
            var resetC = world.Now.AddDays(4);

            // Phase 1: Establish b (1x spend, 20% used -> 80% rem) and c (3x spend, 40% used -> 60% rem).
            world.WriteAntigravityT3Settings([idB, idC]);
            await world.SeedMultiInstanceGoogleT3TurnsAsync(new (string, IReadOnlyList<string>, IReadOnlyList<int>, long)[]
            {
                (idB, new[] { "gemini-4-neon", "gemini-4-neon", "gemini-4-neon", "gemini-4-neon" }, new[] { -26, -20, -14, -8 }, 1L),
                (idC, new[] { "gemini-4-neon", "gemini-4-neon", "gemini-4-neon", "gemini-4-neon" }, new[] { -26, -20, -14, -8 }, 3L)
            });

            for (int k = 0; k <= 4; k++)
            {
                var at = world.Now.AddMinutes(-28 + k * 6);
                world.AgStore.Apply(
                    new AgCachePoll([
                        new AgCacheSource(slot, null, [
                            new AgCacheInstance(idB, at, [
                                new AgCacheWindow(new AgPoolIdentity("Gemini Models · Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds), k * 5.0, resetB)
                            ], []),
                            new AgCacheInstance(idC, at, [
                                new AgCacheWindow(new AgPoolIdentity("Gemini Models · Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds), k * 10.0, resetC)
                            ], [])
                        ])
                    ], []),
                    default);
            }

            var ovPhase1 = await world.WarmOverviewQuotaFiguresAsync();
            Require(ovPhase1.Any(f => f.GetProperty("id").GetString() == "google.gemini.7d" && Math.Abs(f.GetProperty("left").GetDouble() - 80.0) <= 1e-6)
                    && ovPhase1.Any(f => f.GetProperty("id").GetString() == "google-2.gemini.7d" && Math.Abs(f.GetProperty("left").GetDouble() - 60.0) <= 1e-6),
                "Phase 1 Overview must assign b=google.gemini.7d (80%) and c=google-2.gemini.7d (60%).");

            decimal bRoundUsd, cRoundUsd;
            await world.RefreshAsync("google");
            var (phase1Doc, _) = await GetOkWireAsync(world.Client, "?provider=google", "google", world.Sentinels);
            using (phase1Doc)
            {
                var pools = phase1Doc.RootElement.GetProperty("pools");
                var pB = FindPool(pools, "google.gemini.7d");
                var pC = FindPool(pools, "google-2.gemini.7d");
                bRoundUsd = FindModel(pB.GetProperty("models"), "gemini-4-neon").GetProperty("roundUsd").GetProperty("value").GetDecimal();
                cRoundUsd = FindModel(pC.GetProperty("models"), "gemini-4-neon").GetProperty("roundUsd").GetProperty("value").GetDecimal();
                Require(bRoundUsd > 0m && cRoundUsd > 0m && bRoundUsd != cRoundUsd,
                    $"Phase 1 b and c must have distinct calibrated roundUsd (b={bRoundUsd}, c={cRoundUsd}).");
            }

            // Phase 2: Add alphabetically-earlier instance a (2x spend, 16% used -> 84% rem).
            world.WriteAntigravityT3Settings([idA, idB, idC]);
            await world.SeedMultiInstanceGoogleT3TurnsAsync(new (string, IReadOnlyList<string>, IReadOnlyList<int>, long)[]
            {
                (idA, new[] { "gemini-4-neon", "gemini-4-neon", "gemini-4-neon", "gemini-4-neon" }, new[] { -26, -20, -14, -8 }, 2L),
                (idB, new[] { "gemini-4-neon", "gemini-4-neon", "gemini-4-neon", "gemini-4-neon" }, new[] { -26, -20, -14, -8 }, 1L),
                (idC, new[] { "gemini-4-neon", "gemini-4-neon", "gemini-4-neon", "gemini-4-neon" }, new[] { -26, -20, -14, -8 }, 3L)
            });

            for (int k = 0; k <= 4; k++)
            {
                var at = world.Now.AddMinutes(-28 + k * 6);
                world.AgStore.Apply(
                    new AgCachePoll([
                        new AgCacheSource(slot, null, [
                            new AgCacheInstance(idA, at, [
                                new AgCacheWindow(new AgPoolIdentity("Gemini Models · Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds), k * 4.0, resetA)
                            ], []),
                            new AgCacheInstance(idB, at, [
                                new AgCacheWindow(new AgPoolIdentity("Gemini Models · Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds), k * 5.0, resetB)
                            ], []),
                            new AgCacheInstance(idC, at, [
                                new AgCacheWindow(new AgPoolIdentity("Gemini Models · Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds), k * 10.0, resetC)
                            ], [])
                        ])
                    ], []),
                    default);
            }

            var ovPhase2 = await world.WarmOverviewQuotaFiguresAsync();
            var ovB = ovPhase2.Single(f => f.GetProperty("id").GetString() == "google.gemini.7d");
            var ovC = ovPhase2.Single(f => f.GetProperty("id").GetString() == "google-2.gemini.7d");
            var ovA = ovPhase2.Single(f => f.GetProperty("id").GetString() == "google-3.gemini.7d");
            Require(Math.Abs(ovB.GetProperty("left").GetDouble() - 80.0) <= 1e-6
                    && Math.Abs(ovC.GetProperty("left").GetDouble() - 60.0) <= 1e-6
                    && Math.Abs(ovA.GetProperty("left").GetDouble() - 84.0) <= 1e-6,
                "Phase 2 Overview must retain b=google (80%), c=google-2 (60%), and place new a=google-3 (84%).");

            await world.RefreshAsync("google");
            var (phase2Doc, phase2Json) = await GetOkWireAsync(world.Client, "?provider=google", "google", world.Sentinels);
            decimal aRoundUsd;
            using (phase2Doc)
            {
                var pools = phase2Doc.RootElement.GetProperty("pools");
                var pB = FindPool(pools, "google.gemini.7d");
                var pC = FindPool(pools, "google-2.gemini.7d");
                var pA = FindPool(pools, "google-3.gemini.7d");
                decimal bRound2 = FindModel(pB.GetProperty("models"), "gemini-4-neon").GetProperty("roundUsd").GetProperty("value").GetDecimal();
                decimal cRound2 = FindModel(pC.GetProperty("models"), "gemini-4-neon").GetProperty("roundUsd").GetProperty("value").GetDecimal();
                aRoundUsd = FindModel(pA.GetProperty("models"), "gemini-4-neon").GetProperty("roundUsd").GetProperty("value").GetDecimal();
                Require(Math.Abs(pB.GetProperty("remainingPercent").GetDouble() - 80.0) <= 1e-6
                        && Math.Abs(pC.GetProperty("remainingPercent").GetDouble() - 60.0) <= 1e-6
                        && Math.Abs(pA.GetProperty("remainingPercent").GetDouble() - 84.0) <= 1e-6
                        && bRound2 == bRoundUsd
                        && cRound2 == cRoundUsd
                        && aRoundUsd > 0m && aRoundUsd != bRoundUsd && aRoundUsd != cRoundUsd,
                    $"Phase 2 UnifiedForecast must keep b=google, c=google-2, a=google-3 with exact per-account amounts: {phase2Json}");
            }

            foreach (var (slotParam, expectedFig, expectedRem, expectedRound) in new[]
            {
                ("google", "google.gemini.7d", 80.0, bRoundUsd),
                ("google-2", "google-2.gemini.7d", 60.0, cRoundUsd),
                ("google-3", "google-3.gemini.7d", 84.0, aRoundUsd)
            })
            {
                var (singleDoc, _) = await GetOkWireAsync(world.Client, $"?provider=google&slot={slotParam}", "google", world.Sentinels);
                using (singleDoc)
                {
                    var pools = singleDoc.RootElement.GetProperty("pools");
                    Require(pools.GetArrayLength() == 1
                            && pools[0].GetProperty("figureId").GetString() == expectedFig
                            && Math.Abs(pools[0].GetProperty("remainingPercent").GetDouble() - expectedRem) <= 1e-6
                            && FindModel(pools[0].GetProperty("models"), "gemini-4-neon").GetProperty("roundUsd").GetProperty("value").GetDecimal() == expectedRound,
                        $"Single-slot query slot={slotParam} mismatch.");
                }
            }
        }

        // 9F-iii (P1-4). Reverse warmup order: Unified sees b, c first while Overview's QuotaFigureBook
        //                is still empty -> add a (ID-ordered before b, c) -> pause Unified request in
        //                AfterEvaluateHook -> Overview warms a, b, c for the first time -> release Unified:
        //                slot=google MUST return a (84%) matching Overview's slot order & per-slot USD amounts,
        //                and the in-flight QuotaFigureBook hash change must reuse the fit under its verified owner.
        await using (var world = await HostWorld.CreateEmptyAsync())
        {
            world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            await world.StopBackgroundAgWorkerAsync(keepOverviewGoogleReader: true);
            string slot = AntigravityObservationStore.SourceSlot(world.Sources.T3Home);
            string idA = "ag-rev-a";
            string idB = "ag-rev-b";
            string idC = "ag-rev-c";
            var resetA = world.Now.AddDays(3);
            var resetB = world.Now.AddDays(5);
            var resetC = world.Now.AddDays(4);

            // Pause Overview prewarm so QuotaFigureBook stays completely empty while Unified first sees b, c.
            IAsyncDisposable? prewarmPause = await world.PauseOverviewPrewarmAsync();
            try
            {
                world.WriteAntigravityT3Settings([idB, idC]);
                await world.SeedMultiInstanceGoogleT3TurnsAsync(new (string, IReadOnlyList<string>, IReadOnlyList<int>, long)[]
                {
                    (idB, new[] { "gemini-4-neon", "gemini-4-neon", "gemini-4-neon", "gemini-4-neon" }, new[] { -26, -20, -14, -8 }, 1L),
                    (idC, new[] { "gemini-4-neon", "gemini-4-neon", "gemini-4-neon", "gemini-4-neon" }, new[] { -26, -20, -14, -8 }, 3L)
                });
                for (int k = 0; k <= 4; k++)
                {
                    var at = world.Now.AddMinutes(-28 + k * 6);
                    world.AgStore.Apply(
                        new AgCachePoll([
                            new AgCacheSource(slot, null, [
                                new AgCacheInstance(idB, at, [
                                    new AgCacheWindow(new AgPoolIdentity("Gemini Models · Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds), k * 5.0, resetB)
                                ], []),
                                new AgCacheInstance(idC, at, [
                                    new AgCacheWindow(new AgPoolIdentity("Gemini Models · Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds), k * 10.0, resetC)
                                ], [])
                            ])
                        ], []),
                        default);
                }

                // Unified reads b, c while Overview's QuotaFigureBook is empty; must NOT stash private b, c history.
                decimal bRoundUsd, cRoundUsd;
                await world.RefreshAsync("google");
                var (bcDoc, _) = await GetOkWireAsync(world.Client, "?provider=google", "google", world.Sentinels);
                using (bcDoc)
                {
                    var pools = bcDoc.RootElement.GetProperty("pools");
                    var pB = FindPool(pools, "google.gemini.7d");
                    var pC = FindPool(pools, "google-2.gemini.7d");
                    Require(Math.Abs(pB.GetProperty("remainingPercent").GetDouble() - 80.0) <= 1e-6
                            && Math.Abs(pC.GetProperty("remainingPercent").GetDouble() - 60.0) <= 1e-6,
                        "9F-iii precondition: Unified first sees b (80%) and c (60%).");
                    bRoundUsd = FindModel(pB.GetProperty("models"), "gemini-4-neon").GetProperty("roundUsd").GetProperty("value").GetDecimal();
                    cRoundUsd = FindModel(pC.GetProperty("models"), "gemini-4-neon").GetProperty("roundUsd").GetProperty("value").GetDecimal();
                }

                // Add alphabetically-earlier instance a (2x spend, 16% used -> 84% rem) while Overview is still empty.
                world.WriteAntigravityT3Settings([idA, idB, idC]);
                await world.SeedMultiInstanceGoogleT3TurnsAsync(new (string, IReadOnlyList<string>, IReadOnlyList<int>, long)[]
                {
                    (idA, new[] { "gemini-4-neon", "gemini-4-neon", "gemini-4-neon", "gemini-4-neon" }, new[] { -26, -20, -14, -8 }, 2L),
                    (idB, new[] { "gemini-4-neon", "gemini-4-neon", "gemini-4-neon", "gemini-4-neon" }, new[] { -26, -20, -14, -8 }, 1L),
                    (idC, new[] { "gemini-4-neon", "gemini-4-neon", "gemini-4-neon", "gemini-4-neon" }, new[] { -26, -20, -14, -8 }, 3L)
                });
                for (int k = 0; k <= 4; k++)
                {
                    var at = world.Now.AddMinutes(-28 + k * 6);
                    world.AgStore.Apply(
                        new AgCachePoll([
                            new AgCacheSource(slot, null, [
                                new AgCacheInstance(idA, at, [
                                    new AgCacheWindow(new AgPoolIdentity("Gemini Models · Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds), k * 4.0, resetA)
                                ], []),
                                new AgCacheInstance(idB, at, [
                                    new AgCacheWindow(new AgPoolIdentity("Gemini Models · Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds), k * 5.0, resetB)
                                ], []),
                                new AgCacheInstance(idC, at, [
                                    new AgCacheWindow(new AgPoolIdentity("Gemini Models · Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds), k * 10.0, resetC)
                                ], [])
                            ])
                        ], []),
                        default);
                }

                // Pause background fit in AfterEvaluateHook (while QuotaFigureBook is STILL empty),
                // then warm Overview for the FIRST time so Overview assigns a=google, b=google-2, c=google-3.
                var afterPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var afterRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                int googleEvalBatches = 0;
                world.Host.UnifiedForecastPoolsEvaluatedHook = (prov, _) =>
                {
                    if (prov == "google") Interlocked.Increment(ref googleEvalBatches);
                };
                world.Host.UnifiedForecastAfterEvaluateHook = async (prov, token) =>
                {
                    if (prov == "google")
                    {
                        afterPaused.TrySetResult();
                        await afterRelease.Task.WaitAsync(token);
                    }
                };

                try
                {
                    var refresh = world.RefreshAsync("google");
                    await afterPaused.Task.WaitAsync(TimeSpan.FromSeconds(5));

                    // Release Overview prewarm pause and let Overview read a, b, c for the first time.
                    await prewarmPause.DisposeAsync();
                    prewarmPause = null;

                    var ovFigures = await world.WarmOverviewQuotaFiguresAsync();
                    var ovA = ovFigures.Single(f => f.GetProperty("id").GetString() == "google.gemini.7d");
                    var ovB = ovFigures.Single(f => f.GetProperty("id").GetString() == "google-2.gemini.7d");
                    var ovC = ovFigures.Single(f => f.GetProperty("id").GetString() == "google-3.gemini.7d");
                    Require(Math.Abs(ovA.GetProperty("left").GetDouble() - 84.0) <= 1e-6
                            && Math.Abs(ovB.GetProperty("left").GetDouble() - 80.0) <= 1e-6
                            && Math.Abs(ovC.GetProperty("left").GetDouble() - 60.0) <= 1e-6,
                        "Overview first read must assign a=google (84%), b=google-2 (80%), c=google-3 (60%).");

                    afterRelease.SetResult();

                    decimal aRoundUsd;
                    await refresh;
                    using (var resp = await world.Client.GetAsync($"{EndpointPath}?provider=google&slot=google"))
                    {
                        string json = await resp.Content.ReadAsStringAsync();
                        Require(resp.StatusCode == HttpStatusCode.OK,
                            $"9F-iii slot=google failed: {(int)resp.StatusCode} {json}");
                        using var doc = JsonDocument.Parse(json);
                        AssertWireResponseContract(doc.RootElement, json, "google", world.Sentinels);
                        var pools = doc.RootElement.GetProperty("pools");
                        Require(pools.GetArrayLength() == 1,
                            $"9F-iii slot=google must return 1 pool, got: {json}");
                        var pA = pools[0];
                        aRoundUsd = FindModel(pA.GetProperty("models"), "gemini-4-neon").GetProperty("roundUsd").GetProperty("value").GetDecimal();
                        Require(pA.GetProperty("figureId").GetString() == "google.gemini.7d"
                                && pA.GetProperty("slot").GetString() == "google"
                                && Math.Abs(pA.GetProperty("remainingPercent").GetDouble() - 84.0) <= 1e-6
                                && aRoundUsd > 0m && aRoundUsd != bRoundUsd && aRoundUsd != cRoundUsd,
                            $"9F-iii slot=google must return a (84%, distinct roundUsd) matching Overview: {pA.GetRawText()}");
                    }

                    // In-flight QuotaFigureBook hash change (0 -> H_abc) must not force re-evaluation.
                    Require(Volatile.Read(ref googleEvalBatches) == 1,
                        $"9F-iii in-flight QuotaFigureBook warmup must only rebind slots (expected 1 eval batch, observed {googleEvalBatches}).");

                    // Verify all 3 slots align with Overview in both remainingPercent and exact per-account USD,
                    // and reuse the freshly published post-book cache without extra evaluation.
                    foreach (var (slotParam, expectedFig, expectedRem, expectedRound) in new[]
                    {
                        ("google", "google.gemini.7d", 84.0, aRoundUsd),
                        ("google-2", "google-2.gemini.7d", 80.0, bRoundUsd),
                        ("google-3", "google-3.gemini.7d", 60.0, cRoundUsd)
                    })
                    {
                        var (singleDoc, _) = await GetOkWireAsync(world.Client, $"?provider=google&slot={slotParam}", "google", world.Sentinels);
                        using (singleDoc)
                        {
                            var pools = singleDoc.RootElement.GetProperty("pools");
                            Require(pools.GetArrayLength() == 1
                                    && pools[0].GetProperty("figureId").GetString() == expectedFig
                                    && Math.Abs(pools[0].GetProperty("remainingPercent").GetDouble() - expectedRem) <= 1e-6
                                    && FindModel(pools[0].GetProperty("models"), "gemini-4-neon").GetProperty("roundUsd").GetProperty("value").GetDecimal() == expectedRound,
                                $"9F-iii post-warmup single-slot slot={slotParam} mismatch.");
                        }
                    }
                    Require(Volatile.Read(ref googleEvalBatches) == 1,
                        $"9F-iii post-warmup slot queries must hit fresh post-book cache (expected 1 eval batch, observed {googleEvalBatches}).");
                }
                finally
                {
                    afterRelease.TrySetResult();
                    world.Host.UnifiedForecastAfterEvaluateHook = null;
                    world.Host.UnifiedForecastPoolsEvaluatedHook = null;
                }
            }
            finally
            {
                if (prewarmPause is not null)
                    await prewarmPause.DisposeAsync();
            }
        }

        // 9G (P2-1). Google crossing AntigravityObservationStore.Freshness (ValidUntil = CheckedAt + 17m)
        //            between background fits with ZERO new writes: MUST immediately withdraw models & reading.
        await using (var world = await HostWorld.CreateEmptyAsync())
        {
            world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            await world.StopBackgroundAgWorkerAsync();
            string slot = AntigravityObservationStore.SourceSlot(world.Sources.T3Home);
            world.WriteAntigravityT3Settings(["ag-validuntil"]);
            await world.SeedGoogleT3TurnsAsync("ag-validuntil", ["gemini-4-neon", "gemini-4-neon", "gemini-4-neon"], [-22, -16, -10]);

            var reset7d = world.Now.AddDays(6);
            DateTimeOffset lastCheckedAt = default;
            for (int k = 0; k <= 3; k++)
            {
                lastCheckedAt = world.Now.AddMinutes(-24 + k * 6);
                world.AgStore.Apply(
                    new AgCachePoll([
                        new AgCacheSource(slot, null, [
                            new AgCacheInstance("ag-validuntil", lastCheckedAt, [
                                new AgCacheWindow(new AgPoolIdentity("Gemini Models · Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds), k * 5.0, reset7d)
                            ], [])
                        ])
                    ], []),
                    default);
            }

            var syntheticNow = lastCheckedAt + AntigravityObservationStore.Freshness - TimeSpan.FromSeconds(2);
            world.Host.UnifiedForecastClock = () => syntheticNow;
            try
            {
                // At CheckedAt + 16m58s (2s before ValidUntil): calibrated model is served and cached.
                await world.RefreshAsync("google");
                var (freshDoc, _) = await GetOkWireAsync(world.Client, "?provider=google", "google", world.Sentinels);
                using (freshDoc)
                {
                    var p = FindPool(freshDoc.RootElement.GetProperty("pools"), "google.gemini.7d");
                    Require(p.GetProperty("poolConfidenceTier").GetString() is "T1" or "T2" or "T3"
                            && p.GetProperty("models").GetArrayLength() >= 1,
                        $"Before Google ValidUntil (+16m58s), expected calibrated model: {p.GetRawText()}");
                }

                // Advance clock by only 4 seconds (before the next fit) with ZERO new writes -> CheckedAt + 17m02s!
                syntheticNow = lastCheckedAt + AntigravityObservationStore.Freshness + TimeSpan.FromSeconds(2);
                var (expiredDoc, _) = await GetOkWireAsync(world.Client, "?provider=google", "google", world.Sentinels);
                using (expiredDoc)
                {
                    var p = FindPool(expiredDoc.RootElement.GetProperty("pools"), "google.gemini.7d");
                    Require(p.GetProperty("poolConfidenceTier").GetString() == "T4"
                            && p.GetProperty("observedAt").ValueKind == JsonValueKind.Null
                            && p.GetProperty("resetsAt").ValueKind == JsonValueKind.Null
                            && p.GetProperty("remainingPercent").ValueKind == JsonValueKind.Null
                            && p.GetProperty("poolRoundUsd").ValueKind == JsonValueKind.Null
                            && p.GetProperty("models").GetArrayLength() == 0
                            && p.GetProperty("unavailableReason").GetString() == UnifiedForecastWireContract.ReasonNoVerifiedReadings,
                        $"Past Google ValidUntil (+17m02s, zero writes) must immediately withdraw cached model & reading: {p.GetRawText()}");
                }
            }
            finally
            {
                world.Host.UnifiedForecastClock = null;
            }
        }
    }

    // -------------------------------------------------------------------------
    // Scenario 10 (P1 #4, P2 #5, Isolation, Instant Withdrawal, Shutdown Drain)
    // -------------------------------------------------------------------------
    public static async Task FenceCrossResetCacheGenerationIsolationWithdrawalAndShutdownSpecsAsync()
    {
        // 10A. A startup read-ahead must not delay live official readings.
        await using (var world = await HostWorld.CreatePopulatedAsync())
        {
            world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.Parse("openai");
            var startup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            HostWorld.SetStartupReadAhead(world.Repository, startup.Task);
            var fit = world.RefreshAsync("openai");
            try
            {
                world.Host._snapshotRevisions.Advance(SnapshotSource.Codex, scopeChanged: true);
                using var response = await world.Client.GetAsync($"{EndpointPath}?provider=openai").WaitAsync(TimeSpan.FromSeconds(3));
                Require(response.StatusCode == HttpStatusCode.OK && !fit.IsCompleted, "The request joined a startup wait.");
            }
            finally { startup.TrySetResult(); }
            await fit;
        }

        // 10B. A DB-only switch while the old account's fit is paused must be
        // visible before publication and still be correct after publication.
        await using (var world = await HostWorld.CreateEmptyAsync())
        {
            world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            string acct1 = CodexRateLimitObservationExtractor.AccountScopeHash("SENTINEL_OA_SWITCH_1");
            string acct2 = CodexRateLimitObservationExtractor.AccountScopeHash("SENTINEL_OA_SWITCH_2");
            var reset7d = world.Now.AddDays(5);
            await world.SeedOpenAiCalibratedSeriesAsync(
                acct1, "oa-sw-1", "pro", reset7d, CodexRateLimitObservationSources.CodexAppServer, 1, insertQuotaSample: true);

            // Warm Account 1 so ReadCurrentQuotaAsync records _currentQuotaOwner = (acct1, pro).
            long epoch1;
            await world.RefreshAsync("openai");
            var (warmDoc, _) = await GetOkWireAsync(world.Client, "?provider=openai", "openai", [acct1, acct2]);
            using (warmDoc)
                epoch1 = warmDoc.RootElement.GetProperty("scopeEpoch").GetInt64();

            await using (await world.PauseOverviewPrewarmAsync())
            {
                var postReadSwitchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var postReadSwitchRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                world.Host.UnifiedForecastAfterEvaluateHook = async (_, token) =>
                {
                    postReadSwitchEntered.TrySetResult();
                    await postReadSwitchRelease.Task.WaitAsync(token);
                };
                try
                {
                    var switchReq = world.RefreshAsync("openai");
                    await postReadSwitchEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                    var switchAt = world.Now.AddMinutes(-1);
                    await world.InsertVerifiedOpenAiOfficialWindowAsync(acct2, "pro", "primary", 10080, 15.0, reset7d.AddHours(2), switchAt);
                    async Task VerifySwitch()
                    {
                        var (doc, _) = await GetOkWireAsync(world.Client, "?provider=openai", "openai", [acct1, acct2]);
                        using (doc)
                        {
                            var p = FindPool(doc.RootElement.GetProperty("pools"), "openai.7d");
                            Require(doc.RootElement.GetProperty("scopeEpoch").GetInt64() > epoch1
                                && p.GetProperty("remainingPercent").GetDouble() == 85
                                && p.GetProperty("models").GetArrayLength() == 0,
                                "A late result must not cross a DB-only account switch.");
                        }
                    }
                    await VerifySwitch();
                    postReadSwitchRelease.TrySetResult();
                    await switchReq;
                    await VerifySwitch();
                }
                finally { postReadSwitchRelease.TrySetResult(); }
            }
        }

        // 10B-iii. An anonymous primary must not obscure a switch on the secondary.
        await using (var anonPrimaryWorld = await HostWorld.CreateEmptyAsync())
        {
            anonPrimaryWorld.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            await using var prewarmPause = await anonPrimaryWorld.PauseOverviewPrewarmAsync();
            string acctA = CodexRateLimitObservationExtractor.AccountScopeHash("SENTINEL_OA_SEC_A");
            string acctB = CodexRateLimitObservationExtractor.AccountScopeHash("SENTINEL_OA_SEC_B");
            var reset7d = anonPrimaryWorld.Now.AddDays(5);
            var reset5h = anonPrimaryWorld.Now.AddHours(4);
            var t1 = anonPrimaryWorld.Now.AddMinutes(-3);

            // Anonymous primary (no observation/account link) + uniquely named secondary (Account A).
            await anonPrimaryWorld.Repository.InsertQuotaSampleAsync(
                EventKeyFactory.CreateCodexQuotaPoll(QuotaSources.CodexAppServerV2, "primary", reset7d, t1),
                "codex",
                null,
                t1,
                new QuotaWindow("primary", 40.0, 10080, reset7d, "pro", ProvenanceGrade.OfficialLive)
                {
                    Source = QuotaSources.CodexAppServerV2,
                    FetchedAt = t1
                });
            await anonPrimaryWorld.InsertVerifiedOpenAiOfficialWindowAsync(acctA, "pro", "secondary", 300, 20.0, reset5h, t1);

            long epochA;
            var (warmDoc, _) = await GetOkWireAsync(anonPrimaryWorld.Client, "?provider=openai", "openai", [acctA, acctB]);
            using (warmDoc)
            {
                epochA = warmDoc.RootElement.GetProperty("scopeEpoch").GetInt64();
                var pools = warmDoc.RootElement.GetProperty("pools");
                var p7d = FindPool(pools, "openai.7d");
                var p5h = FindPool(pools, "openai.5h");
                Require(p7d.GetProperty("observedAt").ValueKind == JsonValueKind.Null
                        && p7d.GetProperty("unavailableReason").GetString() == UnifiedForecastWireContract.ReasonNoVerifiedReadings,
                    $"Anonymous primary must degrade to null T4: {p7d.GetRawText()}");
                Require(Math.Abs(p5h.GetProperty("remainingPercent").GetDouble() - 80.0) <= 1e-6,
                    $"Named secondary A must report 80% remaining: {p5h.GetRawText()}");
            }

            // Pause at AfterEvaluateHook, switch ONLY secondary from A to B (primary remains anonymous, NO scopeChanged=true).
            var secEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            anonPrimaryWorld.Host.UnifiedForecastAfterEvaluateHook = async (_, token) =>
            {
                secEntered.TrySetResult();
                await secRelease.Task.WaitAsync(token);
            };
            try
            {
                var inflight = anonPrimaryWorld.RefreshAsync("openai");
                await secEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                var t2 = anonPrimaryWorld.Now.AddMinutes(-1);
                await anonPrimaryWorld.InsertVerifiedOpenAiOfficialWindowAsync(acctB, "pro", "secondary", 300, 35.0, reset5h.AddMinutes(30), t2);
                secRelease.SetResult();

                await inflight;
            }
            finally
            {
                secRelease.TrySetResult();
                anonPrimaryWorld.Host.UnifiedForecastAfterEvaluateHook = null;
            }

            var (bDoc, _) = await GetOkWireAsync(anonPrimaryWorld.Client, "?provider=openai", "openai", [acctA, acctB]);
            using (bDoc)
            {
                long epochB = bDoc.RootElement.GetProperty("scopeEpoch").GetInt64();
                Require(epochB > epochA,
                    $"Anonymous primary + named secondary A->B switch must advance scopeEpoch ({epochA} -> {epochB}).");
                var p5h = FindPool(bDoc.RootElement.GetProperty("pools"), "openai.5h");
                Require(Math.Abs(p5h.GetProperty("remainingPercent").GetDouble() - 65.0) <= 1e-6,
                    $"Post-switch secondary B must report 65% remaining: {p5h.GetRawText()}");
            }
        }

        // 10B-v (P1-2). Zero-regression Overview Lead-only ownership behavior when unified forecast is DISABLED:
        //   Subcase A: Anonymous primary + named secondary A -> B -> Overview MUST NOT advance scopeEpoch (HEAD behavior);
        //   Subcase B: Named primary A -> B + named secondary still A -> Overview MUST advance scopeEpoch (HEAD behavior).
        await using (var ovAnonWorld = await HostWorld.CreateEmptyAsync())
        {
            ovAnonWorld.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.Disabled;
            string acctA = CodexRateLimitObservationExtractor.AccountScopeHash("SENTINEL_OV_LEAD_ANON_A");
            string acctB = CodexRateLimitObservationExtractor.AccountScopeHash("SENTINEL_OV_LEAD_ANON_B");
            var reset7d = ovAnonWorld.Now.AddDays(5);
            var reset5h = ovAnonWorld.Now.AddHours(4);
            var t1 = ovAnonWorld.Now.AddMinutes(-3);

            await ovAnonWorld.Repository.InsertQuotaSampleAsync(
                EventKeyFactory.CreateCodexQuotaPoll(QuotaSources.CodexAppServerV2, "primary", reset7d, t1),
                "codex",
                null,
                t1,
                new QuotaWindow("primary", 40.0, 10080, reset7d, "pro", ProvenanceGrade.OfficialLive)
                {
                    Source = QuotaSources.CodexAppServerV2,
                    FetchedAt = t1
                });
            await ovAnonWorld.InsertVerifiedOpenAiOfficialWindowAsync(acctA, "pro", "secondary", 300, 20.0, reset5h, t1);

            await ovAnonWorld.WarmOverviewQuotaFiguresAsync();
            long epochBefore = ovAnonWorld.Host._snapshotRevisions.Capture().ScopeEpoch;

            await ovAnonWorld.InsertVerifiedOpenAiOfficialWindowAsync(acctB, "pro", "secondary", 300, 35.0, reset5h.AddMinutes(30), ovAnonWorld.Now.AddMinutes(-1));
            await ovAnonWorld.WarmOverviewQuotaFiguresAsync();
            long epochAfter = ovAnonWorld.Host._snapshotRevisions.Capture().ScopeEpoch;

            Require(epochAfter == epochBefore,
                $"P1-2 Overview regression (unified disabled): anonymous primary + named secondary A->B must preserve HEAD Lead-only behavior without advancing scopeEpoch ({epochBefore} -> {epochAfter}).");
        }

        await using (var ovLeadWorld = await HostWorld.CreateEmptyAsync())
        {
            ovLeadWorld.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.Disabled;
            string acctA = CodexRateLimitObservationExtractor.AccountScopeHash("SENTINEL_OV_LEAD_PRIM_A");
            string acctB = CodexRateLimitObservationExtractor.AccountScopeHash("SENTINEL_OV_LEAD_PRIM_B");
            var reset7d = ovLeadWorld.Now.AddDays(5);
            var reset5h = ovLeadWorld.Now.AddHours(4);
            var t1 = ovLeadWorld.Now.AddMinutes(-3);

            await ovLeadWorld.InsertVerifiedOpenAiOfficialWindowAsync(acctA, "pro", "primary", 10080, 25.0, reset7d, t1);
            await ovLeadWorld.InsertVerifiedOpenAiOfficialWindowAsync(acctA, "pro", "secondary", 300, 20.0, reset5h, t1);

            await ovLeadWorld.WarmOverviewQuotaFiguresAsync();
            long epochBefore = ovLeadWorld.Host._snapshotRevisions.Capture().ScopeEpoch;

            // Switch ONLY primary (Lead) from A to B while secondary still names A.
            await ovLeadWorld.InsertVerifiedOpenAiOfficialWindowAsync(acctB, "pro", "primary", 10080, 15.0, reset7d.AddHours(2), ovLeadWorld.Now.AddMinutes(-1));
            await ovLeadWorld.WarmOverviewQuotaFiguresAsync();
            long epochAfter = ovLeadWorld.Host._snapshotRevisions.Capture().ScopeEpoch;

            Require(epochAfter > epochBefore,
                $"P1-2 Overview regression (unified disabled): named primary A->B with secondary still A must preserve HEAD Lead-only epoch advance ({epochBefore} -> {epochAfter}).");
        }

        // 10B-vi (P1-2). Dual named windows (primary=pro, secondary=pro) where ONLY secondary switches
        //                from pro -> plus mid-flight (primary remains pro): unified per-window check MUST
        //                detect the new plan without dropping the unaffected primary.
        await using (var dualPlanWorld = await HostWorld.CreateEmptyAsync())
        {
            dualPlanWorld.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            await using var prewarmPause = await dualPlanWorld.PauseOverviewPrewarmAsync();
            string acct = CodexRateLimitObservationExtractor.AccountScopeHash("SENTINEL_OA_DUAL_PLAN_ACCT");
            var reset7d = dualPlanWorld.Now.AddDays(5);
            var reset5h = dualPlanWorld.Now.AddHours(4);
            var endAt = await dualPlanWorld.SeedOpenAiCalibratedSeriesAsync(
                acct, "oa-dual-plan-sess", "pro", reset7d, CodexRateLimitObservationSources.CodexAppServer, 1, insertQuotaSample: true, endOffsetMinutes: -4);
            await dualPlanWorld.InsertVerifiedOpenAiOfficialWindowAsync(acct, "pro", "secondary", 300, 30.0, reset5h, endAt);

            long epochBefore;
            await dualPlanWorld.RefreshAsync("openai");
            var (warmDoc, _) = await GetOkWireAsync(dualPlanWorld.Client, "?provider=openai", "openai", [acct]);
            using (warmDoc)
            {
                epochBefore = warmDoc.RootElement.GetProperty("scopeEpoch").GetInt64();
                var pools = warmDoc.RootElement.GetProperty("pools");
                Require(FindPool(pools, "openai.7d").GetProperty("models").GetArrayLength() >= 2
                        && Math.Abs(FindPool(pools, "openai.5h").GetProperty("remainingPercent").GetDouble() - 70.0) <= 1e-6,
                    "10B-vi precondition: expected calibrated primary (pro) and active secondary (pro).");
            }

            var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            dualPlanWorld.Host.UnifiedForecastAfterEvaluateHook = async (_, token) =>
            {
                paused.TrySetResult();
                await release.Task.WaitAsync(token);
            };
            try
            {
                var req = dualPlanWorld.RefreshAsync("openai");
                await paused.Task.WaitAsync(TimeSpan.FromSeconds(5));

                // Switch ONLY secondary from pro -> plus; primary stays pro on the same account!
                await dualPlanWorld.InsertVerifiedOpenAiOfficialWindowAsync(
                    acct, "plus", "secondary", 300, 30.0, reset5h, dualPlanWorld.Now.AddMinutes(-1));
                release.SetResult();

                await req;
            }
            finally
            {
                release.TrySetResult();
                dualPlanWorld.Host.UnifiedForecastAfterEvaluateHook = null;
            }

            var (postDoc, _) = await GetOkWireAsync(dualPlanWorld.Client, "?provider=openai", "openai", [acct]);
            using (postDoc)
            {
                long epochAfter = postDoc.RootElement.GetProperty("scopeEpoch").GetInt64();
                Require(epochAfter > epochBefore,
                    $"P1-2 secondary-only plan switch must advance scopeEpoch ({epochBefore} -> {epochAfter}).");
            }
        }

        // A cold forecast still shares the account boundary already established by the overview.
        foreach (var scenario in new[] { "cold", "secondary", "switch-back" })
        {
            await using var world = await HostWorld.CreateEmptyAsync();
            world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            var first = CodexRateLimitObservationExtractor.AccountScopeHash("SENTINEL_LEAD_FIRST");
            var next = CodexRateLimitObservationExtractor.AccountScopeHash("SENTINEL_LEAD_NEXT");
            var reset = world.Now.AddDays(5);
            if (scenario == "switch-back")
            {
                await world.InsertVerifiedOpenAiOfficialWindowAsync(next, "pro", "primary", 10080, 20, reset, world.Now.AddMinutes(-5));
                await world.WarmOverviewQuotaFiguresAsync();
                var (old, _) = await GetOkWireAsync(world.Client, "?provider=openai", "openai", [first, next]);
                old.Dispose();
            }
            var initialEpoch = world.Host._snapshotRevisions.Capture().ScopeEpoch;
            await world.InsertVerifiedOpenAiOfficialWindowAsync(first, "pro", "primary", 10080, 25, reset, world.Now.AddMinutes(-3));
            await world.WarmOverviewQuotaFiguresAsync();
            await using var pause = await world.PauseOverviewPrewarmAsync();
            var before = world.Host._snapshotRevisions.Capture().ScopeEpoch;
            if (scenario == "switch-back")
                Require(before > initialEpoch, "The overview must have seen both accounts before the second switch.");
            bool secondary = scenario == "secondary";
            var at = world.Now.AddMinutes(-1);
            if (secondary)
            {
                var newReset = reset.AddHours(2);
                await world.Repository.InsertQuotaSampleAsync(
                    EventKeyFactory.CreateCodexQuotaPoll(QuotaSources.CodexAppServerV2, "primary", newReset, at),
                    "codex", null, at, new QuotaWindow("primary", 40, 10080, newReset, "pro", ProvenanceGrade.OfficialLive)
                    { Source = QuotaSources.CodexAppServerV2, FetchedAt = at });
                await world.InsertVerifiedOpenAiOfficialWindowAsync(next, "pro", "secondary", 300, 15, world.Now.AddHours(4), at);
            }
            else
                await world.InsertVerifiedOpenAiOfficialWindowAsync(next, "pro", "primary", 10080, 15, reset, at);
            var (doc, _) = await GetOkWireAsync(world.Client, "?provider=openai", "openai", [first, next]);
            using (doc)
            {
                var pools = doc.RootElement.GetProperty("pools");
                if (secondary)
                    Require(FindPool(pools, "openai.7d").GetProperty("remainingPercent").ValueKind == JsonValueKind.Null,
                        "The known account must not be lent to an anonymous primary window.");
                var pool = FindPool(pools, secondary ? "openai.5h" : "openai.7d");
                Require(doc.RootElement.GetProperty("scopeEpoch").GetInt64() > before
                        && Math.Abs(pool.GetProperty("remainingPercent").GetDouble() - 85) <= 1e-6,
                    "First response must use the new account's official reading and the new scope.");
            }
        }

        // 10C. After the true official reset neither caller may use a later solver MaxReset.
        await using (var world = await HostWorld.CreateEmptyAsync())
        {
            world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            string acct = CodexRateLimitObservationExtractor.AccountScopeHash("SENTINEL_OA_CROSS_RESET");
            var officialResetT = world.Now.AddSeconds(60);
            var earlierResetTPlus10m = officialResetT.AddMinutes(10);
            await world.SeedOpenAiCalibratedSeriesAsync(
                acct,
                "oa-cross-reset",
                "pro",
                officialResetT,
                CodexRateLimitObservationSources.CodexAppServer,
                1,
                insertQuotaSample: true,
                earlierStepsReset7d: earlierResetTPlus10m);

            TimeSpan clockOffset = TimeSpan.Zero;
            world.Host.UnifiedForecastClock = () => DateTimeOffset.UtcNow + clockOffset;

            try
            {
                // Pre-check: prove calibrated models genuinely exist BEFORE T AND resetsAt binds to T (not T+10m).
                await world.RefreshAsync("openai");
                var (preDoc, _) = await GetOkWireAsync(world.Client, "?provider=openai", "openai", [acct]);
                using (preDoc)
                {
                    var prePool = FindPool(preDoc.RootElement.GetProperty("pools"), "openai.7d");
                    Require(prePool.GetProperty("poolConfidenceTier").GetString() is "T1" or "T2" or "T3"
                            && prePool.GetProperty("poolRoundUsd").ValueKind == JsonValueKind.Object
                            && prePool.GetProperty("models").GetArrayLength() >= 2
                            && prePool.GetProperty("resetsAt").GetDateTimeOffset() == officialResetT,
                        $"10C precondition failed: expected calibrated models with true official resetsAt={officialResetT:O} (not MaxReset {earlierResetTPlus10m:O}): {prePool.GetRawText()}");
                }

                clockOffset = TimeSpan.FromMinutes(3);
                var resps = await Task.WhenAll(world.Client.GetAsync($"{EndpointPath}?provider=openai"),
                    world.Client.GetAsync($"{EndpointPath}?provider=openai"));
                try
                {
                    foreach (var resp in resps)
                    {
                        string json = await resp.Content.ReadAsStringAsync();
                        Require(resp.StatusCode == HttpStatusCode.OK,
                            $"Cross-reset request failed: {(int)resp.StatusCode} {json}");
                        using var doc = JsonDocument.Parse(json);
                        AssertWireResponseContract(doc.RootElement, json, "openai", [acct]);
                        var p = FindPool(doc.RootElement.GetProperty("pools"), "openai.7d");
                        Require(p.GetProperty("poolConfidenceTier").GetString() == "T4"
                                && p.GetProperty("models").GetArrayLength() == 0
                                && p.GetProperty("poolRoundUsd").ValueKind == JsonValueKind.Null
                                && p.GetProperty("observedAt").ValueKind == JsonValueKind.Null
                                && p.GetProperty("resetsAt").ValueKind == JsonValueKind.Null
                                && p.GetProperty("remainingPercent").ValueKind == JsonValueKind.Null,
                            $"Concurrent readers at T+2m (before MaxReset T+10m) must never return previous-round models: {p.GetRawText()}");
                    }
                }
                finally
                {
                    foreach (var r in resps) r.Dispose();
                }
            }
            finally
            {
                world.Host.UnifiedForecastAfterEvaluateHook = null;
                world.Host.UnifiedForecastClock = null;
            }
        }

        // 10C-ii. The peer proof expires independently of the anonymous reading.
        await using (var peerWorld = await HostWorld.CreateEmptyAsync())
        {
            peerWorld.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            await using var prewarmPause = await peerWorld.PauseOverviewPrewarmAsync();
            string acct = CodexRateLimitObservationExtractor.AccountScopeHash("SENTINEL_OA_PEER_PROOF_EXP");
            var baseT = peerWorld.Now;
            var reset7d = baseT.AddDays(5);
            var reset5h = baseT.AddSeconds(60);

            // Seed calibrated 7d series ending at T-13m (verified app-server peer at 25% used).
            await peerWorld.SeedOpenAiCalibratedSeriesAsync(
                acct,
                sessionId: "oa-peer-proof-sess",
                plan: "pro",
                reset7d: reset7d,
                source: CodexRateLimitObservationSources.CodexAppServer,
                stepUsdMultiplier: 1,
                insertQuotaSample: true,
                endOffsetMinutes: -13);

            // Insert newer anonymous JSONL 25% primary reading at T-2m (identical duration/plan/reset/percent -> VerifiedPeer!).
            var anon7dAt = baseT.AddMinutes(-2);
            await peerWorld.Repository.InsertQuotaSampleAsync(
                EventKeyFactory.CreateCodexQuotaPoll(QuotaSources.CodexLocalJsonl, "primary", reset7d, anon7dAt),
                "codex",
                null,
                anon7dAt,
                new QuotaWindow("primary", 25.0, 10080, reset7d, "pro", ProvenanceGrade.OfficialLive)
                {
                    Source = QuotaSources.CodexLocalJsonl,
                    FetchedAt = anon7dAt
                });

            // Insert verified 5h secondary window resetting at T+1m (T+60s).
            await peerWorld.InsertVerifiedOpenAiOfficialWindowAsync(
                acct, "pro", "secondary", 300, 20.0, reset5h, baseT.AddMinutes(-2));

            var syntheticNow = baseT;
            peerWorld.Host.UnifiedForecastClock = () => syntheticNow;
            try
            {
                // Pre-check at T: 5h is active AND 7d is calibrated (75% rem, models present) via VerifiedPeer!
                await peerWorld.RefreshAsync("openai");
                var (preDoc, _) = await GetOkWireAsync(peerWorld.Client, "?provider=openai", "openai", [acct]);
                using (preDoc)
                {
                    var pools = preDoc.RootElement.GetProperty("pools");
                    var p5h = FindPool(pools, "openai.5h");
                    var p7d = FindPool(pools, "openai.7d");
                    Require(p5h.GetProperty("observedAt").ValueKind == JsonValueKind.String
                            && p5h.GetProperty("resetsAt").GetDateTimeOffset() == reset5h,
                        $"10C-ii precondition: 5h must be active at T: {p5h.GetRawText()}");
                    Require(p7d.GetProperty("poolConfidenceTier").GetString() is "T1" or "T2" or "T3"
                            && p7d.GetProperty("models").GetArrayLength() >= 2
                            && Math.Abs(p7d.GetProperty("remainingPercent").GetDouble() - 75.0) <= 1e-6
                            && p7d.GetProperty("observedAt").GetDateTimeOffset() == anon7dAt,
                        $"10C-ii precondition: anonymous 7d backed by 13m-old VerifiedPeer must calibrate at T: {p7d.GetRawText()}");
                }

                syntheticNow = baseT.AddSeconds(90);
                using (var middle = JsonDocument.Parse(await peerWorld.Client.GetStringAsync($"{EndpointPath}?provider=openai")))
                    Require(FindPool(middle.RootElement.GetProperty("pools"), "openai.7d").GetProperty("models").GetArrayLength() >= 2,
                        "A still-valid peer proof was withdrawn early.");
                syntheticNow = baseT.AddSeconds(150);
                var (withdrawnDoc, _) = await GetOkWireAsync(peerWorld.Client, "?provider=openai", "openai", [acct]);
                using (withdrawnDoc)
                {
                    var pools = withdrawnDoc.RootElement.GetProperty("pools");
                    var p5h = FindPool(pools, "openai.5h");
                    var p7d = FindPool(pools, "openai.7d");
                    Require(p5h.GetProperty("poolConfidenceTier").GetString() == "T4"
                            && p5h.GetProperty("observedAt").ValueKind == JsonValueKind.Null
                            && p5h.GetProperty("models").GetArrayLength() == 0,
                        $"10C-ii 5h window must be withdrawn at T+150s: {p5h.GetRawText()}");
                    Require(p7d.GetProperty("poolConfidenceTier").GetString() == "T4"
                            && p7d.GetProperty("observedAt").ValueKind == JsonValueKind.Null
                            && p7d.GetProperty("resetsAt").ValueKind == JsonValueKind.Null
                            && p7d.GetProperty("remainingPercent").ValueKind == JsonValueKind.Null
                            && p7d.GetProperty("poolRoundUsd").ValueKind == JsonValueKind.Null
                            && p7d.GetProperty("models").GetArrayLength() == 0
                            && p7d.GetProperty("unavailableReason").GetString() == UnifiedForecastWireContract.ReasonNoVerifiedReadings,
                        $"The live check must withdraw 7d whose VerifiedPeer proof exceeded 15m: {p7d.GetRawText()}");
                }
            }
            finally
            {
                peerWorld.Host.UnifiedForecastAfterEvaluateHook = null;
                peerWorld.Host.UnifiedForecastClock = null;
            }
        }

        // 10D. Resource release and a ledger revision do not require a new fit.
        await using (var world = await HostWorld.CreatePopulatedAsync())
        {
            world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.AllEnabled;
            foreach (var provider in new[] { "openai", "google" })
            {
                await world.RefreshAsync(provider);
                string route = $"{EndpointPath}?provider={provider}";
                using var warm = JsonDocument.Parse(await world.Client.GetStringAsync(route));
                world.InvokeReleaseDashboardReadCaches();
                world.BumpGoogleLedgerFingerprint(987654321L);
                using var after = JsonDocument.Parse(await world.Client.GetStringAsync(route));
                Require(warm.RootElement.GetProperty("pools").GetRawText() == after.RootElement.GetProperty("pools").GetRawText(),
                    "Cache turnover withdrew or recalculated an existing fit.");
            }
        }

        // 10E (P1-4). Strict cross-provider lock isolation:
        //      FIRST warm Overview so QuotaFigureBook holds live Claude AND Google figures and settle
        //      any background rebuild, THEN hold OverviewSnapshotService._gate + Claude _poolGate +
        //      Google _agStore._gate + T3 _overviewGate simultaneously BEFORE advancing Claude & Google
        //      scopeEpoch (isolating background prewarm so QuotaFigureBook.Follow CANNOT have run early!),
        //      verify QuotaFigureBook._scope stays behind before & after OpenAI cold + warm requests.
        await using (var world = await HostWorld.CreatePopulatedAsync())
        {
            world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.Parse("openai");

            // Warm Overview so QuotaFigureBook has both Claude and Google figures.
            var warmedFigures = await world.WarmOverviewQuotaFiguresAsync();
            Require(warmedFigures.Any(f => f.GetProperty("provider").GetString() == "anthropic")
                    && warmedFigures.Any(f => f.GetProperty("provider").GetString() == "google"),
                "10E precondition failed: Overview QuotaFigureBook must hold both Claude and Google cards.");
            await world.WaitForOverviewIdleAsync();

            int oaEvalCount = 0;
            world.Host.UnifiedForecastBeforeEvaluateHook = (prov, _) =>
            {
                if (prov == "openai") Interlocked.Increment(ref oaEvalCount);
                return Task.CompletedTask;
            };

            object overviewSnapshots = HostWorld.GetPrivateField(world.Host, "_overviewSnapshots");
            object overviewServiceGate = HostWorld.GetPrivateField(overviewSnapshots, "_gate");
            object claudePoolGate = HostWorld.GetPrivateField(world.ClaudeSignals!.Store, "_poolGate");
            object agStoreGate = HostWorld.GetPrivateField(world.AgStore, "_gate");
            object t3OverviewGate = HostWorld.GetPrivateField(world.T3Analytics, "_overviewGate");

            var locksHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseLocks = new ManualResetEventSlim(false);
            var holderTask = Task.Factory.StartNew(() =>
            {
                // Acquire _overviewSnapshots._gate FIRST (matching production lock order) so background
                // prewarm is completely frozen before we hold the three provider locks and advance epoch.
                lock (overviewServiceGate)
                {
                    lock (claudePoolGate)
                    {
                        lock (agStoreGate)
                        {
                            lock (t3OverviewGate)
                            {
                                locksHeld.TrySetResult();
                                releaseLocks.Wait(TimeSpan.FromSeconds(10));
                            }
                        }
                    }
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            try
            {
                await locksHeld.Task.WaitAsync(TimeSpan.FromSeconds(5));

                long bookScopeBeforeAdvance = world.GetQuotaFigureBookScope();
                // Advance Claude & Google scopeEpoch ONLY AFTER all four locks are held!
                world.Host._snapshotRevisions.Advance(SnapshotSource.Claude | SnapshotSource.Ag, scopeChanged: true);
                long advancedEpoch = world.Host._snapshotRevisions.Capture().ScopeEpoch;
                Require(bookScopeBeforeAdvance < advancedEpoch
                        && world.GetQuotaFigureBookScope() == bookScopeBeforeAdvance,
                    $"10E isolation check failed: QuotaFigureBook._scope ({world.GetQuotaFigureBookScope()}) must lag behind advanced epoch ({advancedEpoch}) while locks are held.");

                using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

                string coldPools;
                using (var coldResp = await world.Client.GetAsync($"{EndpointPath}?provider=openai", timeoutCts.Token))
                {
                    string json = await coldResp.Content.ReadAsStringAsync(timeoutCts.Token);
                    Require(coldResp.StatusCode == HttpStatusCode.OK,
                        $"OpenAI cold request blocked/failed while Overview/Claude/Google/T3 locks held: {(int)coldResp.StatusCode} {json}");
                    using var doc = JsonDocument.Parse(json);
                    AssertWireResponseContract(doc.RootElement, json, "openai", world.Sentinels);
                    coldPools = doc.RootElement.GetProperty("pools").GetRawText();
                }
                Require(Volatile.Read(ref oaEvalCount) == 0,
                    $"Expected no OpenAI evaluation, observed {oaEvalCount}.");

                using (var warmResp = await world.Client.GetAsync($"{EndpointPath}?provider=openai", timeoutCts.Token))
                {
                    string json = await warmResp.Content.ReadAsStringAsync(timeoutCts.Token);
                    Require(warmResp.StatusCode == HttpStatusCode.OK,
                        $"OpenAI warm cache hit blocked/failed while Overview/Claude/Google/T3 locks held: {(int)warmResp.StatusCode} {json}");
                    using var doc = JsonDocument.Parse(json);
                    string warmPools = doc.RootElement.GetProperty("pools").GetRawText();
                    Require(warmPools == coldPools,
                        $"OpenAI second request expected unchanged pools '{coldPools}', got '{warmPools}'.");
                }
                Require(Volatile.Read(ref oaEvalCount) == 0,
                    $"OpenAI second request must hit cache (evalCount must remain 0), observed {oaEvalCount}.");
                Require(world.GetQuotaFigureBookScope() == bookScopeBeforeAdvance,
                    $"10E post-check: QuotaFigureBook._scope must remain untouched at {bookScopeBeforeAdvance}, observed {world.GetQuotaFigureBookScope()}.");
            }
            finally
            {
                world.Host.UnifiedForecastBeforeEvaluateHook = null;
                releaseLocks.Set();
                await holderTask;
                releaseLocks.Dispose();
            }
        }

        // 10F. Disabling while an estimate is ready to publish fences out the old worker.
        await using (var world = await HostWorld.CreatePopulatedAsync())
        {
            world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.Parse("openai");
            HttpStatusCode? whileDisabled = null;
            world.Host.UnifiedForecastAfterEvaluateHook = async (_, _) =>
            {
                world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.Disabled;
                using var disabled = await world.Client.GetAsync($"{EndpointPath}?provider=openai");
                whileDisabled = disabled.StatusCode;
                world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.Parse("openai");
            };
            await world.RefreshAsync("openai");
            Require(whileDisabled == HttpStatusCode.NotFound, "Disabled provider must disappear immediately.");
            using var cold = JsonDocument.Parse(await world.Client.GetStringAsync($"{EndpointPath}?provider=openai"));
            Require(FindPool(cold.RootElement.GetProperty("pools"), "openai.7d").GetProperty("models").GetArrayLength() == 0,
                "A pre-disable fit was published on re-enable.");
            world.Host.UnifiedForecastAfterEvaluateHook = null;
            await world.RefreshAsync("openai");
            using var warm = JsonDocument.Parse(await world.Client.GetStringAsync($"{EndpointPath}?provider=openai"));
            Require(FindPool(warm.RootElement.GetProperty("pools"), "openai.7d").GetProperty("models").GetArrayLength() >= 2,
                "The new generation should publish normally.");
        }

        // 10G. A stopped host must cancel the worker, bound its drain, and refuse late persistence.
        foreach (bool cooperative in new[] { true, false })
        {
            await using var world = await HostWorld.CreatePopulatedAsync();
            var ready = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            world.Host.UnifiedForecastAfterEvaluateHook = async (_, token) =>
            {
                ready.TrySetResult(token);
                await resume.Task.WaitAsync(cooperative ? token : CancellationToken.None);
            };
            world.Host.UnifiedForecastManualRefresh = false;
            world.Host.UnifiedForecastRolloutOverride = UnifiedForecastRolloutPolicy.Parse("openai");
            var lifetime = await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var feeds = (System.Collections.IDictionary)HostWorld.GetPrivateField(world.Host, "_unifiedFeeds");
            var feed = feeds["openai"]!;
            var worker = (Task)feed.GetType().GetField("Worker")!.GetValue(feed)!;
            var timer = Stopwatch.StartNew();
            try
            {
                await world.Host.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
                Require(lifetime.IsCancellationRequested, "Stopping the host must cancel its forecast worker.");
                Require(cooperative || timer.Elapsed >= TimeSpan.FromMilliseconds(1500),
                    "Shutdown did not give the outstanding fit its bounded drain.");
            }
            finally { resume.TrySetResult(); }
            try { await worker.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            Require(!File.Exists(Path.Combine(world.Repository.DatabaseDirectory, "unified-forecast-v4-openai.json")),
                "Stopped worker persisted a cancelled fit.");
        }
    }

    private static JsonElement FindModel(JsonElement models, string modelId)
    {
        foreach (var model in models.EnumerateArray())
        {
            if (string.Equals(model.GetProperty("modelId").GetString(), modelId, StringComparison.Ordinal))
                return model;
        }
        throw new InvalidOperationException($"Missing expected model '{modelId}' in {models.GetRawText()}.");
    }

    private static (string FirstId, string SecondId) FindOrderedGooglePair(string sourceSlot, string prefix)
    {
        for (int n = 0; n < 1000; n++)
        {
            string a = $"{prefix}-a-{n}";
            string b = $"{prefix}-b-{n}";
            if (string.CompareOrdinal(a, b) < 0
                && string.CompareOrdinal(GoogleQuotaAdapter.OwnerOf(sourceSlot, a), GoogleQuotaAdapter.OwnerOf(sourceSlot, b)) < 0)
            {
                return (a, b);
            }
        }
        throw new InvalidOperationException("Failed to find deterministically ordered Google instance pair.");
    }

    // -------------------------------------------------------------------------
    // HTTP & Contract Assertion Helpers
    // -------------------------------------------------------------------------
    private static async Task<(JsonDocument Doc, string RawJson)> GetOkWireAsync(
        HttpClient client,
        string query,
        string expectedProvider,
        IReadOnlyList<string> sentinels)
    {
        using var response = await client.GetAsync(EndpointPath + query);
        string json = await response.Content.ReadAsStringAsync();
        Require(response.StatusCode == HttpStatusCode.OK,
            $"Expected 200 OK for '{query}', got {(int)response.StatusCode}: {json}");
        AssertNoStorePrivate(response);
        Require(response.Content.Headers.ContentType?.MediaType == "application/json",
            $"Expected application/json media type, got '{response.Content.Headers.ContentType?.MediaType}'.");

        var doc = JsonDocument.Parse(json);
        try
        {
            AssertWireResponseContract(doc.RootElement, json, expectedProvider, sentinels);
            return (doc, json);
        }
        catch
        {
            doc.Dispose();
            throw;
        }
    }

    private static async Task AssertLegacyEndpointsHealthyAsync(HttpClient client, bool includeClaudeLegacy = true)
    {
        using (var boot = await client.GetAsync("api/v1/overview/bootstrap"))
        {
            string body = await boot.Content.ReadAsStringAsync();
            Require(boot.StatusCode == HttpStatusCode.OK,
                $"Legacy /api/v1/overview/bootstrap failed: {(int)boot.StatusCode} {body}");
            using var doc = JsonDocument.Parse(body);
            Require(!doc.RootElement.TryGetProperty("forecasts", out _),
                "Legacy /api/v1/overview/bootstrap must not gain unexpected v4 forecasts field.");
        }

        using (var hero = await client.GetAsync("api/v1/overview/hero-estimates"))
        {
            string body = await hero.Content.ReadAsStringAsync();
            Require(hero.StatusCode == HttpStatusCode.OK,
                $"Legacy /api/v1/overview/hero-estimates failed: {(int)hero.StatusCode} {body}");
            using var doc = JsonDocument.Parse(body);
            Require(doc.RootElement.TryGetProperty("asOf", out _)
                    && doc.RootElement.TryGetProperty("openai", out _)
                    && doc.RootElement.TryGetProperty("anthropic", out _)
                    && doc.RootElement.TryGetProperty("google", out _),
                "Legacy /api/v1/overview/hero-estimates lost top-level r45 structure.");
        }

        using (var codexV2 = await client.GetAsync("api/v1/analytics/quota-forecast?provider=codex"))
        {
            string body = await codexV2.Content.ReadAsStringAsync();
            Require(codexV2.StatusCode == HttpStatusCode.OK,
                $"Legacy Codex v2 route failed: {(int)codexV2.StatusCode} {body}");
            using var doc = JsonDocument.Parse(body);
            Require(doc.RootElement.GetProperty("schemaVersion").GetInt32() == 2
                    && doc.RootElement.GetProperty("provider").GetString() == "codex",
                $"Legacy Codex v2 contract drifted: {body}");
        }

        if (includeClaudeLegacy)
        {
            using var claudeV3 = await client.GetAsync("api/v1/analytics/quota-forecast?provider=claude&account=all");
            string body = await claudeV3.Content.ReadAsStringAsync();
            Require(claudeV3.StatusCode == HttpStatusCode.OK,
                $"Legacy Claude v3 route failed: {(int)claudeV3.StatusCode} {body}");
            using var doc = JsonDocument.Parse(body);
            Require(doc.RootElement.GetProperty("schemaVersion").GetInt32() == 3
                    && doc.RootElement.GetProperty("provider").GetString() == "claude",
                $"Legacy Claude v3 contract drifted: {body}");
        }
    }

    private static void AssertNoStorePrivate(HttpResponseMessage response)
    {
        var cc = response.Headers.CacheControl;
        Require(cc is not null && cc.NoStore && cc.Private,
            $"Expected Cache-Control: no-store, private, got '{cc?.ToString() ?? "(null)"}'.");
    }

    private static void AssertWireError(string rawJson, string expectedErrorCode)
    {
        using var doc = JsonDocument.Parse(rawJson);
        AssertExactKeys(doc.RootElement, ErrorAllowedKeys, "error");
        string? actual = doc.RootElement.GetProperty("error").GetString();
        Require(string.Equals(actual, expectedErrorCode, StringComparison.Ordinal),
            $"Expected error '{expectedErrorCode}', got '{actual}' ({rawJson}).");
    }

    private static void AssertWireResponseContract(
        JsonElement root,
        string rawJson,
        string expectedProvider,
        IReadOnlyList<string> sentinels)
    {
        AssertNoSentinelsOrForbiddenFields(root, rawJson, sentinels);
        AssertExactKeys(root, ResponseAllowedKeys, "response");

        Require(root.GetProperty("schemaVersion").GetInt32() == UnifiedForecastWireContract.SchemaVersion,
            "schemaVersion must equal 4.");
        Require(root.GetProperty("methodVersion").GetString() == UnifiedForecastWireContract.MethodVersion,
            "methodVersion must equal unified-bayesian-v1.");
        Require(root.GetProperty("provider").GetString() == expectedProvider,
            $"Expected canonical provider '{expectedProvider}', got '{root.GetProperty("provider").GetString()}'.");

        string asOfRaw = root.GetProperty("asOf").GetString() ?? string.Empty;
        Require(UtcIso8601Regex.IsMatch(asOfRaw), $"asOf must be UTC 'Z' ISO-8601, got '{asOfRaw}'.");
        var asOf = root.GetProperty("asOf").GetDateTimeOffset();

        string bootId = root.GetProperty("bootId").GetString() ?? string.Empty;
        Require(!string.IsNullOrWhiteSpace(bootId), "bootId must be non-empty.");
        long scopeEpoch = root.GetProperty("scopeEpoch").GetInt64();
        Require(scopeEpoch >= 0 && scopeEpoch <= UnifiedForecastWireContract.MaxSafeJsonInteger,
            $"scopeEpoch out of safe integer range: {scopeEpoch}.");

        var pools = root.GetProperty("pools");
        Require(pools.ValueKind == JsonValueKind.Array, "pools must be a JSON array.");
        var seenFigureIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var pool in pools.EnumerateArray())
        {
            if (pool.GetProperty("poolConfidenceTier").GetString() == "T4")
                AssertExactKeys(pool, PoolAllowedKeys, "pool");
            else
            {
                AssertExactKeys(pool, new HashSet<string>(PoolAllowedKeys) { "calculatedAt" }, "pool");
                Require(pool.GetProperty("calculatedAt").GetDateTimeOffset() <= asOf, "Fit must not be in the future.");
            }
            string figureId = pool.GetProperty("figureId").GetString() ?? string.Empty;
            string slot = pool.GetProperty("slot").GetString() ?? string.Empty;
            Require(UnifiedForecastWireContract.IsValidSlotForProvider(slot, expectedProvider),
                $"Slot '{slot}' is invalid for provider '{expectedProvider}'.");
            Require(UnifiedForecastWireContract.IsControlledFigureIdForSlot(figureId, slot),
                $"figureId '{figureId}' is not controlled for slot '{slot}'.");
            Require(seenFigureIds.Add(figureId), $"Duplicate figureId '{figureId}'.");

            int windowMinutes = pool.GetProperty("windowMinutes").GetInt32();
            Require(windowMinutes > 0, $"windowMinutes must be positive, got {windowMinutes}.");

            string poolTier = pool.GetProperty("poolConfidenceTier").GetString() ?? string.Empty;
            Require(UnifiedForecastWireContract.IsValidConfidenceTier(poolTier),
                $"Invalid poolConfidenceTier '{poolTier}'.");
            Require(pool.GetProperty("sharing").GetString() == UnifiedForecastWireContract.SharingExclusiveScenarios,
                "sharing must be exclusive_scenarios.");

            var obsElem = pool.GetProperty("observedAt");
            var remElem = pool.GetProperty("remainingPercent");
            var resetElem = pool.GetProperty("resetsAt");
            var poolUsdElem = pool.GetProperty("poolRoundUsd");
            var reasonElem = pool.GetProperty("unavailableReason");
            var modelsElem = pool.GetProperty("models");

            bool hasObs = obsElem.ValueKind != JsonValueKind.Null;
            bool hasRem = remElem.ValueKind != JsonValueKind.Null;
            Require(hasObs == hasRem, "observedAt and remainingPercent must both be present or both be null.");

            if (hasObs)
            {
                string obsText = obsElem.GetString() ?? string.Empty;
                Require(UtcIso8601Regex.IsMatch(obsText), $"observedAt must be UTC 'Z', got '{obsText}'.");
                Require(obsElem.GetDateTimeOffset() <= asOf, "observedAt must not exceed asOf.");
                double rem = remElem.GetDouble();
                Require(double.IsFinite(rem) && rem >= 0.0 && rem <= 100.0, $"remainingPercent out of range: {rem}.");
            }

            if (resetElem.ValueKind != JsonValueKind.Null)
            {
                string resetText = resetElem.GetString() ?? string.Empty;
                Require(UtcIso8601Regex.IsMatch(resetText), $"resetsAt must be UTC 'Z', got '{resetText}'.");
            }

            if (poolTier == UnifiedForecastWireContract.TierT4)
            {
                Require(poolUsdElem.ValueKind == JsonValueKind.Null, "T4 poolRoundUsd must be null.");
                Require(modelsElem.GetArrayLength() == 0, "T4 models must be empty.");
                if (reasonElem.ValueKind != JsonValueKind.Null)
                {
                    string reason = reasonElem.GetString() ?? string.Empty;
                    Require(UnifiedForecastWireContract.IsValidUnavailableReason(reason),
                        $"Invalid unavailableReason '{reason}'.");
                }
            }
            else
            {
                Require(hasObs && hasRem, "T1-T3 pool requires verified observedAt and remainingPercent.");
                Require(reasonElem.ValueKind == JsonValueKind.Null, "T1-T3 unavailableReason must be null.");
                if (poolUsdElem.ValueKind != JsonValueKind.Null)
                    AssertInterval(poolUsdElem, "poolRoundUsd");
            }

            var seenModels = new HashSet<string>(StringComparer.Ordinal);
            foreach (var model in modelsElem.EnumerateArray())
            {
                AssertExactKeys(model, ModelAllowedKeys, "model");
                string modelId = model.GetProperty("modelId").GetString() ?? string.Empty;
                Require(UnifiedForecastWireProjector.IsWireSafeModelId(modelId), $"Unsafe modelId '{modelId}'.");
                Require(seenModels.Add(modelId), $"Duplicate modelId '{modelId}'.");
                Require(UnifiedForecastWireContract.IsValidConfidenceTier(model.GetProperty("confidenceTier").GetString()),
                    "Invalid model confidenceTier.");
                Require(UnifiedForecastWireContract.IsValidPriceTier(model.GetProperty("priceTier").GetString()),
                    "Invalid model priceTier.");
                Require(UnifiedForecastWireContract.IsValidBasisCode(model.GetProperty("basisCode").GetString()),
                    "Invalid model basisCode.");
                double beta = model.GetProperty("multiplierBeta").GetDouble();
                Require(double.IsFinite(beta) && beta > 0.0, $"Invalid multiplierBeta {beta}.");
                AssertInterval(model.GetProperty("roundUsd"), "model.roundUsd");
                Require(model.GetProperty("leftUsd").GetDecimal() >= 0m, "leftUsd must be non-negative.");
                Require(model.GetProperty("usdPerMillion").GetDecimal() >= 0m, "usdPerMillion must be non-negative.");
                long roundTok = model.GetProperty("roundTokens").GetInt64();
                long leftTok = model.GetProperty("leftTokens").GetInt64();
                Require(roundTok >= 0 && roundTok <= UnifiedForecastWireContract.MaxSafeJsonInteger,
                    $"roundTokens out of safe range: {roundTok}.");
                Require(leftTok >= 0 && leftTok <= roundTok,
                    $"leftTokens ({leftTok}) must be within [0, {roundTok}].");
                double relHalf = model.GetProperty("relativeHalfWidth90").GetDouble();
                Require(double.IsFinite(relHalf) && relHalf >= 0.0, $"Invalid relativeHalfWidth90 {relHalf}.");
            }
        }
    }

    private static void AssertInterval(JsonElement elem, string label)
    {
        AssertExactKeys(elem, IntervalAllowedKeys, label);
        decimal val = elem.GetProperty("value").GetDecimal();
        decimal lo = elem.GetProperty("low90").GetDecimal();
        decimal hi = elem.GetProperty("high90").GetDecimal();
        Require(lo >= 0m && lo <= val && val <= hi,
            $"{label} interval invalid: low90={lo}, value={val}, high90={hi}.");
    }

    private static void AssertExactKeys(JsonElement obj, HashSet<string> expected, string label)
    {
        Require(obj.ValueKind == JsonValueKind.Object, $"{label} must be a JSON object.");
        var actual = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prop in obj.EnumerateObject())
            actual.Add(prop.Name);
        Require(actual.SetEquals(expected),
            $"{label} key mismatch. Expected [{string.Join(",", expected.Order())}], got [{string.Join(",", actual.Order())}].");
    }

    private static void AssertNoSentinelsOrForbiddenFields(
        JsonElement root,
        string rawJson,
        IReadOnlyList<string> sentinels)
    {
        for (int i = 0; i < sentinels.Count; i++)
        {
            string sentinel = sentinels[i];
            if (string.IsNullOrEmpty(sentinel)) continue;
            Require(!rawJson.Contains(sentinel, StringComparison.OrdinalIgnoreCase),
                $"Raw HTTP JSON leaked sentinel '{sentinel}'.");
        }

        // Also forbid Chinese BasisNote strings from leaking onto the v4 wire.
        Require(!rawJson.Contains("本轮实测", StringComparison.Ordinal)
                && !rawJson.Contains("共享池容量", StringComparison.Ordinal)
                && !rawJson.Contains("动态调整", StringComparison.Ordinal),
            $"Wire JSON leaked raw Chinese BasisNote text: {rawJson}");

        Walk(root);

        void Walk(JsonElement node)
        {
            switch (node.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var prop in node.EnumerateObject())
                    {
                        Require(!ForbiddenFieldNames.Contains(prop.Name),
                            $"Wire JSON exposed forbidden key '{prop.Name}'.");
                        Walk(prop.Value);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var item in node.EnumerateArray())
                        Walk(item);
                    break;
                case JsonValueKind.String:
                    string text = node.GetString() ?? string.Empty;
                    for (int i = 0; i < sentinels.Count; i++)
                    {
                        string sentinel = sentinels[i];
                        if (string.IsNullOrEmpty(sentinel)) continue;
                        Require(!text.Contains(sentinel, StringComparison.OrdinalIgnoreCase),
                            $"Decoded JSON string leaked sentinel '{sentinel}': '{text}'.");
                    }
                    break;
            }
        }
    }

    private static JsonElement FindPool(JsonElement pools, string figureId)
    {
        foreach (var pool in pools.EnumerateArray())
        {
            if (string.Equals(pool.GetProperty("figureId").GetString(), figureId, StringComparison.Ordinal))
                return pool;
        }
        throw new InvalidOperationException($"Missing expected pool '{figureId}' in [{string.Join(", ", EnumerateFigureIds(pools))}].");
    }

    private static List<string> EnumerateFigureIds(JsonElement pools)
    {
        var ids = new List<string>();
        foreach (var pool in pools.EnumerateArray())
            ids.Add(pool.GetProperty("figureId").GetString() ?? string.Empty);
        return ids;
    }

    private static bool HasModel(JsonElement models, string modelId)
    {
        foreach (var model in models.EnumerateArray())
        {
            if (string.Equals(model.GetProperty("modelId").GetString(), modelId, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    // -------------------------------------------------------------------------
    // Self-contained isolated 3-provider LocalDashboardHost test world
    // -------------------------------------------------------------------------
    private sealed partial class HostWorld : IAsyncDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("tokenscope-uf-host-");
        private readonly CodexCollector _codexCollector;
        private ClaudeCodeStore? _claudeStore;
        private ClaudeCodeCollector? _claudeCollector;
        private ClaudeQuotaSignalCollector? _claudeSignals;
        private readonly List<string> _sentinels = [];

        public FixtureSources Sources { get; }
        public TelemetryRepository Repository { get; }
        public LocalDashboardHost Host { get; }
        public HttpClient Client { get; } = new();
        public DateTimeOffset Now { get; }
        public IReadOnlyList<string> Sentinels => _sentinels;
        public ClaudeQuotaSignalCollector? ClaudeSignals => _claudeSignals;
        public string PersonalOrg { get; private set; } = string.Empty;
        public DateTimeOffset ClaudeProfileFetchedAt { get; private set; }
        public DateTimeOffset ClaudeReset5h { get; private set; }
        public DateTimeOffset ClaudeReset7d { get; private set; }
        private string _personalActor = string.Empty;
        private int _claudeWriteSeq;

        public AntigravityObservationStore AgStore =>
            (AntigravityObservationStore)GetPrivateField(Host, "_agStore");

        public T3CodeAnalyticsService T3Analytics =>
            (T3CodeAnalyticsService)GetPrivateField(Host, "_t3CodeAnalytics");

        public Task RefreshAsync(string provider) =>
            Host.RefreshUnifiedForecastAsync(provider, viewed: true, CancellationToken.None);

        private HostWorld(DateTimeOffset? fixedNow = null)
        {
            Now = fixedNow ?? DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            Sources = FixtureSources.Open(_root.FullName);
            Directory.CreateDirectory(Sources.CodexSessionsRoot);
            Directory.CreateDirectory(Path.Combine(Sources.T3Home, "userdata"));
            Directory.CreateDirectory(Path.Combine(Sources.T3Home, "caches"));
            Directory.CreateDirectory(Path.Combine(_root.FullName, "web"));

            _sentinels.Add(_root.Name);
            _sentinels.Add(_root.FullName);

            Repository = new TelemetryRepository(Path.Combine(_root.FullName, "codex.db"));
            _codexCollector = new CodexCollector(
                new CodexCollectorOptions
                {
                    SessionsRoot = Sources.CodexSessionsRoot,
                    CaptureMessageContent = false,
                    EnableFileSystemWatcher = false
                },
                new TelemetryIngestor(new CodexEventParser(), Repository),
                Repository);
            Host = NewHost();
            Host.UnifiedForecastManualRefresh = true;
        }

        public LocalDashboardHost NewHost()
        {
            var host = new LocalDashboardHost(
                Repository,
                _codexCollector,
                new SettingsStore(Path.Combine(_root.FullName, "settings.json")),
                new CodexProcessMonitor(),
                Path.Combine(_root.FullName, "web"),
                sessionTitleIndex: new CodexSessionTitleIndex(Repository, Sources.CodexSessionIndex));
            host.AttachFixtureSources(Sources);
            return host;
        }

        public static async Task<HostWorld> CreateEmptyAsync(DateTimeOffset? fixedNow = null)
        {
            var world = new HostWorld(fixedNow);
            await world.Repository.InitializeAsync();
            await world.Host.StartAsync();
            world.ConfigureAuthorizedClient();
            return world;
        }

        public static async Task<HostWorld> CreatePopulatedAsync()
        {
            var world = new HostWorld();
            await world.Repository.InitializeAsync();
            await world.SeedOpenAiCalibratedAndForeignAsync();
            await world.SeedClaudePersonalAndSchoolAsync();
            await world.SeedGoogleT3DatabaseAndSettingsAsync();
            await world.Host.StartAsync();
            world.ConfigureAuthorizedClient();
            await world.SeedGoogleObservationsAndRefreshTurnsAsync();
            return world;
        }

        public static async Task<HostWorld> CreateClaudeFixtureAsync(int extraTeamAccounts)
        {
            var world = new HostWorld();
            await world.Repository.InitializeAsync();
            await world.SeedClaudePersonalAndSchoolAsync(extraTeamAccounts);
            await world.Host.StartAsync();
            world.ConfigureAuthorizedClient();
            return world;
        }

        public static async Task<HostWorld> CreateClaudeMultiOrgConflictFixtureAsync()
        {
            var world = new HostWorld();
            await world.Repository.InitializeAsync();
            await world.SeedClaudeMultiOrgConflictAsync();
            await world.Host.StartAsync();
            world.ConfigureAuthorizedClient();
            return world;
        }

        private async Task SeedClaudeMultiOrgConflictAsync()
        {
            string sharedActor = Guid.NewGuid().ToString();
            string org1 = Guid.NewGuid().ToString();
            string org2 = Guid.NewGuid().ToString();
            _sentinels.Add(sharedActor);
            _sentinels.Add(org1);
            _sentinels.Add(org2);
            _sentinels.Add(ClaudeQuotaSignalKeys.Hash(sharedActor) ?? throw new InvalidOperationException("Hash returned null."));
            _sentinels.Add(ClaudeQuotaSignalKeys.Hash(org1) ?? throw new InvalidOperationException("Hash returned null."));
            _sentinels.Add(ClaudeQuotaSignalKeys.Hash(org2) ?? throw new InvalidOperationException("Hash returned null."));

            string folder1 = Path.Combine(_root.FullName, "claude-org-1");
            string folder2 = Path.Combine(_root.FullName, "claude-org-2");
            string projects1 = Path.Combine(folder1, "projects");
            string projects2 = Path.Combine(folder2, "projects");
            Directory.CreateDirectory(Path.Combine(folder1, "backups"));
            Directory.CreateDirectory(projects1);
            Directory.CreateDirectory(Path.Combine(folder2, "backups"));
            Directory.CreateDirectory(projects2);
            Directory.CreateDirectory(Path.Combine(Sources.DesktopDataRoot, "profile", "claude-code-sessions", sharedActor));

            File.WriteAllText(
                Path.Combine(Sources.T3Home, "userdata", "settings.json"),
                JsonSerializer.Serialize(new
                {
                    providerInstances = new Dictionary<string, object>
                    {
                        ["claude-org-1"] = new { driver = "claudeAgent", enabled = true, config = new { homePath = folder1 } },
                        ["claude-org-2"] = new { driver = "claudeAgent", enabled = true, config = new { homePath = folder2 } }
                    }
                }));

            var claudeDbPath = Path.Combine(_root.FullName, "claude.db");
            _claudeStore = new ClaudeCodeStore(claudeDbPath);
            await _claudeStore.InitializeAsync();

            var profileAt = Now.AddHours(-2);
            await _claudeStore.SyncInstanceRootsAsync(
                [
                    new ClaudeInstanceRootObservation(
                        projects1,
                        folder1,
                        ["claude-org-1"],
                        new ClaudeConfigIdentity(
                            ClaudeCodeTranscriptParser.OwnerHash(sharedActor),
                            ClaudeCodeTranscriptParser.OwnerHash(org1),
                            "claude_max",
                            profileAt,
                            1,
                            null)),
                    new ClaudeInstanceRootObservation(
                        projects2,
                        folder2,
                        ["claude-org-2"],
                        new ClaudeConfigIdentity(
                            ClaudeCodeTranscriptParser.OwnerHash(sharedActor),
                            ClaudeCodeTranscriptParser.OwnerHash(org2),
                            "claude_max",
                            profileAt,
                            1,
                            null))
                ],
                default);

            WriteFlexibleClaudeSnapshot(
                Path.Combine(folder1, ".claude.json"),
                sharedActor, org1, "claude_max", "fixture_max_tier", profileAt, Now.AddMinutes(-3),
                includeFiveHour: true, fiveHourActive: true, fiveHourUsed: 20.0, resets5h: Now.AddHours(3),
                includeWeeklyAll: true, weeklyActive: true, weeklyUsed: 15.0, resets7d: Now.AddDays(5),
                includeFable: true, fableActive: true, fableUsed: 10.0, resetsFable: Now.AddDays(5),
                ++_claudeWriteSeq);
            WriteFlexibleClaudeSnapshot(
                Path.Combine(folder2, ".claude.json"),
                sharedActor, org2, "claude_max", "fixture_max_tier", profileAt, Now.AddMinutes(-3),
                includeFiveHour: true, fiveHourActive: true, fiveHourUsed: 30.0, resets5h: Now.AddHours(4),
                includeWeeklyAll: true, weeklyActive: true, weeklyUsed: 25.0, resets7d: Now.AddDays(4),
                includeFable: true, fableActive: true, fableUsed: 12.0, resetsFable: Now.AddDays(4),
                ++_claudeWriteSeq);

            _claudeCollector = new ClaudeCodeCollector(_claudeStore, [projects1, projects2]);
            await _claudeCollector.ScanAsync();

            _claudeSignals = new ClaudeQuotaSignalCollector(
                new ClaudeQuotaSignalStore(claudeDbPath),
                Sources.ClaudeSignalOptions());
            await _claudeSignals.RunOnceAsync();

            Host.AttachClaudeQuotaSignals(_claudeSignals);
            Host.AttachClaudeCode(_claudeStore, _claudeCollector, Sources.DesktopDataRoot);
        }

        public static object GetPrivateField(object target, string fieldName) =>
            target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(target)
            ?? throw new InvalidOperationException($"Missing field '{fieldName}' on {target.GetType().Name}.");

        public static void SetStartupReadAhead(TelemetryRepository repository, Task task) =>
            typeof(TelemetryRepository)
                .GetProperty("StartupReadAhead", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(repository, task);

        public async Task StopBackgroundAgWorkerAsync(bool keepOverviewGoogleReader = false)
        {
            var method = typeof(LocalDashboardHost)
                .GetMethod("StopAntigravityObservationsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)method.Invoke(Host, null)!;
            if (keepOverviewGoogleReader)
            {
                Host.OverviewGoogleQuota = (at, days, token) =>
                    LocalDashboardHost.ReadAntigravityOverviewAsync(AgStore, Host._snapshotRevisions, at, days, token);
            }
        }

        public void SetClaudeCollectorStatus(
            string state,
            string? lastError,
            bool logsCaughtUp,
            bool clearLastPassAt = false)
        {
            var collector = _claudeSignals ?? throw new InvalidOperationException("Claude collector not attached.");
            var gate = GetPrivateField(collector, "_newBySource");
            var stateField = typeof(ClaudeQuotaSignalCollector).GetField("_state", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var errorField = typeof(ClaudeQuotaSignalCollector).GetField("_lastError", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var lastPassField = typeof(ClaudeQuotaSignalCollector).GetField("_lastPassAt", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var logsField = typeof(ClaudeQuotaSignalCollector).GetField("_logs", BindingFlags.Instance | BindingFlags.NonPublic)!;
            lock (gate)
            {
                stateField.SetValue(collector, state);
                errorField.SetValue(collector, lastError);
                lastPassField.SetValue(collector, clearLastPassAt ? null : (DateTimeOffset?)Now);
                logsField.SetValue(
                    collector,
                    new ClaudeQuotaLogStatus[]
                    {
                        new(Sources.T3Home, true, 1, 1024, 0, logsCaughtUp)
                    });
            }
        }

        public long GetQuotaFigureBookScope()
        {
            object service = GetPrivateField(Host, "_overviewSnapshots");
            object book = service.GetType().GetProperty("Quota", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(service)!;
            object bookGate = GetPrivateField(book, "_gate");
            lock (bookGate)
                return (long)GetPrivateField(book, "_scope");
        }

        public async Task WaitForOverviewIdleAsync()
        {
            object service = GetPrivateField(Host, "_overviewSnapshots");
            var cache = (System.Collections.IDictionary)GetPrivateField(service, "_cache");
            object serviceGate = GetPrivateField(service, "_gate");
            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < TimeSpan.FromSeconds(3))
            {
                bool anyRunning = false;
                lock (serviceGate)
                {
                    foreach (object? entry in cache.Values)
                    {
                        if (entry is not null
                            && entry.GetType().GetField("Running", BindingFlags.Instance | BindingFlags.Public) is { } runningField
                            && (bool)runningField.GetValue(entry)!)
                        {
                            anyRunning = true;
                            break;
                        }
                    }
                }
                if (!anyRunning)
                    return;
                await Task.Delay(10);
            }
        }

        public async Task<IAsyncDisposable> PauseOverviewPrewarmAsync()
        {
            await WaitForOverviewIdleAsync();
            object service = GetPrivateField(Host, "_overviewSnapshots");
            object serviceGate = GetPrivateField(service, "_gate");
            object currentQuotaGate = GetPrivateField(Host, "_currentQuotaGate");

            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new ManualResetEventSlim(false);
            var holder = Task.Factory.StartNew(() =>
            {
                lock (serviceGate)
                {
                    lock (currentQuotaGate)
                    {
                        held.TrySetResult();
                        release.Wait(TimeSpan.FromSeconds(20));
                    }
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            await held.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return new LockReleaseGuard(release, holder);
        }

        private sealed class LockReleaseGuard(ManualResetEventSlim release, Task holder) : IAsyncDisposable
        {
            private int _disposed;

            public async ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                    return;
                release.Set();
                try { await holder; }
                finally { release.Dispose(); }
            }
        }

        public async Task<JsonElement[]> WarmOverviewQuotaFiguresAsync()
        {
            using (var histResp = await Client.GetAsync("api/v1/overview/quota-history?tz=UTC&view=overview&days=1"))
            {
                string histBody = await histResp.Content.ReadAsStringAsync();
                Require(histResp.StatusCode == HttpStatusCode.OK,
                    $"Overview quota-history warmup failed: {(int)histResp.StatusCode} {histBody}");
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, "api/v1/overview/bootstrap?tz=UTC");
            req.Headers.Add("X-TokenScope-Quota", "1");
            using var resp = await Client.SendAsync(req);
            string body = await resp.Content.ReadAsStringAsync();
            Require(resp.StatusCode == HttpStatusCode.OK,
                $"Overview bootstrap quota warmup failed: {(int)resp.StatusCode} {body}");
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("quota", out var quota) || quota.ValueKind != JsonValueKind.Array)
                return [];
            var result = new List<JsonElement>();
            foreach (var elem in quota.EnumerateArray())
                result.Add(elem.Clone());
            return [.. result];
        }

        public void InvokeReleaseDashboardReadCaches()
        {
            var method = typeof(LocalDashboardHost)
                .GetMethod("ReleaseDashboardReadCaches", BindingFlags.Instance | BindingFlags.NonPublic)!;
            method.Invoke(Host, null);
        }

        public void BumpGoogleLedgerFingerprint(long newFingerprint)
        {
            var gate = GetPrivateField(T3Analytics, "_overviewGate");
            var field = typeof(T3CodeAnalyticsService)
                .GetField("_agSnapshot", BindingFlags.Instance | BindingFlags.NonPublic)!;
            lock (gate)
            {
                var current = (AntigravityLedgerSnapshot)field.GetValue(T3Analytics)!;
                field.SetValue(T3Analytics, current with { Fingerprint = newFingerprint });
            }
        }

        public async Task<DateTimeOffset> SeedOpenAiCalibratedSeriesAsync(
            string accountHash,
            string sessionId,
            string plan,
            DateTimeOffset reset7d,
            string source,
            int stepUsdMultiplier,
            bool insertQuotaSample,
            int endOffsetMinutes = -2,
            DateTimeOffset? earlierStepsReset7d = null,
            IReadOnlyList<string>? stepModels = null)
        {
            var startAt = Now.AddMinutes(endOffsetMinutes - 30);
            var endAt = Now.AddMinutes(endOffsetMinutes);

            await Repository.UpsertSessionAsync(new SessionSnapshot
            {
                SessionId = sessionId,
                Provider = "codex",
                SourcePath = Path.Combine(Sources.CodexSessionsRoot, sessionId + ".jsonl"),
                StartedAt = startAt,
                LastEventAt = endAt,
                Coverage = "full_history"
            });

            var tierEvents = new List<CodexServiceTierEvent>();
            if (stepModels is { Count: > 0 })
            {
                for (int s = 1; s <= 5; s++)
                {
                    string stepModel = stepModels[Math.Min(s - 1, stepModels.Count - 1)];
                    tierEvents.Add(new CodexServiceTierEvent(sessionId, startAt.AddMinutes(s * 6), "standard", stepModel));
                }
            }
            else
            {
                tierEvents.Add(new CodexServiceTierEvent(sessionId, startAt, "standard", CodexRateLedger.Astra63));
            }
            await Repository.RecordCodexServiceTiersAsync(sessionId, 0, tierEvents.Count, tierEvents);

            var obsList = new List<CodexRateLimitObservation>(6);
            var linksList = new List<CodexRateLimitAccountLink>(6);
            long cumInput = 0, cumCached = 0, cumCacheWrite = 0, cumOutput = 0, cumReasoning = 0, cumTotal = 0;

            for (int step = 0; step <= 5; step++)
            {
                var at = startAt.AddMinutes(step * 6);
                double used7d = step * 5.0;
                var stepReset = step < 5 ? (earlierStepsReset7d ?? reset7d) : reset7d;

                if (step > 0)
                {
                    long mult = Math.Max(1, stepUsdMultiplier);
                    var delta = new TokenUsage(
                        5_700_000 * mult,
                        5_000_000 * mult,
                        200_000 * mult,
                        300_000 * mult,
                        100_000 * mult,
                        6_000_000 * mult);
                    cumInput += delta.InputTokens;
                    cumCached += delta.CachedInputTokens;
                    cumCacheWrite += delta.CacheWriteInputTokens;
                    cumOutput += delta.OutputTokens;
                    cumReasoning += delta.ReasoningOutputTokens;
                    cumTotal += delta.ReportedTotalTokens;
                    var total = new TokenUsage(cumInput, cumCached, cumCacheWrite, cumOutput, cumReasoning, cumTotal);

                    await Repository.InsertTokenSampleAsync(
                        new TokenSample(
                            $"{sessionId}-sample-{step}",
                            "codex",
                            sessionId,
                            at,
                            total,
                            delta,
                            false,
                            ProvenanceGrade.LocalExact)
                        {
                            LogicalEventKey = EventKeyFactory.CreateLogicalToken("codex", sessionId, step),
                            TokenOrdinal = step,
                            SemanticFingerprint = EventKeyFactory.CreateTokenSemanticFingerprint(at, total, delta, null)
                        });
                }

                string key = Hash32($"{sessionId}-{accountHash}-{step}");
                obsList.Add(new CodexRateLimitObservation
                {
                    SourceEventKey = key,
                    EquivalenceKey = key,
                    Source = source,
                    ThreadId = sessionId,
                    OriginThreadId = sessionId,
                    CollectionItem = source == CodexRateLimitObservationSources.CodexAppServer
                        ? "rateLimitsByLimitId.codex"
                        : "rateLimits",
                    LimitId = "codex",
                    PlanType = plan,
                    ObservedAt = at,
                    ObservedAtRaw = at.UtcDateTime.ToString("O"),
                    FetchedAt = at,
                    IngestedAt = at,
                    PrimaryUsedPercent = used7d,
                    PrimaryWindowMinutes = 10080,
                    PrimaryResetsAtUnix = stepReset.ToUnixTimeSeconds()
                });
                linksList.Add(CodexRateLimitObservationExtractor.CreateAccountLink(
                    "observation",
                    key,
                    null,
                    accountHash,
                    CodexRateLimitAccountEvidence.AppServerAccountHash,
                    null,
                    at,
                    at));
            }

            await Repository.InsertCodexRateLimitObservationsAsync(obsList);
            await Repository.InsertCodexRateLimitAccountLinksAsync(linksList);

            if (insertQuotaSample)
            {
                await Repository.InsertQuotaSampleAsync(
                    EventKeyFactory.CreateCodexQuotaPoll(QuotaSources.CodexAppServerV2, "primary", reset7d, endAt),
                    "codex",
                    null,
                    endAt,
                    new QuotaWindow("primary", 25.0, 10080, reset7d, plan, ProvenanceGrade.OfficialLive)
                    {
                        Source = QuotaSources.CodexAppServerV2,
                        FetchedAt = endAt
                    });
            }

            Host._snapshotRevisions.Advance(SnapshotSource.Codex);
            return endAt;
        }

        public async Task InsertVerifiedOpenAiOfficialWindowAsync(
            string accountHash,
            string? planType,
            string windowName,
            int windowMinutes,
            double usedPercent,
            DateTimeOffset resetAt,
            DateTimeOffset at)
        {
            await Repository.InsertQuotaSampleAsync(
                EventKeyFactory.CreateCodexQuotaPoll(QuotaSources.CodexAppServerV2, windowName, resetAt, at),
                "codex",
                null,
                at,
                new QuotaWindow(windowName, usedPercent, windowMinutes, resetAt, planType, ProvenanceGrade.OfficialLive)
                {
                    Source = QuotaSources.CodexAppServerV2,
                    FetchedAt = at
                });

            string obsKey = Hash32($"oa-live-{accountHash}-{planType ?? "null"}-{windowName}-{at.UtcTicks}");
            var obs = new CodexRateLimitObservation
            {
                SourceEventKey = obsKey,
                EquivalenceKey = obsKey,
                Source = CodexRateLimitObservationSources.CodexAppServer,
                CollectionItem = "rateLimitsByLimitId.codex",
                LimitId = "codex",
                PlanType = planType,
                ObservedAt = at,
                ObservedAtRaw = at.UtcDateTime.ToString("O"),
                FetchedAt = at,
                IngestedAt = at,
                PrimaryUsedPercent = windowName == "primary" ? usedPercent : null,
                PrimaryWindowMinutes = windowName == "primary" ? windowMinutes : null,
                PrimaryResetsAtUnix = windowName == "primary" ? resetAt.ToUnixTimeSeconds() : null,
                SecondaryUsedPercent = windowName == "secondary" ? usedPercent : null,
                SecondaryWindowMinutes = windowName == "secondary" ? windowMinutes : null,
                SecondaryResetsAtUnix = windowName == "secondary" ? resetAt.ToUnixTimeSeconds() : null
            };
            await Repository.InsertCodexRateLimitObservationsAsync([obs]);
            await Repository.InsertCodexRateLimitAccountLinksAsync([
                CodexRateLimitObservationExtractor.CreateAccountLink(
                    "observation",
                    obsKey,
                    null,
                    accountHash,
                    CodexRateLimitAccountEvidence.AppServerAccountHash,
                    null,
                    at,
                    at)
            ]);
        }

        public void WriteAntigravityT3Settings(IReadOnlyList<string> instanceIds)
        {
            var providers = new Dictionary<string, object>();
            for (int i = 0; i < instanceIds.Count; i++)
                providers[instanceIds[i]] = new { driver = "antigravity", enabled = true };

            File.WriteAllText(
                Path.Combine(Sources.T3Home, "userdata", "settings.json"),
                JsonSerializer.Serialize(new { providerInstances = providers }));
        }

        public async Task SeedGoogleT3TurnsAsync(
            string instanceId,
            IReadOnlyList<string> models,
            IReadOnlyList<int> minuteOffsets) =>
            await SeedMultiInstanceGoogleT3TurnsAsync(
                new (string, IReadOnlyList<string>, IReadOnlyList<int>, long)[]
                {
                    (instanceId, models, minuteOffsets, 1L)
                });

        public async Task SeedMultiInstanceGoogleT3TurnsAsync(
            IReadOnlyList<(string InstanceId, IReadOnlyList<string> Models, IReadOnlyList<int> MinuteOffsets, long TokenScale)> specs)
        {
            await File.WriteAllTextAsync(
                Path.Combine(Sources.T3Home, "userdata", "desktop-last-started-version"),
                "0.1.13");

            string dbPath = Path.Combine(Sources.T3Home, "userdata", "statev2.sqlite");
            if (File.Exists(dbPath))
                File.Delete(dbPath);

            await using var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False");
            await connection.OpenAsync();
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE orchestration_v2_projection_provider_threads (
                    provider_thread_id TEXT PRIMARY KEY, driver TEXT, provider TEXT,
                    provider_instance_id TEXT, payload_json TEXT NOT NULL);
                CREATE TABLE orchestration_v2_projection_provider_turns (
                    provider_turn_id TEXT PRIMARY KEY, provider_thread_id TEXT NOT NULL,
                    run_attempt_id TEXT, status TEXT, started_at TEXT, completed_at TEXT,
                    payload_json TEXT NOT NULL);
                CREATE TABLE orchestration_v2_projection_run_attempts (
                    attempt_id TEXT PRIMARY KEY, run_id TEXT, payload_json TEXT NOT NULL);
                CREATE TABLE orchestration_v2_projection_runs (
                    run_id TEXT PRIMARY KEY, payload_json TEXT NOT NULL);
                INSERT INTO orchestration_v2_projection_runs VALUES ('run-ag','{"modelSelection":{"model":"gemini-4-neon"}}');
                INSERT INTO orchestration_v2_projection_run_attempts VALUES ('attempt-ag','run-ag','{}');
                """;
            await cmd.ExecuteNonQueryAsync();

            for (int s = 0; s < specs.Count; s++)
            {
                var (instanceId, models, minuteOffsets, tokenScale) = specs[s];
                long scale = Math.Max(1L, tokenScale);

                cmd.Parameters.Clear();
                cmd.CommandText = """
                    INSERT INTO orchestration_v2_projection_provider_threads
                        VALUES ($tid,'antigravity','antigravity',$inst,$threadJson);
                    """;
                cmd.Parameters.AddWithValue("$tid", $"thread-{instanceId}");
                cmd.Parameters.AddWithValue("$inst", instanceId);
                cmd.Parameters.AddWithValue(
                    "$threadJson",
                    JsonSerializer.Serialize(new
                    {
                        driver = "antigravity",
                        providerInstanceId = instanceId,
                        nativeThreadRef = new { driver = "antigravity", nativeId = $"conv-{instanceId}-1" }
                    }));
                await cmd.ExecuteNonQueryAsync();

                for (int k = 0; k < models.Count; k++)
                {
                    var turnAt = Now.AddMinutes(minuteOffsets[k]);
                    cmd.Parameters.Clear();
                    cmd.CommandText = """
                        INSERT INTO orchestration_v2_projection_provider_turns
                            VALUES ($id,$tid,'attempt-ag','completed',$at,$at,$turnJson);
                        """;
                    cmd.Parameters.AddWithValue("$id", $"turn-{instanceId}-{k + 1}");
                    cmd.Parameters.AddWithValue("$tid", $"thread-{instanceId}");
                    cmd.Parameters.AddWithValue("$at", turnAt.ToString("O"));
                    cmd.Parameters.AddWithValue(
                        "$turnJson",
                        JsonSerializer.Serialize(new
                        {
                            id = $"turn-{instanceId}-{k + 1}",
                            model = models[k],
                            nativeTurnRef = new { driver = "antigravity", nativeId = $"native-turn-{instanceId}-{k + 1}" },
                            turnTokenUsage = new
                            {
                                usageStatus = "complete",
                                usageScope = "main_agent",
                                inputTokens = 45_000_000L * scale,
                                cachedInputTokens = 40_000_000L * scale,
                                cacheCreationTokens = 0L,
                                outputTokens = 5_000_000L * scale,
                                reasoningTokens = 0L,
                                models = new[] { models[k] },
                                hasSubagents = false
                            }
                        }));
                    await cmd.ExecuteNonQueryAsync();
                }
            }

            await T3Analytics.RefreshOverviewTurnsAsync(Host._snapshotRevisions, default);
        }

        public void ArchivePersonalClaudeJson(string suffix)
        {
            string currentPath = Path.Combine(ClaudePersonalFolder, ".claude.json");
            string backupPath = Path.Combine(ClaudePersonalFolder, "backups", $".claude.json.{suffix}");
            File.Copy(currentPath, backupPath, overwrite: true);
            File.SetLastWriteTimeUtc(backupPath, DateTime.UtcNow.AddSeconds(++_claudeWriteSeq));
        }

        public void WritePersonalClaudeSnapshotAndTouch(
            DateTimeOffset fetchedAt,
            string organization,
            DateTimeOffset profileFetchedAt,
            bool includeFiveHour,
            bool fiveHourActive,
            double fiveHourUsed,
            DateTimeOffset? resets5h,
            bool includeWeeklyAll,
            bool weeklyActive,
            double weeklyUsed,
            DateTimeOffset? resets7d,
            bool includeFable,
            bool fableActive,
            double fableUsed,
            DateTimeOffset? resetsFable)
        {
            string path = Path.Combine(ClaudePersonalFolder, ".claude.json");
            WriteFlexibleClaudeSnapshot(
                path,
                _personalActor,
                organization,
                "claude_max",
                "fixture_max_tier",
                profileFetchedAt,
                fetchedAt,
                includeFiveHour, fiveHourActive, fiveHourUsed, resets5h,
                includeWeeklyAll, weeklyActive, weeklyUsed, resets7d,
                includeFable, fableActive, fableUsed, resetsFable,
                ++_claudeWriteSeq);
        }

        public void WritePersonalClaudeBackupSnapshotAndTouch(
            string suffix,
            DateTimeOffset fetchedAt,
            string organization,
            DateTimeOffset profileFetchedAt,
            bool includeFiveHour,
            bool fiveHourActive,
            double fiveHourUsed,
            DateTimeOffset? resets5h,
            bool includeWeeklyAll,
            bool weeklyActive,
            double weeklyUsed,
            DateTimeOffset? resets7d,
            bool includeFable,
            bool fableActive,
            double fableUsed,
            DateTimeOffset? resetsFable)
        {
            string path = Path.Combine(ClaudePersonalFolder, "backups", $".claude.json.{suffix}");
            WriteFlexibleClaudeSnapshot(
                path,
                _personalActor,
                organization,
                "claude_max",
                "fixture_max_tier",
                profileFetchedAt,
                fetchedAt,
                includeFiveHour, fiveHourActive, fiveHourUsed, resets5h,
                includeWeeklyAll, weeklyActive, weeklyUsed, resets7d,
                includeFable, fableActive, fableUsed, resetsFable,
                ++_claudeWriteSeq);
        }

        private static void WriteFlexibleClaudeSnapshot(
            string path,
            string actor,
            string organization,
            string plan,
            string tier,
            DateTimeOffset profileFetchedAt,
            DateTimeOffset fetchedAt,
            bool includeFiveHour,
            bool fiveHourActive,
            double fiveHourUsed,
            DateTimeOffset? resets5h,
            bool includeWeeklyAll,
            bool weeklyActive,
            double weeklyUsed,
            DateTimeOffset? resets7d,
            bool includeFable,
            bool fableActive,
            double fableUsed,
            DateTimeOffset? resetsFable,
            int writeSeq)
        {
            var limits = new List<object>();
            var shares = new List<object>();

            if (includeFiveHour)
            {
                limits.Add(new
                {
                    kind = "session",
                    is_active = fiveHourActive,
                    percent_precise = fiveHourUsed,
                    resets_at = resets5h?.ToString("O")
                });
            }

            if (includeWeeklyAll)
            {
                limits.Add(new
                {
                    kind = "weekly_all",
                    is_active = weeklyActive,
                    percent_precise = weeklyUsed,
                    resets_at = resets7d?.ToString("O")
                });
            }

            if (includeFable)
            {
                int fableIdx = limits.Count;
                limits.Add(new
                {
                    kind = "weekly_scoped",
                    is_active = fableActive,
                    percent_precise = fableUsed,
                    resets_at = resetsFable?.ToString("O"),
                    scope = new { model = new { display_name = "Fable" } }
                });
                shares.Add(new
                {
                    limit_index = fableIdx,
                    allowance_percent_of_weekly = 50,
                    used_percent_of_weekly = fableUsed * 0.5
                });
            }

            File.WriteAllText(
                path,
                JsonSerializer.Serialize(new
                {
                    oauthAccount = new
                    {
                        accountUuid = actor,
                        organizationUuid = organization,
                        organizationType = plan,
                        organizationRateLimitTier = tier,
                        profileFetchedAt = profileFetchedAt.ToUnixTimeMilliseconds()
                    },
                    cachedUsageUtilization = new
                    {
                        accountUuid = actor,
                        fetchedAtMs = fetchedAt.ToUnixTimeMilliseconds(),
                        utilization = new
                        {
                            limits,
                            weekly_scoped_shares = shares
                        }
                    }
                }));
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(writeSeq));
        }

        private void ConfigureAuthorizedClient()
        {
            Client.BaseAddress = Host.BaseUri!;
            string token = Host.GetDashboardUri().Fragment["#token=".Length..];
            Client.DefaultRequestHeaders.Add("X-TokenScope-Token", token);
        }

        public async Task WriteOpenAiExhaustedSingleReadingAsync(string accountHash)
        {
            var at = Now.AddMinutes(-4);
            var reset = Now.AddDays(5);
            await Repository.InsertQuotaSampleAsync(
                EventKeyFactory.CreateCodexQuotaPoll(QuotaSources.CodexAppServerV2, "primary", reset, at),
                "codex",
                null,
                at,
                new QuotaWindow("primary", 100.0, 10080, reset, "pro", ProvenanceGrade.OfficialLive)
                {
                    Source = QuotaSources.CodexAppServerV2,
                    FetchedAt = at
                });

            string obsKey = Hash32("exhausted-" + accountHash);
            await Repository.InsertCodexRateLimitObservationsAsync([
                new CodexRateLimitObservation
                {
                    SourceEventKey = obsKey,
                    EquivalenceKey = obsKey,
                    Source = CodexRateLimitObservationSources.CodexAppServer,
                    CollectionItem = "rateLimitsByLimitId.codex",
                    LimitId = "codex",
                    PlanType = "pro",
                    ObservedAt = at,
                    ObservedAtRaw = at.UtcDateTime.ToString("O"),
                    FetchedAt = at,
                    IngestedAt = at,
                    PrimaryUsedPercent = 100.0,
                    PrimaryWindowMinutes = 10080,
                    PrimaryResetsAtUnix = reset.ToUnixTimeSeconds()
                }
            ]);
            await Repository.InsertCodexRateLimitAccountLinksAsync([
                CodexRateLimitObservationExtractor.CreateAccountLink(
                    "observation",
                    obsKey,
                    null,
                    accountHash,
                    CodexRateLimitAccountEvidence.AppServerAccountHash,
                    null,
                    at,
                    at)
            ]);
            Host._snapshotRevisions.Advance(SnapshotSource.Codex);
        }

        private async Task SeedOpenAiCalibratedAndForeignAsync()
        {
            string activeAcct = CodexRateLimitObservationExtractor.AccountScopeHash("SENTINEL_OPENAI_ACTIVE_9F8E");
            string foreignAcct = CodexRateLimitObservationExtractor.AccountScopeHash("SENTINEL_OPENAI_FOREIGN_1B2C");
            _sentinels.Add("SENTINEL_OPENAI_ACTIVE_9F8E");
            _sentinels.Add("SENTINEL_OPENAI_FOREIGN_1B2C");
            _sentinels.Add(activeAcct);
            _sentinels.Add(foreignAcct);

            // Seed a foreign historical account earlier in the day so isolation is proved end-to-end.
            var foreignAt = Now.AddHours(-3);
            var foreignReset = Now.AddDays(6);
            string foreignObsKey = Hash32("oa-foreign-" + foreignAcct);
            await Repository.InsertCodexRateLimitObservationsAsync([
                new CodexRateLimitObservation
                {
                    SourceEventKey = foreignObsKey,
                    EquivalenceKey = foreignObsKey,
                    Source = CodexRateLimitObservationSources.CodexAppServer,
                    CollectionItem = "rateLimitsByLimitId.codex",
                    LimitId = "codex",
                    PlanType = "pro",
                    ObservedAt = foreignAt,
                    ObservedAtRaw = foreignAt.UtcDateTime.ToString("O"),
                    FetchedAt = foreignAt,
                    IngestedAt = foreignAt,
                    PrimaryUsedPercent = 88.0,
                    PrimaryWindowMinutes = 10080,
                    PrimaryResetsAtUnix = foreignReset.ToUnixTimeSeconds()
                }
            ]);
            await Repository.InsertCodexRateLimitAccountLinksAsync([
                CodexRateLimitObservationExtractor.CreateAccountLink(
                    "observation",
                    foreignObsKey,
                    null,
                    foreignAcct,
                    CodexRateLimitAccountEvidence.AppServerAccountHash,
                    null,
                    foreignAt,
                    foreignAt)
            ]);

            // Seed active account: 6 readings (0..25% weekly, 0..50% 5h) + 5 Astra $20 API calls paired by (at, session).
            const string session = "oa-calibrated-session";
            var startAt = Now.AddMinutes(-32);
            var endAt = Now.AddMinutes(-2);
            var reset7d = Now.AddDays(5);
            var reset5h = Now.AddHours(4);

            await Repository.UpsertSessionAsync(new SessionSnapshot
            {
                SessionId = session,
                Provider = "codex",
                SourcePath = Path.Combine(Sources.CodexSessionsRoot, session + ".jsonl"),
                StartedAt = startAt,
                LastEventAt = endAt,
                Coverage = "full_history"
            });
            await Repository.RecordCodexServiceTiersAsync(
                session,
                0,
                1,
                [new CodexServiceTierEvent(session, startAt, "standard", CodexRateLedger.Astra63)]);

            var obsList = new List<CodexRateLimitObservation>(6);
            var linksList = new List<CodexRateLimitAccountLink>(6);
            long cumInput = 0, cumCached = 0, cumCacheWrite = 0, cumOutput = 0, cumReasoning = 0, cumTotal = 0;

            for (int step = 0; step <= 5; step++)
            {
                var at = startAt.AddMinutes(step * 6);
                double used7d = step * 5.0;  // 0, 5, 10, 15, 20, 25% -> remaining 75%
                double used5h = step * 10.0; // 0, 10, 20, 30, 40, 50% -> remaining 50%

                if (step > 0)
                {
                    // Exact $20.00 Astra call: 500k fresh ($4) + 5M cached ($2) + 200k write ($2) + 300k output ($12)
                    var delta = new TokenUsage(5_700_000, 5_000_000, 200_000, 300_000, 100_000, 6_000_000);
                    cumInput += delta.InputTokens;
                    cumCached += delta.CachedInputTokens;
                    cumCacheWrite += delta.CacheWriteInputTokens;
                    cumOutput += delta.OutputTokens;
                    cumReasoning += delta.ReasoningOutputTokens;
                    cumTotal += delta.ReportedTotalTokens;
                    var total = new TokenUsage(cumInput, cumCached, cumCacheWrite, cumOutput, cumReasoning, cumTotal);

                    await Repository.InsertTokenSampleAsync(
                        new TokenSample(
                            $"oa-sample-{step}",
                            "codex",
                            session,
                            at,
                            total,
                            delta,
                            false,
                            ProvenanceGrade.LocalExact)
                        {
                            LogicalEventKey = EventKeyFactory.CreateLogicalToken("codex", session, step),
                            TokenOrdinal = step,
                            SemanticFingerprint = EventKeyFactory.CreateTokenSemanticFingerprint(at, total, delta, null)
                        });
                }

                string key = Hash32($"oa-active-{activeAcct}-{step}");
                obsList.Add(new CodexRateLimitObservation
                {
                    SourceEventKey = key,
                    EquivalenceKey = key,
                    Source = CodexRateLimitObservationSources.CodexAppServer,
                    ThreadId = session,
                    OriginThreadId = session,
                    CollectionItem = "rateLimitsByLimitId.codex",
                    LimitId = "codex",
                    PlanType = "pro",
                    ObservedAt = at,
                    ObservedAtRaw = at.UtcDateTime.ToString("O"),
                    FetchedAt = at,
                    IngestedAt = at,
                    PrimaryUsedPercent = used7d,
                    PrimaryWindowMinutes = 10080,
                    PrimaryResetsAtUnix = reset7d.ToUnixTimeSeconds(),
                    SecondaryUsedPercent = used5h,
                    SecondaryWindowMinutes = 300,
                    SecondaryResetsAtUnix = reset5h.ToUnixTimeSeconds()
                });
                linksList.Add(CodexRateLimitObservationExtractor.CreateAccountLink(
                    "observation",
                    key,
                    null,
                    activeAcct,
                    CodexRateLimitAccountEvidence.AppServerAccountHash,
                    null,
                    at,
                    at));
            }

            await Repository.InsertCodexRateLimitObservationsAsync(obsList);
            await Repository.InsertCodexRateLimitAccountLinksAsync(linksList);

            // Live official windows (primary 7d at 25% used, secondary 5h at 50% used).
            await Repository.InsertQuotaSampleAsync(
                EventKeyFactory.CreateCodexQuotaPoll(QuotaSources.CodexAppServerV2, "primary", reset7d, endAt),
                "codex",
                null,
                endAt,
                new QuotaWindow("primary", 25.0, 10080, reset7d, "pro", ProvenanceGrade.OfficialLive)
                {
                    Source = QuotaSources.CodexAppServerV2,
                    FetchedAt = endAt
                });
            await Repository.InsertQuotaSampleAsync(
                EventKeyFactory.CreateCodexQuotaPoll(QuotaSources.CodexAppServerV2, "secondary", reset5h, endAt),
                "codex",
                null,
                endAt,
                new QuotaWindow("secondary", 50.0, 300, reset5h, "pro", ProvenanceGrade.OfficialLive)
                {
                    Source = QuotaSources.CodexAppServerV2,
                    FetchedAt = endAt
                });
            Host._snapshotRevisions.Advance(SnapshotSource.Codex);
        }

        private string ClaudePersonalFolder => Path.Combine(_root.FullName, "claude-personal");
        private string ClaudeSchoolFolder => Path.Combine(_root.FullName, "claude-school");

        private async Task SeedClaudePersonalAndSchoolAsync(int extraTeamAccounts = 0)
        {
            string personalActor = Guid.NewGuid().ToString();
            string personalOrg = Guid.NewGuid().ToString();
            string schoolActor = Guid.NewGuid().ToString();
            string schoolOrg = Guid.NewGuid().ToString();
            _personalActor = personalActor;
            PersonalOrg = personalOrg;

            _sentinels.Add(personalActor);
            _sentinels.Add(personalOrg);
            _sentinels.Add(schoolActor);
            _sentinels.Add(schoolOrg);
            _sentinels.Add(ClaudeQuotaSignalKeys.Digest(personalActor));
            _sentinels.Add(ClaudeQuotaSignalKeys.Digest(schoolActor));
            _sentinels.Add(ClaudeQuotaSignalKeys.Hash(personalActor) ?? throw new InvalidOperationException("Hash returned null."));
            _sentinels.Add(ClaudeQuotaSignalKeys.Hash(schoolActor) ?? throw new InvalidOperationException("Hash returned null."));
            _sentinels.Add(ClaudeQuotaSignalKeys.Hash(personalOrg) ?? throw new InvalidOperationException("Hash returned null."));
            _sentinels.Add(ClaudeQuotaSignalKeys.Hash(schoolOrg) ?? throw new InvalidOperationException("Hash returned null."));
            _sentinels.Add("fixture_max_tier");
            _sentinels.Add("fixture_ent_tier");
            _sentinels.Add("fixture_team_tier");
            _sentinels.Add("SENTINEL_SCOPE_SECRET");
            _sentinels.Add("SENTINEL_CLAUDE_MSG_KEY");

            string personalProjects = Path.Combine(ClaudePersonalFolder, "projects");
            string schoolProjects = Path.Combine(ClaudeSchoolFolder, "projects");
            Directory.CreateDirectory(Path.Combine(ClaudePersonalFolder, "backups"));
            Directory.CreateDirectory(personalProjects);
            Directory.CreateDirectory(Path.Combine(ClaudeSchoolFolder, "backups"));
            Directory.CreateDirectory(schoolProjects);
            Directory.CreateDirectory(Path.Combine(Sources.DesktopDataRoot, "profile", "claude-code-sessions", personalActor));
            Directory.CreateDirectory(Path.Combine(Sources.DesktopDataRoot, "profile", "claude-code-sessions", schoolActor));

            var extraTeamFolders = new List<(string InstanceId, string Folder, string Projects, string Actor, string Org)>(extraTeamAccounts);
            for (int e = 0; e < extraTeamAccounts; e++)
            {
                string teamActor = Guid.NewGuid().ToString();
                string teamOrg = Guid.NewGuid().ToString();
                string folder = Path.Combine(_root.FullName, $"claude-team-{e + 1}");
                string projects = Path.Combine(folder, "projects");
                Directory.CreateDirectory(Path.Combine(folder, "backups"));
                Directory.CreateDirectory(projects);
                Directory.CreateDirectory(Path.Combine(Sources.DesktopDataRoot, "profile", "claude-code-sessions", teamActor));
                _sentinels.Add(teamActor);
                _sentinels.Add(teamOrg);
                _sentinels.Add(ClaudeQuotaSignalKeys.Hash(teamActor) ?? throw new InvalidOperationException("Hash returned null."));
                _sentinels.Add(ClaudeQuotaSignalKeys.Hash(teamOrg) ?? throw new InvalidOperationException("Hash returned null."));
                extraTeamFolders.Add(($"claude-team-{e + 1}", folder, projects, teamActor, teamOrg));
            }

            // Write T3 settings before signal collection so Claude instances are discovered.
            WriteT3Settings(extraTeamFolders.Select(t => (t.InstanceId, t.Folder)).ToArray());

            var claudeDbPath = Path.Combine(_root.FullName, "claude.db");
            _claudeStore = new ClaudeCodeStore(claudeDbPath);
            await _claudeStore.InitializeAsync();

            var profileFetchedAt = Now.AddHours(-3);
            ClaudeProfileFetchedAt = profileFetchedAt;
            var roots = new List<ClaudeInstanceRootObservation>
            {
                new(
                    personalProjects,
                    ClaudePersonalFolder,
                    ["claude-personal"],
                    new ClaudeConfigIdentity(
                        ClaudeCodeTranscriptParser.OwnerHash(personalActor),
                        ClaudeCodeTranscriptParser.OwnerHash(personalOrg),
                        "claude_max",
                        profileFetchedAt,
                        1,
                        null)),
                new(
                    schoolProjects,
                    ClaudeSchoolFolder,
                    ["claude-school"],
                    new ClaudeConfigIdentity(
                        ClaudeCodeTranscriptParser.OwnerHash(schoolActor),
                        ClaudeCodeTranscriptParser.OwnerHash(schoolOrg),
                        "claude_enterprise",
                        profileFetchedAt,
                        1,
                        null))
            };
            foreach (var team in extraTeamFolders)
            {
                roots.Add(new ClaudeInstanceRootObservation(
                    team.Projects,
                    team.Folder,
                    [team.InstanceId],
                    new ClaudeConfigIdentity(
                        ClaudeCodeTranscriptParser.OwnerHash(team.Actor),
                        ClaudeCodeTranscriptParser.OwnerHash(team.Org),
                        "claude_team",
                        profileFetchedAt,
                        1,
                        null)));
            }
            await _claudeStore.SyncInstanceRootsAsync(roots, default);

            var claudeReset5h = Now.AddHours(3);
            var claudeReset7d = Now.AddDays(5);
            ClaudeReset5h = claudeReset5h;
            ClaudeReset7d = claudeReset7d;

            // Personal snapshots across 5 steps (0% -> 20% five_hour, 0% -> 10% weekly_all, 0% -> 15% scoped Fable).
            var personalRecords = new List<ClaudeTranscriptRecord>
            {
                new(ClaudeTranscriptKind.SessionOwner, "cl-personal-sess", null)
                {
                    OwnerAccount = ClaudeCodeTranscriptParser.OwnerHash(personalActor),
                    OwnerOrganization = ClaudeCodeTranscriptParser.OwnerHash(personalOrg)
                }
            };

            for (int step = 0; step <= 4; step++)
            {
                var snapAt = Now.AddMinutes(-34 + step * 7);
                string filePath = step < 4
                    ? Path.Combine(ClaudePersonalFolder, "backups", $".claude.json.backup.{step + 1}")
                    : Path.Combine(ClaudePersonalFolder, ".claude.json");

                WriteClaudeSnapshot(
                    filePath,
                    personalActor,
                    personalOrg,
                    "claude_max",
                    "fixture_max_tier",
                    profileFetchedAt,
                    snapAt,
                    fiveHourUsed: step * 5.0,
                    weeklyUsed: step * 2.5,
                    resets5h: claudeReset5h,
                    resets7d: claudeReset7d,
                    scopedFableUsed: step * 3.0,
                    includePoisonScoped: true);

                if (step > 0)
                {
                    var callAt = snapAt.AddMinutes(-2);
                    personalRecords.Add(new ClaudeTranscriptRecord(ClaudeTranscriptKind.Usage, "cl-personal-sess", callAt)
                    {
                        MessageKey = $"SENTINEL_CLAUDE_MSG_KEY_{step}",
                        Model = ClaudeModelPricing.CurrentOpus,
                        Speed = "standard",
                        InputTokens = 1_000_000,
                        OutputTokens = 200_000,
                        CacheReadTokens = 5_000_000,
                        CacheWrite5mTokens = 200_000,
                        CacheWrite1hTokens = 0
                    });
                    personalRecords.Add(new ClaudeTranscriptRecord(ClaudeTranscriptKind.Usage, "cl-personal-sess", callAt.AddMinutes(1))
                    {
                        MessageKey = $"SENTINEL_CLAUDE_MSG_KEY_FABLE_{step}",
                        Model = "claude-fable-5-2",
                        Speed = "standard",
                        InputTokens = 500_000,
                        OutputTokens = 100_000,
                        CacheReadTokens = 2_000_000,
                        CacheWrite5mTokens = 100_000,
                        CacheWrite1hTokens = 0
                    });
                }
            }

            await _claudeStore.ApplyAsync(
                Path.Combine(personalProjects, "personal.jsonl"),
                "cl-personal-sess",
                "fixture-personal",
                false,
                personalRecords,
                1000,
                1000,
                Now.AddMinutes(-2),
                new ClaudeReadContext(personalProjects, null, true),
                default);
            await _claudeStore.RefreshAttributionAsync(new ClaudeAttributionOptions(false), 100, default);

            // Organization snapshot (verified enterprise login, T4 official-only reading: 10% 5h, 35% 7d -> 90% / 65% remaining).
            WriteClaudeSnapshot(
                Path.Combine(ClaudeSchoolFolder, ".claude.json"),
                schoolActor,
                schoolOrg,
                "claude_enterprise",
                "fixture_ent_tier",
                profileFetchedAt,
                Now.AddMinutes(-6),
                fiveHourUsed: 10.0,
                weeklyUsed: 35.0,
                resets5h: claudeReset5h.AddMinutes(30),
                resets7d: claudeReset7d.AddHours(6),
                scopedFableUsed: null,
                includePoisonScoped: false);

            var scanRoots = new List<string> { personalProjects, schoolProjects };
            for (int e = 0; e < extraTeamFolders.Count; e++)
            {
                var team = extraTeamFolders[e];
                scanRoots.Add(team.Projects);
                WriteClaudeSnapshot(
                    Path.Combine(team.Folder, ".claude.json"),
                    team.Actor,
                    team.Org,
                    "claude_team",
                    "fixture_team_tier",
                    profileFetchedAt,
                    Now.AddMinutes(-5),
                    fiveHourUsed: 12.0 + e,
                    weeklyUsed: 22.0 + e,
                    resets5h: claudeReset5h.AddMinutes(45 + e * 5),
                    resets7d: claudeReset7d.AddHours(8 + e),
                    scopedFableUsed: null,
                    includePoisonScoped: false);
            }

            _claudeCollector = new ClaudeCodeCollector(_claudeStore, scanRoots);
            await _claudeCollector.ScanAsync();

            _claudeSignals = new ClaudeQuotaSignalCollector(
                new ClaudeQuotaSignalStore(claudeDbPath),
                Sources.ClaudeSignalOptions());
            await _claudeSignals.RunOnceAsync();

            Host.AttachClaudeQuotaSignals(_claudeSignals);
            Host.AttachClaudeCode(_claudeStore, _claudeCollector, Sources.DesktopDataRoot);
        }

        private void WriteT3Settings((string InstanceId, string Folder)[]? extraClaudeInstances = null)
        {
            var providers = new Dictionary<string, object>
            {
                ["claude-personal"] = new
                {
                    driver = "claudeAgent",
                    enabled = true,
                    config = new { homePath = ClaudePersonalFolder }
                },
                ["claude-school"] = new
                {
                    driver = "claudeAgent",
                    enabled = true,
                    config = new { homePath = ClaudeSchoolFolder }
                },
                ["ag-alpha"] = new { driver = "antigravity", enabled = true },
                ["ag-beta"] = new { driver = "antigravity", enabled = true }
            };
            if (extraClaudeInstances is not null)
            {
                for (int i = 0; i < extraClaudeInstances.Length; i++)
                {
                    providers[extraClaudeInstances[i].InstanceId] = new
                    {
                        driver = "claudeAgent",
                        enabled = true,
                        config = new { homePath = extraClaudeInstances[i].Folder }
                    };
                }
            }
            File.WriteAllText(
                Path.Combine(Sources.T3Home, "userdata", "settings.json"),
                JsonSerializer.Serialize(new { providerInstances = providers }));
        }

        private static void WriteClaudeSnapshot(
            string path,
            string actor,
            string organization,
            string plan,
            string tier,
            DateTimeOffset profileFetchedAt,
            DateTimeOffset fetchedAt,
            double fiveHourUsed,
            double weeklyUsed,
            DateTimeOffset resets5h,
            DateTimeOffset resets7d,
            double? scopedFableUsed,
            bool includePoisonScoped)
        {
            var limits = new List<object>
            {
                new
                {
                    kind = "session",
                    is_active = true,
                    percent_precise = fiveHourUsed,
                    resets_at = resets5h.ToString("O")
                },
                new
                {
                    kind = "weekly_all",
                    is_active = true,
                    percent_precise = weeklyUsed,
                    resets_at = resets7d.ToString("O")
                }
            };
            var shares = new List<object>();

            if (scopedFableUsed is { } fableUsed)
            {
                limits.Add(new
                {
                    kind = "weekly_scoped",
                    is_active = true,
                    percent_precise = fableUsed,
                    resets_at = resets7d.ToString("O"),
                    scope = new { model = new { display_name = "Fable" } }
                });
                shares.Add(new
                {
                    limit_index = 2,
                    allowance_percent_of_weekly = 50,
                    used_percent_of_weekly = fableUsed * 0.5
                });
            }

            if (includePoisonScoped)
            {
                limits.Add(new
                {
                    kind = "weekly_scoped",
                    is_active = true,
                    percent_precise = 7.0,
                    resets_at = resets7d.ToString("O"),
                    scope = new { model = new { display_name = "SENTINEL_SCOPE_SECRET" } }
                });
                shares.Add(new
                {
                    limit_index = limits.Count - 1,
                    allowance_percent_of_weekly = 25,
                    used_percent_of_weekly = 1.75
                });
            }

            File.WriteAllText(
                path,
                JsonSerializer.Serialize(new
                {
                    oauthAccount = new
                    {
                        accountUuid = actor,
                        organizationUuid = organization,
                        organizationType = plan,
                        organizationRateLimitTier = tier,
                        profileFetchedAt = profileFetchedAt.ToUnixTimeMilliseconds()
                    },
                    cachedUsageUtilization = new
                    {
                        accountUuid = actor,
                        fetchedAtMs = fetchedAt.ToUnixTimeMilliseconds(),
                        utilization = new
                        {
                            limits,
                            weekly_scoped_shares = shares
                        }
                    }
                }));
        }

        private async Task SeedGoogleT3DatabaseAndSettingsAsync()
        {
            _sentinels.Add("SENTINEL_GOOGLE_SECRET_PROMPT");
            WriteT3Settings();
            await File.WriteAllTextAsync(
                Path.Combine(Sources.T3Home, "userdata", "desktop-last-started-version"),
                "0.1.13");

            // Write matching cache snapshots so the background AntigravityObservationWorker
            // observes the exact same two instances and final readings without scope drift.
            var finalAt = Now.AddMinutes(-6);
            var alphaReset5h = Now.AddHours(4);
            var alphaReset7d = Now.AddDays(6);
            var betaReset7d = Now.AddDays(3);

            await File.WriteAllTextAsync(
                Path.Combine(Sources.T3Home, "caches", "ag-alpha.json"),
                JsonSerializer.Serialize(new
                {
                    driver = "antigravity",
                    instanceId = "ag-alpha",
                    usageLimits = new
                    {
                        checkedAt = finalAt,
                        windows = new object[]
                        {
                            new
                            {
                                id = "gemini-5h",
                                label = "Gemini Models · 5-hour",
                                kind = "session",
                                windowDurationMins = 300,
                                usedPercent = 40.0,
                                resetsAt = alphaReset5h
                            },
                            new
                            {
                                id = "gemini-weekly",
                                label = "Gemini Models · Weekly",
                                kind = "weekly",
                                windowDurationMins = 10080,
                                usedPercent = 20.0,
                                resetsAt = alphaReset7d
                            }
                        }
                    }
                }));
            await File.WriteAllTextAsync(
                Path.Combine(Sources.T3Home, "caches", "ag-beta.json"),
                JsonSerializer.Serialize(new
                {
                    driver = "antigravity",
                    instanceId = "ag-beta",
                    usageLimits = new
                    {
                        checkedAt = finalAt,
                        windows = new object[]
                        {
                            new
                            {
                                id = "gemini-weekly",
                                label = "Gemini Models · Weekly",
                                kind = "weekly",
                                windowDurationMins = 10080,
                                usedPercent = 100.0,
                                resetsAt = betaReset7d
                            }
                        }
                    }
                }));

            string dbPath = Path.Combine(Sources.T3Home, "userdata", "statev2.sqlite");
            await using var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False");
            await connection.OpenAsync();
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE orchestration_v2_projection_provider_threads (
                    provider_thread_id TEXT PRIMARY KEY, driver TEXT, provider TEXT,
                    provider_instance_id TEXT, payload_json TEXT NOT NULL);
                CREATE TABLE orchestration_v2_projection_provider_turns (
                    provider_turn_id TEXT PRIMARY KEY, provider_thread_id TEXT NOT NULL,
                    run_attempt_id TEXT, status TEXT, started_at TEXT, completed_at TEXT,
                    payload_json TEXT NOT NULL);
                CREATE TABLE orchestration_v2_projection_run_attempts (
                    attempt_id TEXT PRIMARY KEY, run_id TEXT, payload_json TEXT NOT NULL);
                CREATE TABLE orchestration_v2_projection_runs (
                    run_id TEXT PRIMARY KEY, payload_json TEXT NOT NULL);
                INSERT INTO orchestration_v2_projection_runs VALUES ('run-ag','{"modelSelection":{"model":"gemini-4-neon"}}');
                INSERT INTO orchestration_v2_projection_run_attempts VALUES ('attempt-ag','run-ag','{}');
                """;
            await cmd.ExecuteNonQueryAsync();

            cmd.CommandText = """
                INSERT INTO orchestration_v2_projection_provider_threads
                    VALUES ('thread-ag-alpha','antigravity','antigravity','ag-alpha',$threadJson);
                """;
            cmd.Parameters.AddWithValue(
                "$threadJson",
                JsonSerializer.Serialize(new
                {
                    driver = "antigravity",
                    providerInstanceId = "ag-alpha",
                    nativeThreadRef = new { driver = "antigravity", nativeId = "conv-ag-alpha-1" },
                    nativeMetadata = new { title = "SENTINEL_GOOGLE_SECRET_PROMPT" }
                }));
            await cmd.ExecuteNonQueryAsync();

            // 4 complete Gemini turns between readings (-30m, -24m, -18m, -12m, -6m).
            for (int k = 1; k <= 4; k++)
            {
                var turnAt = Now.AddMinutes(-30 + k * 6 - 2);
                cmd.Parameters.Clear();
                cmd.CommandText = """
                    INSERT INTO orchestration_v2_projection_provider_turns
                        VALUES ($id,'thread-ag-alpha','attempt-ag','completed',$at,$at,$turnJson);
                    """;
                cmd.Parameters.AddWithValue("$id", $"ag-turn-{k}");
                cmd.Parameters.AddWithValue("$at", turnAt.ToString("O"));
                cmd.Parameters.AddWithValue(
                    "$turnJson",
                    JsonSerializer.Serialize(new
                    {
                        id = $"ag-turn-{k}",
                        model = "gemini-4-neon",
                        nativeTurnRef = new { driver = "antigravity", nativeId = $"native-ag-turn-{k}" },
                        turnTokenUsage = new
                        {
                            usageStatus = "complete",
                            usageScope = "main_agent",
                            inputTokens = 45_000_000L,
                            cachedInputTokens = 40_000_000L,
                            cacheCreationTokens = 0L,
                            outputTokens = 5_000_000L,
                            reasoningTokens = 0L,
                            models = new[] { "gemini-4-neon" },
                            hasSubagents = false
                        },
                        text = "SENTINEL_GOOGLE_SECRET_PROMPT"
                    }));
                await cmd.ExecuteNonQueryAsync();
            }
        }

        private async Task SeedGoogleObservationsAndRefreshTurnsAsync()
        {
            var agStore = (AntigravityObservationStore)typeof(LocalDashboardHost)
                .GetField("_agStore", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(Host)!;
            var t3 = (T3CodeAnalyticsService)typeof(LocalDashboardHost)
                .GetField("_t3CodeAnalytics", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(Host)!;

            string sourceSlot = AntigravityObservationStore.SourceSlot(Sources.T3Home);
            var alphaReset5h = Now.AddHours(4);
            var alphaReset7d = Now.AddDays(6);
            var betaReset7d = Now.AddDays(3);

            // Apply 5 chronological readings for ag-alpha (0..20% weekly, 0..40% 5h) while always
            // keeping both ag-alpha and ag-beta in scope (ag-beta has a single 100% / 0% remaining reading).
            for (int k = 0; k <= 4; k++)
            {
                var at = Now.AddMinutes(-30 + k * 6);
                var betaWindows = k == 4
                    ? new AgCacheWindow[]
                    {
                        new(
                            new AgPoolIdentity("Gemini Models · Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds),
                            100.0,
                            betaReset7d)
                    }
                    : Array.Empty<AgCacheWindow>();

                var instances = new List<AgCacheInstance>
                {
                    new(
                        "ag-alpha",
                        at,
                        [
                            new AgCacheWindow(
                                new AgPoolIdentity("Gemini Models · 5-hour", "Gemini Models", GoogleQuotaAdapter.FiveHourWindowSeconds),
                                k * 10.0,
                                alphaReset5h),
                            new AgCacheWindow(
                                new AgPoolIdentity("Gemini Models · Weekly", "Gemini Models", GoogleQuotaAdapter.WeeklyWindowSeconds),
                                k * 5.0,
                                alphaReset7d)
                        ],
                        []),
                    new(
                        "ag-beta",
                        k == 4 ? at : null,
                        betaWindows,
                        [])
                };

                agStore.Apply(
                    new AgCachePoll([new AgCacheSource(sourceSlot, null, instances)], []),
                    default);
            }

            await t3.RefreshOverviewTurnsAsync(Host._snapshotRevisions, default);
        }

        internal static string Hash32(string value) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant()[..32];

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Host.DisposeAsync();
            await _codexCollector.DisposeAsync();
            if (_claudeCollector is not null)
                await _claudeCollector.DisposeAsync();
            Repository.ClearIdleConnectionPool();
            SqliteConnection.ClearAllPools();
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    _root.Delete(recursive: true);
                    break;
                }
                catch (IOException) when (attempt < 50)
                {
                    await Task.Delay(20);
                }
            }
        }
    }
}
