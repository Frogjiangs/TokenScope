using System.Diagnostics;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Forecast;
using TokenScope.Core.Hosting;
using TokenScope.Core.T3Code;

internal static class UnifiedForecastSpecs
{
    private const string GeminiNeon = "gemini-4-neon-xhigh";
    private static readonly DateTimeOffset Base = new(2026, 12, 24, 0, 0, 0, TimeSpan.Zero);

    private static void Require(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }

    // -------------------------------------------------------------------------
    // Hemostasis fix 1 (r46-claude-gap-check 12-22 & 12-24)
    // -------------------------------------------------------------------------
    public static async Task HeroClaudeSideCallsSkipContaminatedSegmentsAsync()
    {
        const string acctA = "aaaaaaaaaa";
        const string acctAFull = "aaaaaaaaaa001122";
        const string acctBFull = "bbbbbbbbbb001122";
        const string opus = ClaudeModelPricing.CurrentOpus; // $4 in / $20 out per MTok

        static async Task RunSqlAsync(SqliteConnection db, string sql, params (string Name, object Value)[] values)
        {
            await using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value);
            await cmd.ExecuteNonQueryAsync();
        }

        static async Task<SqliteConnection> CreateLedgerAsync()
        {
            var db = new SqliteConnection("Data Source=:memory:");
            await db.OpenAsync();
            await RunSqlAsync(db, """
                CREATE TABLE cc_quota_readings (
                    account_hash TEXT, limit_scope TEXT, is_active INTEGER,
                    used_percent REAL, observed_at TEXT, resets_at TEXT
                );
                CREATE TABLE cc_messages (
                    message_key TEXT PRIMARY KEY, model TEXT, observed_at TEXT,
                    input_tokens INTEGER, output_tokens INTEGER,
                    cache_write_5m_tokens INTEGER, cache_write_1h_tokens INTEGER,
                    cache_read_tokens INTEGER, speed TEXT
                );
                CREATE TABLE cc_message_attribution (
                    message_key TEXT PRIMARY KEY, account TEXT
                );
                CREATE TABLE cc_side_calls (
                    call_key TEXT PRIMARY KEY, root_kind TEXT NOT NULL,
                    session_key TEXT NOT NULL, observed_at TEXT NOT NULL,
                    plugin TEXT, source TEXT, model TEXT NOT NULL, recorded_at TEXT
                );
                CREATE TABLE claude_signal_decisions (
                    id INTEGER PRIMARY KEY, event_key TEXT NOT NULL,
                    account_key TEXT, org_key TEXT, basis TEXT NOT NULL,
                    reason TEXT, series_check TEXT NOT NULL, rule_version TEXT NOT NULL,
                    recorded_at TEXT NOT NULL
                );
                """);
            return db;
        }

        static async Task AddReadingAsync(SqliteConnection db, string acct10, string scope, DateTimeOffset at, double used, DateTimeOffset reset) =>
            await RunSqlAsync(db,
                "INSERT INTO cc_quota_readings VALUES ($a,$s,1,$u,$o,$r);",
                ("$a", acct10), ("$s", scope), ("$u", used),
                ("$o", ClaudeCodeStore.Format(at)), ("$r", ClaudeCodeStore.Format(reset)));

        static async Task AddOpusSpendAsync(SqliteConnection db, string key, string acctFull, DateTimeOffset at, decimal usd)
        {
            long outTok = (long)Math.Round(usd * 50_000m, MidpointRounding.AwayFromZero);
            await RunSqlAsync(db,
                "INSERT INTO cc_messages VALUES ($k,$m,$o,0,$out,0,0,0,'standard');",
                ("$k", key), ("$m", opus), ("$o", ClaudeCodeStore.Format(at)), ("$out", outTok));
            await RunSqlAsync(db,
                "INSERT INTO cc_message_attribution VALUES ($k,$a);",
                ("$k", key), ("$a", acctFull));
        }

        static async Task AddSideCallAsync(
            SqliteConnection db,
            string key,
            string acctFull,
            DateTimeOffset at,
            string? source,
            string? plugin,
            string? reason = null)
        {
            await RunSqlAsync(db,
                "INSERT INTO cc_side_calls VALUES ($k,'dotclaude','sess000001',$o,$p,$s,$m,$o);",
                ("$k", key), ("$o", ClaudeCodeStore.Format(at)),
                ("$p", (object?)plugin ?? DBNull.Value),
                ("$s", (object?)source ?? DBNull.Value),
                ("$m", opus));
            await RunSqlAsync(db,
                "INSERT INTO claude_signal_decisions (event_key,account_key,org_key,basis,reason,series_check,rule_version,recorded_at) " +
                "VALUES ($k,$a,'org0000001','session_owner',$r,'ok','v1',$o);",
                ("$k", key), ("$a", acctFull),
                ("$r", (object?)reason ?? DBNull.Value),
                ("$o", ClaudeCodeStore.Format(at)));
        }

        // Case 1 (12-22 / 12-24 mixed window): 3 contaminated segments (WebSearch, compact, fork/keep-warm)
        // plus 2 clean segments (one containing exempt WebFetch + foreign account WebSearch + quarantined decision).
        await using (var db = await CreateLedgerAsync())
        {
            var t0 = Base.AddHours(1);
            var reset = t0.AddHours(5);

            await AddReadingAsync(db, acctA, "five_hour", t0, 0.0, reset);
            await AddOpusSpendAsync(db, "m1", acctAFull, t0.AddMinutes(5), 8.40m);
            await AddSideCallAsync(db, "sc-ws-1", acctAFull, t0.AddMinutes(6), "WebSearch", null);
            await AddReadingAsync(db, acctA, "five_hour", t0.AddMinutes(10), 12.0, reset);

            await AddOpusSpendAsync(db, "m2", acctAFull, t0.AddMinutes(15), 10.80m);
            await AddSideCallAsync(db, "sc-cmp-1", acctAFull, t0.AddMinutes(16), "compact", null);
            await AddReadingAsync(db, acctA, "five_hour", t0.AddMinutes(20), 24.0, reset);

            await AddOpusSpendAsync(db, "m3", acctAFull, t0.AddMinutes(25), 17.00m);
            await AddSideCallAsync(db, "sc-wf-1", acctAFull, t0.AddMinutes(26), "WebFetch", null);
            await AddSideCallAsync(db, "sc-foreign-ws", acctBFull, t0.AddMinutes(27), "WebSearch", null);
            await AddSideCallAsync(db, "sc-quarantined-ws", acctAFull, t0.AddMinutes(28), "WebSearch", null, reason: "copy_without_original");
            await AddReadingAsync(db, acctA, "five_hour", t0.AddMinutes(30), 34.0, reset);

            await AddOpusSpendAsync(db, "m4", acctAFull, t0.AddMinutes(35), 17.00m);
            await AddReadingAsync(db, acctA, "five_hour", t0.AddMinutes(40), 44.0, reset);

            await AddOpusSpendAsync(db, "m5", acctAFull, t0.AddMinutes(45), 9.00m);
            await AddSideCallAsync(db, "sc-fork-1", acctAFull, t0.AddMinutes(46), "fork", "cache-keepwarm");
            await AddReadingAsync(db, acctA, "five_hour", t0.AddMinutes(50), 54.0, reset);

            var cal = await OverviewHeroEstimates.CalibrateClaudePoolUsdAsync(db, acctA, "five_hour", 46.0, default);
            Require(cal.StandardRoundUsd is >= 165m and <= 175m,
                $"Contaminated WebSearch/compact/fork segments must be skipped (~$170), got ${cal.StandardRoundUsd}.");
        }

        // Case 2 (12-24 12:05 early burst): current cycle has ONLY WebSearch-contaminated segments ($64/100%);
        // calibration must skip them and fall back to the prior clean cycle ($180/100%) instead of halving.
        await using (var db = await CreateLedgerAsync())
        {
            var c1Start = Base.AddHours(-6);
            var c1Reset = c1Start.AddHours(5);
            await AddReadingAsync(db, acctA, "five_hour", c1Start, 0.0, c1Reset);
            await AddOpusSpendAsync(db, "c1-m1", acctAFull, c1Start.AddMinutes(10), 18.00m);
            await AddReadingAsync(db, acctA, "five_hour", c1Start.AddMinutes(20), 10.0, c1Reset);
            await AddOpusSpendAsync(db, "c1-m2", acctAFull, c1Start.AddMinutes(30), 18.00m);
            await AddReadingAsync(db, acctA, "five_hour", c1Start.AddMinutes(40), 20.0, c1Reset);

            var c2Start = Base.AddHours(1);
            var c2Reset = c2Start.AddHours(5);
            await AddReadingAsync(db, acctA, "five_hour", c2Start, 0.0, c2Reset);
            await AddOpusSpendAsync(db, "c2-m1", acctAFull, c2Start.AddMinutes(5), 3.84m);
            await AddSideCallAsync(db, "c2-ws-1", acctAFull, c2Start.AddMinutes(6), "WebSearch", null);
            await AddReadingAsync(db, acctA, "five_hour", c2Start.AddMinutes(10), 6.0, c2Reset);
            await AddOpusSpendAsync(db, "c2-m2", acctAFull, c2Start.AddMinutes(15), 3.71m);
            await AddSideCallAsync(db, "c2-ws-2", acctAFull, c2Start.AddMinutes(16), "WebSearch", null);
            await AddReadingAsync(db, acctA, "five_hour", c2Start.AddMinutes(20), 11.8, c2Reset);

            var cal = await OverviewHeroEstimates.CalibrateClaudePoolUsdAsync(db, acctA, "five_hour", 88.2, default);
            Require(cal.StandardRoundUsd is >= 175m and <= 185m,
                $"Fully WebSearch-contaminated early cycle must fall back to prior clean cycle (~$180, not ~$64), got ${cal.StandardRoundUsd}.");
        }
    }

    // -------------------------------------------------------------------------
    // Hemostasis fix 2 (r45-forecast-eval Google 12-24 18:36)
    // -------------------------------------------------------------------------
    public static Task HeroGoogleMidCycleRollbackToZeroAsync()
    {
        const decimal dollarsPerPoint = 24.50m;
        const decimal usdPerMillion = 0.441m;
        static AgTurnSample MakeTurn(DateTimeOffset at, decimal usd)
        {
            decimal total = usd / usdPerMillion * 1_000_000m;
            return new AgTurnSample(at, GeminiNeon, total, total * 0.05m, total * 0.94m, total * 0.01m);
        }

        // Case 1: 12-24 18:36 exact mid-cycle rollback 38.8% -> 0.0% with ResetAt unchanged, then 0.0% -> 55.0%.
        {
            var start = Base.AddDays(-3);
            var reset = Base.AddDays(4);
            var weekly = new List<AgCalibrationSample>
            {
                new(start, 0.0, reset),
                new(start.AddHours(6), 12.0, reset),
                new(start.AddHours(12), 25.0, reset),
                new(start.AddHours(18), 38.8, reset),
                new(start.AddHours(20), 0.0, reset),
                new(start.AddHours(26), 15.0, reset),
                new(start.AddHours(32), 35.0, reset),
                new(start.AddHours(38), 55.0, reset),
            };
            var turns = new List<AgTurnSample>
            {
                MakeTurn(start.AddHours(3), 12.0m * dollarsPerPoint),
                MakeTurn(start.AddHours(9), 13.0m * dollarsPerPoint),
                MakeTurn(start.AddHours(15), 13.8m * dollarsPerPoint),
                MakeTurn(start.AddHours(23), 15.0m * dollarsPerPoint),
                MakeTurn(start.AddHours(29), 20.0m * dollarsPerPoint),
                MakeTurn(start.AddHours(35), 20.0m * dollarsPerPoint),
            };
            var at = start.AddHours(39);

            var (_, wk) = OverviewHeroEstimates.CalibrateAntigravityWindows([], null, weekly, 45.0, turns, at);
            Require(wk.ApiRefRoundUsd is >= 2380m and <= 2520m,
                $"Google mid-cycle 38.8% -> 0% rollback must keep weekly round USD ~$2,450 (not +30-70% inflated), got ${wk.ApiRefRoundUsd}.");
        }

        // Case 2: Missed-zero mid-cycle rollback (38.8% -> 0.8% -> 25.8% with unchanged ResetAt).
        {
            var start = Base.AddDays(-2);
            var reset = Base.AddDays(5);
            var weekly = new List<AgCalibrationSample>
            {
                new(start, 0.0, reset),
                new(start.AddHours(10), 38.8, reset),
                new(start.AddHours(12), 0.8, reset),
                new(start.AddHours(22), 25.8, reset),
            };
            var turns = new List<AgTurnSample>
            {
                MakeTurn(start.AddHours(5), 38.8m * dollarsPerPoint),
                MakeTurn(start.AddHours(17), 25.0m * dollarsPerPoint),
            };
            var at = start.AddHours(23);

            var (_, wk) = OverviewHeroEstimates.CalibrateAntigravityWindows([], null, weekly, 74.2, turns, at);
            Require(wk.ApiRefRoundUsd is >= 2380m and <= 2520m,
                $"Google missed-zero rollback 38.8% -> 0.8% must split cleanly (~$2,450), got ${wk.ApiRefRoundUsd}.");
        }

        // Case 3: Single transient 0% glitch poll that rebounds immediately within 4 minutes must NOT split or crush.
        {
            var start = Base.AddDays(-1);
            var reset = Base.AddDays(6);
            var weekly = new List<AgCalibrationSample>
            {
                new(start, 0.0, reset),
                new(start.AddHours(4), 20.0, reset),
                new(start.AddHours(4).AddMinutes(2), 0.0, reset),
                new(start.AddHours(4).AddMinutes(4), 20.5, reset),
                new(start.AddHours(8), 40.0, reset),
            };
            var turns = new List<AgTurnSample>
            {
                MakeTurn(start.AddHours(2), 20.0m * dollarsPerPoint),
                MakeTurn(start.AddHours(6), 20.0m * dollarsPerPoint),
            };
            var at = start.AddHours(9);

            var (_, wk) = OverviewHeroEstimates.CalibrateAntigravityWindows([], null, weekly, 60.0, turns, at);
            Require(wk.ApiRefRoundUsd is >= 2380m and <= 2520m,
                $"Single transient 0% poll must be ignored (~$2,450), got ${wk.ApiRefRoundUsd}.");
        }

        return Task.CompletedTask;
    }

    // -------------------------------------------------------------------------
    // ClaudeModelPricing optional webSearchRequests parameter & backward compatibility
    // -------------------------------------------------------------------------
    public static Task ClaudePricingWebSearchFeeAsync()
    {
        var baseStd = ClaudeModelPricing.Estimate("claude-opus-5-6", 1_000_000, 0, 0, 0, 0);
        var withZero = ClaudeModelPricing.Estimate("claude-opus-5-6", 1_000_000, 0, 0, 0, 0, "standard", 0);
        var withNeg = ClaudeModelPricing.Estimate("claude-opus-5-6", 1_000_000, 0, 0, 0, 0, "standard", -5);
        var with100 = ClaudeModelPricing.Estimate("claude-opus-5-6", 1_000_000, 0, 0, 0, 0, "standard", 100);
        var fastWith100 = ClaudeModelPricing.Estimate("claude-opus-5-6", 1_000_000, 0, 0, 0, 0, "fast", 100);
        var unknown = ClaudeModelPricing.Estimate("claude-unknown-9", 1_000_000, 0, 0, 0, 0, "standard", 10);

        Require(baseStd == 4.00m && withZero == 4.00m && withNeg == 4.00m,
            $"Default/zero/negative webSearchRequests must preserve $4.00m, got {baseStd}/{withZero}/{withNeg}.");
        Require(with100 == 5.00m, $"100 web searches must add $1.00m ($0.01 each), got {with100}.");
        Require(fastWith100 == 9.00m,
            $"Fast mode doubles token cost ($8.00m) without doubling flat $0.01 web search tool fee ($1.00m => $9.00m), got {fastWith100}.");
        Require(unknown is null, "Unknown model must stay null in explicit accounting card.");
        return Task.CompletedTask;
    }

    // -------------------------------------------------------------------------
    // UnifiedRateCardRegistry 3-tier priors + Google Gemini card + custom provider onboarding
    // -------------------------------------------------------------------------
    public static Task RateCardRegistryThreeTierAndGoogleCardAsync()
    {
        var reg = UnifiedRateCardRegistry.Default;

        // Tier 1 exact official across all 3 platforms (including Google Neon vs Flash 10x ratio)
        var oaExact = reg.Price(new UnifiedCall(Base, "openai", "gpt-6.3-astra", "standard", 1_000_000, 0, 0, 0, 0));
        var clExact = reg.Price(new UnifiedCall(Base, "claude", "claude-opus-5-6", "standard", 1_000_000, 0, 0, 0, 0, WebSearchRequests: 50));
        var ggNeon = reg.Price(new UnifiedCall(Base, "google", "models/gemini-4-neon-xhigh", "standard", 1_000_000, 0, 0, 0, 0));
        var ggFlash = reg.Price(new UnifiedCall(Base, "google", "gemini-4-flash", "standard", 1_000_000, 0, 0, 0, 0));

        Require(oaExact.Tier == ForecastPriceTier.ExactOfficial && oaExact.ApiUsd == 8.0m && oaExact.PriorLogSigma == 0.30,
            $"OpenAI exact quote mismatch: {oaExact}.");
        Require(clExact.Tier == ForecastPriceTier.ExactOfficial && clExact.ApiUsd == 4.50m && clExact.PriorLogSigma == 0.30,
            $"Claude exact quote with 50 web searches must be $4.50m, got {clExact}.");
        Require(ggNeon.Tier == ForecastPriceTier.ExactOfficial && ggNeon.ApiUsd == 3.00m
                && ggFlash.Tier == ForecastPriceTier.ExactOfficial && ggFlash.ApiUsd == 0.30m,
            $"Google Gemini card must separate Neon ($3.00) and Flash ($0.30): {ggNeon} vs {ggFlash}.");

        // Tier 2 same-family prior (tau = 0.65)
        var oaFam = reg.Price(new UnifiedCall(Base, "openai", "gpt-6.4-astra", "standard", 1_000_000, 0, 0, 0, 0));
        var clFam = reg.Price(new UnifiedCall(Base, "claude", "claude-opus-5-7", "standard", 1_000_000, 0, 0, 0, 0));
        var ggFam = reg.Price(new UnifiedCall(Base, "google", "gemini-5-flash", "standard", 1_000_000, 0, 0, 0, 0));
        Require(oaFam.Tier == ForecastPriceTier.FamilyPrior && oaFam.PriorLogSigma == 0.65 && oaFam.ApiUsd == 8.0m,
            $"OpenAI family prior mismatch: {oaFam}.");
        Require(clFam.Tier == ForecastPriceTier.FamilyPrior && clFam.PriorLogSigma == 0.65 && clFam.ApiUsd == 4.0m,
            $"Claude family prior mismatch: {clFam}.");
        Require(ggFam.Tier == ForecastPriceTier.FamilyPrior && ggFam.PriorLogSigma == 0.65 && ggFam.ApiUsd == 0.30m,
            $"Google family prior mismatch: {ggFam}.");

        // Tier 3 totally unlisted family (tau = 1.40) -> never null / never poisons segment
        var unlisted = reg.Price(new UnifiedCall(Base, "openai", "gpt-7-nova", "standard", 1_000_000, 0, 0, 0, 0));
        Require(unlisted.Tier == ForecastPriceTier.UnlistedPrior && unlisted.PriorLogSigma == 1.40 && unlisted.ApiUsd == 2.50m,
            $"Unlisted generic prior mismatch: {unlisted}.");

        // Custom 4th-provider onboarding
        var customReg = new UnifiedRateCardRegistry([("cursor", "cursor-fast-1", new UnifiedRateCardEntry("fast", 1.5m, 0.15m, 1.8m, 2.5m, 6.0m))]);
        var customQuote = customReg.Price(new UnifiedCall(Base, "cursor", "cursor-fast-1", "standard", 1_000_000, 0, 0, 0, 0));
        Require(customQuote.Tier == ForecastPriceTier.ExactOfficial && customQuote.ApiUsd == 1.5m,
            $"Custom 4th-provider card mismatch: {customQuote}.");

        // Google Gemini model-name defensive normalization (PR-2 section 3.5 + thinking/tiered suffixes)
        Require(GoogleGeminiRateCard.NormalizeModel("gemini-carbon (Lite)") == "gemini-carbon-lite"
            && GoogleGeminiRateCard.NormalizeModel("Gemini 4 Carbon (Extra High)") == "gemini-4-carbon"
            && GoogleGeminiRateCard.NormalizeModel("gemini-4-neon (Thinking)") == "gemini-4-neon", "What stands in brackets decided the wrong price.");
        Require(GoogleGeminiRateCard.NormalizeModel("Gemini 4 Neon (High)") == "gemini-4-neon"
                && GoogleGeminiRateCard.NormalizeModel("gemini-4-neon-xhigh") == "gemini-4-neon"
                && GoogleGeminiRateCard.NormalizeModel("gemini-4-neon-high") == "gemini-4-neon"
                && GoogleGeminiRateCard.NormalizeModel("gemini-4-hydrogen-tiered-high") == "gemini-4-hydrogen"
                && GoogleGeminiRateCard.NormalizeModel("gemini-helium-xhigh") == "gemini-helium"
                && GoogleGeminiRateCard.NormalizeModel("gemini-4-carbon-high") == "gemini-4-carbon"
                && GoogleGeminiRateCard.NormalizeModel("models/gemini_4_flash_preview_2026-12-01") == "gemini-4-flash"
                && GoogleGeminiRateCard.NormalizeModel("gemini-3-pro-12-15-latest") == "gemini-3-pro"
                && GoogleGeminiRateCard.NormalizeModel("gemini-4-neon-minimal-exp") == "gemini-4-neon",
            "GoogleGeminiRateCard.NormalizeModel failed defensive suffix/parenthesis/separator cleanup.");
        var ggNeonHigh = reg.Price(new UnifiedCall(Base, "google", "gemini-4-neon-high", "standard", 1_000_000, 0, 0, 0, 0));
        Require(ggNeonHigh.Tier == ForecastPriceTier.ExactOfficial && ggNeonHigh.ApiUsd == 3.00m,
            $"gemini-4-neon-high must hit Tier 1 ExactOfficial ($3.00/M), got {ggNeonHigh}.");

        // Gemini Standard has no long-context price step. Aliases must share one forecast model.
        foreach (var (id, alias, input, cached, output) in new[]
        {
            ("gemini-4-carbon", "gemini-carbon", 4m, 0.20m, 20m),
            ("gemini-4-hydrogen", "gemini-hydrogen", 1.50m, 0.075m, 7.50m),
            ("gemini-helium", "gemini-4-helium", 1.50m, 0.075m, 7.50m),
            ("gemini-4-neon", "gemini-neon", 3m, 0.15m, 15m)
        })
        {
            foreach (var name in new[] { id, alias, id + "-thinking", alias + "-xhigh", $"models/{alias}-thinking-tiered-high" })
            {
                Require(UnifiedForecastWireProjector.SanitizePublicModelId(name, "antigravity") == id,
                    $"Expected {name} to project as {id}.");
                foreach (int prompt in new[] { 200_000, 200_001, 999_000 })
                {
                    var quote = reg.Price(new UnifiedCall(Base, "antigravity", name, "standard",
                        prompt - 50_000, 50_000, 0, 0, 1_000));
                    Require(quote.Tier == ForecastPriceTier.ExactOfficial
                            && quote.InputPerMillion == input && quote.CachedPerMillion == cached
                            && quote.OutputPerMillion == output
                            && quote.CacheWrite5mPerMillion == 0m && quote.CacheWrite1hPerMillion == 0m
                            && quote.ApiUsd == ((prompt - 50_000) * input + 50_000 * cached + 1_000 * output) / 1_000_000m,
                        $"Unexpected Gemini Standard quote for {name} at {prompt} prompt tokens: {quote}.");
                }
            }
        }

        var cutover = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var carbon = new UnifiedCall(cutover, "google", "gemini-carbon-xhigh", "standard", 100_000, 100_000, 0, 0, 10_000);
        var intro = reg.Price(carbon with { At = cutover.AddTicks(-1) });
        Require(intro.Tier == ForecastPriceTier.ExactOfficial && intro.InputPerMillion == 2m
                && intro.CachedPerMillion == 0.10m && intro.OutputPerMillion == 10m && intro.ApiUsd == 0.31m
                && reg.Price(carbon).ApiUsd == 0.62m,
            $"Carbon introductory pricing must end on December 1, got {intro} / {reg.Price(carbon)}.");

        // SideChargeUsd override preserves model price tier while overriding ApiUsd
        var sideExact = reg.Price(new UnifiedCall(Base, "claude", "claude-opus-5-6", "standard", 0, 0, 0, 0, 0, SideChargeUsd: 15.42m));
        var sideFam = reg.Price(new UnifiedCall(Base, "claude", "claude-opus-5-7", "standard", 0, 0, 0, 0, 0, SideChargeUsd: 3.25m));
        var sideNeg = reg.Price(new UnifiedCall(Base, "claude", "claude-opus-5-6", "standard", 0, 0, 0, 0, 0, SideChargeUsd: -2.0m));
        Require(sideExact.Tier == ForecastPriceTier.ExactOfficial && sideExact.ApiUsd == 15.42m
                && sideFam.Tier == ForecastPriceTier.FamilyPrior && sideFam.ApiUsd == 3.25m
                && sideNeg.ApiUsd == 0m,
            $"SideChargeUsd pricing contract mismatch: {sideExact}, {sideFam}, {sideNeg}.");
        return Task.CompletedTask;
    }

    // -------------------------------------------------------------------------
    // PR-2 adversarial readiness: widened mid-cycle rollback variants, conflict gap propagation,
    // >100% clamping, and SideChargeUsd calibration without workload EWMA pollution
    // -------------------------------------------------------------------------
    public static Task EngineAdversarialEdgeCasesAsync()
    {
        var engine = new UnifiedForecastEngine();

        // 1. CycleNormalizer widened mid-cycle rollback variants (from r46-forecast-pr2-prep section 3.4):
        //    (a) missed reading after reset (42% -> 3%), (b) 9% -> 1% rollback, (c) partial rollback (42% -> 30%),
        //    (d) 35-minute gap + simultaneous 0.6x quota cut + rollback, (e) multi-poll 15-min rebound dip ignored.
        {
            const double poolUsd = 2450.0;
            var reset = Base.AddDays(7);

            UnifiedPoolForecast RunRollbackCase(double beforePct, double afterStartPct, double afterEndPct,
                TimeSpan gapSpan, double postPoolUsd)
            {
                var rng = new Random(8100 + (int)(beforePct * 10 + afterStartPct));
                var readings = new List<UnifiedReading> { new(Base, 0.0, reset, 1.0, "round", "ag", "gg-rb") };
                var calls = new List<UnifiedCall>();
                double used = 0.0;
                var t = Base;
                int preSteps = Math.Max(3, (int)Math.Round(beforePct / 3.0));
                for (int s = 1; s <= preSteps; s++)
                {
                    t = t.AddMinutes(20);
                    double targetPts = beforePct / preSteps;
                    var c = MakeCall(rng, t.AddSeconds(-20), "google", "gemini-4-neon", targetPts / 100.0 * poolUsd, 0.90);
                    calls.Add(c);
                    used += (double)UnifiedRateCardRegistry.Default.Price(c).ApiUsd / poolUsd * 100.0;
                    readings.Add(new(t, Quantize(used, 1.0, "round"), reset, 1.0, "round", "ag", "gg-rb"));
                }

                // Rollback with UNCHANGED ResetAt
                t = t.Add(gapSpan);
                used = afterStartPct;
                readings.Add(new(t, afterStartPct, reset, 1.0, "round", "ag", "gg-rb"));

                int postSteps = 6;
                double deltaPost = afterEndPct - afterStartPct;
                for (int s = 1; s <= postSteps; s++)
                {
                    t = t.AddMinutes(20);
                    double targetPts = deltaPost / postSteps;
                    var c = MakeCall(rng, t.AddSeconds(-20), "google", "gemini-4-neon", targetPts / 100.0 * postPoolUsd, 0.90);
                    calls.Add(c);
                    used += (double)UnifiedRateCardRegistry.Default.Price(c).ApiUsd / postPoolUsd * 100.0;
                    readings.Add(new(t, Quantize(used, 1.0, "round"), reset, 1.0, "round", "ag", "gg-rb"));
                }

                return engine.EvaluatePool(new("google", "gg-rb", "ag", "weekly", "Weekly", 10080, readings, calls, ["gemini-4-neon"]), t);
            }

            // (a) 42% -> 3% (missed 0% poll)
            var rMissed3 = RunRollbackCase(42.0, 3.0, 21.0, TimeSpan.FromMinutes(10), poolUsd).FindModel("gemini-4-neon")!;
            Require(rMissed3.RoundUsd.Value is >= 2150m and <= 2750m,
                $"Missed-zero rollback 42% -> 3% must stay near $2,450 (not +334%), got ${rMissed3.RoundUsd.Value}.");

            // (b) 9% -> 1% rollback
            var rNineToOne = RunRollbackCase(9.0, 1.0, 19.0, TimeSpan.FromMinutes(10), poolUsd).FindModel("gemini-4-neon")!;
            Require(rNineToOne.RoundUsd.Value is >= 2150m and <= 2750m,
                $"Small-base rollback 9% -> 1% must stay near $2,450 (not +54%), got ${rNineToOne.RoundUsd.Value}.");

            // (c) Partial rollback 42% -> 30% -> 48%
            var rPartial = RunRollbackCase(42.0, 30.0, 48.0, TimeSpan.FromMinutes(10), poolUsd).FindModel("gemini-4-neon")!;
            Require(rPartial.RoundUsd.Value is >= 2150m and <= 2750m,
                $"Partial rollback 42% -> 30% must stay near $2,450 (not +28%), got ${rPartial.RoundUsd.Value}.");

            // (d) 35-minute gap + rollback + simultaneous 0.6x quota cut ($2450 -> $1470)
            var rCut35 = RunRollbackCase(42.0, 2.0, 26.0, TimeSpan.FromMinutes(35), 1470.0).FindModel("gemini-4-neon")!;
            Require(rCut35.RoundUsd.Value is >= 1250m and <= 1700m,
                $"35-min gap + rollback + 0.6x cut must track ~$1,470, got ${rCut35.RoundUsd.Value}.");

            // (e) Multi-poll 15-min rebound dip (42% -> 0% -> 0% -> 43% within 8 min) must NOT split cycle
            var dipReadings = new List<UnifiedReading>
            {
                new(Base, 0.0, reset, 1.0, "round", "ag", "gg-dip"),
                new(Base.AddMinutes(10), 42.0, reset, 1.0, "round", "ag", "gg-dip"),
                new(Base.AddMinutes(12), 0.0, reset, 1.0, "round", "ag", "gg-dip"),
                new(Base.AddMinutes(14), 0.0, reset, 1.0, "round", "ag", "gg-dip"),
                new(Base.AddMinutes(18), 43.0, reset, 1.0, "round", "ag", "gg-dip"),
            };
            var dipCycles = CycleNormalizer.SegmentCycles(dipReadings);
            Require(dipCycles.Count == 1 && dipCycles[0].Readings.Count == 3 && dipCycles[0].Readings[^1].UsedPercent == 43.0,
                $"Multi-poll rebound dip within 15 min must be skipped without splitting, got cycles={dipCycles.Count}.");
        }

        // 2. Conflict reading with IsGapBefore=true propagates gap to next kept reading
        //    (and de-spiking does not cross IsGapBefore)
        {
            var reset = Base.AddDays(7);
            var rng = new Random(8200);
            var readings = new List<UnifiedReading> { new(Base, 0.0, reset, 1.0, "round", "pro", "oa-gap") };
            var calls = new List<UnifiedCall>();
            double used = 0.0;
            var t = Base;
            for (int s = 1; s <= 6; s++)
            {
                t = t.AddMinutes(10);
                var c = MakeCall(rng, t.AddSeconds(-10), "openai", "gpt-6.3-astra", 40.0, 0.75);
                calls.Add(c);
                used += (double)UnifiedRateCardRegistry.Default.Price(c).ApiUsd / 2000.0 * 100.0;
                readings.Add(new(t, Quantize(used, 1.0, "round"), reset, 1.0, "round", "pro", "oa-gap"));
            }
            // Conflicted reading carrying IsGapBefore=true during an unlogged +20% jump!
            t = t.AddMinutes(5);
            used += 20.0; // unlogged external/missing spend during the gap
            readings.Add(new(t, Quantize(used, 1.0, "round"), reset, 1.0, "round", "pro", "oa-gap", HasConflict: true, IsGapBefore: true));
            // Next kept reading has IsGapBefore=false; must inherit IsGapBefore=true from the dropped conflict!
            t = t.AddMinutes(5);
            var cDuringGap = MakeCall(rng, t.AddSeconds(-10), "openai", "gpt-6.3-astra", 40.0, 0.75);
            calls.Add(cDuringGap);
            used += (double)UnifiedRateCardRegistry.Default.Price(cDuringGap).ApiUsd / 2000.0 * 100.0;
            readings.Add(new(t, Quantize(used, 1.0, "round"), reset, 1.0, "round", "pro", "oa-gap", HasConflict: false, IsGapBefore: false));
            for (int s = 1; s <= 4; s++)
            {
                t = t.AddMinutes(10);
                var c = MakeCall(rng, t.AddSeconds(-10), "openai", "gpt-6.3-astra", 40.0, 0.75);
                calls.Add(c);
                used += (double)UnifiedRateCardRegistry.Default.Price(c).ApiUsd / 2000.0 * 100.0;
                readings.Add(new(t, Quantize(used, 1.0, "round"), reset, 1.0, "round", "pro", "oa-gap"));
            }
            var res = engine.EvaluatePool(new("openai", "oa-gap", "pro", "primary", "Weekly", 10080, readings, calls, ["gpt-6.3-astra"]), t);
            var m = res.FindModel("gpt-6.3-astra")!;
            Require(m.RoundUsd.Value is >= 1800m and <= 2200m,
                $"Gap on dropped HasConflict reading must propagate to next kept reading (~$2,000), got ${m.RoundUsd.Value}.");
        }

        // 3. Readings with UsedPercent > 100% are clamped to 100% (remaining = 0%, left = 0) instead of dropped
        {
            var reset = Base.AddDays(7);
            var rng = new Random(8300);
            var readings = new List<UnifiedReading> { new(Base, 0.0, reset, 1.0, "round", "pro", "oa-over") };
            var calls = new List<UnifiedCall>();
            double used = 0.0;
            var t = Base;
            for (int s = 1; s <= 5; s++)
            {
                t = t.AddMinutes(10);
                var c = MakeCall(rng, t.AddSeconds(-10), "openai", "gpt-6.3-astra", 300.0, 0.75);
                calls.Add(c);
                used += (double)UnifiedRateCardRegistry.Default.Price(c).ApiUsd / 2000.0 * 100.0;
                readings.Add(new(t, Quantize(used, 1.0, "round"), reset, 1.0, "round", "pro", "oa-over"));
            }
            // Final overage reading > 100%
            t = t.AddMinutes(10);
            readings.Add(new(t, 104.5, reset, 1.0, "round", "pro", "oa-over"));
            var res = engine.EvaluatePool(new("openai", "oa-over", "pro", "primary", "Weekly", 10080, readings, calls, ["gpt-6.3-astra"]), t);
            var m = res.FindModel("gpt-6.3-astra")!;
            Require(res.RemainingPercent == 0.0 && m.LeftUsd == 0m && m.LeftTokens == 0L && m.RoundUsd.Value is >= 1800m and <= 2200m,
                $"Reading >100% must clamp to 100% (remaining=0%, left=0) while preserving calibration (~$2000), got rem={res.RemainingPercent}%, round=${m.RoundUsd.Value}, left=${m.LeftUsd}.");
        }

        // 4. SideChargeUsd settles missing Claude WebSearch dollars into RoundUsd WITHOUT distorting UsdPerMillion
        {
            var reset = Base.AddHours(5);
            var readings = new List<UnifiedReading> { new(Base, 0.0, reset, 0.1, "round", "enterprise", "cl-side") };
            var calls = new List<UnifiedCall>();
            double used = 0.0;
            var t = Base;
            // True pool = $170. Each step has $8.50 of high-cache Opus 5.6 main calls ($0.50/MTok)
            // PLUS $8.50 of unlogged WebSearch settled via SideChargeUsd (TotalTokens=0).
            for (int s = 1; s <= 6; s++)
            {
                t = t.AddMinutes(10);
                // Main call: 100% cached read ($0.20/M) + small fresh/out so exact rate is ~$0.40/MTok
                var mainCall = new UnifiedCall(t.AddSeconds(-30), "claude", "claude-opus-5-6", "standard",
                    FreshInput: 500_000, CachedInput: 22_500_000, CacheWrite5m: 0, CacheWrite1h: 0, OutputTokens: 100_000);
                // ApiUsd = (0.5*4 + 22.5*0.2 + 0.1*20) = 2.0 + 4.5 + 2.0 = $8.50 across 23.1M tokens => $0.3680/MTok
                var sideCall = new UnifiedCall(t.AddSeconds(-15), "claude", "claude-opus-5-6", "standard",
                    0, 0, 0, 0, 0, SideChargeUsd: 8.50m);
                calls.Add(mainCall);
                calls.Add(sideCall);
                used += 17.0 / 170.0 * 100.0; // +10% per step
                readings.Add(new(t, Quantize(used, 0.1, "round"), reset, 0.1, "round", "enterprise", "cl-side"));
            }

            var res = engine.EvaluatePool(new("claude", "cl-side", "enterprise", "five_hour", "5h", 300, readings, calls, ["claude-opus-5-6"]), t);
            var m = res.FindModel("claude-opus-5-6")!;
            decimal expectedUsdPerM = 8.50m / 23.1m; // ~$0.3680/MTok
            Require(m.RoundUsd.Value is >= 165m and <= 175m,
                $"SideChargeUsd must restore true $170 round USD instead of halved $85, got ${m.RoundUsd.Value}.");
            Require(Math.Abs(m.UsdPerMillion - expectedUsdPerM) <= 0.01m,
                $"SideChargeUsd must stay out of the price of tokens (~${expectedUsdPerM:F4}/M), got ${m.UsdPerMillion:F4}/M.");
        }

        // 5. Half-cycle pure model switch (steps 1..8 100% Model A 1x, steps 9..16 100% Model B 2x):
        //    EM cross-changepoint model-mix check must recover BOTH models without a false pool-wide CP!
        {
            var rng = new Random(8500);
            var reset = Base.AddDays(7);
            var readings = new List<UnifiedReading> { new(Base, 0.0, reset, 0.1, "round", "max", "cl-swap") };
            var calls = new List<UnifiedCall>();
            double used = 0.0;
            var t = Base;
            for (int s = 1; s <= 16; s++)
            {
                t = t.AddMinutes(15);
                if (s <= 8)
                {
                    var cA = MakeCall(rng, t.AddSeconds(-10), "claude", "claude-opus-5-6", 15.0, 0.80);
                    calls.Add(cA);
                    used += (double)UnifiedRateCardRegistry.Default.Price(cA).ApiUsd / 500.0 * 100.0;
                }
                else
                {
                    var cB = MakeCall(rng, t.AddSeconds(-10), "claude", "claude-fable-5-2", 7.5, 0.80);
                    calls.Add(cB);
                    used += (double)UnifiedRateCardRegistry.Default.Price(cB).ApiUsd * 2.0 / 500.0 * 100.0;
                }
                readings.Add(new(t, Quantize(used, 0.1, "round"), reset, 0.1, "round", "max", "cl-swap"));
            }
            var res = engine.EvaluatePool(new("claude", "cl-swap", "max", "weekly_all", "Weekly", 10080, readings, calls,
                ["claude-opus-5-6", "claude-fable-5-2"]), t);
            var mA = res.FindModel("claude-opus-5-6")!;
            var mB = res.FindModel("claude-fable-5-2")!;
            Require(!res.Regime.ChangePointDetected && mA.RoundUsd.Value is >= 450m and <= 550m && mB.RoundUsd.Value is >= 225m and <= 275m,
                $"Pure half-cycle 1x->2x model switch must recover both ~$500 / ~$250 without false CP, got ${mA.RoundUsd.Value} / ${mB.RoundUsd.Value} (cp={res.Regime.ChangePointDetected}).");
        }

        // 6. Account switch A -> B -> A preserves A's prior without B contamination, and garbage inputs never crash
        {
            var rng = new Random(8600);
            var r1 = Base.AddDays(-7);
            var r2 = Base;
            var r3 = Base.AddDays(7);
            var readings = new List<UnifiedReading>();
            var calls = new List<UnifiedCall>();
            // Week 1: Account A ($2000)
            double used = 0.0;
            var t = r1.AddDays(-6);
            readings.Add(new(t, 0.0, r1, 1.0, "round", "pro", "acct-A"));
            for (int s = 1; s <= 10; s++)
            {
                t = t.AddHours(2);
                var c = MakeCall(rng, t.AddMinutes(-5), "openai", "gpt-6.3-astra", 40.0, 0.80);
                calls.Add(c);
                used += (double)UnifiedRateCardRegistry.Default.Price(c).ApiUsd / 2000.0 * 100.0;
                readings.Add(new(t, Quantize(used, 1.0, "round"), r1, 1.0, "round", "pro", "acct-A"));
            }
            // Week 2: Account B ($400, different account!)
            used = 0.0;
            t = r1.AddHours(2);
            readings.Add(new(t, 0.0, r2, 1.0, "round", "pro", "acct-B"));
            for (int s = 1; s <= 8; s++)
            {
                t = t.AddHours(2);
                var c = MakeCall(rng, t.AddMinutes(-5), "openai", "gpt-6.2-sol", 8.0, 0.10);
                calls.Add(c);
                used += (double)UnifiedRateCardRegistry.Default.Price(c).ApiUsd / 400.0 * 100.0;
                readings.Add(new(t, Quantize(used, 1.0, "round"), r2, 1.0, "round", "pro", "acct-B"));
            }
            // Week 3: Account A returns at 0% -> must still carry A's $2000 prior, never B's $400!
            t = r2.AddMinutes(5);
            readings.Add(new(t, 0.0, r3, 1.0, "round", "pro", "acct-A"));
            var resA = engine.EvaluatePool(new("openai", "acct-A", "pro", "primary", "Weekly", 10080, readings, calls, ["gpt-6.3-astra"]), t);
            var mA = resA.FindModel("gpt-6.3-astra")!;
            Require(mA.RoundUsd.Value is >= 1800m and <= 2200m,
                $"A -> B -> A must retain A's own $2,000 prior without B's $400 leaking in, got ${mA.RoundUsd.Value}.");

            // Garbage inputs (NaN, Infinity, negative used%, step<=0/Inf, out-of-order, same-instant conflict) never throw
            var garbageReadings = new List<UnifiedReading>
            {
                new(Base.AddMinutes(2), double.NaN, r3, double.NaN, "round", "pro", "g"),
                new(Base.AddMinutes(1), -5.0, r3, -1.0, "round", "pro", "g"),
                new(Base.AddMinutes(3), double.PositiveInfinity, r3, double.PositiveInfinity, "round", "pro", "g"),
                new(Base.AddMinutes(4), 10.0, r3, 1.0, "round", "pro", "g"),
                new(Base.AddMinutes(4), 25.0, r3, 1.0, "round", "pro", "g"), // same-instant equal-step conflict -> dropped!
            };
            var garbageRes = engine.EvaluatePool(new("openai", "g", "pro", "primary", "Weekly", 10080,
                garbageReadings, [], ["gpt-6.3-astra"], OverrideRemainingPercent: double.NaN), Base.AddMinutes(10));
            Require(garbageRes.PoolConfidenceTier == ForecastConfidenceTier.T4_OfficialOnly && double.IsFinite(garbageRes.RemainingPercent),
                $"Garbage readings must degrade cleanly to T4_OfficialOnly without throwing, got {garbageRes.PoolConfidenceTier}.");

            // 7. Shuffle & duplicate-reading invariance + unmarked same-instant clash without dropping calls
            var baseReadings = new List<UnifiedReading> { new(Base, 0.0, r3, 1.0, "round", "pro", "inv-acct") };
            var baseCalls = new List<UnifiedCall>();
            double invUsed = 0.0;
            var it = Base;
            for (int s = 1; s <= 12; s++)
            {
                it = it.AddMinutes(10);
                var c = MakeCall(rng, it.AddSeconds(-10), "openai", "gpt-6.3-astra", 40.0, 0.80);
                baseCalls.Add(c);
                invUsed += (double)UnifiedRateCardRegistry.Default.Price(c).ApiUsd / 2000.0 * 100.0;
                baseReadings.Add(new(it, Quantize(invUsed, 1.0, "round"), r3, 1.0, "round", "pro", "inv-acct"));
            }
            var plainEval = engine.EvaluatePool(new("openai", "inv-acct", "pro", "primary", "Weekly", 10080,
                baseReadings, baseCalls, ["gpt-6.3-astra"]), it).FindModel("gpt-6.3-astra")!;
            var shuffledEval = engine.EvaluatePool(new("openai", "inv-acct", "pro", "primary", "Weekly", 10080,
                baseReadings.OrderBy(_ => rng.Next()).ToArray(),
                baseCalls.OrderBy(_ => rng.Next()).ToArray(),
                ["gpt-6.3-astra"]), it).FindModel("gpt-6.3-astra")!;
            var doubledEval = engine.EvaluatePool(new("openai", "inv-acct", "pro", "primary", "Weekly", 10080,
                baseReadings.Concat(baseReadings).ToArray(),
                baseCalls,
                ["gpt-6.3-astra"]), it).FindModel("gpt-6.3-astra")!;
            Require(plainEval.RoundUsd == shuffledEval.RoundUsd && plainEval.LeftTokens == shuffledEval.LeftTokens,
                $"Shuffling readings/calls changed output: plain={plainEval.RoundUsd.Value}/{plainEval.LeftTokens}, shuffled={shuffledEval.RoundUsd.Value}/{shuffledEval.LeftTokens}.");
            Require(plainEval.RoundUsd == doubledEval.RoundUsd && plainEval.LeftTokens == doubledEval.LeftTokens,
                $"Duplicating every reading changed output: plain={plainEval.RoundUsd.Value}/{plainEval.LeftTokens}, doubled={doubledEval.RoundUsd.Value}/{doubledEval.LeftTokens}.");

            // Unmarked same-instant clash at step 6 must drop only that instant without discarding surrounding calls
            var clashReadings = new List<UnifiedReading>(baseReadings)
            {
                baseReadings[6] with { UsedPercent = baseReadings[6].UsedPercent + 2.0 }
            };
            var clashEval = engine.EvaluatePool(new("openai", "inv-acct", "pro", "primary", "Weekly", 10080,
                clashReadings, baseCalls, ["gpt-6.3-astra"]), it).FindModel("gpt-6.3-astra")!;
            Require(clashEval.RoundUsd.Value is >= 1850m and <= 2150m,
                $"Unmarked same-instant clash must keep surrounding spend intact (~$2,000), got ${clashEval.RoundUsd.Value}.");

            // 8. Mid-cell starting phase half-step correction (30% -> 33%, 3 points climbed via small calls):
            //    Without !phaseKnown half-step correction, average estimate underestimates $2,000 by ~19% (~$1,620).
            //    With !phaseKnown correction, mean estimate across random starting phases stays within +-7% of $2,000!
            {
                const double truePool = 2000.0;
                double sumEst = 0.0;
                const int trials = 25;
                for (int tr = 0; tr < trials; tr++)
                {
                    var trRng = new Random(8800 + tr);
                    // True starting level falls uniformly inside the 30% rounding cell [29.5%, 30.5%)
                    double trueUsed = 29.5 + trRng.NextDouble();
                    var mcReset = Base.AddDays(7);
                    var mt = Base;
                    var mcReadings = new List<UnifiedReading>
                    {
                        new(mt, Quantize(trueUsed, 1.0, "round"), mcReset, 1.0, "round", "pro", "mid-cell")
                    };
                    var mcCalls = new List<UnifiedCall>();
                    while (Quantize(trueUsed, 1.0, "round") < 33.0)
                    {
                        mt = mt.AddMinutes(2);
                        double spend = (0.15 + trRng.NextDouble() * 0.15) / 100.0 * truePool;
                        var c = MakeCall(trRng, mt.AddSeconds(-5), "openai", "gpt-6.3-astra", spend, 0.80);
                        mcCalls.Add(c);
                        trueUsed += (double)UnifiedRateCardRegistry.Default.Price(c).ApiUsd / truePool * 100.0;
                        mcReadings.Add(new(mt, Quantize(trueUsed, 1.0, "round"), mcReset, 1.0, "round", "pro", "mid-cell"));
                    }
                    var mcRes = engine.EvaluatePool(new("openai", "mid-cell", "pro", "primary", "Weekly", 10080,
                        mcReadings, mcCalls, ["gpt-6.3-astra"]), mt);
                    sumEst += (double)mcRes.FindModel("gpt-6.3-astra")!.RoundUsd.Value;
                }
                double meanEst = sumEst / trials;
                double meanSignedPct = (meanEst - truePool) / truePool * 100.0;
                Require(Math.Abs(meanSignedPct) < 8.0,
                    $"Mid-cell 30%->33% start must not systematically underestimate by ~19%; got mean=${meanEst:F1} ({meanSignedPct:+0.0;-0.0}%).");
            }
        }

        return Task.CompletedTask;
    }

    // -------------------------------------------------------------------------
    // Google hero persisted calibration cache must key by stable Owner (not BootId-scoped InstanceKey)
    // so saved Google full-round figures survive process restarts.
    // -------------------------------------------------------------------------
    public static async Task HeroGooglePersistedCacheSurvivesRestartAsync()
    {
        var tempRoot = Directory.CreateTempSubdirectory("tokenscope-ag-cache-restart-");
        try
        {
            var obsDir = Path.Combine(tempRoot.FullName, "obs");
            var cacheDir1 = Path.Combine(tempRoot.FullName, "cache1");
            var cacheDir2 = Path.Combine(tempRoot.FullName, "cache2");
            Directory.CreateDirectory(obsDir);
            Directory.CreateDirectory(cacheDir1);
            Directory.CreateDirectory(cacheDir2);

            var slot = AntigravityObservationStore.SourceSlot(Path.Combine(tempRoot.FullName, "t3-root"));
            var reset1 = Base.AddDays(5);
            var tStart = Base.AddHours(-2);
            var tEnd = Base.AddMinutes(-2);
            var poolId = new AgPoolIdentity("Gemini Models · Weekly", "Gemini Models", 604800);

            // Boot 1: observe 0% -> 20% with 4e8 Gemini tokens => RoundTokens ~ 2.0e9, persisted to cacheDir1
            var tracker1 = new SnapshotRevisionTracker("boot-1");
            var store1 = new AntigravityObservationStore(obsDir, tracker1);
            store1.Apply(new AgCachePoll([new AgCacheSource(slot, null, [
                new AgCacheInstance("antigravity", tStart, [new AgCacheWindow(poolId, 0.0, reset1)], [])])], []), default);
            store1.Apply(new AgCachePoll([new AgCacheSource(slot, null, [
                new AgCacheInstance("antigravity", tEnd, [new AgCacheWindow(poolId, 20.0, reset1)], [])])], []), default);

            string boot1Key, boot1Owner;
            using (var snap1 = store1.OpenSnapshot(tracker1))
            {
                var v1 = snap1.Project(Base, Base.AddDays(-30), Base, null, default, out _);
                boot1Key = v1.Instances.Single().InstanceKey;
                boot1Owner = v1.Instances.Single().Owner ?? "";
            }
            Require(boot1Owner.Length > 0, "AntigravityObservationStore must populate stable Owner.");

            var turns1 = new OverviewT3([
                new("google", "antigravity", "s1", "u1", "u1", Base.AddHours(-1), GeminiNeon, 400_000_000m, true,
                    FreshInput: 20_000_000m, CachedInput: 376_000_000m, OutputTokens: 4_000_000m)
            ], Complete: true);

            var hero1 = await OverviewHeroEstimates.BuildAsync(Base, null, null, null, null, cacheDir1, null, null, null,
                store1, tracker1, turns1, default);
            var wk1 = hero1.Google.Windows.Single(w => w.WindowKind == "weekly");
            Require(wk1.RoundTokens is >= 1_900_000_000L and <= 2_100_000_000L && wk1.ApiRefRoundUsd is > 800m,
                $"Boot 1 must calibrate and persist Google weekly round (~2.0e9 tokens), got {wk1.RoundTokens} / ${wk1.ApiRefRoundUsd}.");

            // Simulate process restart: copy persisted cache file into fresh cacheDir2 (cold memory cache),
            // open a new store + new BootId ("boot-2") whose InstanceKey differs while Owner is identical,
            // and evaluate right after weekly reset (0% used, zero turns in new week yet).
            File.Copy(Path.Combine(cacheDir1, "hero-calibration-cache.json"),
                Path.Combine(cacheDir2, "hero-calibration-cache.json"));

            var obsDir2 = Path.Combine(tempRoot.FullName, "obs2");
            Directory.CreateDirectory(obsDir2);
            var tracker2 = new SnapshotRevisionTracker("boot-2");
            var store2 = new AntigravityObservationStore(obsDir2, tracker2);
            var afterRestart = reset1.AddMinutes(5);
            var reset2 = reset1.AddDays(7);
            store2.Apply(new AgCachePoll([new AgCacheSource(slot, null, [
                new AgCacheInstance("antigravity", afterRestart.AddMinutes(-1), [new AgCacheWindow(poolId, 0.0, reset2)], [])])], []), default);

            string boot2Key, boot2Owner;
            using (var snap2 = store2.OpenSnapshot(tracker2))
            {
                var v2 = snap2.Project(afterRestart, afterRestart.AddDays(-30), afterRestart, null, default, out _);
                boot2Key = v2.Instances.Single().InstanceKey;
                boot2Owner = v2.Instances.Single().Owner ?? "";
            }
            Require(boot1Key != boot2Key && boot1Owner == boot2Owner,
                "Restart fixture must change InstanceKey while preserving Owner.");

            var hero2 = await OverviewHeroEstimates.BuildAsync(afterRestart, null, null, null, null, cacheDir2, null, null, null,
                store2, tracker2, OverviewT3.Missing, default);
            var wk2 = hero2.Google.Windows.Single(w => w.WindowKind == "weekly");
            Require(wk2.RoundTokens == wk1.RoundTokens && wk2.ApiRefRoundUsd == wk1.ApiRefRoundUsd,
                $"Persisted Google hero calibration must survive restart via stable Owner: boot1={wk1.RoundTokens}/${wk1.ApiRefRoundUsd}, boot2={wk2.RoundTokens}/${wk2.ApiRefRoundUsd}.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            tempRoot.Delete(recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // Strict causality (asOf & AvailableAt), T4 contract, and IQuotaProviderAdapter
    // -------------------------------------------------------------------------
    private sealed class MockProviderAdapter(string providerId, IReadOnlyList<UnifiedPoolInput> pools) : IQuotaProviderAdapter
    {
        public string ProviderId { get; } = providerId;
        public Task<IReadOnlyList<UnifiedPoolInput>> ReadPoolsAsync(DateTimeOffset asOf, bool live, CancellationToken cancellationToken = default) =>
            Task.FromResult(pools);
    }

    public static async Task EngineStrictCausalityAndContractAsync()
    {
        var engine = new UnifiedForecastEngine();
        var reset = Base.AddDays(7);
        var readings = new List<UnifiedReading> { new(Base, 0.0, reset, 1.0, "round", "pro", "acct-1") };
        var calls = new List<UnifiedCall>();
        var rng = new Random(101);
        double used = 0.0;
        var t = Base;

        for (int step = 1; step <= 12; step++)
        {
            t = t.AddMinutes(15);
            double poolUsd = step <= 8 ? 2000.0 : 500.0; // Dramatic future shift after step 8!
            var c = MakeCall(rng, t.AddSeconds(-10), "openai", "gpt-6.3-astra", 40.0, 0.75);
            calls.Add(c);
            used += (double)UnifiedRateCardRegistry.Default.Price(c).ApiUsd / poolUsd * 100.0;
            readings.Add(new UnifiedReading(t, Quantize(used, 1.0, "round"), reset, 1.0, "round", "pro", "acct-1"));
        }

        var asOf = Base.AddMinutes(15 * 8);
        // Also inject a late-arriving reading whose event At <= asOf but AvailableAt > asOf (must be hidden!)
        readings.Add(new UnifiedReading(asOf.AddMinutes(-1), 95.0, reset, 1.0, "round", "pro", "acct-1",
            AvailableAt: asOf.AddMinutes(5)));
        // Also inject a conflicted reading at asOf (must be ignored!)
        readings.Add(new UnifiedReading(asOf, 99.0, reset, 1.0, "round", "pro", "acct-1", HasConflict: true));

        var prefixInput = new UnifiedPoolInput("openai", "acct-1", "pro", "weekly_all", "Weekly", 10080,
            readings.Where(r => r.At <= asOf && (r.AvailableAt ?? r.At) <= asOf && !r.HasConflict).ToArray(),
            calls.Where(c => c.At <= asOf).ToArray(),
            ["gpt-6.3-astra"]);
        var fullInput = new UnifiedPoolInput("openai", "acct-1", "pro", "weekly_all", "Weekly", 10080,
            readings, calls, ["gpt-6.3-astra"]);

        var prefixRes = engine.EvaluatePool(prefixInput, asOf);
        var causalRes = engine.EvaluatePool(fullInput, asOf);
        var pm = prefixRes.FindModel("gpt-6.3-astra")!;
        var cm = causalRes.FindModel("gpt-6.3-astra")!;
        Require(pm.RoundUsd.Value == cm.RoundUsd.Value && pm.LeftTokens == cm.LeftTokens && causalRes.RemainingPercent == prefixRes.RemainingPercent,
            $"Future events or late-available rows leaked across asOf: prefix=${pm.RoundUsd.Value}, full=${cm.RoundUsd.Value}.");
        Require(cm.RoundUsd.Value is >= 1850m and <= 2150m,
            $"Pre-shift estimate at step 8 should reflect $2,000 pool, got ${cm.RoundUsd.Value}.");

        // T4_OfficialOnly on empty/no-evidence pool via IQuotaProviderAdapter
        var emptyPool = new UnifiedPoolInput("cursor", "acct-x", "pro", "main", "Main", 300, [], [], ["cursor-1"]);
        var snap = await engine.EvaluateProviderAsync(new MockProviderAdapter("cursor", [fullInput, emptyPool]), asOf, live: false);
        Require(snap.SchemaVersion == 4 && snap.MethodVersion == "unified-bayesian-v1" && snap.Pools.Count == 2,
            $"Unexpected contract header: v{snap.SchemaVersion} / {snap.MethodVersion} / pools={snap.Pools.Count}.");
        Require(snap.Pools[1].PoolConfidenceTier == ForecastConfidenceTier.T4_OfficialOnly && snap.Pools[1].PoolRoundUsd is null,
            $"Zero-reading pool must emit T4_OfficialOnly with null PoolRoundUsd, got {snap.Pools[1].PoolConfidenceTier}.");
    }

    // -------------------------------------------------------------------------
    // Core Scenarios (a1, a2, b1/b2/b3, c, e, f, Google mid-cycle rollback)
    // -------------------------------------------------------------------------
    public static Task EngineCoreScenariosCoverageAsync()
    {
        var engine = new UnifiedForecastEngine();
        PendingChangeScenarios(engine);

        // (a1) Google 80% Neon + 20% Flash + 0% unseen Pro -> zero blanking, Flash & Neon both accurate
        {
            var rng = new Random(1101);
            var reset = Base.AddDays(7);
            var readings = new List<UnifiedReading> { new(Base, 0, reset, 0.5, "round", "ag", "gg-1") };
            var calls = new List<UnifiedCall>();
            double used = 0;
            var t = Base;
            for (int step = 0; step < 20; step++)
            {
                t = t.AddMinutes(15);
                var cA = MakeCall(rng, t.AddSeconds(-40), "google", "gemini-4-neon", 6.0, 0.70);
                var cB = MakeCall(rng, t.AddSeconds(-10), "google", "gemini-4-flash", 1.5, 0.70);
                calls.Add(cA); calls.Add(cB);
                used += (double)(UnifiedRateCardRegistry.Default.Price(cA).ApiUsd + UnifiedRateCardRegistry.Default.Price(cB).ApiUsd) / 300.0 * 100.0;
                readings.Add(new(t, Quantize(used, 0.5, "round"), reset, 0.5, "round", "ag", "gg-1"));
            }
            var res = engine.EvaluatePool(new("google", "gg-1", "ag", "weekly", "Weekly", 10080, readings, calls,
                ["gemini-4-neon", "gemini-4-flash", "gemini-3-pro"]), t);
            var neon = res.FindModel("gemini-4-neon")!;
            var flash = res.FindModel("gemini-4-flash")!;
            var unseen = res.FindModel("gemini-3-pro")!;
            Require(neon.RoundUsd.Value is >= 270m and <= 330m, $"Google a1 Neon expected ~$300, got ${neon.RoundUsd.Value}.");
            Require(flash.RoundUsd.Value is >= 240m and <= 360m, $"Google a1 Flash expected ~$300, got ${flash.RoundUsd.Value}.");
            Require(unseen.RoundUsd.Value is >= 270m and <= 330m && unseen.ConfidenceTier == ForecastConfidenceTier.T2_PoolExtrapolated,
                $"Google a1 Unseen Pro must extrapolate via T2 (~$300), got ${unseen.RoundUsd.Value} ({unseen.ConfidenceTier}).");
        }

        // (a2) Asymmetric multiplier (Model A = 1x, Model B = 2x) + EM anti-false-changepoint check
        {
            var rng = new Random(2202);
            var reset = Base.AddDays(7);
            var readings = new List<UnifiedReading> { new(Base, 0, reset, 0.1, "round", "max", "cl-1") };
            var calls = new List<UnifiedCall>();
            double used = 0;
            var t = Base;
            double[] shares = [1.0, 0.85, 0.5, 0.2, 0.0, 0.8, 0.3, 0.9, 0.15, 0.6, 0.4, 0.9, 0.2, 0.7, 0.3];
            for (int step = 0; step < shares.Length; step++)
            {
                t = t.AddMinutes(15);
                double sh = shares[step];
                double effRate = sh * 1.0 + (1 - sh) * 2.0;
                double budget = (3.0 / 100.0 * 500.0) / effRate;
                if (sh > 0)
                {
                    var cA = MakeCall(rng, t.AddSeconds(-40), "claude", "claude-opus-5-6", budget * sh, 0.80);
                    calls.Add(cA);
                    used += (double)UnifiedRateCardRegistry.Default.Price(cA).ApiUsd / 500.0 * 100.0;
                }
                if (sh < 1)
                {
                    var cB = MakeCall(rng, t.AddSeconds(-10), "claude", "claude-fable-5-2", budget * (1 - sh), 0.80);
                    calls.Add(cB);
                    used += (double)UnifiedRateCardRegistry.Default.Price(cB).ApiUsd * 2.0 / 500.0 * 100.0;
                }
                readings.Add(new(t, Quantize(used, 0.1, "round"), reset, 0.1, "round", "max", "cl-1"));
            }
            var res = engine.EvaluatePool(new("claude", "cl-1", "max", "weekly_all", "Weekly", 10080, readings, calls,
                ["claude-opus-5-6", "claude-fable-5-2"]), t);
            var mA = res.FindModel("claude-opus-5-6")!;
            var mB = res.FindModel("claude-fable-5-2")!;
            Require(mA.RoundUsd.Value is >= 475m and <= 525m && mB.RoundUsd.Value is >= 235m and <= 265m,
                $"Claude a2 asymmetric multipliers expected ~$500 / ~$250, got ${mA.RoundUsd.Value} / ${mB.RoundUsd.Value}.");
            Require(!res.Regime.ChangePointDetected,
                "Model ratio variation with 2x surcharge must not trigger a false pool-wide changepoint.");
        }

        // (b1) OpenAI mid-cycle halving ($2000 -> $1000) adapts within 5 steps; (b3) single +6% glitch has 0 false CP
        {
            var rng = new Random(3303);
            var reset = Base.AddDays(7);
            var readings = new List<UnifiedReading> { new(Base, 0, reset, 1.0, "round", "pro", "oa-1") };
            var calls = new List<UnifiedCall>();
            double used = 0;
            var t = Base;
            for (int step = 1; step <= 20; step++)
            {
                t = t.AddMinutes(15);
                double poolUsd = step <= 15 ? 2000.0 : 1000.0;
                var c = MakeCall(rng, t.AddSeconds(-10), "openai", "gpt-6.3-astra", 0.025 * poolUsd, 0.75);
                calls.Add(c);
                used += (double)UnifiedRateCardRegistry.Default.Price(c).ApiUsd / poolUsd * 100.0;
                readings.Add(new(t, Quantize(used, 1.0, "round"), reset, 1.0, "round", "pro", "oa-1"));
            }
            var res = engine.EvaluatePool(new("openai", "oa-1", "pro", "primary", "Weekly", 10080, readings, calls, ["gpt-6.3-astra"]), t);
            var m = res.FindModel("gpt-6.3-astra")!;
            Require(res.Regime.ChangePointDetected && m.RoundUsd.Value is >= 900m and <= 1100m,
                $"OpenAI halving at +5 steps must detect changepoint and converge to ~$1000, got ${m.RoundUsd.Value} (cp={res.Regime.ChangePointDetected}).");
        }
        {
            var rng = new Random(3304);
            var reset = Base.AddDays(7);
            var readings = new List<UnifiedReading> { new(Base, 0, reset, 1.0, "round", "pro", "oa-1") };
            var calls = new List<UnifiedCall>();
            double used = 0;
            var t = Base;
            for (int step = 1; step <= 20; step++)
            {
                t = t.AddMinutes(15);
                var c = MakeCall(rng, t.AddSeconds(-10), "openai", "gpt-6.3-astra", 44.0, 0.75);
                calls.Add(c);
                used += (double)UnifiedRateCardRegistry.Default.Price(c).ApiUsd / 2000.0 * 100.0;
                if (step == 12) used += 6.0; // isolated +6% external glitch
                readings.Add(new(t, Quantize(used, 1.0, "round"), reset, 1.0, "round", "pro", "oa-1"));
            }
            var res = engine.EvaluatePool(new("openai", "oa-1", "pro", "primary", "Weekly", 10080, readings, calls, ["gpt-6.3-astra"]), t);
            var m = res.FindModel("gpt-6.3-astra")!;
            Require(!res.Regime.ChangePointDetected && res.Regime.ExternalGlitchSteps >= 1 && m.RoundUsd.Value is >= 1900m and <= 2100m,
                $"Isolated +6% glitch must be guarded without false CP (~$2000), got ${m.RoundUsd.Value}, cp={res.Regime.ChangePointDetected}, glitches={res.Regime.ExternalGlitchSteps}.");
        }

        // (c) Cache hit-rate collapse 95% -> 10% that stays: LeftTokens moves to the new use with every call and
        // stands on it alone after a day of use (within 5%). The dollars of the round do not move meanwhile.
        {
            var rng = new Random(4404);
            var reset = Base.AddDays(7);
            var readings = new List<UnifiedReading> { new(Base, 0, reset, 0.1, "round", "max", "cl-1") };
            var calls = new List<UnifiedCall>();
            double used = 0, before = 0;
            var t = Base;
            for (int step = 1; step <= 72; step++)
            {
                t = t.AddMinutes(40);
                for (int k = 4; k > 0; k--)
                {
                    var c = MakeCall(rng, t.AddMinutes(-9 * k), "claude", "claude-opus-5-6", 1.25, step > 36 ? 0.10 : 0.95);
                    calls.Add(c);
                    used += (double)UnifiedRateCardRegistry.Default.Price(c).ApiUsd / 500.0 * 100.0;
                }
                readings.Add(new(t, Quantize(used, 0.1, "round"), reset, 0.1, "round", "max", "cl-1"));
                if (step is not (36 or 48 or 60 or 72)) continue;

                var res = engine.EvaluatePool(new("claude", "cl-1", "max", "weekly_all", "Weekly", 10080, readings, calls, ["claude-opus-5-6"]), t);
                var m = res.FindModel("claude-opus-5-6")!;
                var post = calls.Skip(step > 36 ? 36 * 4 : 0).ToArray();
                double perTok = post.Sum(c => (double)UnifiedRateCardRegistry.Default.Price(c).ApiUsd) / post.Sum(c => (double)c.TotalTokens);
                double now = (double)m.UsdPerMillion;
                Require(m.RoundUsd.Value is >= 480m and <= 520m && now > before,
                    $"Step {step}: the price of tokens must rise with the collapse and leave the $500 round alone, got {before} -> {now}, round {m.RoundUsd.Value}.");
                before = now;
                if (step is 48 or 60) continue;
                double trueLeftTok = 500.0 * (100.0 - readings[^1].UsedPercent) / 100.0 / perTok;
                double errPct = Math.Abs(m.LeftTokens - trueLeftTok) / trueLeftTok * 100.0;
                Require(errPct < 5.0, $"Step {step}: a day of one kind of use must give LeftTokens within 5%, got {errPct:F2}%.");
            }
        }

        // (e) Google mid-cycle rollback to 0% inside UnifiedForecastEngine + Plan switch hard reset
        {
            var rng = new Random(5505);
            var reset = Base.AddDays(7);
            var readings = new List<UnifiedReading> { new(Base, 0.0, reset, 0.5, "round", "ag", "gg-1") };
            var calls = new List<UnifiedCall>();
            double used = 0.0;
            var t = Base;
            for (int step = 1; step <= 10; step++)
            {
                t = t.AddHours(2);
                var c = MakeCall(rng, t.AddMinutes(-10), "google", "gemini-4-neon", 12.0, 0.75);
                calls.Add(c);
                used += (double)UnifiedRateCardRegistry.Default.Price(c).ApiUsd / 300.0 * 100.0;
                readings.Add(new(t, Quantize(used, 0.5, "round"), reset, 0.5, "round", "ag", "gg-1"));
            }
            // Official mid-cycle rollback to 0% with unchanged ResetAt!
            t = t.AddHours(2);
            used = 0.0;
            readings.Add(new(t, 0.0, reset, 0.5, "round", "ag", "gg-1"));
            for (int step = 1; step <= 6; step++)
            {
                t = t.AddHours(2);
                var c = MakeCall(rng, t.AddMinutes(-10), "google", "gemini-4-neon", 12.0, 0.75);
                calls.Add(c);
                used += (double)UnifiedRateCardRegistry.Default.Price(c).ApiUsd / 300.0 * 100.0;
                readings.Add(new(t, Quantize(used, 0.5, "round"), reset, 0.5, "round", "ag", "gg-1"));
            }
            var res = engine.EvaluatePool(new("google", "gg-1", "ag", "weekly", "Weekly", 10080, readings, calls, ["gemini-4-neon"]), t);
            var m = res.FindModel("gemini-4-neon")!;
            Require(m.RoundUsd.Value is >= 285m and <= 315m,
                $"UnifiedForecastEngine must recognize Google mid-cycle rollback to 0% (~$300), got ${m.RoundUsd.Value}.");
        }

        // (f2) Unknown new family model (2.5x generic prior) never poisons known Astra and learns online
        {
            var rng = new Random(6606);
            var reset = Base.AddDays(7);
            var readings = new List<UnifiedReading> { new(Base, 0.0, reset, 1.0, "round", "pro", "oa-1") };
            var calls = new List<UnifiedCall>();
            double used = 0.0;
            var t = Base;
            for (int step = 1; step <= 15; step++)
            {
                t = t.AddMinutes(15);
                double knownShare = (step % 3 == 0) ? 0.20 : 0.75;
                var cOld = MakeCall(rng, t.AddSeconds(-40), "openai", "gpt-6.3-astra", 60.0 * knownShare, 0.75);
                var cNew = MakeCall(rng, t.AddSeconds(-10), "openai", "gpt-7-nova", 60.0 * (1 - knownShare), 0.75, truePriceScale: 2.5);
                calls.Add(cOld); calls.Add(cNew);
                double trueUsd = (double)UnifiedRateCardRegistry.Default.Price(cOld).ApiUsd
                    + (double)UnifiedRateCardRegistry.Default.Price(cNew).ApiUsd * 2.5;
                used += trueUsd / 2000.0 * 100.0;
                readings.Add(new(t, Quantize(used, 1.0, "round"), reset, 1.0, "round", "pro", "oa-1"));
            }
            var res = engine.EvaluatePool(new("openai", "oa-1", "pro", "primary", "Weekly", 10080, readings, calls,
                ["gpt-6.3-astra", "gpt-7-nova"]), t);
            var mOld = res.FindModel("gpt-6.3-astra")!;
            var mNew = res.FindModel("gpt-7-nova")!;
            Require(mOld.RoundUsd.Value is >= 1750m and <= 2250m,
                $"Unlisted model must not poison known Astra (~$2000), got ${mOld.RoundUsd.Value}.");
            Require(mNew.PriceTier == ForecastPriceTier.UnlistedPrior && mNew.RoundUsd.Value is >= 620m and <= 1000m,
                $"Unlisted 2.5x model must learn online toward ~$800 generic-prior USD, got ${mNew.RoundUsd.Value}.");
        }

        return Task.CompletedTask;
    }

    private static void PendingChangeScenarios(UnifiedForecastEngine engine)
    {
        const string model = "gpt-6.3-astra";
        var reset = Base.AddDays(7);
        var rate = UnifiedRateCardRegistry.Default.UnitQuoteForMix("openai", model, Base,
            1.0, 0.0, 0.0, 0.0, 0.0, "pro").InputPerMillion;
        DateTimeOffset At(int i) => Base.AddMinutes(10 * i);

        // Identical purchases in every world, including after the shock. Only the
        // observed meter trajectory differs. $40 -> 2 points, then $30 -> 3 at t16.
        var calls = Enumerable.Range(1, 20).Select(i => new UnifiedCall(At(i).AddMinutes(-1),
            "openai", model, "standard", (long)Math.Round((i <= 15 ? 40m : 30m) * 1_000_000m / rate),
            0, 0, 0, 0)).ToArray();
        UnifiedPoolInput World(double step, params double[] tail)
        {
            var readings = Enumerable.Range(0, 16).Select(i => 2.0 * i).Concat(tail)
                .Select((used, i) => new UnifiedReading(At(i), used, reset, step, "round", "pro", "paired"))
                .ToArray();
            return new("openai", "paired", "pro", "primary", "Weekly", 10080, readings,
                calls.Take(readings.Length - 1).ToArray(), [model]);
        }

        var persistent = World(0.1, 33, 36, 39, 42, 45);
        var external = World(0.1, 33, 34.5, 36, 37.5, 39);
        var reservation = World(0.1, 33, 33, 34.5, 36, 37.5);
        var first = World(0.1, 33);
        var pending = engine.EvaluatePool(first, At(16));
        var estimate = pending.Models.Single();
        Require(pending.Regime.PendingChange && !pending.Regime.ChangePointDetected
                && pending.PoolConfidenceTier == ForecastConfidenceTier.T3_Adapting
                && estimate.ConfidenceTier == ForecastConfidenceTier.T3_Adapting
                && estimate.PriceTier == ForecastPriceTier.ExactOfficial
                && estimate.BasisNote.Contains("待", StringComparison.Ordinal)
                && pending.RemainingPercent == 67.0 && pending.ResetsAt == reset,
            $"First excess must stay observable and unresolved: {pending.Regime}, {estimate}.");
        Require(estimate.RoundUsd is { Low90: < 1000m, High90: > 2000m, Value: > 0m }
                && pending.PoolRoundUsd is { Low90: < 1000m, High90: > 2000m }
                && Math.Abs(estimate.LeftUsd - 0.67m * estimate.RoundUsd.Value) <= 0.01m
                && estimate.LeftTokens > 0 && Math.Abs(estimate.LeftTokens - 0.67 * estimate.RoundTokens) <= 1.0
                && Math.Abs(estimate.RelativeHalfWidth90 -
                    (double)((estimate.RoundUsd.High90 - estimate.RoundUsd.Low90) / (2 * estimate.RoundUsd.Value))) < 0.0001,
            $"Both supported capacities and consistent downstream values required: {estimate}.");

        var late = persistent with
        {
            Readings = [.. persistent.Readings, first.Readings[^1] with
                { At = At(16).AddSeconds(-1), UsedPercent = 80, AvailableAt = At(17) }],
            Calls = [.. persistent.Calls, calls[15] with { FreshInput = 100_000_000, AvailableAt = At(17) }]
        };
        foreach (var full in new[] { persistent, external, reservation, late })
        {
            _ = engine.EvaluatePool(full, At(20));
            var replay = engine.EvaluatePool(full, At(16));
            Require(replay.Regime == pending.Regime && replay.PoolRoundUsd == pending.PoolRoundUsd
                    && replay.PoolConfidenceTier == pending.PoolConfidenceTier
                    && replay.RemainingPercent == pending.RemainingPercent && replay.Models.SequenceEqual(pending.Models),
                "An identical available prefix must produce the same state, tiers, estimates and intervals after replay.");
        }

        foreach (var recovered in new[] { external, reservation, World(0.1, 32.5, 33) })
        {
            var result = engine.EvaluatePool(recovered, At(17));
            var m = result.Models.Single();
            Require(!result.Regime.PendingChange && !result.Regime.ChangePointDetected
                    && m.ConfidenceTier == ForecastConfidenceTier.T1_Calibrated
                    && m.RoundUsd.Value is >= 1900m and <= 2100m && m.RoundUsd.Low90 > 1000m,
                $"Restored slope or adjacent payback must clear the warning: {result.Regime}, {m}.");
        }
        var gap = reservation with
        {
            Readings = [.. first.Readings, reservation.Readings[17] with { IsGapBefore = true }]
        };
        Require(engine.EvaluatePool(gap, At(17)).Regime.PendingChange,
            "A flat poll across a gap cannot establish cancellation.");
        var changed = engine.EvaluatePool(persistent, At(20));
        Require(!changed.Regime.PendingChange && changed.Regime.ChangePointDetected
                && changed.Models.Single().RoundUsd.Value is >= 900m and <= 1100m,
            $"Sustained excess must confirm the new regime: {changed.Regime}, {changed.Models.Single()}.");

        // A coarse meter rounds 31.5 to 32. The same $30 producing 33 instead
        // is surprising even if the hard glitch filter still keeps this observation.
        var stable = engine.EvaluatePool(World(1.0, 32), At(16));
        var coarse = engine.EvaluatePool(World(1.0, 33), At(16));
        Require(!stable.Regime.PendingChange && stable.PoolConfidenceTier == ForecastConfidenceTier.T1_Calibrated
                && stable.Models.Single().RoundUsd.Low90 > 1000m,
            $"Ordinary rounding must keep the calibrated forecast: {stable.Regime}, {stable.Models.Single()}.");
        Require(coarse.Regime.PendingChange && coarse.Regime.ExternalGlitchSteps == 0
                && coarse.Models.Single().RoundUsd is { Low90: < 1000m, High90: > 2000m },
            $"An inlier classification cannot rule out a new regime: {coarse.Regime}, {coarse.Models.Single()}.");
        var priced = first.Calls.Select(c => new PricedUnifiedCall(c, model, UnifiedRateCardRegistry.Default.Price(c))).ToArray();
        var spans = CycleNormalizer.ExtractSteps(CycleNormalizer.SegmentCycles(World(1.0, 33).Readings).Single(), priced);
        var branches = BocpdRegimeTracker.DetectActiveRegime(spans, null, null, retainAlternatives: true).Alternatives!;
        int endpoint = spans.Count - 1;
        Require(Math.Abs(branches.Sum(b => b.Weight) - 1.0) < 1e-12
                && branches.Any(b => b.StartIndex == 0 && b.Weight > 0.0 && b.ExternalGlitchIndices.Contains(endpoint))
                && branches.Any(b => b.StartIndex == 0 && b.Weight > 0.0 && !b.ExternalGlitchIndices.Contains(endpoint))
                && branches.Single(b => b.StartIndex == endpoint) is { Weight: > 0.0, ExternalGlitchIndices.Count: 0 },
            "A kept endpoint must still split the continuation mass once, alongside one fresh hypothesis.");
        var single = first with
        {
            Readings = [first.Readings[0], first.Readings[1] with { UsedPercent = 6.0 }],
            Calls = [first.Calls[0]]
        };
        Require(engine.EvaluatePool(single, At(1)).PoolConfidenceTier == ForecastConfidenceTier.T3_Adapting,
            "One large span alone cannot establish stability.");
    }

    // -------------------------------------------------------------------------
    // 100-seed Monte Carlo acceptance gate for Scenario (d) Google 1% + 0.9% Spikes
    // Target: blank=0%, |bias| < 2%, MAPE < 2.5%, cov90 in [80%, 96%], mean latency < 1 ms/call
    // -------------------------------------------------------------------------
    public static Task EngineGoogleSpikes100SeedGateAsync()
    {
        var engine = new UnifiedForecastEngine();
        const int seeds = 100;
        const double poolUsd = 300.0;

        // Warm up .NET JIT once before timing so cold compilation does not skew per-call latency when filtered alone.
        {
            var wRng = new Random(4999);
            var wReset = Base.AddDays(7);
            var wReadings = new List<UnifiedReading> { new(Base, 0.0, wReset, 1.0, "round", "ag", "gg-warm") };
            var wCalls = new List<UnifiedCall>();
            double wUsed = 0.0;
            var wt = Base;
            for (int step = 1; step <= 6; step++)
            {
                wt = wt.AddMinutes(10);
                var wc = MakeCall(wRng, wt.AddSeconds(-20), "google", "gemini-4-neon", 4.5, 0.70);
                wCalls.Add(wc);
                wUsed += (double)UnifiedRateCardRegistry.Default.Price(wc).ApiUsd / poolUsd * 100.0;
                double wSpike = step == 3 ? 0.9 : 0.0;
                wReadings.Add(new(wt, Quantize(wUsed + wSpike, 1.0, "round"), wReset, 1.0, "round", "ag", "gg-warm"));
            }
            _ = engine.EvaluatePool(new("google", "gg-warm", "ag", "weekly", "Weekly", 10080, wReadings, wCalls, ["gemini-4-neon"]), wt);
        }

        int blank = 0;
        int cov90 = 0;
        double sumAbsPct = 0.0;
        double sumSignedPct = 0.0;
        long totalTicks = 0;

        for (int seed = 0; seed < seeds; seed++)
        {
            var rng = new Random(5000 + seed);
            var reset = Base.AddDays(7);
            var readings = new List<UnifiedReading> { new(Base, 0.0, reset, 1.0, "round", "ag", "gg-1") };
            var calls = new List<UnifiedCall>();
            double used = 0.0;
            var t = Base;

            for (int step = 1; step <= 20; step++)
            {
                t = t.AddMinutes(10);
                double spend = (1.2 + rng.NextDouble() * 0.8) / 100.0 * poolUsd;
                var c = MakeCall(rng, t.AddSeconds(-20), "google", "gemini-4-neon", spend, 0.70);
                calls.Add(c);
                used += (double)UnifiedRateCardRegistry.Default.Price(c).ApiUsd / poolUsd * 100.0;
                double spike = (step < 20 && rng.NextDouble() < 0.25) ? 0.9 : 0.0;
                readings.Add(new(t, Quantize(used + spike, 1.0, "round"), reset, 1.0, "round", "ag", "gg-1"));
            }

            var input = new UnifiedPoolInput("google", "gg-1", "ag", "weekly", "Weekly", 10080, readings, calls, ["gemini-4-neon"]);
            long sw = Stopwatch.GetTimestamp();
            var res = engine.EvaluatePool(input, t);
            totalTicks += Stopwatch.GetTimestamp() - sw;

            var m = res.FindModel("gemini-4-neon");
            if (m is null || m.RoundUsd.Value <= 0m)
            {
                blank++;
                continue;
            }
            double est = (double)m.RoundUsd.Value;
            double signed = (est - poolUsd) / poolUsd * 100.0;
            sumSignedPct += signed;
            sumAbsPct += Math.Abs(signed);
            if (poolUsd >= (double)m.RoundUsd.Low90 && poolUsd <= (double)m.RoundUsd.High90)
                cov90++;
        }

        double bias = sumSignedPct / seeds;
        double mape = sumAbsPct / seeds;
        double covPct = 100.0 * cov90 / seeds;
        double meanMs = (totalTicks * 1000.0 / Stopwatch.Frequency) / seeds;

        Require(blank == 0, $"Google Spikes 100-seed blank must be 0, got {blank}.");
        Require(Math.Abs(bias) < 2.0, $"Google Spikes 100-seed |bias| must be < 2.0%, got {bias:+0.00;-0.00}%.");
        Require(mape < 2.5, $"Google Spikes 100-seed MAPE must be < 2.5%, got {mape:F2}%.");
        Require(covPct is >= 80.0 and <= 96.0, $"Google Spikes 100-seed cov90 must be in [80%, 96%], got {covPct:F1}%.");
        Require(meanMs < 1.0, $"UnifiedForecastEngine mean latency must be < 1.0 ms/call, got {meanMs:F3} ms.");
        return Task.CompletedTask;
    }

    // -------------------------------------------------------------------------
    // Fix2 P1-1: A -> B -> A account switch must never let B's ultrafast calls
    // downgrade A's standard PriceTier, prior sigma or 90% interval.
    // -------------------------------------------------------------------------
    public static Task Fix2ForeignAccountDoesNotPollutePriceTierOrPriorAsync()
    {
        var engine = new UnifiedForecastEngine();
        var rng = new Random(9101);
        var r1 = Base.AddDays(-7);
        var r2 = Base;
        var r3 = Base.AddDays(7);

        // Verify pricing prerequisite: gpt-6.3-astra ultrafast falls back to FamilyPrior (sigma=0.65),
        // while standard hits ExactOfficial (sigma=0.30).
        var probeUltra = new UnifiedCall(r1.AddHours(3), "openai", "gpt-6.3-astra", "ultrafast", 1_000_000, 0, 0, 0, 0);
        var probeStd = new UnifiedCall(r2.AddHours(1), "openai", "gpt-6.3-astra", "standard", 1_000_000, 0, 0, 0, 0);
        var qUltra = UnifiedRateCardRegistry.Default.Price(probeUltra, "pro");
        var qStd = UnifiedRateCardRegistry.Default.Price(probeStd, "pro");
        Require(qUltra.Tier == ForecastPriceTier.FamilyPrior && Math.Abs(qUltra.PriorLogSigma - 0.65) < 1e-9
                && qStd.Tier == ForecastPriceTier.ExactOfficial && Math.Abs(qStd.PriorLogSigma - 0.30) < 1e-9,
            $"Fixture prerequisite changed: ultra={qUltra.Tier}/{qUltra.PriorLogSigma}, std={qStd.Tier}/{qStd.PriorLogSigma}.");

        var readings = new List<UnifiedReading>();
        var ownCallsOnly = new List<UnifiedCall>();
        var foreignCalls = new List<UnifiedCall>();

        // Week 1: Account A ($2,000 pool) uses gpt-6.2-sol standard (has not called gpt-6.3-astra yet).
        double used = 0.0;
        var t = r1.AddDays(-6);
        readings.Add(new(t, 0.0, r1, 1.0, "round", "pro", "acct-A"));
        for (int s = 1; s <= 10; s++)
        {
            t = t.AddHours(2);
            var c = MakeCall(rng, t.AddMinutes(-5), "openai", "gpt-6.2-sol", 40.0, 0.80, tier: "standard");
            ownCallsOnly.Add(c);
            used += (double)UnifiedRateCardRegistry.Default.Price(c, "pro").ApiUsd / 2000.0 * 100.0;
            readings.Add(new(t, Quantize(used, 1.0, "round"), r1, 1.0, "round", "pro", "acct-A"));
        }

        // Week 2: Account B ($400 pool) uses gpt-6.3-astra ultrafast (FamilyPrior, sigma=0.65).
        used = 0.0;
        t = r1.AddHours(2);
        readings.Add(new(t, 0.0, r2, 1.0, "round", "pro", "acct-B"));
        for (int s = 1; s <= 6; s++)
        {
            t = t.AddHours(2);
            var cB = MakeCall(rng, t.AddMinutes(-5), "openai", "gpt-6.3-astra", 12.0, 0.20, tier: "ultrafast");
            foreignCalls.Add(cB);
            used += (double)UnifiedRateCardRegistry.Default.Price(cB, "pro").ApiUsd / 400.0 * 100.0;
            readings.Add(new(t, Quantize(used, 1.0, "round"), r2, 1.0, "round", "pro", "acct-B"));
        }

        // Case 1: Account A returns at 0% (prior carried from Week 1, zero Week-3 calls yet,
        // gpt-6.3-astra highlighted only). Adding/removing B's ultrafast calls must not alter A at all.
        var tReturn = r2.AddMinutes(10);
        readings.Add(new(tReturn, 0.0, r3, 1.0, "round", "pro", "acct-A"));

        var allCallsReturn = ownCallsOnly.Concat(foreignCalls).ToArray();
        var resCarryWithB = engine.EvaluatePool(
            new("openai", "acct-A", "pro", "primary", "Weekly", 10080, readings, allCallsReturn, ["gpt-6.3-astra", "gpt-6.2-sol"]),
            tReturn);
        var resCarryWithoutB = engine.EvaluatePool(
            new("openai", "acct-A", "pro", "primary", "Weekly", 10080, readings, ownCallsOnly, ["gpt-6.3-astra", "gpt-6.2-sol"]),
            tReturn);

        var astraCarryWithB = resCarryWithB.FindModel("gpt-6.3-astra")!;
        var astraCarryWithoutB = resCarryWithoutB.FindModel("gpt-6.3-astra")!;
        Require(astraCarryWithB.PriceTier == ForecastPriceTier.ExactOfficial,
            $"A's highlighted gpt-6.3-astra must remain ExactOfficial (not B's FamilyPrior), got {astraCarryWithB.PriceTier}.");
        Require(astraCarryWithB.PriceTier == astraCarryWithoutB.PriceTier
                && astraCarryWithB.RoundUsd == astraCarryWithoutB.RoundUsd
                && astraCarryWithB.RelativeHalfWidth90 == astraCarryWithoutB.RelativeHalfWidth90
                && astraCarryWithB.ConfidenceTier == astraCarryWithoutB.ConfidenceTier
                && resCarryWithB.PoolRoundUsd == resCarryWithoutB.PoolRoundUsd,
            $"Adding/removing B's ultrafast calls altered A's carried-prior forecast: withB={astraCarryWithB}, withoutB={astraCarryWithoutB}.");
        Require(astraCarryWithB.RoundUsd.Value is >= 1800m and <= 2200m,
            $"A must still carry its Week 1 ~$2,000 prior across B, got ${astraCarryWithB.RoundUsd.Value}.");

        // Case 2: Account A makes standard gpt-6.3-astra calls in Week 3.
        used = 0.0;
        t = tReturn;
        for (int s = 1; s <= 3; s++)
        {
            t = t.AddHours(1);
            var cA = MakeCall(rng, t.AddMinutes(-5), "openai", "gpt-6.3-astra", 40.0, 0.80, tier: "standard");
            ownCallsOnly.Add(cA);
            used += (double)UnifiedRateCardRegistry.Default.Price(cA, "pro").ApiUsd / 2000.0 * 100.0;
            readings.Add(new(t, Quantize(used, 1.0, "round"), r3, 1.0, "round", "pro", "acct-A"));
        }

        var allCallsActive = ownCallsOnly.Concat(foreignCalls).ToArray();
        var resActiveWithB = engine.EvaluatePool(
            new("openai", "acct-A", "pro", "primary", "Weekly", 10080, readings, allCallsActive, ["gpt-6.3-astra", "gpt-6.2-sol"]),
            t);
        var resActiveWithoutB = engine.EvaluatePool(
            new("openai", "acct-A", "pro", "primary", "Weekly", 10080, readings, ownCallsOnly, ["gpt-6.3-astra", "gpt-6.2-sol"]),
            t);

        var astraWithB = resActiveWithB.FindModel("gpt-6.3-astra")!;
        var astraWithoutB = resActiveWithoutB.FindModel("gpt-6.3-astra")!;
        Require(astraWithB.PriceTier == ForecastPriceTier.ExactOfficial,
            $"A's standard gpt-6.3-astra must remain ExactOfficial, got {astraWithB.PriceTier}.");
        Require(astraWithB.PriceTier == astraWithoutB.PriceTier
                && astraWithB.RoundUsd == astraWithoutB.RoundUsd
                && astraWithB.MultiplierBeta == astraWithoutB.MultiplierBeta
                && astraWithB.RelativeHalfWidth90 == astraWithoutB.RelativeHalfWidth90
                && astraWithB.UsdPerMillion == astraWithoutB.UsdPerMillion
                && astraWithB.RoundTokens == astraWithoutB.RoundTokens
                && astraWithB.LeftTokens == astraWithoutB.LeftTokens
                && astraWithB.ConfidenceTier == astraWithoutB.ConfidenceTier
                && resActiveWithB.PoolRoundUsd == resActiveWithoutB.PoolRoundUsd,
            $"Adding/removing B's ultrafast calls changed A's active gpt-6.3-astra output: withB={astraWithB}, withoutB={astraWithoutB}.");

        // Case 3 (Fix3 P1-1 x P1-3): When B's switch instant has conflicting ResetAt (7 days apart)
        // and is dropped from cycle segmentation/fitting while all rows at that instant agree on acct-B,
        // the account attribution boundary at min 10 must still isolate B's min-15 ultrafast call from A.
        {
            var rA = Base.AddDays(7);
            var rB1 = Base.AddDays(3);
            var rB2 = rB1.AddDays(7);
            var t0 = Base;
            var t10 = Base.AddMinutes(10);
            var t15 = Base.AddMinutes(15);
            var t20 = Base.AddMinutes(20);
            var t30 = Base.AddMinutes(30);
            var t35 = Base.AddMinutes(35);
            var t40 = Base.AddMinutes(40);

            var rBClash1 = new UnifiedReading(t10, 0.0, rB1, 1.0, "round", "pro", "acct-B");
            var rBClash2 = new UnifiedReading(t10, 0.0, rB2, 1.0, "round", "pro", "acct-B");
            UnifiedReading[] switchReadings =
            [
                new(t0, 0.0, rA, 1.0, "round", "pro", "acct-A"),
                rBClash1,
                rBClash2,
                new(t20, 2.0, rB2, 1.0, "round", "pro", "acct-B"),
                new(t30, 0.0, rA, 1.0, "round", "pro", "acct-A"),
                new(t40, 2.0, rA, 1.0, "round", "pro", "acct-A"),
            ];
            UnifiedReading[] switchReadingsSwapped =
            [
                switchReadings[0], rBClash2, rBClash1, switchReadings[3], switchReadings[4], switchReadings[5]
            ];

            var callBUltra = new UnifiedCall(t15, "openai", "gpt-6.3-astra", "ultrafast", 1_000_000, 0, 0, 0, 0);
            var callAStd = new UnifiedCall(t35, "openai", "gpt-6.3-astra", "standard", 1_000_000, 0, 0, 0, 0);

            var resWithB = engine.EvaluatePool(
                new("openai", "acct-A", "pro", "primary", "Weekly", 10080, switchReadings, [callBUltra, callAStd], ["gpt-6.3-astra"]),
                t40);
            var resWithBSwapped = engine.EvaluatePool(
                new("openai", "acct-A", "pro", "primary", "Weekly", 10080, switchReadingsSwapped, [callBUltra, callAStd], ["gpt-6.3-astra"]),
                t40);
            var resWithoutB = engine.EvaluatePool(
                new("openai", "acct-A", "pro", "primary", "Weekly", 10080, switchReadings, [callAStd], ["gpt-6.3-astra"]),
                t40);

            var mWithB = resWithB.FindModel("gpt-6.3-astra")!;
            var mWithBSwapped = resWithBSwapped.FindModel("gpt-6.3-astra")!;
            var mWithoutB = resWithoutB.FindModel("gpt-6.3-astra")!;

            Require(mWithB.PriceTier == ForecastPriceTier.ExactOfficial
                    && Math.Abs(mWithB.UsdPerMillion - 8.00m) <= 0.001m
                    && resWithB.Regime.ActiveSteps == 1,
                $"Conflicted unanimous acct-B switch instant must isolate B's ultrafast call from A: tier={mWithB.PriceTier}, usdPerM=${mWithB.UsdPerMillion}, steps={resWithB.Regime.ActiveSteps}.");
            Require(mWithB == mWithoutB && resWithB.PoolRoundUsd == resWithoutB.PoolRoundUsd
                    && mWithB == mWithBSwapped && resWithB.PoolRoundUsd == resWithBSwapped.PoolRoundUsd,
                $"Adding/removing B's post-conflict ultrafast call (or swapping conflict rows) altered A: withB={mWithB}, swapped={mWithBSwapped}, withoutB={mWithoutB}.");

            // Even if B has no subsequent kept reading at all, the unanimous conflicted switch instant at t10
            // must still trigger foreign-account isolation for B's min-15 ultrafast call.
            UnifiedReading[] onlyConflictedBReadings =
            [
                switchReadings[0], rBClash1, rBClash2, switchReadings[4], switchReadings[5]
            ];
            var resOnlyConflictedB = engine.EvaluatePool(
                new("openai", "acct-A", "pro", "primary", "Weekly", 10080, onlyConflictedBReadings, [callBUltra, callAStd], ["gpt-6.3-astra"]),
                t40);
            var mOnlyConflictedB = resOnlyConflictedB.FindModel("gpt-6.3-astra")!;
            Require(mOnlyConflictedB == mWithoutB && resOnlyConflictedB.PoolRoundUsd == resWithoutB.PoolRoundUsd,
                $"Unanimous conflicted acct-B boundary without any kept B reading must still isolate B's ultrafast call: got {mOnlyConflictedB}, expected {mWithoutB}.");
        }
        return Task.CompletedTask;
    }

    // -------------------------------------------------------------------------
    // Fix2 P1-2 & Fix3 P1-2: Claude zero-token positive WebSearchRequests rows must enter
    // pricing ($1 main + 100 searches=$1 => $2 fitted over 0%->2%) for BOTH default and
    // custom injected Claude rate cards without skewing AdaptiveWorkloadMeter rates.
    // -------------------------------------------------------------------------
    public static Task Fix2ClaudeZeroTokenWebSearchPricingAndWorkloadAsync()
    {
        var defaultEngine = new UnifiedForecastEngine();
        var customRegistry = new UnifiedRateCardRegistry([
            ("claude", "claude-opus-5-6", new UnifiedRateCardEntry("opus", 4.0m, 0.20m, 5.0m, 8.0m, 20.0m, FastMultiplier: 2m)),
            ("claude", "claude-sonnet-5-5", new UnifiedRateCardEntry("sonnet", 2.0m, 0.10m, 2.5m, 4.0m, 10.0m, FastMultiplier: 1m))
        ]);
        var customEngine = new UnifiedForecastEngine(customRegistry);
        var reset = Base.AddHours(5);
        var t0 = Base;
        var t1 = Base.AddMinutes(10);

        // Case 1: Single 0% -> 2% span with $1.00 main call (5M cached Opus 5.6 @ $0.20/M)
        // plus a separate zero-token row carrying 100 WebSearchRequests ($1.00, SideChargeUsd=null).
        // True fitted spend for 2% is $2.00 => RoundUsd must be $100.00 (NOT $50.00) on BOTH default & custom cards.
        var readings = new List<UnifiedReading>
        {
            new(t0, 0.0, reset, 0.1, "round", "pro", "cl-ws"),
            new(t1, 2.0, reset, 0.1, "round", "pro", "cl-ws")
        };
        var mainCall = new UnifiedCall(
            t0.AddMinutes(2), "claude", "claude-opus-5-6", "standard",
            FreshInput: 0, CachedInput: 5_000_000, CacheWrite5m: 0, CacheWrite1h: 0, OutputTokens: 0);
        var zeroTokSearch = new UnifiedCall(
            t0.AddMinutes(5), "claude", "claude-opus-5-6", "standard",
            FreshInput: 0, CachedInput: 0, CacheWrite5m: 0, CacheWrite1h: 0, OutputTokens: 0,
            WebSearchRequests: 100, SideChargeUsd: null);

        var singleInput = new UnifiedPoolInput(
            "claude", "cl-ws", "pro", "five_hour", "5h", 300, readings, [mainCall, zeroTokSearch],
            ["claude-opus-5-6", "claude-sonnet-5-5"]);
        var resDefault = defaultEngine.EvaluatePool(singleInput, t1);
        var resCustom = customEngine.EvaluatePool(singleInput, t1);
        foreach (var (label, res) in new[] { ("default", resDefault), ("custom", resCustom) })
        {
            var opus = res.FindModel("claude-opus-5-6")!;
            Require(res.PoolRoundUsd is not null && Math.Abs(res.PoolRoundUsd.Value - 100.00m) <= 0.50m,
                $"[{label}] 0%->2% with $1 main + 100 zero-token searches ($1) must fit $2/2% ($100 round, not $50), got ${res.PoolRoundUsd?.Value}.");
            Require(Math.Abs(opus.RoundUsd.Value - 100.00m) <= 0.50m,
                $"[{label}] Opus RoundUsd must reflect $2 total step spend (~$100), got ${opus.RoundUsd.Value}.");
            Require(Math.Abs(opus.UsdPerMillion - 0.20m) <= 0.001m,
                $"[{label}] Zero-token WebSearch fee row must not distort Opus UsdPerMillion ($0.20/M), got ${opus.UsdPerMillion}/M.");
        }
        Require(resCustom.PoolRoundUsd == resDefault.PoolRoundUsd
                && resCustom.FindModel("claude-opus-5-6") == resDefault.FindModel("claude-opus-5-6"),
            $"Custom Claude rate card must match built-in card on zero-token WebSearch fixture: custom={resCustom.PoolRoundUsd}, default={resDefault.PoolRoundUsd}.");

        // Case 2: 35 separate zero-token search rows (total 100 searches = $1.00, provider inherited from pool)
        // must still price $2.00 total AND must NOT push mainCall out of the platform's mix.
        var manySearches = new List<UnifiedCall> { mainCall };
        for (int k = 0; k < 35; k++)
        {
            long count = k < 30 ? 3 : 2; // 30*3 + 5*2 = 100 searches = $1.00
            manySearches.Add(new UnifiedCall(
                t0.AddMinutes(3).AddSeconds(k * 5), "", "claude-opus-5-6", "standard",
                0, 0, 0, 0, 0, WebSearchRequests: count, SideChargeUsd: null));
        }

        var manyInput = new UnifiedPoolInput(
            "anthropic", "cl-ws", "pro", "five_hour", "5h", 300, readings, manySearches,
            ["claude-opus-5-6", "claude-sonnet-5-5"]);
        var resManyDefault = defaultEngine.EvaluatePool(manyInput, t1);
        var resManyCustom = customEngine.EvaluatePool(manyInput, t1);
        foreach (var (label, resMany) in new[] { ("default", resManyDefault), ("custom", resManyCustom) })
        {
            var opusMany = resMany.FindModel("claude-opus-5-6")!;
            var sonnetUnseen = resMany.FindModel("claude-sonnet-5-5")!;
            Require(Math.Abs(opusMany.RoundUsd.Value - 100.00m) <= 0.50m,
                $"[{label}] 35 zero-token search rows totaling 100 searches must still fit ~$100 round, got ${opusMany.RoundUsd.Value}.");
            Require(Math.Abs(opusMany.UsdPerMillion - 0.20m) <= 0.001m,
                $"[{label}] 35 zero-token search rows must not skew Opus UsdPerMillion ($0.20/M), got ${opusMany.UsdPerMillion}/M.");
            // Unseen Sonnet 5.5 under 100% cached fallback profile is $0.10/M (not default mix ~$1.32/M).
            Require(Math.Abs(sonnetUnseen.UsdPerMillion - 0.10m) <= 0.001m,
                $"[{label}] 35 zero-token search rows displaced real token calls from the platform mix: expected Sonnet $0.10/M, got ${sonnetUnseen.UsdPerMillion}/M.");
        }
        Require(resManyCustom.PoolRoundUsd == resManyDefault.PoolRoundUsd
                && resManyCustom.FindModel("claude-opus-5-6") == resManyDefault.FindModel("claude-opus-5-6")
                && resManyCustom.FindModel("claude-sonnet-5-5") == resManyDefault.FindModel("claude-sonnet-5-5"),
            $"Custom Claude rate card must match built-in card on 35-row WebSearch fixture: custom={resManyCustom.PoolRoundUsd}, default={resManyDefault.PoolRoundUsd}.");

        // Direct custom Claude card invariants: flat $0.01/search sits outside fast speed multiplier,
        // and SideChargeUsd retains final override precedence.
        var customFastSearch = customRegistry.Price(new UnifiedCall(
            t0, "claude", "claude-opus-5-6", "fast", 1_000_000, 0, 0, 0, 0, WebSearchRequests: 100));
        var customFastZeroTok = customRegistry.Price(new UnifiedCall(
            t0, "anthropic", "claude-opus-5-6", "fast", 0, 0, 0, 0, 0, WebSearchRequests: 100));
        var customSideOverride = customRegistry.Price(new UnifiedCall(
            t0, "claude", "claude-opus-5-6", "fast", 1_000_000, 0, 0, 0, 0, WebSearchRequests: 100, SideChargeUsd: 0.35m));
        var customZeroSideOverride = customRegistry.Price(new UnifiedCall(
            t0, "claude", "claude-opus-5-6", "standard", 0, 0, 0, 0, 0, WebSearchRequests: 100, SideChargeUsd: 0m));
        Require(customFastSearch.Tier == ForecastPriceTier.ExactOfficial && customFastSearch.ApiUsd == 9.00m,
            $"Custom Claude fast call ($4*2=$8) + 100 searches ($1 flat, outside fast 2x) must equal $9.00, got {customFastSearch}.");
        Require(customFastZeroTok.Tier == ForecastPriceTier.ExactOfficial && customFastZeroTok.ApiUsd == 1.00m,
            $"Custom Claude zero-token fast 100 searches must equal $1.00 (not doubled), got {customFastZeroTok}.");
        Require(customSideOverride.ApiUsd == 0.35m && customZeroSideOverride.ApiUsd == 0m,
            $"Custom Claude card must preserve SideChargeUsd final override: got {customSideOverride.ApiUsd} / {customZeroSideOverride.ApiUsd}.");

        // Case 3: Non-Claude provider zero-token WebSearchRequests row must not fabricate a $0 model entry,
        // nor add Claude web-search fees on a custom non-Claude card.
        var oaReadings = new List<UnifiedReading>
        {
            new(t0, 0.0, reset, 1.0, "round", "pro", "oa-ws"),
            new(t1, 2.0, reset, 1.0, "round", "pro", "oa-ws")
        };
        var oaMain = new UnifiedCall(t0.AddMinutes(2), "openai", "gpt-6.3-astra", "standard", 5_000_000, 0, 0, 0, 0);
        var oaZeroWs = new UnifiedCall(t0.AddMinutes(4), "openai", "gpt-6.2-sol", "standard", 0, 0, 0, 0, 0, WebSearchRequests: 100);
        var oaRes = defaultEngine.EvaluatePool(
            new("openai", "oa-ws", "pro", "primary", "Weekly", 10080, oaReadings, [oaMain, oaZeroWs], ["gpt-6.3-astra"]),
            t1);
        Require(oaRes.FindModel("gpt-6.2-sol") is null,
            "OpenAI zero-token WebSearchRequests row must not enter pricedCalls or fabricate a model entry.");
        var customOpenAi = new UnifiedRateCardRegistry([
            ("openai", "gpt-6.3-astra", new UnifiedRateCardEntry("astra", 8.0m, 0.40m, 10.0m, 10.0m, 40.0m, 2m, 6m))
        ]);
        Require(customOpenAi.Price(new UnifiedCall(t0, "openai", "gpt-6.3-astra", "standard", 0, 0, 0, 0, 0, WebSearchRequests: 100)).ApiUsd == 0m,
            "Custom OpenAI rate card must not add Claude web-search fees.");
        return Task.CompletedTask;
    }

    // -------------------------------------------------------------------------
    // Fix2 P1-3: Same-instant readings with equal account/plan/precision/usage
    // must be 100% order-invariant on ResetAt (conflict beyond 15m tolerance,
    // prefer valid ResetAt over null, deterministic canonical UTC within 15m).
    // -------------------------------------------------------------------------
    public static Task Fix2SameInstantResetConflictOrderInvariantAsync()
    {
        var engine = new UnifiedForecastEngine();
        var rng = new Random(9103);
        var reset1 = Base.AddDays(7);
        var resetNextWeek = reset1.AddDays(7);

        var prefixReadings = new List<UnifiedReading> { new(Base, 0.0, reset1, 1.0, "round", "pro", "acct-r") };
        var calls = new List<UnifiedCall>();
        double used = 0.0;
        var t = Base;
        for (int s = 1; s <= 5; s++)
        {
            t = t.AddMinutes(10);
            var c = MakeCall(rng, t.AddSeconds(-10), "openai", "gpt-6.3-astra", 40.0, 0.80);
            calls.Add(c);
            used += (double)UnifiedRateCardRegistry.Default.Price(c, "pro").ApiUsd / 2000.0 * 100.0;
            prefixReadings.Add(new(t, Quantize(used, 1.0, "round"), reset1, 1.0, "round", "pro", "acct-r"));
        }

        var tClash = t.AddMinutes(10);
        var cClash = MakeCall(rng, tClash.AddSeconds(-10), "openai", "gpt-6.3-astra", 40.0, 0.80);
        calls.Add(cClash);
        used += (double)UnifiedRateCardRegistry.Default.Price(cClash, "pro").ApiUsd / 2000.0 * 100.0;
        double clashPct = Quantize(used, 1.0, "round");

        static void AssertSnapshotsEqual(UnifiedPoolForecast a, UnifiedPoolForecast b, string context)
        {
            Require(a.ResetsAt == b.ResetsAt
                    && a.ResetsAt?.Offset == b.ResetsAt?.Offset
                    && Math.Abs(a.RemainingPercent - b.RemainingPercent) < 1e-9
                    && a.PoolConfidenceTier == b.PoolConfidenceTier
                    && a.PoolRoundUsd == b.PoolRoundUsd
                    && a.Regime == b.Regime
                    && a.Models.Count == b.Models.Count,
                $"{context}: pool forecasts differed under input reorder: a=({a.ResetsAt:O}, rem={a.RemainingPercent}, {a.PoolRoundUsd}, {a.Regime}) vs b=({b.ResetsAt:O}, rem={b.RemainingPercent}, {b.PoolRoundUsd}, {b.Regime}).");
            for (int i = 0; i < a.Models.Count; i++)
            {
                Require(a.Models[i] == b.Models[i],
                    $"{context}: model[{i}] differed under input reorder: {a.Models[i]} vs {b.Models[i]}.");
            }
        }

        // Case 1: Two same-instant readings with ResetAt 7 days apart (>15m tolerance) must conflict
        // and be dropped in forward, swapped, and fully reversed orders (never continuing vs splitting cycle).
        var rOld = new UnifiedReading(tClash, clashPct, reset1, 1.0, "round", "pro", "acct-r");
        var rNew = new UnifiedReading(tClash, clashPct, resetNextWeek, 1.0, "round", "pro", "acct-r");
        UnifiedReading[] fwdClash = [.. prefixReadings, rOld, rNew];
        UnifiedReading[] swapClash = [.. prefixReadings, rNew, rOld];
        UnifiedReading[] revClash = [.. fwdClash.Reverse()];

        var resFwdClash = engine.EvaluatePool(
            new("openai", "acct-r", "pro", "primary", "Weekly", 10080, fwdClash, calls, ["gpt-6.3-astra"]), tClash);
        var resSwapClash = engine.EvaluatePool(
            new("openai", "acct-r", "pro", "primary", "Weekly", 10080, swapClash, calls, ["gpt-6.3-astra"]), tClash);
        var resRevClash = engine.EvaluatePool(
            new("openai", "acct-r", "pro", "primary", "Weekly", 10080, revClash, calls, ["gpt-6.3-astra"]), tClash);
        AssertSnapshotsEqual(resFwdClash, resSwapClash, "7-day ResetAt conflict (swap)");
        AssertSnapshotsEqual(resFwdClash, resRevClash, "7-day ResetAt conflict (reverse)");
        Require(resFwdClash.ResetsAt == reset1 && resFwdClash.Regime.ActiveSteps == 5
                && Math.Abs(resFwdClash.RemainingPercent - (100.0 - prefixReadings[^1].UsedPercent)) < 1e-9,
            $"Conflicting 7-day ResetAt instant must be dropped (falling back to step 5), got resets={resFwdClash.ResetsAt:O}, steps={resFwdClash.Regime.ActiveSteps}, rem={resFwdClash.RemainingPercent}.");

        // Case 2: Same-instant null ResetAt vs valid ResetAt must deterministically pick valid ResetAt.
        var rNull = new UnifiedReading(tClash, clashPct, null, 1.0, "round", "pro", "acct-r");
        UnifiedReading[] fwdNull = [.. prefixReadings, rNull, rOld];
        UnifiedReading[] swapNull = [.. prefixReadings, rOld, rNull];
        UnifiedReading[] revNull = [.. fwdNull.Reverse()];
        var resFwdNull = engine.EvaluatePool(
            new("openai", "acct-r", "pro", "primary", "Weekly", 10080, fwdNull, calls, ["gpt-6.3-astra"]), tClash);
        var resSwapNull = engine.EvaluatePool(
            new("openai", "acct-r", "pro", "primary", "Weekly", 10080, swapNull, calls, ["gpt-6.3-astra"]), tClash);
        var resRevNull = engine.EvaluatePool(
            new("openai", "acct-r", "pro", "primary", "Weekly", 10080, revNull, calls, ["gpt-6.3-astra"]), tClash);
        AssertSnapshotsEqual(resFwdNull, resSwapNull, "null vs valid ResetAt (swap)");
        AssertSnapshotsEqual(resFwdNull, resRevNull, "null vs valid ResetAt (reverse)");
        Require(resFwdNull.ResetsAt == reset1 && resFwdNull.Regime.ActiveSteps == 6
                && Math.Abs(resFwdNull.RemainingPercent - (100.0 - clashPct)) < 1e-9,
            $"Valid ResetAt must win over null ResetAt regardless of order, got resets={resFwdNull.ResetsAt:O}, steps={resFwdNull.Regime.ActiveSteps}.");

        // Case 3: Two valid ResetAt within 15-min tolerance (with different UTC offsets) must keep instant
        // and deterministically pick earliest canonical UTC ResetAt in forward, swapped, and reversed orders.
        var rEarlyOffset = new UnifiedReading(tClash, clashPct, reset1.ToOffset(TimeSpan.FromHours(8)), 1.0, "round", "pro", "acct-r");
        var rLateJitter = new UnifiedReading(tClash, clashPct, reset1.AddMinutes(5), 1.0, "round", "pro", "acct-r");
        UnifiedReading[] fwdJitter = [.. prefixReadings, rEarlyOffset, rLateJitter];
        UnifiedReading[] swapJitter = [.. prefixReadings, rLateJitter, rEarlyOffset];
        UnifiedReading[] revJitter = [.. fwdJitter.Reverse()];
        var resFwdJitter = engine.EvaluatePool(
            new("openai", "acct-r", "pro", "primary", "Weekly", 10080, fwdJitter, calls, ["gpt-6.3-astra"]), tClash);
        var resSwapJitter = engine.EvaluatePool(
            new("openai", "acct-r", "pro", "primary", "Weekly", 10080, swapJitter, calls, ["gpt-6.3-astra"]), tClash);
        var resRevJitter = engine.EvaluatePool(
            new("openai", "acct-r", "pro", "primary", "Weekly", 10080, revJitter, calls, ["gpt-6.3-astra"]), tClash);
        AssertSnapshotsEqual(resFwdJitter, resSwapJitter, "within-tolerance ResetAt jitter (swap)");
        AssertSnapshotsEqual(resFwdJitter, resRevJitter, "within-tolerance ResetAt jitter (reverse)");
        Require(resFwdJitter.ResetsAt == reset1.ToUniversalTime()
                && resFwdJitter.ResetsAt!.Value.Offset == TimeSpan.Zero
                && resFwdJitter.Regime.ActiveSteps == 6,
            $"Within-tolerance ResetAt jitter must pick earliest canonical UTC reset, got {resFwdJitter.ResetsAt:O}, steps={resFwdJitter.Regime.ActiveSteps}.");

        // Case 4: Three readings at tClash spanning 20 min (0m, +10m, +20m) exceed 15m tolerance across
        // ALL 6 permutations (cannot depend on which reading was seen first).
        var r0 = new UnifiedReading(tClash, clashPct, reset1, 1.0, "round", "pro", "acct-r");
        var r10 = new UnifiedReading(tClash, clashPct, reset1.AddMinutes(10), 1.0, "round", "pro", "acct-r");
        var r20 = new UnifiedReading(tClash, clashPct, reset1.AddMinutes(20), 1.0, "round", "pro", "acct-r");
        UnifiedReading[][] perms =
        [
            [r0, r10, r20], [r0, r20, r10], [r10, r0, r20],
            [r10, r20, r0], [r20, r0, r10], [r20, r10, r0]
        ];
        UnifiedPoolForecast? baselinePerm = null;
        foreach (var perm in perms)
        {
            UnifiedReading[] permReadings = [.. prefixReadings, .. perm];
            var pRes = engine.EvaluatePool(
                new("openai", "acct-r", "pro", "primary", "Weekly", 10080, permReadings, calls, ["gpt-6.3-astra"]), tClash);
            Require(pRes.Regime.ActiveSteps == 5,
                $"3-way 20-min ResetAt spread must conflict across all permutations, got steps={pRes.Regime.ActiveSteps}.");
            if (baselinePerm is null) baselinePerm = pRes;
            else AssertSnapshotsEqual(baselinePerm, pRes, "3-way 20-min ResetAt permutations");
        }

        // Case 5 (Fix3 P1-3a): Conflicting coarse UTC readings (42% & 43%, step 1) at the same instant
        // must NOT poison a finer reading written with a different timezone offset (+08:00, 42.3%, step 0.1).
        // Output must keep 42.3% (remaining 57.7%) and match the UTC representation across all 6 permutations.
        {
            var rMix = Base.AddDays(7);
            var tStart = Base;
            var tNextUtc = Base.AddMinutes(10);
            var tNextPlus8 = tNextUtc.ToOffset(TimeSpan.FromHours(8));
            var rInit = new UnifiedReading(tStart, 40.0, rMix, 0.1, "round", "pro", "acct-off");
            var callMix = new UnifiedCall(Base.AddMinutes(5), "openai", "gpt-6.3-astra", "standard", 1_000_000, 0, 0, 0, 0);

            var coarse42 = new UnifiedReading(tNextUtc, 42.0, rMix, 1.0, "round", "pro", "acct-off");
            var coarse43 = new UnifiedReading(tNextUtc, 43.0, rMix, 1.0, "round", "pro", "acct-off");
            var fineUtc = new UnifiedReading(tNextUtc, 42.3, rMix, 0.1, "round", "pro", "acct-off");
            var finePlus8 = new UnifiedReading(tNextPlus8, 42.3, rMix, 0.1, "round", "pro", "acct-off");

            var expectedUtc = engine.EvaluatePool(
                new("openai", "acct-off", "pro", "primary", "Weekly", 10080,
                    [rInit, coarse42, coarse43, fineUtc], [callMix], ["gpt-6.3-astra"]),
                tNextUtc);
            Require(Math.Abs(expectedUtc.RemainingPercent - 57.7) < 1e-9 && expectedUtc.Regime.ActiveSteps == 1,
                $"UTC fine 42.3% (step 0.1) must beat coarse UTC conflict (42%/43%, step 1), got rem={expectedUtc.RemainingPercent}, steps={expectedUtc.Regime.ActiveSteps}.");

            UnifiedReading[][] mixedPerms =
            [
                [coarse42, coarse43, finePlus8], [coarse42, finePlus8, coarse43],
                [coarse43, coarse42, finePlus8], [coarse43, finePlus8, coarse42],
                [finePlus8, coarse42, coarse43], [finePlus8, coarse43, coarse42]
            ];
            foreach (var perm in mixedPerms)
            {
                UnifiedReading[] seq = [rInit, .. perm];
                var resMix = engine.EvaluatePool(
                    new("openai", "acct-off", "pro", "primary", "Weekly", 10080, seq, [callMix], ["gpt-6.3-astra"]),
                    tNextUtc);
                Require(Math.Abs(resMix.RemainingPercent - 57.7) < 1e-9 && resMix.Regime.ActiveSteps == 1,
                    $"+08:00 fine 42.3% (step 0.1) must beat coarse UTC conflict (42%/43%, step 1), got rem={resMix.RemainingPercent}, steps={resMix.Regime.ActiveSteps}.");
                AssertSnapshotsEqual(expectedUtc, resMix, "mixed At.Offset coarse conflict vs fine reading");
            }
        }

        // Case 6 (Fix3 P1-3b): Same-instant equal effective step with raw Step=0 (invalid) vs Step=1 (valid)
        // must deterministically prefer valid positive Step=1 so input reversal never alters the 90% CI.
        {
            var rStep = Base.AddDays(7);
            var tStepStart = Base;
            var tStepEnd = Base.AddMinutes(10);
            var rInvalidStep = new UnifiedReading(tStepStart, 10.0, rStep, 0.0, "round", "pro", "acct-step");
            var rValidStep = new UnifiedReading(tStepStart, 10.0, rStep, 1.0, "round", "pro", "acct-step");
            var rNext = new UnifiedReading(tStepEnd, 12.0, rStep, 0.1, "round", "pro", "acct-step");
            var callStep = new UnifiedCall(Base.AddMinutes(5), "openai", "gpt-6.3-astra", "standard", 1_000_000, 0, 0, 0, 0);

            var resZeroFirst = engine.EvaluatePool(
                new("openai", "acct-step", "pro", "primary", "Weekly", 10080,
                    [rInvalidStep, rValidStep, rNext], [callStep], ["gpt-6.3-astra"]),
                tStepEnd);
            var resOneFirst = engine.EvaluatePool(
                new("openai", "acct-step", "pro", "primary", "Weekly", 10080,
                    [rValidStep, rInvalidStep, rNext], [callStep], ["gpt-6.3-astra"]),
                tStepEnd);
            var resReversed = engine.EvaluatePool(
                new("openai", "acct-step", "pro", "primary", "Weekly", 10080,
                    [rNext, rValidStep, rInvalidStep], [callStep], ["gpt-6.3-astra"]),
                tStepEnd);

            AssertSnapshotsEqual(resZeroFirst, resOneFirst, "Step=0 vs Step=1 swap");
            AssertSnapshotsEqual(resZeroFirst, resReversed, "Step=0 vs Step=1 full reverse");

            var mStep = resZeroFirst.FindModel("gpt-6.3-astra")!;
            Require(Math.Abs(mStep.RoundUsd.Value - 405.06m) <= 0.10m
                    && mStep.RoundUsd.Low90 is >= 310m and <= 325m
                    && mStep.RoundUsd.High90 is >= 510m and <= 526m,
                $"Step=0 vs Step=1 tie must deterministically prefer valid Step=1 (CI ~$316.53-$518.36), got {mStep.RoundUsd}.");

            // Also verify Step=1 with null ResetAt vs Step=0 with valid ResetAt keeps both valid Step=1 and valid ResetAt.
            var rValidNullReset = new UnifiedReading(tStepStart, 10.0, null, 1.0, "round", "pro", "acct-step");
            var resMixA = engine.EvaluatePool(
                new("openai", "acct-step", "pro", "primary", "Weekly", 10080,
                    [rInvalidStep, rValidNullReset, rNext], [callStep], ["gpt-6.3-astra"]),
                tStepEnd);
            var resMixB = engine.EvaluatePool(
                new("openai", "acct-step", "pro", "primary", "Weekly", 10080,
                    [rValidNullReset, rInvalidStep, rNext], [callStep], ["gpt-6.3-astra"]),
                tStepEnd);
            AssertSnapshotsEqual(resZeroFirst, resMixA, "Step=0(validReset) vs Step=1(nullReset) fwd");
            AssertSnapshotsEqual(resZeroFirst, resMixB, "Step=0(validReset) vs Step=1(nullReset) swap");
        }

        return Task.CompletedTask;
    }

    // -------------------------------------------------------------------------
    // Fix2 P2-1: Pass-3 EM re-check must compare glitch index sets via SetEquals
    // rather than Count, so a shift in glitch position with equal count triggers refit.
    // -------------------------------------------------------------------------
    public static Task Fix2Pass3RefitsOnEqualCountGlitchPositionShiftAsync()
    {
        var engine = new UnifiedForecastEngine();
        var reset = Base.AddDays(7);

        // True burn rates (pts / API-$):
        //   claude-opus-5-6   (ExactOfficial, sigma=0.30, $4/M fresh): 0.20 pts/$ => $500 round
        //   claude-sonnet-5-6 (FamilyPrior,   sigma=0.65, $2/M fresh): 0.05 pts/$ => $2000 round
        //   claude-fable-5-3  (FamilyPrior,   sigma=0.65, $8/M fresh): 0.60 pts/$ => $166.67 round
        // Step 3 is a clean pure Fable step ($10 -> 6.0%) misclassified as a glitch in Pass 1 (beta=1).
        // Step 12 is a pure Sonnet step ($25) with +3.75% REAL external usage (dy=5.0%) that hides in Pass 1
        // (0.20 * $25 = 5.0% => err=0) and is exposed only in Pass 3 after EM learns beta_Sonnet < 1.
        // Thus Pass 1 glitches = {3} (Count=1) and Pass 3 glitches = {12} (Count=1, same count, different set).
        const string mOpus = "claude-opus-5-6";
        const string mSonnet = "claude-sonnet-5-6";
        const string mFable = "claude-fable-5-3";

        var stepPlan = new (Dictionary<string, double> Spend, double ExternalPts)[]
        {
            (new() { [mOpus] = 10.0 }, 0.0),
            (new() { [mOpus] = 10.0 }, 0.0),
            (new() { [mOpus] = 10.0 }, 0.0),
            (new() { [mFable] = 10.0 }, 0.0),
            (new() { [mOpus] = 12.0, [mFable] = 2.0 }, 0.0),
            (new() { [mOpus] = 14.0, [mSonnet] = 6.0 }, 0.0),
            (new() { [mOpus] = 12.0, [mFable] = 2.0 }, 0.0),
            (new() { [mOpus] = 14.0, [mSonnet] = 6.0 }, 0.0),
            (new() { [mOpus] = 12.0, [mFable] = 2.0 }, 0.0),
            (new() { [mOpus] = 14.0, [mSonnet] = 6.0 }, 0.0),
            (new() { [mOpus] = 14.0, [mSonnet] = 6.0 }, 0.0),
            (new() { [mOpus] = 14.0, [mSonnet] = 6.0 }, 0.0),
            (new() { [mSonnet] = 25.0 }, 3.75),
            (new() { [mOpus] = 10.0 }, 0.0),
            (new() { [mOpus] = 10.0 }, 0.0),
        };

        var trueRate = new Dictionary<string, double>(StringComparer.Ordinal)
        {
            [mOpus] = 0.20,
            [mSonnet] = 0.05,
            [mFable] = 0.60,
        };
        var freshRatePerMillion = new Dictionary<string, double>(StringComparer.Ordinal)
        {
            [mOpus] = 4.0,
            [mSonnet] = 2.0,
            [mFable] = 8.0,
        };

        var readings = new List<UnifiedReading> { new(Base, 0.0, reset, 0.1, "round", "max", "cl-p21") };
        var calls = new List<UnifiedCall>();
        double used = 0.0;
        var t = Base;
        foreach (var (spendMap, extPts) in stepPlan)
        {
            t = t.AddMinutes(15);
            int offsetSec = -40;
            foreach (var (model, usd) in spendMap)
            {
                long freshTok = (long)Math.Round(usd / freshRatePerMillion[model] * 1_000_000.0, MidpointRounding.AwayFromZero);
                calls.Add(new UnifiedCall(t.AddSeconds(offsetSec), "claude", model, "standard", freshTok, 0, 0, 0, 0));
                offsetSec += 15;
                used += usd * trueRate[model];
            }
            used += extPts;
            readings.Add(new(t, Quantize(used, 0.1, "round"), reset, 0.1, "round", "max", "cl-p21"));
        }

        // Verify the exact Pass-1 -> Pass-3 equal-count glitch position shift precondition.
        var priced = calls
            .Select(c => new PricedUnifiedCall(c, UnifiedRateCardRegistry.NormalizeModel("claude", c.ModelId),
                UnifiedRateCardRegistry.Default.Price(c, "max")))
            .ToArray();
        var sigmas = new Dictionary<string, double>(StringComparer.Ordinal)
        {
            [mOpus] = UnifiedRateCardRegistry.ExactOfficialPriorLogSigma,
            [mSonnet] = UnifiedRateCardRegistry.FamilyPriorLogSigma,
            [mFable] = UnifiedRateCardRegistry.FamilyPriorLogSigma,
        };
        var cycles = CycleNormalizer.SegmentCycles(readings);
        var steps = CycleNormalizer.ExtractSteps(cycles[^1], priced);
        var pass1 = BocpdRegimeTracker.DetectActiveRegime(steps, prior: null, betaOverride: null);
        var pass1Active = steps.Where((_, idx) => !pass1.ExternalGlitchIndices.Contains(idx)).ToList();
        var pass2Gls = HierarchicalGlsPoolSolver.Solve(pass1Active, prior: null, sigmas);
        var emBeta = pass2Gls.Betas.ToDictionary(kv => kv.Key, kv => Math.Exp(kv.Value.LogMean), StringComparer.Ordinal);
        var pass3 = BocpdRegimeTracker.DetectActiveRegime(steps, prior: null, emBeta);

        Require(pass1.ActiveStartIndex == 0 && pass3.ActiveStartIndex == 0
                && pass1.ExternalGlitchIndices.Count == 1 && pass3.ExternalGlitchIndices.Count == 1
                && !pass3.ExternalGlitchIndices.SetEquals(pass1.ExternalGlitchIndices)
                && pass1.ExternalGlitchIndices.Contains(3) && pass3.ExternalGlitchIndices.Contains(12),
            $"Precondition failed: expected Pass1 glitches={{3}} and Pass3 glitches={{12}}, got Pass1={{{string.Join(",", pass1.ExternalGlitchIndices)}}}, Pass3={{{string.Join(",", pass3.ExternalGlitchIndices)}}}.");

        // End-to-end engine must refit on the shifted glitch set:
        // stale Pass-2 gives Sonnet ~$845 / Fable ~$179, whereas refitted Pass-3 gives Sonnet ~$1,819 / Fable ~$167.
        var res = engine.EvaluatePool(
            new("claude", "cl-p21", "max", "weekly_all", "Weekly", 10080, readings, calls, [mOpus, mSonnet, mFable]), t);
        var opus = res.FindModel(mOpus)!;
        var sonnet = res.FindModel(mSonnet)!;
        var fable = res.FindModel(mFable)!;

        Require(!res.Regime.ChangePointDetected && res.Regime.ExternalGlitchSteps == 1,
            $"Expected stationary regime with 1 external glitch, got cp={res.Regime.ChangePointDetected}, glitches={res.Regime.ExternalGlitchSteps}.");
        Require(sonnet.RoundUsd.Value is >= 1500m and <= 2100m,
            $"Pass-3 must refit when glitch shifts from step 3 to step 12 (Sonnet ~$1,819, stale Pass-2 ~$845), got ${sonnet.RoundUsd.Value}.");
        Require(fable.RoundUsd.Value is >= 160m and <= 173m,
            $"Restoring step 3 must sharpen Fable toward ~$167 (stale Pass-2 ~$179), got ${fable.RoundUsd.Value}.");
        Require(opus.RoundUsd.Value is >= 490m and <= 512m,
            $"Opus must stay calibrated near $500, got ${opus.RoundUsd.Value}.");
        return Task.CompletedTask;
    }

    // -------------------------------------------------------------------------
    // Fix2 P2-2: Google dual-window cold restart without paired samples must
    // prefer same-Owner weekly cache (3.0e9) over default 4x * 5h cache (2.0e9),
    // falling back to default 4x only when weekly cache is also missing.
    // -------------------------------------------------------------------------
    public static async Task Fix2GoogleHeroDualWindowColdRestartPreservesWeeklyCacheAsync()
    {
        var tempRoot = Directory.CreateTempSubdirectory("tokenscope-ag-dual-restart-");
        try
        {
            var obsDir1 = Path.Combine(tempRoot.FullName, "obs1");
            var obsDir2 = Path.Combine(tempRoot.FullName, "obs2");
            var cacheDir1 = Path.Combine(tempRoot.FullName, "cache1");
            var cacheDir2 = Path.Combine(tempRoot.FullName, "cache2");
            Directory.CreateDirectory(obsDir1);
            Directory.CreateDirectory(obsDir2);
            Directory.CreateDirectory(cacheDir1);
            Directory.CreateDirectory(cacheDir2);

            var slot = AntigravityObservationStore.SourceSlot(Path.Combine(tempRoot.FullName, "t3-root"));
            var pool5h = new AgPoolIdentity("Gemini Models · 5-hour", "Gemini Models", 18000);
            var poolWk = new AgPoolIdentity("Gemini Models · Weekly", "Gemini Models", 604800);
            var reset5h1 = Base.AddHours(2);
            var resetWk1 = Base.AddDays(5);
            var tStart = Base.AddHours(-2);
            var tEnd = Base.AddMinutes(-2);

            // Boot 1: 6:1 true ratio: 1.5e8 Gemini tokens move 5h 0%->30% (Round = 5.0e8)
            // and weekly 0%->5% (Round = 3.0e9), mix = 5% fresh / 94% cached / 1% out ($0.441/M).
            var tracker1 = new SnapshotRevisionTracker("dual-boot-1");
            var store1 = new AntigravityObservationStore(obsDir1, tracker1);
            store1.Apply(new AgCachePoll([new AgCacheSource(slot, null, [
                new AgCacheInstance("antigravity", tStart,
                    [new AgCacheWindow(pool5h, 0.0, reset5h1), new AgCacheWindow(poolWk, 0.0, resetWk1)], [])])], []), default);
            store1.Apply(new AgCachePoll([new AgCacheSource(slot, null, [
                new AgCacheInstance("antigravity", tEnd,
                    [new AgCacheWindow(pool5h, 30.0, reset5h1), new AgCacheWindow(poolWk, 5.0, resetWk1)], [])])], []), default);

            string boot1Key, boot1Owner;
            using (var snap1 = store1.OpenSnapshot(tracker1))
            {
                var v1 = snap1.Project(Base, Base.AddDays(-30), Base, null, default, out _);
                boot1Key = v1.Instances.Single().InstanceKey;
                boot1Owner = v1.Instances.Single().Owner ?? "";
            }
            Require(boot1Owner.Length > 0, "AntigravityObservationStore must populate stable Owner.");

            var turns1 = new OverviewT3([
                new("google", "antigravity", "s-dual", "u1", "u1", Base.AddHours(-1), GeminiNeon, 150_000_000m, true,
                    FreshInput: 7_500_000m, CachedInput: 141_000_000m, OutputTokens: 1_500_000m)
            ], Complete: true);

            var hero1 = await OverviewHeroEstimates.BuildAsync(Base, null, null, null, null, cacheDir1, null, null, null,
                store1, tracker1, turns1, default);
            var h5_1 = hero1.Google.Windows.Single(w => w.WindowKind == "5h");
            var wk_1 = hero1.Google.Windows.Single(w => w.WindowKind == "weekly");
            Require(h5_1.RoundTokens == 500_000_000L && wk_1.RoundTokens == 3_000_000_000L,
                $"Boot 1 must calibrate 5h=5.0e8 and weekly=3.0e9, got 5h={h5_1.RoundTokens}, weekly={wk_1.RoundTokens}.");
            Require(h5_1.ApiRefRoundUsd == 220.50m && wk_1.ApiRefRoundUsd == 1323.00m,
                $"Boot 1 USD mismatch: 5h=${h5_1.ApiRefRoundUsd}, weekly=${wk_1.ApiRefRoundUsd}.");

            // Boot 2: Cold restart with new BootId (different InstanceKey, same Owner), both windows freshly reset
            // (0% used, zero turns, zero paired deltas). Weekly cache (3.0e9) MUST survive intact (NOT 5e8 * 4 = 2.0e9).
            File.Copy(Path.Combine(cacheDir1, "hero-calibration-cache.json"),
                Path.Combine(cacheDir2, "hero-calibration-cache.json"));

            var tracker2 = new SnapshotRevisionTracker("dual-boot-2");
            var store2 = new AntigravityObservationStore(obsDir2, tracker2);
            var afterRestart = resetWk1.AddMinutes(5);
            var reset5h2 = afterRestart.AddHours(5);
            var resetWk2 = resetWk1.AddDays(7);
            store2.Apply(new AgCachePoll([new AgCacheSource(slot, null, [
                new AgCacheInstance("antigravity", afterRestart.AddMinutes(-1),
                    [new AgCacheWindow(pool5h, 0.0, reset5h2), new AgCacheWindow(poolWk, 0.0, resetWk2)], [])])], []), default);

            string boot2Key, boot2Owner;
            using (var snap2 = store2.OpenSnapshot(tracker2))
            {
                var v2 = snap2.Project(afterRestart, afterRestart.AddDays(-30), afterRestart, null, default, out _);
                boot2Key = v2.Instances.Single().InstanceKey;
                boot2Owner = v2.Instances.Single().Owner ?? "";
            }
            Require(boot1Key != boot2Key && boot1Owner == boot2Owner,
                "Dual-window restart fixture must change InstanceKey while preserving Owner.");

            var hero2 = await OverviewHeroEstimates.BuildAsync(afterRestart, null, null, null, null, cacheDir2, null, null, null,
                store2, tracker2, OverviewT3.Missing, default);
            var h5_2 = hero2.Google.Windows.Single(w => w.WindowKind == "5h");
            var wk_2 = hero2.Google.Windows.Single(w => w.WindowKind == "weekly");
            Require(h5_2.RoundTokens == 500_000_000L && h5_2.ApiRefRoundUsd == 220.50m,
                $"Dual-window cold restart altered 5h cache: got {h5_2.RoundTokens} / ${h5_2.ApiRefRoundUsd}.");
            Require(wk_2.RoundTokens == 3_000_000_000L && wk_2.LeftTokens == 3_000_000_000L && wk_2.ApiRefRoundUsd == 1323.00m,
                $"Dual-window cold restart must keep Owner weekly cache 3.0e9 (not default 4x = 2.0e9), got {wk_2.RoundTokens} / left={wk_2.LeftTokens} / ${wk_2.ApiRefRoundUsd}.");

            // Direct unit checks of all 3 fallback tiers in CalibrateAntigravityWindows:
            // (a) No direct weekly, no observed paired ratio, weekly cache missing -> falls back to default 4x * 5h cache.
            var (fb5, fbW) = OverviewHeroEstimates.CalibrateAntigravityWindows(
                [], 80.0, [], 90.0, [], afterRestart,
                cachedFiveHourRound: 500_000_000L, cachedWeeklyRound: null,
                cachedFiveHourRoundUsd: 220.50m, cachedWeeklyRoundUsd: null);
            Require(fb5.RoundTokens == 500_000_000L && fbW.RoundTokens == 2_000_000_000L,
                $"When weekly cache is also missing, default 4x fallback must apply (2.0e9), got 5h={fb5.RoundTokens}, weekly={fbW.RoundTokens}.");

            // (b) No direct weekly, real observed 5:1 paired ratio (d5=10%, dw=2% with no turns in cycle 1) +
            // direct 5h calibration in cycle 2 (5.0e8) -> observed 5:1 ratio (2.5e9) takes precedence over stale cache (3.0e9).
            var pair5 = new AgCalibrationSample[]
            {
                new(Base.AddHours(0), 0.0, Base.AddHours(5)),
                new(Base.AddHours(2), 10.0, Base.AddHours(5)),
                new(Base.AddHours(6), 0.0, Base.AddHours(11)),
                new(Base.AddHours(8), 20.0, Base.AddHours(11)),
            };
            var pairW = new AgCalibrationSample[]
            {
                new(Base.AddHours(0), 0.0, Base.AddDays(7)),
                new(Base.AddHours(2), 2.0, Base.AddDays(7)),
            };
            var pairTurns = new AgTurnSample[]
            {
                new(Base.AddHours(7), GeminiNeon, 100_000_000m)
            };
            var (obs5, obsW) = OverviewHeroEstimates.CalibrateAntigravityWindows(
                pair5, 80.0, pairW, 98.0, pairTurns, Base.AddHours(9),
                cachedFiveHourRound: 400_000_000L, cachedWeeklyRound: 3_000_000_000L);
            Require(obs5.RoundTokens == 500_000_000L && obsW.RoundTokens == 2_500_000_000L,
                $"Measured 5:1 paired ratio must produce 2.5e9 over stale 3.0e9 cache, got 5h={obs5.RoundTokens}, weekly={obsW.RoundTokens}.");

            // Fix3 P2-2: Weekly cache (3.0e9 / $1,323) below 1.5x * 5h cache (2.5e9 -> 3.75e9 floor)
            // on a dual-window cold restart with zero calls and no paired ratio must NOT be overwritten
            // by default 4x (10.0e9 / $1,323) or written back into the persisted cache.
            var obsDir3 = Path.Combine(tempRoot.FullName, "obs3");
            var obsDir4 = Path.Combine(tempRoot.FullName, "obs4");
            var cacheDir3 = Path.Combine(tempRoot.FullName, "cache3");
            var cacheDir4 = Path.Combine(tempRoot.FullName, "cache4");
            var cacheDir5 = Path.Combine(tempRoot.FullName, "cache5");
            Directory.CreateDirectory(obsDir3);
            Directory.CreateDirectory(obsDir4);
            Directory.CreateDirectory(cacheDir3);
            Directory.CreateDirectory(cacheDir4);
            Directory.CreateDirectory(cacheDir5);

            // Boot 3: Start from Boot 1 cache (weekly=3.0e9/$1,323), update ONLY 5h window to 2.5e9/$1,102.50.
            File.Copy(Path.Combine(cacheDir1, "hero-calibration-cache.json"),
                Path.Combine(cacheDir3, "hero-calibration-cache.json"));
            var tracker3 = new SnapshotRevisionTracker("dual-boot-3");
            var store3 = new AntigravityObservationStore(obsDir3, tracker3);
            var t3At = resetWk1.AddDays(1);
            var reset5h3 = t3At.AddHours(3);
            store3.Apply(new AgCachePoll([new AgCacheSource(slot, null, [
                new AgCacheInstance("antigravity", t3At.AddHours(-2),
                    [new AgCacheWindow(pool5h, 0.0, reset5h3)], [])])], []), default);
            store3.Apply(new AgCachePoll([new AgCacheSource(slot, null, [
                new AgCacheInstance("antigravity", t3At.AddMinutes(-2),
                    [new AgCacheWindow(pool5h, 20.0, reset5h3)], [])])], []), default);
            var turns3 = new OverviewT3([
                new("google", "antigravity", "s-dual-3", "u3", "u3", t3At.AddHours(-1), GeminiNeon, 500_000_000m, true,
                    FreshInput: 25_000_000m, CachedInput: 470_000_000m, OutputTokens: 5_000_000m)
            ], Complete: true);
            var hero3 = await OverviewHeroEstimates.BuildAsync(t3At, null, null, null, null, cacheDir3, null, null, null,
                store3, tracker3, turns3, default);
            var h5_3 = hero3.Google.Windows.Single(w => w.WindowKind == "5h");
            Require(h5_3.RoundTokens == 2_500_000_000L && h5_3.ApiRefRoundUsd == 1102.50m,
                $"Boot 3 must update 5h cache to 2.5e9 / $1,102.50 while keeping weekly cache untouched, got {h5_3.RoundTokens} / ${h5_3.ApiRefRoundUsd}.");

            // Boot 4: Dual-window cold restart (new BootId, same Owner, zero calls, zero paired deltas,
            // 5h 10% used => 90% rem, weekly 20% used => 80% rem). Weekly cache (3.0e9 < 1.5 * 2.5e9) must survive intact.
            File.Copy(Path.Combine(cacheDir3, "hero-calibration-cache.json"),
                Path.Combine(cacheDir4, "hero-calibration-cache.json"));
            var tracker4 = new SnapshotRevisionTracker("dual-boot-4");
            var store4 = new AntigravityObservationStore(obsDir4, tracker4);
            var t4At = resetWk1.AddDays(7).AddMinutes(5);
            var reset5h4 = t4At.AddHours(5);
            var resetWk4 = resetWk1.AddDays(14);
            store4.Apply(new AgCachePoll([new AgCacheSource(slot, null, [
                new AgCacheInstance("antigravity", t4At.AddMinutes(-1),
                    [new AgCacheWindow(pool5h, 10.0, reset5h4), new AgCacheWindow(poolWk, 20.0, resetWk4)], [])])], []), default);

            var hero4 = await OverviewHeroEstimates.BuildAsync(t4At, null, null, null, null, cacheDir4, null, null, null,
                store4, tracker4, OverviewT3.Missing, default);
            var h5_4 = hero4.Google.Windows.Single(w => w.WindowKind == "5h");
            var wk_4 = hero4.Google.Windows.Single(w => w.WindowKind == "weekly");
            Require(h5_4.RoundTokens == 2_500_000_000L && h5_4.LeftTokens == 2_250_000_000L
                    && h5_4.ApiRefRoundUsd == 1102.50m && h5_4.ApiRefLeftUsd == 992.25m,
                $"Boot 4 5h window mismatch: round={h5_4.RoundTokens}, left={h5_4.LeftTokens}, roundUsd=${h5_4.ApiRefRoundUsd}, leftUsd=${h5_4.ApiRefLeftUsd}.");
            Require(wk_4.RoundTokens == 3_000_000_000L && wk_4.LeftTokens == 2_400_000_000L
                    && wk_4.ApiRefRoundUsd == 1323.00m && wk_4.ApiRefLeftUsd == 1058.40m,
                $"Boot 4 weekly cache (<1.5x of 5h cache) must keep 3.0e9 / left 2.4e9 / $1,323 / left $1,058.40 (not default 4x = 10.0e9), got round={wk_4.RoundTokens}, left={wk_4.LeftTokens}, roundUsd=${wk_4.ApiRefRoundUsd}, leftUsd=${wk_4.ApiRefLeftUsd}.");

            // Confirm persisted cache from Boot 4 still holds 3.0e9 (never written back as 10.0e9).
            File.Copy(Path.Combine(cacheDir4, "hero-calibration-cache.json"),
                Path.Combine(cacheDir5, "hero-calibration-cache.json"));
            var hero5 = await OverviewHeroEstimates.BuildAsync(t4At, null, null, null, null, cacheDir5, null, null, null,
                store4, tracker4, OverviewT3.Missing, default);
            var wk_5 = hero5.Google.Windows.Single(w => w.WindowKind == "weekly");
            Require(wk_5.RoundTokens == 3_000_000_000L && wk_5.LeftTokens == 2_400_000_000L
                    && wk_5.ApiRefRoundUsd == 1323.00m && wk_5.ApiRefLeftUsd == 1058.40m,
                $"Persisted cache after Boot 4 must remain 3.0e9 / $1,323, got round={wk_5.RoundTokens}, left={wk_5.LeftTokens}, roundUsd=${wk_5.ApiRefRoundUsd}, leftUsd=${wk_5.ApiRefLeftUsd}.");

            // (c) Direct CalibrateAntigravityWindows check for weekly cache (3.0e9) < 1.5x * 5h cache (2.5e9).
            var (subFloor5, subFloorW) = OverviewHeroEstimates.CalibrateAntigravityWindows(
                [], 90.0, [], 80.0, [], t4At,
                cachedFiveHourRound: 2_500_000_000L, cachedWeeklyRound: 3_000_000_000L,
                cachedFiveHourRoundUsd: 1102.50m, cachedWeeklyRoundUsd: 1323.00m);
            Require(subFloor5.RoundTokens == 2_500_000_000L && subFloor5.LeftTokens == 2_250_000_000L
                    && subFloor5.ApiRefRoundUsd == 1102.50m && subFloor5.ApiRefLeftUsd == 992.25m
                    && subFloorW.RoundTokens == 3_000_000_000L && subFloorW.LeftTokens == 2_400_000_000L
                    && subFloorW.ApiRefRoundUsd == 1323.00m && subFloorW.ApiRefLeftUsd == 1058.40m,
                $"Direct CalibrateAntigravityWindows must skip 1.5x->4x override when weekly cache hits: 5h={subFloor5}, weekly={subFloorW}.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            tempRoot.Delete(recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // Fix2 P2-3: When Gauss-Newton exits at maxIter, Laplace covariance H^{-1}
    // must be evaluated at the exact final parameter phi (never previous iter).
    // -------------------------------------------------------------------------
    public static Task Fix2GlsCurvatureMatchesFinalParameterAtMaxIterAsync()
    {
        // Construct 11 non-adjacent steps (distinct RunId so dipole Pass-2 is inactive) whose
        // rawThetaInit (~10.0, log ~ +2.303) sits > 7.0 log-units above the clean optimum (~0.001, log ~ -6.9),
        // guaranteeing Gauss-Newton takes full 0.7-capped steps on all 10 iterations and exits at maxIter=10.
        const string mA = "model-a";
        const string mB = "model-b";
        const double stepSize = 2.0;
        const double huberK = 2.8;

        var steps = new List<NormalizedStep>(11)
        {
            new()
            {
                RunId = 0, FromAt = Base, ToAt = Base.AddMinutes(5),
                FromUsed = 0.0, ToUsed = 50_000.0, DeltaPoints = 50_000.0, RawDeltaPoints = 50_000.0,
                StepPrev = stepSize, StepCurr = stepSize, FromExactZero = false, HalfStepAdjusted = false,
                ModelUsd = new(StringComparer.Ordinal) { [mA] = 0.01 }, TotalUsd = 0.01
            }
        };
        for (int i = 1; i <= 10; i++)
        {
            string model = i <= 5 ? mA : mB;
            steps.Add(new NormalizedStep
            {
                RunId = i, FromAt = Base.AddMinutes(i * 10), ToAt = Base.AddMinutes(i * 10 + 5),
                FromUsed = 10.0, ToUsed = 10.5, DeltaPoints = 0.5, RawDeltaPoints = 0.5,
                StepPrev = stepSize, StepCurr = stepSize, FromExactZero = false, HalfStepAdjusted = false,
                ModelUsd = new(StringComparer.Ordinal) { [model] = 500.0 }, TotalUsd = 500.0
            });
        }

        var priorSigma = new Dictionary<string, double>(StringComparer.Ordinal)
        {
            [mA] = 0.30,
            [mB] = 0.30
        };

        var result = HierarchicalGlsPoolSolver.Solve(steps, prior: null, priorSigma);

        double finalLogTheta = Math.Log(result.Theta);
        double finalBetaA = result.Betas[mA].LogMean;
        double finalBetaB = result.Betas[mB].LogMean;

        // Verify the solver actually exited at the maxIter=10 cap (~2.3027 - 10*0.7 = -4.6973),
        // far from the unconstrained clean optimum (~ -6.9078).
        double rawThetaInit = steps.Sum(s => s.DeltaPoints) / steps.Sum(s => s.TotalUsd);
        double initLogTheta = Math.Log(Math.Clamp(rawThetaInit, 1e-5, 100.0));
        Require(Math.Abs((initLogTheta - finalLogTheta) - 7.0) < 0.05,
            $"Fixture must hit maxIter=10 (7.0 log-unit move), got init={initLogTheta:F4}, final={finalLogTheta:F4}.");

        // Independently recompute weighted Gauss-Newton information matrix H at exact final phi = [finalLogTheta, finalBetaA, finalBetaB]
        // (steps are non-adjacent, so R is diagonal).
        const int pDim = 3;
        var H = new double[pDim, pDim];
        double[] phi = [finalLogTheta, finalBetaA, finalBetaB];
        double[] priorPrec = [1e-4, 1.0 / (0.30 * 0.30), 1.0 / (0.30 * 0.30)];
        double theta = Math.Exp(phi[0]);
        double expA = Math.Exp(phi[1]);
        double expB = Math.Exp(phi[2]);

        foreach (var s in steps)
        {
            double xA = s.ModelUsd.GetValueOrDefault(mA, 0.0);
            double xB = s.ModelUsd.GetValueOrDefault(mB, 0.0);
            double cA = theta * expA * xA;
            double cB = theta * expB * xB;
            double pred = cA + cB;
            double res = s.DeltaPoints - pred;

            double startVar = (s.StepPrev * s.StepPrev) / 12.0;
            double endVar = (s.StepCurr * s.StepCurr) / 12.0;
            double relVar = (0.03 * s.DeltaPoints) * (0.03 * s.DeltaPoints);
            double lDiag = Math.Sqrt(Math.Max(1e-4, startVar + endVar + relVar));

            double wRes = res / lDiag;
            double absR = Math.Abs(wRes);
            double hw = absR <= huberK ? 1.0 : huberK / absR;
            double[] wJ = [pred / lDiag, cA / lDiag, cB / lDiag];
            for (int a = 0; a < pDim; a++)
            {
                for (int b = 0; b < pDim; b++)
                    H[a, b] += hw * wJ[a] * wJ[b];
            }
        }
        for (int a = 0; a < pDim; a++)
            H[a, a] += priorPrec[a];

        // Invert 3x3 SPD matrix H using Gauss-Jordan elimination.
        var aug = new double[pDim, 2 * pDim];
        for (int r = 0; r < pDim; r++)
        {
            for (int c = 0; c < pDim; c++) aug[r, c] = H[r, c];
            aug[r, pDim + r] = 1.0;
        }
        for (int col = 0; col < pDim; col++)
        {
            double piv = aug[col, col];
            for (int c = 0; c < 2 * pDim; c++) aug[col, c] /= piv;
            for (int r = 0; r < pDim; r++)
            {
                if (r == col) continue;
                double factor = aug[r, col];
                for (int c = 0; c < 2 * pDim; c++) aug[r, c] -= factor * aug[col, c];
            }
        }

        double expLogThetaVar = aug[0, pDim + 0];
        double expBetaAVar = aug[1, pDim + 1];
        double expBetaBVar = aug[2, pDim + 2];
        double expCombA = aug[0, pDim + 0] + aug[1, pDim + 1] + 2.0 * aug[0, pDim + 1];
        double expCombB = aug[0, pDim + 0] + aug[2, pDim + 2] + 2.0 * aug[0, pDim + 2];

        // Before fix: LogThetaVar drifted by ~5.6% (0.0480 vs 0.0507) and CombinedLogRateVar by ~85% (0.0058 vs 0.0108).
        Require(Math.Abs(result.LogThetaVar - expLogThetaVar) <= 1e-9,
            $"LogThetaVar must match curvature at final phi: expected {expLogThetaVar:F9}, got {result.LogThetaVar:F9}.");
        Require(Math.Abs(result.Betas[mA].LogVar - expBetaAVar) <= 1e-9
                && Math.Abs(result.Betas[mB].LogVar - expBetaBVar) <= 1e-9,
            $"Model beta LogVar must match curvature at final phi: expected ({expBetaAVar:F9}, {expBetaBVar:F9}), got ({result.Betas[mA].LogVar:F9}, {result.Betas[mB].LogVar:F9}).");
        Require(Math.Abs(result.Betas[mA].CombinedLogRateVar - expCombA) <= 1e-9
                && Math.Abs(result.Betas[mB].CombinedLogRateVar - expCombB) <= 1e-9,
            $"CombinedLogRateVar (90% CI basis) must match curvature at final phi: expected ({expCombA:F9}, {expCombB:F9}), got ({result.Betas[mA].CombinedLogRateVar:F9}, {result.Betas[mB].CombinedLogRateVar:F9}).");
        return Task.CompletedTask;
    }

    // -------------------------------------------------------------------------
    // R49 Real-Data Audit Regression 1 (F1):
    // Learned cross-model quota multiplier survives unobserved cycles, separates
    // real 2.5x divergence via Pseudo-Huber prior, re-centers PoolRoundUsd gauge,
    // and scales proportionally under a genuine global capacity halving.
    // -------------------------------------------------------------------------
    public static Task R49CrossCycleMultiplierSurvivalAndGaugeRecenteringAsync()
    {
        var engine = new UnifiedForecastEngine();
        var rng = new Random(4901);
        var readings = new List<UnifiedReading>();
        var calls = new List<UnifiedCall>();
        var t0 = new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);

        // Cycle 1: 100% gpt-6.2-sol at $900/round
        var r1 = t0.AddDays(7);
        double u1 = 0.0;
        readings.Add(new(t0, 0.0, r1, 1.0, "round", "pro", "acct-f1"));
        for (int s = 1; s <= 25; s++)
        {
            var ts = t0.AddHours(s * 2);
            calls.Add(MakeCall(rng, ts.AddMinutes(-5), "openai", "gpt-6.2-sol", 18.0, 0.90));
            u1 += 18.0 / 900.0 * 100.0;
            readings.Add(new(ts, Quantize(u1, 1.0, "round"), r1, 1.0, "round", "pro", "acct-f1"));
        }

        // Cycle 2: Mixed gpt-6.3-astra ($2250/round) + gpt-6.2-sol ($900/round, 2.5x burn rate)
        var t2 = t0.AddDays(7).AddHours(1);
        var r2 = t2.AddDays(7);
        double u2 = 0.0;
        readings.Add(new(t2, 0.0, r2, 1.0, "round", "pro", "acct-f1"));
        for (int s = 1; s <= 32; s++)
        {
            var ts = t2.AddHours(s * 2);
            if (s % 4 == 0)
            {
                calls.Add(MakeCall(rng, ts.AddMinutes(-5), "openai", "gpt-6.2-sol", 18.0, 0.90));
                u2 += 18.0 / 900.0 * 100.0;
            }
            else
            {
                calls.Add(MakeCall(rng, ts.AddMinutes(-5), "openai", "gpt-6.3-astra", 45.0, 0.95));
                u2 += 45.0 / 2250.0 * 100.0;
            }
            readings.Add(new(ts, Quantize(u2, 1.0, "round"), r2, 1.0, "round", "pro", "acct-f1"));
        }

        // Cycle 3: 100% gpt-6.3-astra (0 calls of gpt-6.2-sol in this cycle!)
        var t3 = t2.AddDays(7).AddHours(1);
        var r3 = t3.AddDays(7);
        double u3 = 0.0;
        readings.Add(new(t3, 0.0, r3, 1.0, "round", "pro", "acct-f1"));
        DateTimeOffset asOf3 = t3;
        for (int s = 1; s <= 20; s++)
        {
            asOf3 = t3.AddHours(s * 2);
            calls.Add(MakeCall(rng, asOf3.AddMinutes(-5), "openai", "gpt-6.3-astra", 45.0, 0.95));
            u3 += 45.0 / 2250.0 * 100.0;
            readings.Add(new(asOf3, Quantize(u3, 1.0, "round"), r3, 1.0, "round", "pro", "acct-f1"));
        }

        var pool = new UnifiedPoolInput("openai", "acct-f1", "pro", "codex:7d", "Weekly", 10080,
            readings, calls, ["gpt-6.3-astra", "gpt-6.2-sol"]);
        var res3 = engine.EvaluatePool(pool, asOf3);
        var astra3 = res3.FindModel("gpt-6.3-astra")!;
        var sol3 = res3.FindModel("gpt-6.2-sol")!;

        Require(res3.PoolRoundUsd is { Value: >= 1650m and <= 2700m },
            $"Cycle 3 PoolRoundUsd must be gauge-centered near Cycle 2/3 Astra scale (not stuck at $900), got {res3.PoolRoundUsd}.");
        Require(astra3.ConfidenceTier == ForecastConfidenceTier.T1_Calibrated
                && astra3.RoundUsd.Value is >= 2000m and <= 2500m,
            $"Cycle 3 Astra must be T1 calibrated near $2250, got {astra3.ConfidenceTier} {astra3.RoundUsd}.");
        Require(sol3.ConfidenceTier == ForecastConfidenceTier.T2_PoolExtrapolated
                && sol3.MultiplierBeta >= 1.7
                && sol3.RoundUsd.Value is >= 700m and <= 1350m
                && sol3.RoundUsd.Low90 <= 900m && sol3.RoundUsd.High90 >= 900m
                && sol3.BasisNote.Contains("历史实测倍率", StringComparison.Ordinal),
            $"Cycle 3 unobserved Sol must preserve learned ~2.5x multiplier (not snap to beta=1/$2250), got beta={sol3.MultiplierBeta:F2} {sol3.RoundUsd} note='{sol3.BasisNote}'.");

        // Cycle 4: Global capacity halving on known model Astra ($2250 -> $1125); Sol's relative beta must scale proportionally!
        var t4 = t3.AddDays(7).AddHours(1);
        var r4 = t4.AddDays(7);
        double u4 = 0.0;
        readings.Add(new(t4, 0.0, r4, 1.0, "round", "pro", "acct-f1"));
        DateTimeOffset asOf4 = t4;
        for (int s = 1; s <= 15; s++)
        {
            asOf4 = t4.AddHours(s * 2);
            calls.Add(MakeCall(rng, asOf4.AddMinutes(-5), "openai", "gpt-6.3-astra", 33.75, 0.95));
            u4 += 33.75 / 1125.0 * 100.0;
            readings.Add(new(asOf4, Quantize(u4, 1.0, "round"), r4, 1.0, "round", "pro", "acct-f1"));
        }
        var res4 = engine.EvaluatePool(pool, asOf4);
        var astra4 = res4.FindModel("gpt-6.3-astra")!;
        var sol4 = res4.FindModel("gpt-6.2-sol")!;
        Require(astra4.RoundUsd.Value is >= 950m and <= 1300m
                && sol4.RoundUsd.Value < sol3.RoundUsd.Value * 0.65m,
            $"Global capacity halving must scale both Astra ($1125) and unobserved Sol (~$450) proportionally, got Astra={astra4.RoundUsd.Value}, Sol={sol4.RoundUsd.Value} (was {sol3.RoundUsd.Value}).");
        return Task.CompletedTask;
    }

    // -------------------------------------------------------------------------
    // R49 Real-Data Audit Regression 2 (F2):
    // Continuous high-precision meter (Step=0.0001) with real async polling-lag
    // dipoles never triggers false 1-step BOCPD spikes, while still catching a
    // genuine 2x mid-cycle quota cut and leaving clean Step=0.1 meters unchanged.
    // -------------------------------------------------------------------------
    public static Task R49ContinuousMeterAsyncBoundaryDipolesAsync()
    {
        var engine = new UnifiedForecastEngine();
        var rng = new Random(4902);
        var t0 = new DateTimeOffset(2026, 12, 16, 22, 0, 0, TimeSpan.Zero);
        var reset = t0.AddHours(5);
        var readings = new List<UnifiedReading> { new(t0, 0.0, reset, 0.0001, "round", "antigravity", "acct-g") };
        var calls = new List<UnifiedCall>();

        // 18 steady steps at $600/round with +/-0.55% MA(1) boundary-timing lags,
        // followed by a delayed-debit step (0.26% for $4.93, expected 0.82%) and catch-up.
        double[] boundaryLags = [0.0, -0.45, +0.40, -0.50, +0.45, -0.35, +0.55, -0.40, +0.30, -0.50,
            +0.45, -0.60, +0.55, -0.45, +0.50, -0.55, +0.45, -0.30, -0.56, 0.0];
        double cumTrue = 0.0;
        DateTimeOffset tDelayed = t0;
        for (int i = 0; i < boundaryLags.Length; i++)
        {
            var ts = t0.AddMinutes((i + 1) * 10);
            double usd = i == 18 ? 4.93 : 10.0;
            calls.Add(MakeCall(rng, ts.AddMinutes(-2), "google", "gemini-4-neon", usd, 0.90));
            cumTrue += usd / 600.0 * 100.0;
            double reported = Math.Round(cumTrue + boundaryLags[i], 4);
            readings.Add(new(ts, reported, reset, 0.0001, "round", "antigravity", "acct-g"));
            if (i == 18) tDelayed = ts;
        }

        var pool = new UnifiedPoolInput("google", "acct-g", "antigravity", "gemini-5h", "5h", 300,
            readings, calls, ["gemini-4-neon"]);

        // At the delayed-debit step (previously exploded to $1915, stp=1, in90=False!),
        // BOCPD keeps the active run intact (no false changepoint) and covers $600 inside 90% CI!
        var atDelayed = engine.EvaluatePool(pool, tDelayed);
        Require(atDelayed.PoolRoundUsd is { Value: >= 450m and <= 880m, Low90: <= 600m, High90: >= 600m }
                && atDelayed.Regime.ActiveSteps >= 15
                && !atDelayed.Regime.ChangePointDetected,
            $"Async billing-lag dipole on Step=0.0001 must not trigger false 1-step spike near $1915, got {atDelayed.PoolRoundUsd}, steps={atDelayed.Regime.ActiveSteps}, cp={atDelayed.Regime.ChangePointDetected}.");

        // After the immediate catch-up step (step 19), forecast locks squarely onto ~$600!
        var tCatchup = t0.AddMinutes(boundaryLags.Length * 10);
        var atCatchup = engine.EvaluatePool(pool, tCatchup);
        Require(atCatchup.PoolRoundUsd is { Value: >= 520m and <= 680m } && !atCatchup.Regime.ChangePointDetected,
            $"After delayed-debit catch-up step, forecast must lock onto $600, got {atCatchup.PoolRoundUsd}, cp={atCatchup.Regime.ChangePointDetected}.");

        // Now append a genuine 2x mid-cycle quota cut ($600 -> $300, same-sign positive residuals!)
        var tLast = t0.AddMinutes(boundaryLags.Length * 10);
        for (int k = 1; k <= 8; k++)
        {
            tLast = tLast.AddMinutes(10);
            calls.Add(MakeCall(rng, tLast.AddMinutes(-2), "google", "gemini-4-neon", 12.0, 0.90));
            cumTrue += 12.0 / 300.0 * 100.0; // 4.0% instead of 2.0%!
            readings.Add(new(tLast, Math.Round(cumTrue, 4), reset, 0.0001, "round", "antigravity", "acct-g"));
        }
        var afterCut = engine.EvaluatePool(pool, tLast);
        Require(afterCut.Regime.ChangePointDetected
                && afterCut.PoolRoundUsd is { Value: >= 240m and <= 380m },
            $"Real 2x quota cut on Step=0.0001 must still be detected cleanly, got cp={afterCut.Regime.ChangePointDetected}, roundUsd={afterCut.PoolRoundUsd}.");
        return Task.CompletedTask;
    }

    // -------------------------------------------------------------------------
    // R49 Real-Data Audit Regression 3 (F3):
    // ClaudeQuotaAdapter.CurrentPlanStart resolves superseded half-written config
    // profile reads causally (matching ClaudeLogins.SetPlans), preventing a single
    // transient account-switch dual-plan timestamp from wiping Fable/Max history.
    // -------------------------------------------------------------------------
    public static Task R49ClaudeSupersededPlanGlitchPreservesFableHistoryAsync()
    {
        var t0 = new DateTimeOffset(2026, 12, 16, 0, 0, 0, TimeSpan.Zero);
        var glitchAt = new DateTimeOffset(2026, 12, 26, 16, 27, 5, TimeSpan.Zero);
        var wrongIngest = glitchAt.AddSeconds(1);
        var fixedIngest = glitchAt.AddSeconds(2);
        var asOfAfter = new DateTimeOffset(2026, 12, 27, 23, 0, 0, TimeSpan.Zero);

        var bridges = new[]
        {
            new TokenScope.Core.ClaudeCode.Forecast.ClaudeIdentityBridge(
                "personal", "channel-p1", "acct-p", "org-p", "personal-id")
        };
        var links = new[]
        {
            new TokenScope.Core.ClaudeCode.Forecast.ClaudeIdentityLink(
                "l1", "channel-p1", "acct-p", "org-p", "open", t0.AddDays(-5), t0.AddDays(-5), "v2")
        };
        var profiles = new[]
        {
            new TokenScope.Core.ClaudeCode.Forecast.ClaudePlanFact(
                "p-init", "channel-p1", "acct-p", "org-p", "claude_max", "default_claude_max_20x",
                t0.AddDays(-2), t0.AddDays(-2), SourceChannel: "home", IngestedAt: t0.AddDays(-2)),
            // Half-written account-switch glitch under the exact same At, superseded 1s later on same channel
            new TokenScope.Core.ClaudeCode.Forecast.ClaudePlanFact(
                "p-glitch", "channel-p1", "acct-p", "org-p", "claude_enterprise", "default_raven_enterprise",
                glitchAt, wrongIngest, SourceChannel: "home", IngestedAt: wrongIngest),
            new TokenScope.Core.ClaudeCode.Forecast.ClaudePlanFact(
                "p-fixed", "channel-p1", "acct-p", "org-p", "claude_max", "default_claude_max_20x",
                glitchAt, fixedIngest, SourceChannel: "home", IngestedAt: fixedIngest),
        };

        var reset1 = t0.AddDays(7);
        var reset2 = t0.AddDays(14);
        var readings = new List<TokenScope.Core.ClaudeCode.Forecast.ClaudeReadingFact>();
        var calls = new List<TokenScope.Core.ClaudeCode.Forecast.ClaudeUsageFact>();
        var decisions = new List<TokenScope.Core.ClaudeCode.Forecast.ClaudeDecisionFact>();

        for (int i = 0; i <= 10; i++)
        {
            var rt = t0.AddHours(i * 6);
            readings.Add(new($"r-{i}", $"o-{i}", "S2", "channel-p1", rt, rt, "weekly_scoped", reset1, i * 5.0)
            {
                AccountKey = "acct-p", OrgKey = "org-p", Plan = "claude_max", Scope = "model:Fable",
                LimitIndex = 2, IsActive = true, Step = 1.0, Rounding = "round", ProofVisibleAt = rt
            });
            if (i > 0)
            {
                var ct = rt.AddMinutes(-10);
                var ck = $"c-{i}";
                calls.Add(new(ck, ct, ct, "claude-fable-5-2", "standard",
                    new(2_000_000, 100_000, 0, 0, 10_000_000), false)
                {
                    Instance = "channel-p1", AccountKey = "acct-p", OrgKey = "org-p"
                });
                decisions.Add(new(ck, i, "acct-p", "owner", "v1", ct, ct));
            }
        }
        // Current-cycle active reading after the glitch
        readings.Add(new("r-cur", "o-cur", "S2", "channel-p1", asOfAfter.AddMinutes(-5), asOfAfter.AddMinutes(-5),
            "weekly_scoped", reset2, 1.0)
        {
            AccountKey = "acct-p", OrgKey = "org-p", Plan = "claude_max", Scope = "model:Fable",
            LimitIndex = 2, IsActive = true, Step = 1.0, Rounding = "round", ProofVisibleAt = asOfAfter.AddMinutes(-5)
        });

        var input = new TokenScope.Core.ClaudeCode.Forecast.ClaudeForecastInput(asOfAfter, asOfAfter)
        {
            Bridges = bridges, Links = links, Profiles = profiles, Readings = readings, Calls = calls, Decisions = decisions
        };
        var pools = TokenScope.Core.Forecast.Adapters.ClaudeQuotaAdapter.FromInput(input, asOfAfter, CancellationToken.None);
        var fablePool = pools.FirstOrDefault(p => p.PoolKey.Contains("Fable", StringComparison.OrdinalIgnoreCase));
        Require(fablePool is not null && fablePool.Calls.Count == 10,
            $"Superseded dual-plan glitch must preserve all 10 prior Fable calls, got pool={(fablePool is null ? "null" : fablePool.Calls.Count.ToString())}.");

        var eval = new UnifiedForecastEngine().EvaluatePool(fablePool!, asOfAfter);
        Require(eval.PoolRoundUsd is { Value: > 100m } && eval.PoolConfidenceTier != ForecastConfidenceTier.T4_OfficialOnly,
            $"Recovered Fable pool must calibrate from prior cycle instead of T4_OfficialOnly, got {eval.PoolConfidenceTier} {eval.PoolRoundUsd}.");

        // Strictly causal check BEFORE replacement ingestion arrives: wrong plan still gates at wrongIngest!
        var poolsBeforeFix = TokenScope.Core.Forecast.Adapters.ClaudeQuotaAdapter.FromInput(
            input with { GeneratedAt = wrongIngest, RecordedThrough = wrongIngest }, wrongIngest, CancellationToken.None);
        var fableBeforeFix = poolsBeforeFix.FirstOrDefault(p => p.PoolKey.Contains("Fable", StringComparison.OrdinalIgnoreCase));
        Require(fableBeforeFix is null || fableBeforeFix.Calls.Count == 0,
            $"Before replacement ingestion arrives, wrong plan row must remain strictly causal (not peek into future), got calls={fableBeforeFix?.Calls.Count}.");
        return Task.CompletedTask;
    }

    // -------------------------------------------------------------------------
    // R49 Real-Data Audit Regression 4 (F4):
    // Fast unit-rate cache & O(1) cycle cursor produce bit-for-bit identical
    // results across intraday Codex 2027-03-01 08:00Z UltraChange and Claude
    // >200k long-prompt pricing thresholds.
    // -------------------------------------------------------------------------
    public static Task R49PricingCacheIntradayAndLongPromptParityAsync()
    {
        var engine = new UnifiedForecastEngine();
        var cards = UnifiedRateCardRegistry.Default;

        // 1. OpenAI intraday boundary: 2027-03-01 07:30Z (3x promo) vs 08:30Z (6x post-promo) on the SAME UTC date!
        var dayStart = new DateTimeOffset(2027, 3, 1, 6, 0, 0, TimeSpan.Zero);
        var reset = dayStart.AddDays(7);
        var preUltra = new UnifiedCall(new(2027, 3, 1, 7, 30, 0, TimeSpan.Zero), "openai", "gpt-6.2-sol", "ultrafast", 1_000_000, 0, 0, 0, 0);
        var postUltra = new UnifiedCall(new(2027, 3, 1, 8, 30, 0, TimeSpan.Zero), "openai", "gpt-6.2-sol", "ultrafast", 1_000_000, 0, 0, 0, 0);
        var qPre = cards.Price(preUltra, "pro");
        var qPost = cards.Price(postUltra, "pro");
        Require(qPost.ApiUsd == qPre.ApiUsd * 2m && qPre.ApiUsd > 0m,
            $"Precondition: 2027-03-01 08:00Z doubles ultrafast API multiplier (3x->6x), got {qPre.ApiUsd} vs {qPost.ApiUsd}.");

        var rOpenAi = new UnifiedReading[]
        {
            new(dayStart, 0.0, reset, 1.0, "round", "pro", "acct-cache"),
            new(new(2027, 3, 1, 7, 45, 0, TimeSpan.Zero), 1.0, reset, 1.0, "round", "pro", "acct-cache"),
            new(new(2027, 3, 1, 8, 45, 0, TimeSpan.Zero), 3.0, reset, 1.0, "round", "pro", "acct-cache"),
        };
        var resOa = engine.EvaluatePool(
            new("openai", "acct-cache", "pro", "codex:7d", "Weekly", 10080, rOpenAi, [preUltra, postUltra], ["gpt-6.2-sol"]),
            new(2027, 3, 1, 9, 0, 0, TimeSpan.Zero));
        var mSol = resOa.FindModel("gpt-6.2-sol")!;
        // Post-promo 6x call ($12/M) must be priced at $12/M, NOT cached at pre-promo 3x ($6/M)!
        Require(mSol.UsdPerMillion >= 11.5m && mSol.UsdPerMillion <= 12.5m,
            $"Intraday 2027-03-01 08:00Z ultrafast switch must not reuse 07:30Z cached 3x rate, got UsdPerMillion={mSol.UsdPerMillion}.");

        // 2. Claude long-prompt (>200k) vs short-prompt (<150k) parity on the SAME UTC date!
        var cDay = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
        var shortCall = new UnifiedCall(cDay.AddMinutes(5), "claude", "claude-sonnet-5-5", "standard", 10_000, 0, 0, 0, 1_000);
        var longCall = new UnifiedCall(cDay.AddMinutes(10), "claude", "claude-sonnet-5-5", "standard", 250_000, 0, 0, 0, 1_000);
        var qShort = cards.Price(shortCall, "max");
        var qLong = cards.Price(longCall, "max");
        var rCl = new UnifiedReading[]
        {
            new(cDay, 0.0, cDay.AddHours(5), 0.1, "round", "max", "acct-cl-lp"),
            new(cDay.AddMinutes(8), 2.0, cDay.AddHours(5), 0.1, "round", "max", "acct-cl-lp"),
            new(cDay.AddMinutes(15), 20.0, cDay.AddHours(5), 0.1, "round", "max", "acct-cl-lp"),
        };
        var resCl = engine.EvaluatePool(
            new("claude", "acct-cl-lp", "max", "five_hour", "5h", 300, rCl, [shortCall, longCall], ["claude-sonnet-5-5"]),
            cDay.AddMinutes(20));
        double expectedPool = (double)(qShort.ApiUsd + qLong.ApiUsd) / 0.20;
        Require(resCl.PoolRoundUsd is { Value: > 0m }
                && Math.Abs((double)resCl.PoolRoundUsd.Value - expectedPool) / expectedPool < 0.20,
            $"Claude >200k long-prompt call must match direct rate-card pricing (~${expectedPool:F2}), got {resCl.PoolRoundUsd}.");
        return Task.CompletedTask;
    }

    // -------------------------------------------------------------------------
    // R49 Review P1-1..P1-4 + P2 Regressions (exact Astra REVIEW-1 counterexamples)
    // -------------------------------------------------------------------------
    public static Task R49ReviewFixCounterexamplesAsync()
    {
        var engine = new UnifiedForecastEngine();
        var cards = UnifiedRateCardRegistry.Default;

        // P1-1 + P2-5: Haiku 5.5 100k threshold (100,000 vs 100,001 vs 120,000 vs cache-crossing) + Tier=null ExactOfficial
        {
            var t0 = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
            var reset = t0.AddHours(5);
            var h100k = new UnifiedCall(t0.AddMinutes(5), "claude", "claude-haiku-5-5", "standard", 100_000, 0, 0, 0, 1_000);
            var h100k1 = new UnifiedCall(t0.AddMinutes(10), "claude", "claude-haiku-5-5", "standard", 100_001, 0, 0, 0, 1_000);
            var h120k = new UnifiedCall(t0.AddMinutes(15), "claude", "claude-haiku-5-5", "standard", 120_000, 0, 0, 0, 1_000);
            var hCacheCross = new UnifiedCall(t0.AddMinutes(20), "claude", "claude-haiku-5-5", "standard", 20_000, 80_001, 0, 0, 1_000);
            var q100k = cards.Price(h100k, "max");
            var q120k = cards.Price(h120k, "max");
            Require(q120k.ApiUsd > q100k.ApiUsd * 4m, $"Precondition: Haiku 5.5 >100k switches to 5x pricing ({q100k.ApiUsd} vs {q120k.ApiUsd}).");

            var reads = new UnifiedReading[]
            {
                new(t0, 0.0, reset, 0.1, "round", "max", "acct-haiku"),
                new(t0.AddMinutes(7), 1.0, reset, 0.1, "round", "max", "acct-haiku"),
                new(t0.AddMinutes(12), 6.0, reset, 0.1, "round", "max", "acct-haiku"),
                new(t0.AddMinutes(17), 12.0, reset, 0.1, "round", "max", "acct-haiku"),
                new(t0.AddMinutes(25), 14.0, reset, 0.1, "round", "max", "acct-haiku"),
            };
            var res = engine.EvaluatePool(
                new("claude", "acct-haiku", "max", "five_hour", "5h", 300, reads, [h100k, h100k1, h120k, hCacheCross], ["claude-haiku-5-5"]),
                t0.AddMinutes(30));
            decimal totalExactUsd = q100k.ApiUsd + cards.Price(h100k1, "max").ApiUsd + q120k.ApiUsd + cards.Price(hCacheCross, "max").ApiUsd;
            decimal expectedPool = totalExactUsd / 0.14m;
            Require(res.PoolRoundUsd is { Value: > 0m }
                    && Math.Abs(res.PoolRoundUsd.Value - expectedPool) / expectedPool < 0.25m,
                $"Haiku 5.5 100k-150k long-prompt calls must be priced at 5x (~${expectedPool:F2}), got {res.PoolRoundUsd}.");

            // Tier=null on OpenAI gpt-6.2-sol must stay ExactOfficial (not FamilyPrior!)
            var oaT = new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
            var nullTierCall = new UnifiedCall(oaT.AddMinutes(5), "openai", "gpt-6.2-sol", null!, 1_000_000, 0, 0, 0, 0);
            var oaReads = new UnifiedReading[]
            {
                new(oaT, 0.0, oaT.AddDays(7), 1.0, "round", "pro", "acct-nt"),
                new(oaT.AddMinutes(10), 1.0, oaT.AddDays(7), 1.0, "round", "pro", "acct-nt"),
            };
            var oaRes = engine.EvaluatePool(
                new("openai", "acct-nt", "pro", "codex:7d", "7d", 10080, oaReads, [nullTierCall], ["gpt-6.2-sol"]),
                oaT.AddMinutes(15));
            Require(oaRes.FindModel("gpt-6.2-sol")!.PriceTier == ForecastPriceTier.ExactOfficial,
                $"Tier=null OpenAI gpt-6.2-sol must remain ExactOfficial, got {oaRes.FindModel("gpt-6.2-sol")!.PriceTier}.");
        }

        // P1-2: Real quota halving immediately followed by model switch (exact Astra REVIEW-1 counterexample)
        // Prior: A $10x10 ($1000/rnd), B $5x10 ($500/rnd). Current: A $10x10, A $5x1 (halved!), B $2.50x10 (halved!).
        {
            var t0 = new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);
            var r1 = t0.AddDays(7);
            var r2 = t0.AddDays(14);
            var reads = new List<UnifiedReading>();
            var calls = new List<UnifiedCall>();
            var rng = new Random(4912);

            double u1 = 0.0;
            reads.Add(new(t0, 0.0, r1, 0.1, "round", "pro", "acct-p12"));
            for (int s = 1; s <= 20; s++)
            {
                var ts = t0.AddHours(s * 2);
                if (s <= 10)
                {
                    calls.Add(MakeCall(rng, ts.AddMinutes(-5), "openai", "gpt-6.3-astra", 10.0, 0.0));
                    u1 += 1.0;
                }
                else
                {
                    calls.Add(MakeCall(rng, ts.AddMinutes(-5), "openai", "gpt-6.2-sol", 5.0, 0.0));
                    u1 += 1.0;
                }
                reads.Add(new(ts, Math.Round(u1, 1), r1, 0.1, "round", "pro", "acct-p12"));
            }

            var t2 = t0.AddDays(7).AddHours(1);
            double u2 = 0.0;
            reads.Add(new(t2, 0.0, r2, 0.1, "round", "pro", "acct-p12"));
            DateTimeOffset asOf2 = t2;
            for (int s = 1; s <= 21; s++)
            {
                asOf2 = t2.AddHours(s * 2);
                if (s <= 10)
                    calls.Add(MakeCall(rng, asOf2.AddMinutes(-5), "openai", "gpt-6.3-astra", 10.0, 0.0));
                else if (s == 11)
                    calls.Add(MakeCall(rng, asOf2.AddMinutes(-5), "openai", "gpt-6.3-astra", 5.0, 0.0));
                else
                    calls.Add(MakeCall(rng, asOf2.AddMinutes(-5), "openai", "gpt-6.2-sol", 2.5, 0.0));
                u2 += 1.0;
                reads.Add(new(asOf2, Math.Round(u2, 1), r2, 0.1, "round", "pro", "acct-p12"));
            }

            var res = engine.EvaluatePool(
                new("openai", "acct-p12", "pro", "codex:7d", "7d", 10080, reads, calls, ["gpt-6.3-astra", "gpt-6.2-sol"]),
                asOf2);
            var mA = res.FindModel("gpt-6.3-astra")!;
            var mB = res.FindModel("gpt-6.2-sol")!;
            Require(res.Regime.ChangePointDetected
                    && mA.RoundUsd.Value is >= 400m and <= 650m
                    && mB.RoundUsd.Value is >= 200m and <= 310m,
                $"Real halving + model switch must keep changepoint (A~$500, B~$250, never ~$987), got cp={res.Regime.ChangePointDetected}, A={mA.RoundUsd}, B={mB.RoundUsd}.");
        }

        // P1-3 + P2-3: 100% A vs 80% A + 20% B (Step=0.0001) never mistakes mix shift for boundary noise,
        // and symmetric -then+ 2-step delayed debit combines cleanly without downgrading to T3.
        {
            var t0 = new DateTimeOffset(2026, 12, 15, 0, 0, 0, TimeSpan.Zero);
            var reset = t0.AddDays(7);
            var reads = new List<UnifiedReading> { new(t0, 0.0, reset, 0.0001, "round", "pro", "acct-p13") };
            var calls = new List<UnifiedCall>();
            var rng = new Random(4913);
            double u = 0.0;
            DateTimeOffset ts = t0;
            for (int i = 0; i < 8; i++)
            {
                ts = t0.AddHours(i + 1);
                if (i % 2 == 0)
                {
                    calls.Add(MakeCall(rng, ts.AddMinutes(-5), "openai", "gpt-6.3-astra", 20.0, 0.0));
                    u += 2.0; // $1000/round
                }
                else
                {
                    calls.Add(MakeCall(rng, ts.AddMinutes(-10), "openai", "gpt-6.3-astra", 16.0, 0.0));
                    calls.Add(MakeCall(rng, ts.AddMinutes(-5), "openai", "gpt-6.2-sol", 4.0, 0.0));
                    u += 2.4; // B is 2x ($500/round)
                }
                reads.Add(new(ts, Math.Round(u, 4), reset, 0.0001, "round", "pro", "acct-p13"));
            }
            var resMix = engine.EvaluatePool(
                new("openai", "acct-p13", "pro", "codex:7d", "7d", 10080, reads, calls, ["gpt-6.3-astra", "gpt-6.2-sol"]),
                ts);
            var solMix = resMix.FindModel("gpt-6.2-sol")!;
            Require(solMix.RoundUsd.Value is >= 450m and <= 560m,
                $"80/20 mix alternation on Step=0.0001 must not inflate EmpiricalBoundaryVar (Sol ~$500, not ~$660), got {solMix.RoundUsd}.");

            // P2-3: 15 steady steps ($20 -> 2%), then -then+ pair ($20 -> 1%, $20 -> 3%) on Step=0.1
            var tR = new DateTimeOffset(2026, 12, 16, 0, 0, 0, TimeSpan.Zero);
            var rReads = new List<UnifiedReading> { new(tR, 0.0, tR.AddDays(7), 0.1, "round", "pro", "acct-reb") };
            var rCalls = new List<UnifiedCall>();
            double ur = 0.0;
            DateTimeOffset tr = tR;
            for (int i = 1; i <= 17; i++)
            {
                tr = tR.AddMinutes(i * 15);
                rCalls.Add(MakeCall(rng, tr.AddMinutes(-5), "openai", "gpt-6.3-astra", 20.0, 0.0));
                ur += i == 16 ? 1.0 : i == 17 ? 3.0 : 2.0;
                rReads.Add(new(tr, Math.Round(ur, 1), tR.AddDays(7), 0.1, "round", "pro", "acct-reb"));
            }
            var resReb = engine.EvaluatePool(
                new("openai", "acct-reb", "pro", "codex:7d", "7d", 10080, rReads, rCalls, ["gpt-6.3-astra"]),
                tr);
            Require(!resReb.Regime.PendingChange && resReb.PoolConfidenceTier == ForecastConfidenceTier.T1_Calibrated,
                $"Symmetric -then+ delayed debit pair must combine cleanly into T1 (not PendingChange/T3), got tier={resReb.PoolConfidenceTier}, pend={resReb.Regime.PendingChange}.");
        }

        // P1-4 + P2-4: Claude intermediate different-regime call inside recovered window marks a gap (no $500 under-estimate!)
        {
            var t0 = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
            var reset = t0.AddHours(5);
            var links = new[]
            {
                new TokenScope.Core.ClaudeCode.Forecast.ClaudeIdentityLink("l1", "ch-1", "acct-x", "org-x", "open", t0.AddMinutes(-10), t0.AddMinutes(-10), "v2")
            };
            var bridges = new[]
            {
                new TokenScope.Core.ClaudeCode.Forecast.ClaudeIdentityBridge("personal", "ch-1", "acct-x", "org-x", "p-id")
            };
            var profiles = new[]
            {
                new TokenScope.Core.ClaudeCode.Forecast.ClaudePlanFact("p0", "ch-1", "acct-x", "org-x", "claude_max", "tA", t0.AddMinutes(-5), t0.AddMinutes(-5), SourceChannel: "home", IngestedAt: t0.AddMinutes(-5)),
                new TokenScope.Core.ClaudeCode.Forecast.ClaudePlanFact("p1", "ch-1", "acct-x", "org-x", "claude_enterprise", "tB", t0.AddMinutes(2), t0.AddMinutes(2), SourceChannel: "home", IngestedAt: t0.AddMinutes(2)),
                new TokenScope.Core.ClaudeCode.Forecast.ClaudePlanFact("p2", "ch-1", "acct-x", "org-x", "claude_max", "tA", t0.AddMinutes(2), t0.AddMinutes(5), SourceChannel: "home", IngestedAt: t0.AddMinutes(5)),
                new TokenScope.Core.ClaudeCode.Forecast.ClaudePlanFact("p3", "ch-1", "acct-x", "org-x", "claude_max", "tA", t0.AddMinutes(3), t0.AddMinutes(3), SourceChannel: "t3", IngestedAt: t0.AddMinutes(3)),
            };
            var readings = new[]
            {
                new TokenScope.Core.ClaudeCode.Forecast.ClaudeReadingFact("r0", "o0", "S2", "ch-1", t0, t0, "five_hour", reset, 0.0)
                    { AccountKey = "acct-x", OrgKey = "org-x", Plan = "claude_max", IsActive = true, Step = 0.1, Rounding = "round", ProofVisibleAt = t0 },
                new TokenScope.Core.ClaudeCode.Forecast.ClaudeReadingFact("r6", "o6", "S2", "ch-1", t0.AddMinutes(6), t0.AddMinutes(6), "five_hour", reset, 2.0)
                    { AccountKey = "acct-x", OrgKey = "org-x", Plan = "claude_max", IsActive = true, Step = 0.1, Rounding = "round", ProofVisibleAt = t0.AddMinutes(6) },
            };
            var calls = new[]
            {
                new TokenScope.Core.ClaudeCode.Forecast.ClaudeUsageFact("c1", t0.AddMinutes(1), t0.AddMinutes(1), "claude-opus-5-6", "standard", new(2_500_000, 0, 0, 0, 0))
                    { Instance = "ch-1", AccountKey = "acct-x", OrgKey = "org-x" },
                // At t=4 (before p2 ingested at t=5!), Login.At(t=4) sees p3's different Regime vs p0!
                new TokenScope.Core.ClaudeCode.Forecast.ClaudeUsageFact("c4", t0.AddMinutes(4), t0.AddMinutes(4), "claude-opus-5-6", "standard", new(2_500_000, 0, 0, 0, 0))
                    { Instance = "ch-1", AccountKey = "acct-x", OrgKey = "org-x" },
            };
            var decisions = new[]
            {
                new TokenScope.Core.ClaudeCode.Forecast.ClaudeDecisionFact("c1", 1, "acct-x", "owner", "v1", t0.AddMinutes(1), t0.AddMinutes(1)),
                new TokenScope.Core.ClaudeCode.Forecast.ClaudeDecisionFact("c4", 2, "acct-x", "owner", "v1", t0.AddMinutes(4), t0.AddMinutes(4)),
            };
            var asOf6 = t0.AddMinutes(6);
            var input = new TokenScope.Core.ClaudeCode.Forecast.ClaudeForecastInput(asOf6, asOf6)
            {
                Bridges = bridges, Links = links, Profiles = profiles, Readings = readings, Calls = calls, Decisions = decisions
            };
            var pools = TokenScope.Core.Forecast.Adapters.ClaudeQuotaAdapter.FromInput(input, asOf6, CancellationToken.None);
            var p5h = pools.Single(p => p.PoolKey == "five_hour");
            // Because c4 (same account/org, different regime) sits between r0 and r6, r6 MUST be marked IsGapBefore (never fitting $10 -> 2% = $500)!
            Require(p5h.Readings.Count == 2 && p5h.Readings[1].IsGapBefore,
                $"Intermediate different-regime same-account call must mark gap on subsequent reading, got count={p5h.Readings.Count}, IsGapBefore={(p5h.Readings.Count > 1 ? p5h.Readings[1].IsGapBefore : false)}.");

            // REVIEW-2 P2-4: Same Key with tied max RecordedAt conflicting A/B must be excluded order-independently (just like ClaudeSnapshot.Latest)
            var tiedA = new TokenScope.Core.ClaudeCode.Forecast.ClaudePlanFact("p-tied", "ch-1", "acct-x", "org-x", "claude_max", "tA", t0.AddMinutes(2), t0.AddMinutes(2), SourceChannel: "home", IngestedAt: t0.AddMinutes(2));
            var tiedB = new TokenScope.Core.ClaudeCode.Forecast.ClaudePlanFact("p-tied", "ch-1", "acct-x", "org-x", "claude_enterprise", "tB", t0.AddMinutes(2), t0.AddMinutes(2), SourceChannel: "home", IngestedAt: t0.AddMinutes(2));
            var pConfirm = new TokenScope.Core.ClaudeCode.Forecast.ClaudePlanFact("p-ok", "ch-1", "acct-x", "org-x", "claude_max", "tA", t0.AddMinutes(3), t0.AddMinutes(3), SourceChannel: "t3", IngestedAt: t0.AddMinutes(3));
            var poolsAB = TokenScope.Core.Forecast.Adapters.ClaudeQuotaAdapter.FromInput(
                new TokenScope.Core.ClaudeCode.Forecast.ClaudeForecastInput(asOf6, asOf6)
                {
                    Bridges = bridges, Links = links, Profiles = [profiles[0], tiedA, tiedB, pConfirm],
                    Readings = readings, Calls = [calls[0]], Decisions = [decisions[0]]
                }, asOf6, CancellationToken.None);
            var poolsBA = TokenScope.Core.Forecast.Adapters.ClaudeQuotaAdapter.FromInput(
                new TokenScope.Core.ClaudeCode.Forecast.ClaudeForecastInput(asOf6, asOf6)
                {
                    Bridges = bridges, Links = links, Profiles = [profiles[0], tiedB, tiedA, pConfirm],
                    Readings = readings, Calls = [calls[0]], Decisions = [decisions[0]]
                }, asOf6, CancellationToken.None);
            Require(poolsAB.Single(p => p.PoolKey == "five_hour").Calls.Count == 1
                    && poolsBA.Single(p => p.PoolKey == "five_hour").Calls.Count == 1,
                $"Tied conflicting revisions under same Key must keep minute-1 call identically in both row orders, got AB={poolsAB.Single(p => p.PoolKey == "five_hour").Calls.Count}, BA={poolsBA.Single(p => p.PoolKey == "five_hour").Calls.Count}.");

            // REVIEW-2 F3 supplementary: Conflicting profiles at same timestamp WITHOUT a confirming p3
            // (matches ClaudePlanIslandSpecs.Input(90, 150, null, 0): p2 ingested at t=5 resolves asOf6,
            // while at t=4 p1/p2 still conflict -> c4 has PlanAmbiguous=true -> marks gap instead of entering calls).
            var poolsAmbig = TokenScope.Core.Forecast.Adapters.ClaudeQuotaAdapter.FromInput(
                new TokenScope.Core.ClaudeCode.Forecast.ClaudeForecastInput(asOf6, asOf6)
                {
                    Bridges = bridges, Links = links,
                    Profiles = [profiles[0], profiles[1], profiles[2]],
                    Readings = readings, Calls = calls, Decisions = decisions
                }, asOf6, CancellationToken.None);
            var pAmbig = poolsAmbig.Single(p => p.PoolKey == "five_hour");
            Require(pAmbig.Calls.Count == 1 && pAmbig.Readings.Count == 2 && pAmbig.Readings[1].IsGapBefore,
                $"Unresolved ambiguous-plan call must mark gap and stay out of calls, got calls={pAmbig.Calls.Count}, gap={pAmbig.Readings[1].IsGapBefore}.");
        }

        // REVIEW-2 P1-2: 0.5-point resolved step on Step=0.1 meter ($2.50 -> 0.5pt) must still guard against Case B erasing real halving
        {
            var t0 = new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);
            var r1 = t0.AddDays(7);
            var r2 = t0.AddDays(14);
            var reads = new List<UnifiedReading>();
            var calls = new List<UnifiedCall>();
            double u1 = 0.0;
            reads.Add(new(t0, 0.0, r1, 0.1, "round", "pro", "acct-p12b"));
            for (int s = 1; s <= 20; s++)
            {
                var ts = t0.AddHours(s * 2);
                calls.Add(s <= 10
                    ? new UnifiedCall(ts.AddMinutes(-5), "openai", "gpt-6.3-astra", "standard", 1_250_000, 0, 0, 0, 0)
                    : new UnifiedCall(ts.AddMinutes(-5), "openai", "gpt-6.2-sol", "standard", 2_500_000, 0, 0, 0, 0));
                u1 += 1.0;
                reads.Add(new(ts, Math.Round(u1, 1), r1, 0.1, "round", "pro", "acct-p12b"));
            }

            var t2 = t0.AddDays(7).AddHours(1);
            double u2 = 0.0;
            reads.Add(new(t2, 0.0, r2, 0.1, "round", "pro", "acct-p12b"));
            DateTimeOffset asOf2 = t2;
            for (int s = 1; s <= 21; s++)
            {
                asOf2 = t2.AddHours(s * 2);
                if (s <= 10)
                {
                    calls.Add(new UnifiedCall(asOf2.AddMinutes(-5), "openai", "gpt-6.3-astra", "standard", 1_250_000, 0, 0, 0, 0));
                    u2 += 1.0;
                }
                else if (s == 11)
                {
                    // Exact Astra REVIEW-2 Row 3: $2.50 -> 0.5pt (5 ticks on 0.1-step meter)
                    calls.Add(new UnifiedCall(asOf2.AddMinutes(-5), "openai", "gpt-6.3-astra", "standard", 312_500, 0, 0, 0, 0));
                    u2 += 0.5;
                }
                else
                {
                    calls.Add(new UnifiedCall(asOf2.AddMinutes(-5), "openai", "gpt-6.2-sol", "standard", 1_250_000, 0, 0, 0, 0));
                    u2 += 1.0;
                }
                reads.Add(new(asOf2, Math.Round(u2, 1), r2, 0.1, "round", "pro", "acct-p12b"));
            }

            var res = engine.EvaluatePool(
                new("openai", "acct-p12b", "pro", "codex:7d", "7d", 10080, reads, calls, ["gpt-6.3-astra", "gpt-6.2-sol"]),
                asOf2);
            var mA = res.FindModel("gpt-6.3-astra")!;
            var mB = res.FindModel("gpt-6.2-sol")!;
            Require(res.Regime.ChangePointDetected
                    && mA.RoundUsd.Value is >= 450m and <= 550m
                    && mB.RoundUsd.Value is >= 225m and <= 275m,
                $"REVIEW-2 P1-2 (0.5pt Step=0.1 halving + switch) must keep changepoint and estimate A~$500/B~$250, got cp={res.Regime.ChangePointDetected}, A={mA.RoundUsd}, B={mB.RoundUsd}.");
        }

        // REVIEW-2 P2-5: Double-suffixed Claude Fable Fast ID must price identically ($1.60) in Price() and engine fast cache
        {
            var tF = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
            var fableFastCall = new UnifiedCall(tF.AddMinutes(5), "claude", "anthropic.claude-fable-5-2-20261119-v1:0", "fast", 100_000, 0, 0, 0, 0);
            var directQuote = UnifiedRateCardRegistry.Default.Price(fableFastCall, "claude_max");
            Require(directQuote.ApiUsd == 1.60m && directQuote.InputPerMillion == 16m,
                $"Double-suffixed Fable Fast must price at $1.60 ($16/M), got ApiUsd={directQuote.ApiUsd}, InPerM={directQuote.InputPerMillion}.");
            var fReads = new UnifiedReading[]
            {
                new(tF, 0.0, tF.AddHours(5), 0.1, "round", "claude_max", "acct-ff"),
                new(tF.AddMinutes(10), 1.0, tF.AddHours(5), 0.1, "round", "claude_max", "acct-ff"),
                new(tF.AddMinutes(20), 2.0, tF.AddHours(5), 0.1, "round", "claude_max", "acct-ff"),
                new(tF.AddMinutes(30), 3.0, tF.AddHours(5), 0.1, "round", "claude_max", "acct-ff")
            };
            var fCalls = new[]
            {
                fableFastCall,
                fableFastCall with { At = tF.AddMinutes(15) },
                fableFastCall with { At = tF.AddMinutes(25) }
            };
            var fRes = engine.EvaluatePool(
                new("claude", "acct-ff", "claude_max", "five_hour", "5h", 300, fReads, fCalls, ["claude-fable-5-2"]),
                tF.AddMinutes(35));
            Require(fRes.PoolRoundUsd is { Value: >= 145m and <= 175m },
                $"Engine fast cache on double-suffixed Fable Fast ($1.60 -> 1% => $160/round, never $80) got {fRes.PoolRoundUsd}.");
        }

        return Task.CompletedTask;
    }

    private static double Quantize(double trueUsed, double step, string rounding)
    {
        double clamped = Math.Clamp(trueUsed, 0.0, 100.0);
        double q = rounding switch
        {
            "floor" => Math.Floor(clamped / step) * step,
            "ceil" => Math.Ceiling(clamped / step) * step,
            _ => Math.Round(clamped / step, MidpointRounding.AwayFromZero) * step
        };
        return Math.Clamp(Math.Round(q, 4), 0.0, 100.0);
    }

    private static UnifiedCall MakeCall(
        Random rng,
        DateTimeOffset at,
        string provider,
        string modelId,
        double targetUsd,
        double cacheReadShare,
        double truePriceScale = 1.0,
        string tier = "standard")
    {
        double outShare = Math.Clamp((1.0 - cacheReadShare) * (0.14 + 0.08 * rng.NextDouble()), 0.005, 0.30);
        double cw5Share = provider == "claude" ? Math.Clamp((1.0 - cacheReadShare - outShare) * 0.15, 0.0, 0.15) : 0.0;
        double freshShare = Math.Max(0.005, 1.0 - cacheReadShare - outShare - cw5Share);
        var unit = UnifiedRateCardRegistry.Default.UnitQuoteForMix(provider, modelId, at, freshShare, cacheReadShare, cw5Share, 0.0, outShare, "pro", tier);
        double trueUsdPerM = Math.Max(0.01, (double)unit.ApiUsd * truePriceScale);
        double totalTok = Math.Max(1000.0, targetUsd / trueUsdPerM * 1_000_000.0);
        long cached = (long)Math.Round(totalTok * cacheReadShare);
        long cw5 = (long)Math.Round(totalTok * cw5Share);
        long outp = Math.Max(100L, (long)Math.Round(totalTok * outShare));
        long fresh = Math.Max(100L, (long)Math.Round(totalTok) - cached - cw5 - outp);
        return new UnifiedCall(at, provider, modelId, tier, fresh, cached, cw5, 0, outp);
    }
}
