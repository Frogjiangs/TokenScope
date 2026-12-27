using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;
using TokenScope.Core.Ingestion;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

internal static class TodaySubagentSpecs
{
    public static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("tokenscope-ux21-");
        try
        {
            var path = Path.Combine(root.FullName, "trace.db");
            var repository = new TelemetryRepository(path);
            await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
            var start = new DateTimeOffset(new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Local)).ToUniversalTime();
            var to = new DateTimeOffset(new DateTime(2026, 11, 1, 23, 59, 59, DateTimeKind.Local)).ToUniversalTime();
            var empty = await repository.GetTodaySubagentUsageAsync(to, true);
            Expect(empty.TodayFrom == start && empty.ExactTokens == 0 && empty.Rows.Count == 0, "Empty day or local midnight.");
            var parent = Guid.NewGuid().ToString();
            var child = Guid.NewGuid().ToString();
            var orphan = Guid.NewGuid().ToString();
            var branch = Guid.NewGuid().ToString();
            var ambiguous = Guid.NewGuid().ToString();
            var unknown = Guid.NewGuid().ToString();
            async Task Session(string id, string kind, string? owner) =>
                await repository.UpsertSessionAsync(new SessionSnapshot
                {
                    SessionId = id, Provider = "codex", SourcePath = Path.Combine(root.FullName, id + ".jsonl"),
                    ParentSessionId = owner, SessionKind = kind, ThreadSource = kind == "root" ? "user" : kind,
                    StartedAt = start.AddHours(-1), LastEventAt = to, Model = "not-the-serving-model",
                    Coverage = "full", Provenance = ProvenanceGrade.LocalExact
                });
            await Session(parent, "root", null);
            await Session(child, "subagent", parent);
            await Session(orphan, "subagent", Guid.NewGuid().ToString());
            await Session(branch, "fork", parent);
            await Session(ambiguous, "fork_ambiguous", null);
            await repository.SetSessionManualAliasAsync("codex", parent, "合成校对任务");
            await AddResponsesAsync(repository, root.FullName, child, parent, start, to);
            await SampleAsync(repository, orphan, start.AddHours(3), 77);
            await CodexResponseLedgerSpecs.RecordModelEventAsync(path, orphan, start.AddHours(2), "event-only");
            await SampleAsync(repository, unknown, start.AddHours(4), 33);
            await SampleAsync(repository, ambiguous, start.AddHours(5), 19);
            await SampleAsync(repository, parent, start.AddHours(6), 301);
            await SampleAsync(repository, branch, start.AddHours(7), 12);
            await SampleAsync(repository, orphan, start.AddHours(8), 777, baseline: true);
            await repository.InsertToolObservationAsync(new("collaboration-only", "codex", parent, start,
                "spawn_agent", "collaboration", "call-one", null, null));

            var summary = await repository.GetUsageSummaryAsync(to);
            var recent = await repository.GetRecentLedgerAsync(to, CancellationToken.None);
            var result = await repository.GetTodaySubagentUsageAsync(to, true);
            Expect(result.TodayFrom == recent.TodayFrom && result.To == recent.To
                && result.TodaySubagentTokens == recent.TodaySubagentTokens
                && result.ExactTokens == summary.Periods.Single(p => p.Key == "today").Exact.ReportedTotalTokens,
                "The trace is not the dashboard's local-day subset.");
            Expect(result is { ExactTokens: 912, TodaySubagentTokens: 547, AttributedTokens: 420,
                UnsplitTokens: 127, UnverifiedTokens: 52, OtherTokens: 313 }, "An activity, baseline or boundary changed totals.");
            var assigned = result.Rows.Where(x => x.Status == "attributed").ToArray();
            Expect(assigned.Length == 2 && assigned.All(x => x.TaskTitle == "合成校对任务" && x.TaskKey == parent[^12..]
                && x.SessionKey == child[^12..] && x.ModelSource == "record")
                && assigned.Single(x => x.ModelId == "served-a") is { Tokens: 200, Calls: 2 } first
                && first.FirstAt == start && first.LastAt == start.AddMinutes(1)
                && assigned.Single(x => x.ModelId == "served-b") is { Tokens: 220, Calls: 1 },
                "Wrong task, model switch, time or call count.");
            Expect(result.Rows.Single(x => x.Tokens == 77) is { Calls: null, TaskKey: null, ModelSource: "model_event" } missing
                && missing.Reasons.Contains("parent_missing") && missing.Reasons.Contains("unpaired")
                && result.Rows.Single(x => x.Tokens == 50) is { Calls: 1, Status: "unsplit", ModelSource: "turn_evidence" }
                && result.Rows.Count(x => x.Status == "unverified") == 2,
                "Unpaired records, unknown roles or turn-only evidence were promoted.");
            var payload = JsonSerializer.Serialize(result);
            Expect(!payload.Contains("not-the-serving-model") && !payload.Contains(child) && !payload.Contains(root.FullName)
                && !payload.Contains("resp-"), "Current model, raw path or response identifier escaped.");
            await SampleAsync(repository, orphan, start.AddHours(9), 15);
            var corrected = await repository.GetTodaySubagentUsageAsync(to, true);
            Expect(corrected.TodaySubagentTokens == 562 && corrected.To == result.To, "Late arrival hidden by an as-of cache.");

            // A second eligible delta at the same instant cannot claim the
            // same response ID twice. The response ledger counts it once.
            await SampleAsync(repository, child, start, 22, ordinalOffset: 1);
            var coincident = await repository.GetTodaySubagentUsageAsync(to, true);
            var legacy = coincident.LedgerGeneration == 1;
            Expect(legacy
                ? coincident.Rows.Any(x => x.Calls is null && x.Tokens == 132 && x.Reasons.Contains("ambiguous_response"))
                : coincident.TodaySubagentTokens == corrected.TodaySubagentTokens,
                "Multiple deltas manufactured extra verified calls.");
            var otherParent = Guid.NewGuid().ToString();
            await Session(otherParent, "root", null);
            await Session(child, "subagent", otherParent);
            var conflict = await repository.GetTodaySubagentUsageAsync(to, true);
            Expect(conflict.Rows.Single(x => x.ModelId == "served-b") is { TaskKey: null, Calls: 1 } disputed
                && disputed.Reasons.Contains("parent_conflict") && conflict.TodaySubagentTokens == coincident.TodaySubagentTokens,
                "The current session relationship overrode the original response's parent.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    private static async Task AddResponsesAsync(TelemetryRepository repository, string root,
        string child, string parent, DateTimeOffset start, DateTimeOffset to)
    {
        var sessions = Directory.CreateDirectory(Path.Combine(root, "sessions")).FullName;
        var lines = new List<string>();
        void Line(DateTimeOffset at, string type, object payload) => lines.Add(JsonSerializer.Serialize(
            new { ordinal = lines.Count, timestamp = at.UtcDateTime.ToString("O"), type, payload }));
        Line(start.AddMinutes(-1), "session_meta", new
        {
            id = child, session_id = parent, parent_thread_id = parent, thread_source = "subagent", model_provider = "openai"
        });
        async Task Response(DateTimeOffset at, long n, string? model)
        {
            var turn = "turn-" + lines.Count;
            Line(at, "turn_context", new { turn_id = turn, model = "turn-setting" });
            var usage = new { input_tokens = n, cached_input_tokens = 0, cache_write_input_tokens = 0,
                output_tokens = 0, reasoning_output_tokens = 0, total_tokens = n };
            Line(at, "token_usage_record", new { thread_id = child, session_id = parent, turn_id = turn, model,
                root_turn_id = turn, response_id = "resp-" + lines.Count, usage, turn_token_usage = usage, thread_token_usage = usage });
            Line(at, "event_msg", new { type = "token_count", info = new { total_token_usage = usage, last_token_usage = usage } });
            await SampleAsync(repository, child, at, n);
        }
        await Response(start.AddSeconds(-1), 999, "yesterday");
        await Response(start, 110, "served-a");
        await Response(start.AddMinutes(1), 90, "served-a");
        await Response(start.AddMinutes(2), 220, "served-b");
        await Response(start.AddMinutes(3), 50, null);
        await Response(to, 999, "outside");
        await File.WriteAllLinesAsync(Path.Combine(sessions, $"rollout-{child}.jsonl"), lines);
        var sweep = await new CodexResponseLedgerService(repository, [sessions]).SweepOnceAsync();
        Expect(sweep.ResponsesInserted == 6, "The synthetic response fixture was not ingested.");
    }

    private static async Task SampleAsync(TelemetryRepository repository, string id, DateTimeOffset at,
        long amount, bool baseline = false, int ordinalOffset = 0)
    {
        var usage = new TokenUsage(amount, 0, 0, 0, 0, amount);
        await repository.InsertTokenSampleAsync(new TokenSample(Guid.NewGuid().ToString(), "codex", id, at,
            usage, usage, baseline, ProvenanceGrade.LocalExact)
        {
            TokenOrdinal = at.UtcTicks + ordinalOffset,
            LogicalEventKey = EventKeyFactory.CreateLogicalToken("codex", id, at.UtcTicks + ordinalOffset),
            SemanticFingerprint = EventKeyFactory.CreateTokenSemanticFingerprint(at, usage, usage, null)
        });
    }

    private static void Expect(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
}
