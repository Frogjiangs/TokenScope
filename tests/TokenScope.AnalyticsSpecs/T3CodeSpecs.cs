using System.Net;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Collectors;
using TokenScope.Core.Configuration;
using TokenScope.Core.Domain;
using TokenScope.Core.Hosting;
using TokenScope.Core.Ingestion;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;
using TokenScope.Core.T3Code;

internal static class T3CodeSpecs
{
    public static async Task ApiKeepsHistoricalModelsAndNativeLedgersAsync()
    {
        await WithFixtureAsync(async fixture =>
        {
            var at = DateTimeOffset.UtcNow.AddHours(-1);
            await fixture.AddTurnAsync("turn-a", "native-a", "claude-old", at,
                Usage(1_000, 50, 600, 300, 20, ["claude-old"]));
            await fixture.AddTurnAsync("turn-b", "native-b", "claude-new", at.AddMinutes(1),
                Usage(2_000, 70, 1_000, 900, 20, ["claude-new"]));
            await fixture.AddTurnAsync("turn-c", "native-c", "gpt-future-id", at.AddMinutes(2),
                Usage(100, 30, 80, 0, 10, ["gpt-future-id"]), "codex", "codex");
            // The same native turn can be restored under another T3 projection id.
            await fixture.AddTurnAsync("turn-a-copy", "native-a", "claude-old", at,
                Usage(1_000, 50, 600, 300, 20, ["claude-old"]));

            using var unauthorized = await fixture.Client.GetAsync(fixture.Uri("7d"));
            Expect(unauthorized.StatusCode == HttpStatusCode.Unauthorized,
                "The T3 route accepted an unauthenticated request.");
            fixture.Authorize();
            using var response = await fixture.Client.GetAsync(fixture.Uri("7d"));
            Expect(response.StatusCode == HttpStatusCode.OK,
                $"T3 monitoring route should exist, got {(int)response.StatusCode}.");
            Expect(response.Headers.CacheControl?.NoStore == true,
                "T3 usage response was cacheable outside the local authenticated session.");
            var text = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var totals = root.GetProperty("totals");
            Expect(totals.GetProperty("turns").GetInt32() == 3,
                "A restored native turn was counted twice.");
            Expect(totals.GetProperty("inputTokens").GetInt64() == 3_100
                   && totals.GetProperty("outputTokens").GetInt64() == 150
                   && totals.GetProperty("totalTokens").GetInt64() == 3_250,
                "Cached input, cache creation, or reasoning was added to inclusive totals again.");
            var models = root.GetProperty("models").EnumerateArray().ToArray();
            Expect(models.Any(row => row.GetProperty("model").GetString() == "claude-old"
                                     && row.GetProperty("totalTokens").GetInt64() == 1_050),
                "The historical response model was replaced by the current thread selection.");
            Expect(models.Any(row => row.GetProperty("model").GetString() == "gpt-future-id"),
                "An unfamiliar actual model id was discarded.");
            Expect(!text.Contains("request-secret", StringComparison.Ordinal)
                   && !text.Contains("private-body", StringComparison.Ordinal)
                   && !text.Contains("billing@example.invalid", StringComparison.Ordinal)
                   && !text.Contains("native-a", StringComparison.Ordinal)
                   && !text.Contains(fixture.Root, StringComparison.OrdinalIgnoreCase),
                "The public T3 DTO exposed message content, credentials, billing identity, paths, or raw request ids.");
            Expect(root.GetProperty("usageScope").GetString() == "main_agent"
                   && root.GetProperty("overlapsNativeLedgers").GetBoolean(),
                "The T3 view lost its main-agent and provider-overlap semantics.");

            using var again = await fixture.GetAsync("7d");
            Expect(again.RootElement.GetProperty("totals").GetProperty("totalTokens").GetInt64() == 3_250,
                "Reading the T3 client view changed its cumulative usage.");
            var claude = await fixture.ClaudeStore.GetTotalsAsync();
            Expect(claude.Messages == 1 && claude.InputTokens == 17 && claude.OutputTokens == 3,
                "T3 turns were ingested into the existing Claude Desktop/unassigned ledger.");
            var unassigned = await fixture.ClaudeStore.GetMessagesAsync(
                DateTimeOffset.MinValue, DateTimeOffset.MaxValue, accountKey: "unassigned");
            Expect(unassigned.Count == 1,
                "T3 instance-only usage polluted the Claude account-unassigned bucket.");
            var codex = await fixture.Repository.GetSessionsAsync();
            Expect(codex.Count == 0, "A T3 view read inserted Codex sessions into the native ledger.");
        });
    }

    public static async Task MissingMixedPartialAndZeroStayDistinctAsync()
    {
        await WithFixtureAsync(async fixture =>
        {
            fixture.Authorize();
            var at = DateTimeOffset.UtcNow.AddHours(-1);
            await fixture.AddTurnAsync("zero", "zero", "zero-model", at,
                Usage(0, 0, 0, 0, 0, ["zero-model"]));
            await fixture.AddTurnAsync("partial", "partial", "partial-model", at,
                new { usageStatus = "partial", usageScope = "main_agent", inputTokens = 10,
                    models = new[] { "partial-model" } });
            await fixture.AddTurnAsync("missing", "missing", null, at, null);
            await fixture.AddTurnAsync("mixed", "mixed", "mixed-b", at,
                Usage(20, 2, 10, 0, 1, ["mixed-a", "mixed-b"]));
            await fixture.AddTurnAsync("bad", "bad", "invalid-counter", at,
                new { usageStatus = "complete", usageScope = "main_agent", inputTokens = -8,
                    outputTokens = "9", models = new[] { "invalid-counter" } });
            using var doc = await fixture.GetAsync("7d");
            var root = doc.RootElement;
            var models = root.GetProperty("models").EnumerateArray().ToArray();
            var zero = models.Single(row => row.GetProperty("model").GetString() == "zero-model");
            Expect(zero.GetProperty("totalTokens").GetInt64() == 0
                   && zero.GetProperty("tokenStatus").GetString() == "complete",
                "Explicit zero usage became missing or partial.");
            var partial = models.Single(row => row.GetProperty("model").GetString() == "partial-model");
            Expect(partial.GetProperty("inputTokens").GetInt64() == 10
                   && partial.GetProperty("outputTokens").ValueKind == JsonValueKind.Null
                   && partial.GetProperty("tokenStatus").GetString() == "partial",
                "A missing token component was silently filled with zero.");
            var unknown = models.Single(row => row.GetProperty("modelStatus").GetString() == "unknown");
            Expect(unknown.GetProperty("model").ValueKind == JsonValueKind.Null
                   && unknown.GetProperty("totalTokens").ValueKind == JsonValueKind.Null
                   && unknown.GetProperty("requestedModels").EnumerateArray().Any(
                       value => value.GetString() == "current-requested-model"),
                "The requested/current model was substituted for absent historical model evidence.");
            var mixed = models.Single(row => row.GetProperty("modelStatus").GetString() == "mixed");
            Expect(mixed.GetProperty("model").ValueKind == JsonValueKind.Null
                   && mixed.GetProperty("observedModels").GetArrayLength() == 2
                   && mixed.GetProperty("turns").GetInt32() == 1
                   && mixed.GetProperty("totalTokens").GetInt64() == 22,
                "A mixed-model turn was split or wholly attributed to its final model.");
            var invalid = models.Single(row => row.GetProperty("model").GetString() == "invalid-counter");
            Expect(invalid.GetProperty("totalTokens").ValueKind == JsonValueKind.Null
                   && invalid.GetProperty("tokenStatus").GetString() == "unavailable",
                "Invalid or negative token counters were accepted as exact zero usage.");
            var coverage = root.GetProperty("coverage");
            Expect(coverage.GetProperty("completeTurns").GetInt32() == 2
                   && coverage.GetProperty("partialTurns").GetInt32() == 1
                   && coverage.GetProperty("unavailableTurns").GetInt32() == 2
                   && coverage.GetProperty("mixedModelTurns").GetInt32() == 1
                   && root.GetProperty("totals").GetProperty("totalTokens").GetInt64() == 32,
                "Coverage or known partial totals did not conserve recorded turns.");
        });
    }

    public static async Task SupplierScopesConserveUsageAsync()
    {
        await WithFixtureAsync(async fixture =>
        {
            var now = DateTimeOffset.UtcNow;
            var at = now.AddHours(-1);
            await fixture.AddTurnAsync("native", "n", "same", at, Usage(100, 1, 90, 0, 1, ["same"]), "codex", "openai");
            await fixture.AddTurnAsync("school", "s", "same", at, Usage(200, 2, 0, 0, 0, ["same"]));
            await fixture.AddTurnAsync("personal", "p", "same", at, Usage(300, 3, 0, 0, 0, ["same"]), "claudeAgent", "personal");
            await fixture.AddTurnAsync("ag", "g", "same", at, Usage(400, 4, 50, 0, 0, ["same"]), "antigravity", "ag");
            await fixture.AddTurnAsync("copy", "g", "same", at, Usage(400, 4, 50, 0, 0, ["same"]), "antigravity", "ag");
            await fixture.AddTurnAsync("no-usage", "m", null, at, null, "antigravity", "ag");
            await fixture.AddTurnAsync("unassigned", "u", "same", at, Usage(500, 5, 0, 0, 0, ["same"]), "otherDriver", "unmapped");
            const string flash = "deepseek-v4.1-flash:1214";
            await fixture.AddTurnAsync("o1", "o", flash, at, Usage(120, 7, 80, 0, 1, [flash]), "claudeAgent", "claudeAgent");
            await fixture.AddTurnAsync("g1", "g1", null, at, Usage(80, 3, 55, 0, 1, ["opencode-go/deepseek-v4.1-flash"]), "opencode", "opencode");
            await fixture.AddTurnAsync("g1copy", "g1", null, at, Usage(80, 3, 55, 0, 1, ["opencode-go/deepseek-v4.1-flash"]), "opencode", "opencode");
            fixture.Authorize();
            using var all = await fixture.GetAsync("48h");
            Expect(all.RootElement.GetProperty("totals").GetProperty("totalTokens").GetInt64() == 1_725,
                "Supplier slicing changed the unfiltered T3 total.");
            foreach (var (supplier, tokens, turns) in new[] {
                ("openai", 101L, 1), ("anthropic", 505L, 2), ("google", 404L, 2), ("deepseek", 210L, 2), ("other", 505L, 1) })
            {
                using var doc = await fixture.GetAsync("48h&supplier=" + supplier);
                var root = doc.RootElement;
                var rows = root.GetProperty("models").EnumerateArray().ToArray();
                var totals = root.GetProperty("totals");
                Expect(root.GetProperty("supplier").GetString() == supplier
                    && totals.GetProperty("totalTokens").GetInt64() == tokens
                    && totals.GetProperty("turns").GetInt32() == turns
                    && rows.Sum(x => x.GetProperty("turns").GetInt32()) == turns
                    && rows.Sum(x => x.GetProperty("totalTokens").ValueKind == JsonValueKind.Number ? x.GetProperty("totalTokens").GetInt64() : 0) == tokens
                    && root.GetProperty("timeline").EnumerateArray().Sum(b => b.GetProperty("totalTokens").GetInt64()) == tokens,
                    $"Mixed supplier scope in {supplier} totals, models or timeline.");
                if (supplier == "anthropic") Expect(rows.Length == 2, "Account instances were collapsed.");
                if (supplier == "google")
                {
                    var coverage = root.GetProperty("coverage");
                    Expect(coverage.GetProperty("unavailableTurns").GetInt32() == 1
                        && coverage.GetProperty("deduplicatedTurns").GetInt32() == 1
                        && !root.GetProperty("overlapsNativeLedgers").GetBoolean()
                        && rows.All(x => x.GetProperty("provider").GetString() == "antigravity")
                        && root.GetProperty("sources").EnumerateArray().SelectMany(s => s.GetProperty("instances").EnumerateArray())
                            .All(x => x.GetProperty("provider").GetString() == "antigravity"),
                        "A missing counter, duplicate turn, or other supplier leaked into Google.");
                }
            }
            using var invalid = await fixture.Client.GetAsync(fixture.Uri("48h&supplier=typo"));
            Expect(invalid.StatusCode == HttpStatusCode.BadRequest, "An unknown supplier returned every source.");
            await fixture.AddTurnAsync("lower", "lo", "only", now.AddHours(-48), Usage(11, 0, 0, 0, 0, ["only"]), "gemini", "gm");
            await fixture.AddTurnAsync("upper", "hi", "only", now, Usage(23, 0, 0, 0, 0, ["only"]), "gemini", "gm");
            var service = new T3CodeAnalyticsService([Path.Combine(fixture.Root, "t3-home")], () => now);
            var window = await service.GetOverviewAsync("48h", supplier: "google");
            Expect(window.Totals.TotalTokens == 415 && window.BucketMinutes == 60
                && window.StartsAt == now.AddHours(-48) && window.EndsAt == now,
                "Rolling 48 hours must be [now - 48h, now) even without a time zone.");

            // A projected subtotal that happens to equal a complete native span
            // still lacks independent proof of completeness.
            await fixture.ClaudeStore.ApplyAsync(Path.Combine(fixture.Root, "partial.jsonl"),
                "partial-session", "p", false, [new ClaudeTranscriptRecord(
                    ClaudeTranscriptKind.Usage, "partial-session", at)
                {
                    MessageKey = "partial-message", RecordUuid = "partial-line", Model = "same",
                    InputTokens = 32, OutputTokens = 5
                }], 1, 1, now);
            await fixture.AddTurnAsync("partial", "partial-line", "same", at.AddMinutes(1),
                new { usageScope = "main_agent", usageStatus = "partial", inputTokens = 32, outputTokens = 5 },
                instance: "partial-client", nativeSessionId: "partial-session");
            service.AttachClaudeLedger(fixture.ClaudeStore, () => new("ready", [], 0, now, now, 0, null));
            var partial = await service.GetOverviewAsync("48h", supplier: "anthropic");
            Expect(partial.Totals.TotalTokens == 542 && partial.Coverage.PartialTurns == 1
                   && partial.Overlap?.ClaudeTokens is ClaudeOverlapTokens
                       { Confirmed: 0, Unverified.T3MissingUsage: { Spans: 1, NativeTokens: 37 } },
                "A partial T3 row was dropped or treated as a confirmed complete Claude span.");
        });
    }

    public static async Task RangesAndLiveProjectionUpdatesStayConsistentAsync()
    {
        await WithFixtureAsync(async fixture =>
        {
            fixture.Authorize();
            var now = DateTimeOffset.UtcNow;
            await fixture.AddTurnAsync("recent", "recent", "model-one", now.AddHours(-1),
                Usage(10, 2, 0, 0, 0, ["model-one"]));
            await fixture.AddTurnAsync("day3", "day3", "model-two", now.AddDays(-3),
                Usage(20, 4, 0, 0, 0, ["model-two"]));
            await fixture.AddTurnAsync("day20", "day20", "model-three", now.AddDays(-20),
                Usage(30, 6, 0, 0, 0, ["model-three"]));
            await fixture.AddTurnAsync("day50", "day50", "model-four", now.AddDays(-50),
                Usage(40, 8, 0, 0, 0, ["model-four"]));
            foreach (var (range, turns, tokens) in new[]
                     { ("24h", 1, 12L), ("7d", 2, 36L), ("30d", 3, 72L), ("all", 4, 120L) })
            {
                using var doc = await fixture.GetAsync(range);
                var root = doc.RootElement;
                Expect(root.GetProperty("totals").GetProperty("turns").GetInt32() == turns
                       && root.GetProperty("totals").GetProperty("totalTokens").GetInt64() == tokens,
                    $"The {range} total used a different time range from the model view.");
                Expect(root.GetProperty("models").EnumerateArray().Sum(
                           row => row.GetProperty("totalTokens").GetInt64()) == tokens
                       && root.GetProperty("timeline").EnumerateArray().Sum(
                           row => row.GetProperty("totalTokens").GetInt64()) == tokens,
                    $"The {range} timeline, model rows, and summary did not conserve usage.");
                foreach (var model in root.GetProperty("models").EnumerateArray())
                {
                    Expect(model.GetProperty("timeline").EnumerateArray().Sum(
                               point => point.GetProperty("totalTokens").GetInt64())
                           == model.GetProperty("totalTokens").GetInt64()
                           && model.GetProperty("timeline").EnumerateArray().Sum(
                               point => point.GetProperty("turns").GetInt32())
                           == model.GetProperty("turns").GetInt32(),
                        $"The {range} per-model timeline did not preserve that model's selected-range usage.");
                }
            }
            await fixture.AddTurnAsync("recent-new", "recent-new", "model-new", now.AddMinutes(-2),
                Usage(50, 10, 0, 0, 0, ["model-new"]));
            using var changed = await fixture.GetAsync("24h");
            Expect(changed.RootElement.GetProperty("totals").GetProperty("totalTokens").GetInt64() == 72,
                "A newly committed provider turn was not visible on refresh.");
            using var badRange = await fixture.Client.GetAsync(fixture.Uri("forever"));
            Expect(badRange.StatusCode == HttpStatusCode.BadRequest,
                "An unsupported range silently selected a different history window.");
        });
    }

    public static async Task NamedCalendarAsync()
    {
        await WithFixtureAsync(async fixture =>
        {
            var midnight = DateTimeOffset.Parse("2026-11-01T04:00:00Z");
            var now = midnight.AddHours(25);
            foreach (var minute in new[] { -1, 0, 90, 150, 1499, 1500 })
                await fixture.AddTurnAsync($"dst{minute}", $"dst{minute}", "calendar",
                    midnight.AddMinutes(minute), Usage(5, 1, 0, 0, 0, ["calendar"]));
            var service = new T3CodeAnalyticsService([Path.Combine(fixture.Root, "t3-home")], () => now);
            var d = await service.GetOverviewAsync("7d", tz: "America/New_York");
            Expect(d.TimeZone == "America/New_York" && d.Timeline.Count == 2 &&
                d.Timeline[1].StartsAt == midnight && d.Timeline[1].EndsAt == now &&
                d.Timeline[1].Turns == 4 && d.From == midnight.AddDays(-5) && d.To == now &&
                d.Timeline.SequenceEqual(d.Models.Single().Timeline), "Daily T3 boundaries diverged.");
            var h = await service.GetOverviewAsync("24h", tz: "America/New_York");
            Expect(h.Timeline.Count == 3 && h.Timeline[0].StartsAt == midnight.AddHours(1)
                && h.Timeline[1].StartsAt == midnight.AddHours(2), "Repeated local 01:00 was collapsed.");
            fixture.Authorize();
            using var good = JsonDocument.Parse(await fixture.Client.GetStringAsync(fixture.Uri("all") + "&tz=America/New_York"));
            Expect(good.RootElement.GetProperty("timeZone").GetString() == "America/New_York", "T3 failed to echo tz.");
            using var bad = await fixture.Client.GetAsync(fixture.Uri("all") + "&tz=Invalid/Zone");
            Expect(bad.StatusCode == HttpStatusCode.BadRequest, "Invalid time zone was silently ignored.");
        });
    }

    public static async Task ModelTimelinesConserveBucketsAndMissingEvidenceAsync()
    {
        await WithFixtureAsync(async fixture =>
        {
            var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
            await fixture.AddTurnAsync("model-first", "model-first", "switched-model",
                now.AddHours(-3).AddMinutes(10), Usage(10, 2, 0, 0, 0, ["switched-model"]));
            await fixture.AddTurnAsync("model-first-copy", "model-first", "switched-model",
                now.AddHours(-3).AddMinutes(10), Usage(10, 2, 0, 0, 0, ["switched-model"]));
            await fixture.AddTurnAsync("model-second", "model-second", "switched-model",
                now.AddHours(-3).AddMinutes(40), Usage(20, 4, 0, 0, 0, ["switched-model"]));
            await fixture.AddTurnAsync("model-third", "model-third", "switched-model",
                now.AddHours(-2).AddMinutes(15), Usage(5, 1, 0, 0, 0, ["switched-model"]));
            await fixture.AddTurnAsync("model-zero", "model-zero", "zero-or-missing",
                now.AddHours(-2).AddMinutes(30), Usage(0, 0, 0, 0, 0, ["zero-or-missing"]));
            await fixture.AddTurnAsync("model-missing", "model-missing", "zero-or-missing",
                now.AddHours(-1).AddMinutes(10), null);
            await fixture.AddTurnAsync("model-partial", "model-partial", "partial-model",
                now.AddHours(-1).AddMinutes(20), new
                {
                    usageStatus = "partial", usageScope = "main_agent", inputTokens = 7,
                    models = new[] { "partial-model" }
                });
            await fixture.AddTurnAsync("model-unknown", "model-unknown", null,
                now.AddHours(-1).AddMinutes(30), null);
            await fixture.AddTurnAsync("model-mixed", "model-mixed", "mixed-b",
                now.AddHours(-1).AddMinutes(40), Usage(8, 2, 0, 0, 0, ["mixed-a", "mixed-b"]));
            var service = new T3CodeAnalyticsService([Path.Combine(fixture.Root, "t3-home")], () => now);
            var hourly = await service.GetOverviewAsync("24h");
            var switched = hourly.Models.Single(model => model.Model == "switched-model");
            Expect(hourly.BucketMinutes == 60 && switched.Turns == 3 && switched.TotalTokens == 42
                   && switched.Timeline.Count == 2
                   && switched.Timeline[0].StartsAt == new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.Zero)
                   && switched.Timeline[0].Turns == 2 && switched.Timeline[0].TotalTokens == 36
                   && switched.Timeline[1].StartsAt == new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero)
                   && switched.Timeline[1].Turns == 1 && switched.Timeline[1].TotalTokens == 6,
                "A per-model curve used the wrong bucket, copied native turns, or another model's usage.");
            var zeroAndMissing = hourly.Models.Single(model => model.Model == "zero-or-missing");
            Expect(zeroAndMissing.TotalTokens == 0 && zeroAndMissing.TokenStatus == "partial"
                   && zeroAndMissing.Timeline.Count == 2
                   && zeroAndMissing.Timeline[0].TotalTokens == 0
                   && zeroAndMissing.Timeline[0].TokenStatus == "complete"
                   && zeroAndMissing.Timeline[1].TotalTokens is null
                   && zeroAndMissing.Timeline[1].TokenStatus == "unavailable",
                "A per-model curve replaced missing usage with an observed zero or filled an unobserved bucket.");
            var partial = hourly.Models.Single(model => model.Model == "partial-model");
            Expect(partial.Timeline.Single().TotalTokens == 7
                   && partial.Timeline.Single().TokenStatus == "partial",
                "A per-model curve lost the known part of partial usage.");
            var unknown = hourly.Models.Single(model => model.ModelStatus == "unknown");
            var mixed = hourly.Models.Single(model => model.ModelStatus == "mixed");
            Expect(unknown.Model is null && unknown.Timeline.Single().TotalTokens is null
                   && unknown.Timeline.Single().TokenStatus == "unavailable"
                   && mixed.Model is null && mixed.ObservedModels.Count == 2
                   && mixed.Timeline.Single().Turns == 1 && mixed.Timeline.Single().TotalTokens == 10,
                "Per-model curves guessed an unknown model or split one mixed-model turn.");
            foreach (var range in new[] { "7d", "30d", "all" })
            {
                var daily = await service.GetOverviewAsync(range);
                var model = daily.Models.Single(row => row.Model == "switched-model");
                Expect(daily.BucketMinutes == 1_440 && model.Timeline.Count == 1
                       && model.Timeline[0].StartsAt == new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero)
                       && model.Timeline[0].Turns == 3 && model.Timeline[0].TotalTokens == 42,
                    $"The {range} model curve did not share the global UTC day buckets and selected range.");
            }
        });
    }

    public static async Task SourceFailuresRemainDifferentFromRecordedZeroAsync()
    {
        await WithFixtureAsync(async fixture =>
        {
            var home = Path.Combine(fixture.Root, "t3-home");
            var reader = new T3CodeAnalyticsService([home]);
            var empty = await reader.GetOverviewAsync();
            Expect(empty.State == "ready" && empty.Sources.Single().State == "empty"
                   && empty.Totals.TotalTokens == 0 && empty.Totals.TokenStatus == "complete",
                "An accessible empty T3 projection did not remain recorded zero.");

            await using (var locked = new FileStream(fixture.DatabasePath,
                             FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var unavailable = await reader.GetOverviewAsync();
                Expect(unavailable.State == "unavailable"
                       && unavailable.Sources.Single().State == "unreadable"
                       && unavailable.Totals.TotalTokens is null
                       && unavailable.Totals.TokenStatus == "unavailable",
                    "A sharing/permission failure was silently reported as zero use.");
            }

            var missingHome = Path.Combine(fixture.Root, "not-installed");
            var missing = await new T3CodeAnalyticsService([missingHome]).GetOverviewAsync();
            Expect(missing.State == "not_found" && missing.Sources.Single().State == "missing"
                   && missing.Totals.TotalTokens is null && !Directory.Exists(missingHome),
                "Missing T3 data created a database or became an exact-zero observation.");

            var oldHome = Path.Combine(fixture.Root, "old-t3");
            Directory.CreateDirectory(Path.Combine(oldHome, "userdata"));
            await using (var connection = new SqliteConnection(
                             $"Data Source={Path.Combine(oldHome, "userdata", "statev2.sqlite")};Pooling=False"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE legacy_messages (unused TEXT);";
                await command.ExecuteNonQueryAsync();
            }
            var unsupported = await new T3CodeAnalyticsService([oldHome]).GetOverviewAsync();
            Expect(unsupported.State == "unavailable"
                   && unsupported.Sources.Single().State == "unsupported_schema"
                   && unsupported.Totals.TotalTokens is null,
                "An unsupported T3 schema was mislabeled as an empty history.");

            await fixture.AddTurnAsync("configuration-test", "configuration-test", "historical-model",
                DateTimeOffset.UtcNow.AddHours(-1), Usage(5, 2, 0, 0, 0, ["historical-model"]));
            await File.WriteAllTextAsync(Path.Combine(home, "userdata", "settings.json"), "{");
            var invalidSettings = await reader.GetOverviewAsync();
            Expect(invalidSettings.State == "partial" && invalidSettings.Totals.TotalTokens == 7
                   && invalidSettings.Sources.Single().Error is not null
                   && invalidSettings.Sources.Single().Instances.Single().Enabled is null,
                "Unreadable settings hid valid historical usage or invented current instance state.");
        });
    }

    public static async Task EmptyReadableSourceCannotHideAnUnavailableSourceAsync()
    {
        await WithFixtureAsync(async fixture =>
        {
            var home = Path.Combine(fixture.Root, "t3-home");
            var lockedHome = Path.Combine(fixture.Root, "locked-t3");
            Directory.CreateDirectory(Path.Combine(lockedHome, "userdata"));
            var lockedDatabase = Path.Combine(lockedHome, "userdata", "statev2.sqlite");
            File.Copy(fixture.DatabasePath, lockedDatabase);
            var reader = new T3CodeAnalyticsService([home, lockedHome]);
            await using (var locked = new FileStream(lockedDatabase,
                             FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var unavailable = await reader.GetOverviewAsync();
                Expect(unavailable.State == "partial" && unavailable.Totals.Turns == 0
                       && unavailable.Totals.InputTokens is null
                       && unavailable.Totals.OutputTokens is null
                       && unavailable.Totals.TotalTokens is null
                       && unavailable.Totals.TokenStatus == "unavailable",
                    "An empty readable source hid an unreadable source behind a complete zero.");
                Expect(unavailable.Coverage.ReadableSources == 1
                       && unavailable.Coverage.UnavailableSources == 1
                       && unavailable.Coverage.SourceStatus == "partial"
                       && unavailable.Coverage.CompleteTurns == 0,
                    "Source coverage confused zero observed turns with complete source coverage.");
            }
            var recovered = await reader.GetOverviewAsync();
            Expect(recovered.Totals.TotalTokens == 0 && recovered.Totals.TokenStatus == "complete"
                   && recovered.Coverage.ReadableSources == 2
                   && recovered.Coverage.UnavailableSources == 0
                   && recovered.Coverage.SourceStatus == "complete",
                "Fully readable empty sources did not recover to recorded zero.");

            var oldHome = Path.Combine(fixture.Root, "unsupported-t3");
            Directory.CreateDirectory(Path.Combine(oldHome, "userdata"));
            await using (var connection = new SqliteConnection(
                             $"Data Source={Path.Combine(oldHome, "userdata", "statev2.sqlite")};Pooling=False"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE legacy_messages (unused TEXT);";
                await command.ExecuteNonQueryAsync();
            }
            var mixedReader = new T3CodeAnalyticsService([home, oldHome]);
            var emptyWithUnsupported = await mixedReader.GetOverviewAsync();
            Expect(emptyWithUnsupported.State == "partial"
                   && emptyWithUnsupported.Totals.TotalTokens is null
                   && emptyWithUnsupported.Totals.TokenStatus == "unavailable"
                   && emptyWithUnsupported.Coverage.SourceStatus == "partial",
                "An empty source converted an unsupported sibling schema into complete zero use.");

            await fixture.AddTurnAsync("known-subtotal", "known-subtotal", "known-model",
                DateTimeOffset.UtcNow.AddHours(-1), Usage(17, 3, 10, 0, 1, ["known-model"]));
            var subtotal = await mixedReader.GetOverviewAsync();
            Expect(subtotal.Totals.TotalTokens == 20 && subtotal.Totals.TokenStatus == "partial"
                   && subtotal.Models.Single().TotalTokens == 20
                   && subtotal.Models.Single().TokenStatus == "partial"
                   && subtotal.Models.Single().Timeline.Single().TotalTokens == 20
                   && subtotal.Models.Single().Timeline.Single().TokenStatus == "partial"
                   && subtotal.Timeline.Single().TotalTokens == 20
                   && subtotal.Timeline.Single().TokenStatus == "partial",
                "Known usage was lost or marked complete while a source remained unavailable.");
            Expect(subtotal.Coverage.CompleteTurns == 1
                   && subtotal.Coverage.PartialTurns == 0
                   && subtotal.Coverage.ReadableSources == 1
                   && subtotal.Coverage.UnavailableSources == 1,
                "Source incompleteness invented missing turns or reclassified an observed complete turn.");
        });
    }

    public static async Task MainAgentDoesNotAddBroaderOtherUsageAsync()
    {
        await WithFixtureAsync(async fixture =>
        {
            fixture.Authorize();
            await fixture.AddTurnAsync("main-and-other", "main-and-other", "main-model",
                DateTimeOffset.UtcNow.AddHours(-1), new
                {
                    usageStatus = "complete", usageScope = "main_agent", inputTokens = 1_000,
                    outputTokens = 40, cachedInputTokens = 600, cacheCreationTokens = 300,
                    reasoningTokens = 10, models = new[] { "main-model" }, hasSubagents = false,
                    otherUsage = new { inputTokens = 9_000, outputTokens = 5_000 }
                });
            using var doc = await fixture.GetAsync("7d");
            var root = doc.RootElement;
            Expect(root.GetProperty("totals").GetProperty("totalTokens").GetInt64() == 1_040
                   && root.GetProperty("models").EnumerateArray().Single()
                       .GetProperty("totalTokens").GetInt64() == 1_040
                   && root.GetProperty("timeline").EnumerateArray().Single()
                       .GetProperty("totalTokens").GetInt64() == 1_040,
                "The broader SDK ledger's otherUsage was charged to the observed main-agent model.");
        });
    }

    public static async Task CopiesAndUtcBoundariesConserveOneNativeTurnAsync()
    {
        await WithFixtureAsync(async fixture =>
        {
            var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
            await fixture.AddTurnAsync("edge", "edge", "edge-model", now.AddHours(-24),
                Usage(100, 20, 80, 0, 10, ["edge-model"]));
            await fixture.AddTurnAsync("before", "before", "before-model", now.AddHours(-24).AddTicks(-1),
                Usage(200, 40, 0, 0, 0, ["before-model"]));
            await fixture.AddTurnAsync("future", "future", "future-model", now.AddTicks(1),
                Usage(300, 60, 0, 0, 0, ["future-model"]));
            await fixture.AddTurnAsync("undated", "undated", "undated-model", now,
                Usage(400, 80, 0, 0, 0, ["undated-model"]));
            await fixture.AddTurnAsync("outside-final", "copied-outside", "outside-model", now.AddHours(-25),
                Usage(500, 100, 0, 0, 0, ["outside-model"]));
            await fixture.AddTurnAsync("stale-inside", "copied-outside", "outside-model", now.AddHours(-1),
                new { usageStatus = "partial", usageScope = "main_agent", inputTokens = 100,
                    models = new[] { "outside-model" } });
            await using (var connection = new SqliteConnection($"Data Source={fixture.DatabasePath};Pooling=False"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    UPDATE orchestration_v2_projection_provider_turns
                    SET started_at = NULL, completed_at = NULL WHERE provider_turn_id = 'undated';
                    """;
                await command.ExecuteNonQueryAsync();
            }
            var copyHome = Path.Combine(fixture.Root, "copied-t3");
            Directory.CreateDirectory(Path.Combine(copyHome, "userdata"));
            File.Copy(fixture.DatabasePath, Path.Combine(copyHome, "userdata", "statev2.sqlite"));
            var reader = new T3CodeAnalyticsService(
                [Path.Combine(fixture.Root, "t3-home"), copyHome], () => now);
            var first = await reader.GetOverviewAsync("24h");
            Expect(first.Totals.Turns == 1 && first.Totals.TotalTokens == 120
                   && first.Coverage.DeduplicatedTurns == 1,
                "Copies or inclusive/exclusive UTC boundaries counted the same native turn again.");
            Expect(first.Timeline.Single().StartsAt == new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero)
                   && first.Timeline.Single().TotalTokens == 120,
                "T3 hourly buckets used local rather than UTC boundaries.");
            Expect(first.Coverage.UndatedTurns == 1
                   && !first.Models.Any(model => model.Model is "undated-model" or "future-model"),
                "Undated or future turns were inserted into an observed historical bucket.");
            var combined = await new T3CodeAnalyticsService(
                [Path.Combine(fixture.Root, "t3-home"), Path.Combine(fixture.Root, "missing-source")], () => now)
                .GetOverviewAsync("24h");
            Expect(combined.State == "partial" && combined.Totals.TotalTokens == 120,
                "An independent missing source hid or zeroed readable T3 observations.");
        });
    }

    public static async Task CodexOverlapOnlyConfirmsIdenticalTurnsAsync()
    {
        await WithFixtureAsync(async fixture =>
        {
            var at = DateTimeOffset.UtcNow.AddHours(-1);
            async Task Turn(string id, object? usage) =>
                await fixture.AddTurnAsync(id, id, null, at, usage, "codex", "codex", "native");
            await Turn("equal", Usage(90, 10, 0, 0, 0, []));
            await Turn("missing", null);
            await Turn("partial-totals", new { usageStatus = "partial", usageScope = "main_agent",
                inputTokens = 19, outputTokens = 1, cachedInputTokens = 2, reasoningTokens = 0, cacheCreationTokens = 0 });
            await Turn("no-output", new { usageStatus = "partial", usageScope = "main_agent", inputTokens = 50 });
            await Turn("compaction", Usage(105, 5, 0, 0, 0, []));
            await Turn("small-gap", Usage(999, 0, 0, 0, 0, []));
            await Turn("component-gap", Usage(4, 6, 0, 0, 0, []));
            await Turn("t3-only", Usage(14, 1, 0, 0, 0, []));
            await fixture.AddTurnAsync("no-key", "", null, at, Usage(0, 0, 0, 0, 0, []), "codex", "codex", "native");
            await fixture.AddTurnAsync("no-key-again", "", null, at, Usage(0, 0, 0, 0, 0, []), "codex", "codex", "native");
            var service = new T3CodeAnalyticsService([Path.Combine(fixture.Root, "t3-home")]);
            service.AttachCodexLedger(new WindowLedger());
            var overview = await service.GetOverviewAsync("7d");
            var tokens = overview.Overlap!.CodexTokens as T3CodeOverlapTokens;
            Expect(tokens is { Confirmed: 120, T3Only: 15, NativeOnly: 30, MatchedTurns: 7,
                               NativeOnlySubagentTokens: 30, Basis: "turn_id" },
                "T3-only, native-only and exact overlap must be disjoint.");
            Expect(tokens is { ConfirmedResponses: 4, NativeOnlyResponses: 6, NativeOnlySubagentResponses: 3,
                               NativeOnlyResponsesWithoutKey: 3, NativeResponses: 17, UnmatchedTurns: 3,
                               UnmatchedTurnsWithoutKey: 2, UnmatchedTurnsWithoutUsage: 0,
                               Unverified.Mismatched.NativeResponses: 4, Unverified.T3MissingUsage.NativeResponses: 3 },
                "Native responses, including zero-token and unkeyed rows, must balance independently of T3 turns.");
            Expect(overview.Models.Sum(m => m.PartialTurns) == 2 && overview.Models.Sum(m => m.UnavailableTurns) == 1
                && overview.Coverage.PartialTurns == 2 && overview.Coverage.UnavailableTurns == 1,
                "Model/instance coverage must use the same observed rows as the top-level counts.");
            Expect(tokens!.Unverified.T3MissingUsage is { Spans: 2, NativeTokens: 550, T3Tokens: 50 },
                "The missing T3 projection was replaced by native usage.");
            Expect(tokens.Unverified.Mismatched is { Spans: 3, NativeTokens: 1_220, T3Tokens: 1_119,
                                                     AboveThresholdSpans: 1, Threshold: "1%" },
                "Compaction, a sub-1% difference or a component mismatch was counted as confirmed.");
            Expect(overview.Overlap.TimeZone == overview.TimeZone && overview.Overlap.From == overview.StartsAt
                   && overview.Overlap.To == overview.EndsAt,
                "Overlap and the selected T3 window must have identical boundaries.");
        });
    }

    private sealed class WindowLedger : ICodexTurnLedger
    {
        public Task<IReadOnlyDictionary<(string ThreadId, string TurnId), CodexTurnLedgerTotals>>
            GetTurnsAsync(IReadOnlyCollection<(string ThreadId, string TurnId)> turns, CancellationToken token) =>
            throw new InvalidOperationException("Overlap cannot use unbounded native totals.");

        public Task<IReadOnlyList<CodexTurnLedgerTotals>> GetTurnsInWindowAsync(
            DateTimeOffset? from, DateTimeOffset to, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<CodexTurnLedgerTotals>>([
                new("native", "equal", 3, 100, 0, ["gpt-test"], "root") { InputTokens = 90, OutputTokens = 10 },
                new("native", "missing", 2, 500, 0, ["gpt-test"], "root"),
                new("native", "partial-totals", 1, 20, 0, ["gpt-test"], "root")
                {
                    InputTokens = 19, OutputTokens = 1, CachedInputTokens = 2, ReasoningTokens = 0, CacheWriteTokens = 0
                },
                new("native", "no-output", 1, 50, 0, ["gpt-test"], "root") { InputTokens = 50, OutputTokens = 0 },
                new("native", "compaction", 2, 210, 100, ["gpt-test"], "root"),
                new("native", "small-gap", 1, 1000, 0, ["gpt-test"], "root"),
                new("native", "component-gap", 1, 10, 0, ["gpt-test"], "root") { InputTokens = 3, OutputTokens = 7 },
                new("child", "other", 1, 30, 0, ["gpt-test"], "subagent"),
                new("fork", "outside", 2, 0, 0, ["gpt-test"], "fork"),
                new("native", "", 3, 0, 0, ["gpt-test"], "root")
            ]);

        public Task<SourceCoverage> GetCoverageAsync(CancellationToken token) =>
            Task.FromResult(new SourceCoverage(new(0, 0), []));
    }

    private static object Usage(long input, long output, long cached, long created, long reasoning,
        string[] models) => new
    {
        usageStatus = "complete", usageScope = "main_agent", inputTokens = input,
        outputTokens = output, cachedInputTokens = cached, cacheCreationTokens = created,
        reasoningTokens = reasoning, models, hasSubagents = false
    };

    internal static async Task WithFixtureAsync(Func<Fixture, Task> run)
    {
        var root = Path.Combine(Path.GetTempPath(), "tokenscope-t3-specs", Guid.NewGuid().ToString("N"));
        var previous = Environment.GetEnvironmentVariable("T3CODE_HOME");
        Directory.CreateDirectory(root);
        Environment.SetEnvironmentVariable("T3CODE_HOME", Path.Combine(root, "t3-home"));
        try
        {
            await using var fixture = await Fixture.CreateAsync(root);
            await run(fixture);
        }
        finally
        {
            Environment.SetEnvironmentVariable("T3CODE_HOME", previous);
            // A read that was running when the host stopped closes its own connection a moment later.
            for (var attempt = 0; ; attempt++)
            {
                SqliteConnection.ClearAllPools();
                try
                {
                    Directory.Delete(root, recursive: true);
                    break;
                }
                catch (IOException) when (attempt < 100)
                {
                    await Task.Delay(20);
                }
            }
        }
    }

    internal sealed class Fixture : IAsyncDisposable
    {
        public required string Root { get; init; }
        public required string DatabasePath { get; init; }
        public required LocalDashboardHost Host { get; init; }
        public required CodexCollector Collector { get; init; }
        public required TelemetryRepository Repository { get; init; }
        public required ClaudeCodeStore ClaudeStore { get; init; }
        public HttpClient Client { get; } = new();

        public Uri Uri(string range) => new(Host.BaseUri!, $"api/v1/t3/overview?range={range}");

        public void Authorize()
        {
            var token = typeof(LocalDashboardHost).GetField("_accessToken",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(Host) as string;
            Client.DefaultRequestHeaders.Add("X-TokenScope-Token", token);
        }

        public async Task<JsonDocument> GetAsync(string range)
        {
            using var response = await Client.GetAsync(Uri(range));
            response.EnsureSuccessStatusCode();
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        }

        public static async Task<Fixture> CreateAsync(string root)
        {
            var userdata = Path.Combine(root, "t3-home", "userdata");
            var web = Path.Combine(root, "web");
            var sessions = Path.Combine(root, "sessions");
            Directory.CreateDirectory(userdata);
            Directory.CreateDirectory(web);
            Directory.CreateDirectory(sessions);
            await File.WriteAllTextAsync(Path.Combine(userdata, "settings.json"),
                JsonSerializer.Serialize(new
                {
                    defaultModelSelection = new { instanceId = "school", model = "current-requested-model" },
                    providerInstances = new Dictionary<string, object>
                    {
                        ["school"] = new { driver = "claudeAgent", enabled = true,
                            config = new { homePath = Path.Combine(root, "t3-claude"),
                                apiKey = "request-secret", email = "billing@example.invalid" } },
                        ["codex"] = new { driver = "codex", enabled = true,
                            config = new { homePath = Path.Combine(root, "t3-codex") } }
                    }
                }));
            await File.WriteAllTextAsync(Path.Combine(userdata, "desktop-last-started-version"), "0.1.13");
            var db = Path.Combine(userdata, "statev2.sqlite");
            await using (var connection = new SqliteConnection($"Data Source={db};Pooling=False"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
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
                    INSERT INTO orchestration_v2_projection_runs VALUES
                        ('run-one','{"modelSelection":{"model":"current-requested-model"}}');
                    INSERT INTO orchestration_v2_projection_run_attempts VALUES
                        ('attempt-one','run-one','{}');
                    """;
                await command.ExecuteNonQueryAsync();
            }
            var repository = new TelemetryRepository(Path.Combine(root, "native-codex.db"));
            await repository.InitializeAsync();
            var claude = new ClaudeCodeStore(Path.Combine(root, "native-claude.db"));
            await claude.InitializeAsync();
            await claude.ApplyAsync(Path.Combine(root, "desktop.jsonl"), "desktop-session", "project", false,
                [new ClaudeTranscriptRecord(ClaudeTranscriptKind.Usage, "desktop-session", DateTimeOffset.UtcNow)
                    { MessageKey = "native-a", Model = "claude-old", InputTokens = 17, OutputTokens = 3 }],
                1, 1, DateTimeOffset.UtcNow);
            var collector = new CodexCollector(new CodexCollectorOptions
                { SessionsRoot = sessions, CaptureMessageContent = false },
                new TelemetryIngestor(new CodexEventParser(), repository), repository);
            var host = new LocalDashboardHost(repository, collector,
                new SettingsStore(Path.Combine(root, "tokenscope-settings.json")), new CodexProcessMonitor(), web);
            await host.StartAsync();
            return new Fixture { Root = root, DatabasePath = db, Host = host, Collector = collector,
                Repository = repository, ClaudeStore = claude };
        }

        public async Task AddTurnAsync(string id, string nativeId, string? model, DateTimeOffset at,
            object? usage, string provider = "claudeAgent", string instance = "school",
            string? nativeSessionId = null, string? sourceThreadId = null)
        {
            var providerThread = sourceThreadId ?? "provider-thread-" + instance;
            await using var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT OR IGNORE INTO orchestration_v2_projection_provider_threads
                    VALUES ($thread,$driver,$instance,$instance,$threadJson);
                INSERT INTO orchestration_v2_projection_provider_turns
                    VALUES ($id,$thread,'attempt-one','completed',$at,$at,$turnJson)
                    ON CONFLICT(provider_turn_id) DO UPDATE SET payload_json=excluded.payload_json;
                """;
            command.Parameters.AddWithValue("$thread", providerThread);
            command.Parameters.AddWithValue("$driver", provider);
            command.Parameters.AddWithValue("$instance", instance);
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$at", at.ToString("O"));
            command.Parameters.AddWithValue("$threadJson", JsonSerializer.Serialize(new
                { driver = provider, providerInstanceId = instance,
                    nativeThreadRef = new { driver = provider,
                        nativeId = nativeSessionId ?? "native-session-" + instance },
                    nativeMetadata = new { title = "private-body" } }));
            command.Parameters.AddWithValue("$turnJson", JsonSerializer.Serialize(new
                { id, model, nativeTurnRef = new { driver = provider, nativeId },
                    turnTokenUsage = usage, text = "private-body", requestId = "request-secret" }));
            await command.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Host.DisposeAsync();
            await Collector.DisposeAsync();
        }
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
