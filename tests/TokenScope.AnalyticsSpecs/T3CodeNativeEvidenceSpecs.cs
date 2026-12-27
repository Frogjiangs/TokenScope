using System.Text.Json;
using TokenScope.Core.T3Code;

internal static class T3CodeNativeEvidenceSpecs
{
    public static async Task CodexOversizedRecordsPreserveValidNeighborsAsync()
    {
        await T3CodeSpecs.WithFixtureAsync(async fixture =>
        {
            const string session = "99999999-9999-4999-8999-999999999999";
            const string turn = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
            const string foreign = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
            await fixture.AddTurnAsync("oversized-gap", turn, null, DateTimeOffset.UtcNow.AddHours(-1),
                null, "codex", "codex", session);
            var path = Path.Combine(fixture.Root, "t3-codex", "sessions", "rollout-" + session + ".jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            foreach (var kind in new[] { "compacted", "response_item", "future_record", "turn_context" })
            {
                var oversized = JsonSerializer.Serialize(new
                {
                    timestamp = DateTimeOffset.UtcNow, type = kind,
                    payload = new { turn_id = foreign,
                        padding = new string('x', (kind == "turn_context" ? 33 : 17) * 1024 * 1024) }
                });
                var lines = new List<string>
                {
                    CodexMeta(session), CodexToken(100, 10, 20, 5, 100, 10, 20, 5),
                    CodexStarted(turn), CodexContext(turn, "requested-only"),
                    CodexToken(110, 12, 23, 6, 10, 2, 3, 1), oversized,
                    CodexToken(120, 14, 26, 7, 10, 2, 3, 1)
                };
                if (kind == "future_record")
                {
                    lines.Add(CodexStarted(turn));
                    lines.Add(CodexContext(turn, "requested-only"));
                    lines.Add(CodexToken(130, 16, 29, 8, 10, 2, 3, 1));
                }
                else if (kind == "turn_context")
                {
                    // The oversized context may belong to another turn: no
                    // tokens until an explicit matching context is observed.
                    lines.Add(CodexContext(turn, "requested-only"));
                    lines.Add(CodexToken(130, 16, 29, 8, 10, 2, 3, 1));
                }
                await File.WriteAllLinesAsync(path, lines);
                var service = new T3CodeAnalyticsService([Path.Combine(fixture.Root, "t3-home")]);
                var result = await service.GetOverviewAsync();
                Expect(result.Totals.InputTokens == 20 && result.Totals.OutputTokens == 6
                       && result.Totals.TotalTokens == 26 && result.Totals.TokenStatus == "partial",
                    $"Oversized {kind} dropped valid neighboring deltas or retained an invalid ownership context.");
                Console.WriteLine($"PASS oversized native {kind} preserves the two proven increments");
            }
        });
    }

    // Opt-in local probe. Pass one archive's root/session/turn on stdin;
    // neither the path, the identifiers nor message text are emitted.
    public static async Task ProbeArchiveAsync()
    {
        var root = Console.ReadLine()!;
        var session = Console.ReadLine()!;
        var turn = Console.ReadLine()!;
        var reader = new T3NativeEvidenceReader();
        T3NativeEvidenceTarget[] targets = [new("probe", "codex", session, turn, [root])];
        var cold = await reader.ReadAsync(targets, CancellationToken.None);
        var warm = await reader.ReadAsync(targets, CancellationToken.None);
        Expect(cold.FilesRead == 1 && cold.BytesRead > 0 && cold.Evidence.ContainsKey("probe"),
            "The archive did not yield a matched native turn.");
        var evidence = cold.Evidence["probe"];
        Expect(warm.BytesRead == 0 && warm.CacheHits == 1 && warm.Evidence["probe"].Usage == evidence.Usage,
            "The warm archive read changed or duplicated the turn.");
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            cold.FilesRead, cold.BytesRead, warm.CacheHits, evidence.Source, evidence.Usage
        }));
    }

    public static async Task ProbeLiveAsync()
    {
        var service = new T3CodeAnalyticsService();
        foreach (var phase in new[] { "cold", "warm" })
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var result = await service.GetOverviewAsync("all");
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                phase, elapsedMilliseconds = clock.Elapsed.TotalMilliseconds,
                result.GeneratedAt, result.Totals, result.Coverage,
                recoveredGroups = result.Models.Where(row => row.NativeUsageRecoveredTurns > 0)
                    .Select(row => new { row.Provider, row.ModelStatus,
                        row.NativeUsageRecoveredTurns, row.NativeKnownTokensAdded })
            }));
        }
    }

    public static async Task ClaudeUuidEvidenceFillsOnlyMissingFieldsAsync()
    {
        await T3CodeSpecs.WithFixtureAsync(async fixture =>
        {
            const string session = "11111111-1111-4111-8111-111111111111";
            const string reply = "22222222-2222-4222-8222-222222222222";
            var at = DateTimeOffset.UtcNow.AddHours(-1);
            await fixture.AddTurnAsync("claude-gap", reply, null, at, null,
                nativeSessionId: session);
            var path = Path.Combine(fixture.Root, "t3-claude", "projects", "project", session + ".jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllLinesAsync(path,
            [
                ClaudeReply("99999999-9999-4999-8999-999999999999", reply, "wrong-model", 900, 0, 0, 900),
                ClaudeReply(session, reply, "claude-observed-response", 5, 10, 3, 2),
                ClaudeReply(session, reply, "claude-observed-response", 5, 10, 3, 2)
            ]);
            var service = new T3CodeAnalyticsService([Path.Combine(fixture.Root, "t3-home")]);
            var first = await service.GetOverviewAsync();
            var row = first.Models.Single();
            Expect(first.Totals.InputTokens == 18 && first.Totals.OutputTokens == 2
                   && first.Totals.TotalTokens == 20 && first.Totals.TokenStatus == "partial"
                   && row.Model == "claude-observed-response" && row.TokenStatus == "partial",
                "A precise native assistant UUID was not recovered as a response-level lower bound.");
            Expect(first.Coverage.NativeModelRecoveredTurns == 1
                   && first.Coverage.NativeUsageRecoveredTurns == 1
                   && first.Coverage.NativeUsageLowerBoundTurns == 1
                   && first.Coverage.NativeKnownTokensAdded == 20
                   && row.NativeKnownTokensAdded == 20
                   && row.EvidenceSources.Contains("claude_native_assistant_uuid"),
                "Native additions were not auditable independently of model regrouping.");
            var hot = await service.GetOverviewAsync();
            Expect(hot.Totals.TotalTokens == 20 && hot.Coverage.NativeBytesRead == 0
                   && hot.Coverage.NativeCacheHits > 0,
                "A hot refresh reread the whole native transcript or counted its duplicate block twice.");

            await fixture.AddTurnAsync("claude-gap", reply, null, at,
                new { usageScope = "main_agent", usageStatus = "complete", inputTokens = 0,
                    outputTokens = 4, models = Array.Empty<string>() }, nativeSessionId: session);
            var modelOnly = await service.GetOverviewAsync();
            Expect(modelOnly.Totals.TotalTokens == 4 && modelOnly.Totals.TokenStatus == "complete"
                   && modelOnly.Coverage.NativeModelRecoveredTurns == 1
                   && modelOnly.Coverage.NativeUsageRecoveredTurns == 0
                   && modelOnly.Coverage.NativeKnownTokensAdded == 0,
                "Native model regrouping was counted as additional tokens or replaced complete T3 usage.");

            // Explicit T3 counters, including zero, cannot be overwritten or added to.
            await fixture.AddTurnAsync("claude-gap", reply, "t3-observed-model", at,
                new { usageScope = "main_agent", usageStatus = "complete", inputTokens = 0,
                    outputTokens = 4, models = new[] { "t3-observed-model" } }, nativeSessionId: session);
            var projected = await service.GetOverviewAsync();
            Expect(projected.Totals.TotalTokens == 4 && projected.Coverage.NativeKnownTokensAdded == 0
                   && projected.Coverage.NativeUsageRecoveredTurns == 0
                   && projected.Models.Single().Model == "t3-observed-model",
                "A native reply replaced or was added to already observed T3 counters/model.");
            var text = JsonSerializer.Serialize(first);
            Expect(!text.Contains("private-native-body", StringComparison.Ordinal)
                   && !text.Contains(reply, StringComparison.Ordinal)
                   && !text.Contains(session, StringComparison.Ordinal)
                   && !text.Contains(fixture.Root, StringComparison.OrdinalIgnoreCase),
                "Native evidence exposed text, raw ids, or local paths in the public DTO.");
        });
    }

    public static async Task CodexUsesOnlyMatchedDeltasAndFollowsAppendsAsync()
    {
        await T3CodeSpecs.WithFixtureAsync(async fixture =>
        {
            const string session = "33333333-3333-4333-8333-333333333333";
            const string turn = "44444444-4444-4444-8444-444444444444";
            var at = DateTimeOffset.UtcNow.AddHours(-1);
            await fixture.AddTurnAsync("codex-gap", turn, null, at, null, "codex", "codex", session);
            var path = Path.Combine(fixture.Root, "t3-codex", "sessions", "2026", "12", "02",
                "rollout-fixture-" + session + ".jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllLinesAsync(path,
            [
                CodexMeta(session),
                CodexToken(100, 10, 20, 5, 100, 10, 20, 5), // baseline, never an increment
                CodexStarted(turn), CodexContext(turn, "requested-context-only"),
                CodexToken(110, 12, 23, 6, 10, 2, 3, 1),
                CodexToken(110, 12, 23, 6, 10, 2, 3, 1), // quota-only repeat
                CodexContext("55555555-5555-4555-8555-555555555555", "other-context"),
                CodexToken(210, 22, 43, 8, 100, 10, 20, 2), // wrong turn/context
                CodexContext(turn, "requested-context-only"),
                CodexToken(220, 24, 46, 9, 900, 2, 3, 1), // last/cumulative mismatch
                CodexToken(5, 1, 1, 0, 5, 1, 1, 0), // reset, never an increment
                CodexToken(12, 2, 3, 1, 7, 1, 2, 1)
            ]);
            // An archived copy must not duplicate the same accepted request.
            var copy = Path.Combine(fixture.Root, "t3-codex", "archived_sessions", Path.GetFileName(path));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(path, copy);
            // A malformed compressed sibling must not discard usable pages.
            await File.WriteAllBytesAsync(Path.ChangeExtension(copy, null) + "_bad.jsonl.zst", [1, 2, 3, 4]);
            var service = new T3CodeAnalyticsService([Path.Combine(fixture.Root, "t3-home")]);
            var first = await service.GetOverviewAsync();
            Expect(first.Totals.InputTokens == 17 && first.Totals.OutputTokens == 5
                   && first.Totals.TotalTokens == 22 && first.Totals.TokenStatus == "partial"
                   && first.Models.Single().ModelStatus == "unknown"
                   && first.Coverage.NativeModelRecoveredTurns == 0
                   && first.Coverage.NativeKnownTokensAdded == 22,
                "Codex native recovery accepted a cumulative/repeated/mismatched/foreign token event or a context model.");
            var hot = await service.GetOverviewAsync();
            Expect(hot.Totals.TotalTokens == 22 && hot.Coverage.NativeBytesRead == 0,
                "A warm Codex evidence refresh rescanned or recounted existing bytes.");
            var extra = CodexToken(21, 3, 7, 2, 9, 1, 4, 1);
            await File.AppendAllTextAsync(path, extra[..^1]);
            var partialLine = await service.GetOverviewAsync();
            Expect(partialLine.Totals.TotalTokens == 22,
                "An incomplete native JSONL record was admitted.");
            await File.AppendAllTextAsync(path, extra[^1..] + "\n");
            var growing = await service.GetOverviewAsync();
            Expect(growing.Totals.TotalTokens == 35 && growing.Coverage.NativeKnownTokensAdded == 35
                   && growing.Totals.TokenStatus == "partial" && growing.Coverage.NativeBytesRead > 0,
                "A running same-thread turn did not grow from newly appended complete native evidence.");
        });
    }

    public static async Task UnsafeReferencesCannotSelectNativeFilesAsync()
    {
        await T3CodeSpecs.WithFixtureAsync(async fixture =>
        {
            await fixture.AddTurnAsync("unsafe", "../escape", null, DateTimeOffset.UtcNow.AddHours(-1), null,
                nativeSessionId: "../escape");
            var service = new T3CodeAnalyticsService([Path.Combine(fixture.Root, "t3-home")]);
            var result = await service.GetOverviewAsync();
            Expect(result.Totals.TotalTokens is null && result.Coverage.NativeUsageRecoveredTurns == 0
                   && result.Coverage.NativeBytesRead == 0,
                "An untrusted native reference escaped the configured local source roots.");
        });
    }

    public static async Task CodexRejectsForeignSessionsAndUnanchoredContextsAsync()
    {
        await T3CodeSpecs.WithFixtureAsync(async fixture =>
        {
            const string session = "66666666-6666-4666-8666-666666666666";
            const string turn = "77777777-7777-4777-8777-777777777777";
            const string foreign = "88888888-8888-4888-8888-888888888888";
            await fixture.AddTurnAsync("foreign-proof", turn, null, DateTimeOffset.UtcNow.AddHours(-1),
                null, "codex", "codex", session);
            var path = Path.Combine(fixture.Root, "t3-codex", "sessions", "rollout-" + session + ".jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllLinesAsync(path,
            [
                CodexMeta(foreign), CodexStarted(turn), CodexContext(turn, "requested-only"),
                CodexToken(100, 10, 20, 2, 100, 10, 20, 2),
                CodexToken(110, 11, 22, 3, 10, 1, 2, 1),
                CodexMeta(session), CodexStarted(turn), CodexContext(foreign, "stale-context"),
                CodexToken(200, 20, 40, 4, 200, 20, 40, 4),
                CodexToken(210, 21, 42, 5, 10, 1, 2, 1),
                CodexStarted(turn), CodexContext(turn, "requested-only"),
                CodexToken(220, 22, 44, 6, 10, 1, 2, 1, foreign),
                CodexContext(turn, "requested-only"), // no fresh matching start after foreign evidence
                CodexToken(230, 23, 46, 7, 10, 1, 2, 1),
                CodexToken(240, 24, 48, 8, 10, 1, 2, 1)
            ]);
            var result = await new T3CodeAnalyticsService([Path.Combine(fixture.Root, "t3-home")])
                .GetOverviewAsync();
            Expect(result.Totals.TotalTokens is null && result.Totals.TokenStatus == "unavailable"
                   && result.Models.Single().Model is null && result.Coverage.NativeUsageRecoveredTurns == 0,
                "An unrelated native session/child event or a context without a fresh anchor entered T3 usage.");
        });
    }

    private static string ClaudeReply(string session, string uuid, string model, long input, long cached,
        long created, long output) => JsonSerializer.Serialize(new
    {
        type = "assistant", uuid, sessionId = session, timestamp = DateTimeOffset.UtcNow,
        message = new { id = "message-for-" + uuid, model,
            content = new[] { new { type = "text", text = "private-native-body" } },
            usage = new { input_tokens = input, cache_read_input_tokens = cached,
                cache_creation_input_tokens = created, output_tokens = output } }
    });

    private static string CodexMeta(string session) => JsonSerializer.Serialize(new
        { timestamp = DateTimeOffset.UtcNow, type = "session_meta", payload = new { id = session } });
    private static string CodexStarted(string turn) => JsonSerializer.Serialize(new
        { timestamp = DateTimeOffset.UtcNow, type = "event_msg", payload = new { type = "task_started", turn_id = turn } });
    private static string CodexContext(string turn, string model) => JsonSerializer.Serialize(new
        { timestamp = DateTimeOffset.UtcNow, type = "turn_context", payload = new { turn_id = turn, model } });
    private static string CodexToken(long input, long cached, long output, long reasoning,
        long lastInput, long lastCached, long lastOutput, long lastReasoning,
        string? threadId = null) => JsonSerializer.Serialize(new
        { timestamp = DateTimeOffset.UtcNow, type = "event_msg", payload = new { type = "token_count", thread_id = threadId, info = new
            { total_token_usage = new { input_tokens = input, cached_input_tokens = cached,
                output_tokens = output, reasoning_output_tokens = reasoning, total_tokens = input + output },
              last_token_usage = new { input_tokens = lastInput, cached_input_tokens = lastCached,
                output_tokens = lastOutput, reasoning_output_tokens = lastReasoning, total_tokens = lastInput + lastOutput } } } });

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
